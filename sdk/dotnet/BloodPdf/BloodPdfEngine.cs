using System.Diagnostics;
using System.Runtime.CompilerServices;
using Wasmtime;

namespace BloodPdf;

/// <summary>
/// Pure-Blood HTML5/CSS3-to-PDF 1.7 rendering engine backed by a zero-import WebAssembly instance running in Wasmtime.
/// </summary>
public sealed class BloodPdfEngine : IDisposable
{
    private readonly bool _shared;

    private readonly object _gate = new();
    private readonly Engine _engine;
    private readonly Wasmtime.Module _module;
    private readonly List<(string Family, byte[] Data, int Weight, bool Italic)> _fonts = new();
    private readonly Dictionary<string, byte[]> _images = new(StringComparer.Ordinal);
    private readonly List<PdfAttachment> _attachments = new();
    private Store? _store;
    private WasmInstance? _instance;
    private bool _disposed;

    /// <summary>
    /// ABI version reported by <c>bloodpdf_abi_version()</c>.
    /// </summary>
    public int AbiVersion { get; }

    /// <summary>
    /// Host imports required by the loaded Wasm module (always <c>0</c>).
    /// </summary>
    public int HostImportCount { get; }

    /// <summary>
    /// Raw byte length of the loaded <c>bloodpdf.wasm</c> binary.
    /// </summary>
    public int WasmBytesLength { get; }

    /// <summary>True when the embedded native image loaded. False for runtime compilation, including custom Wasm.</summary>
    public bool IsPrecompiled { get; }

    /// <summary>
    /// Initializes a new <see cref="BloodPdfEngine"/> from the embedded zero-import <c>bloodpdf.wasm</c> resource.
    /// </summary>
    public BloodPdfEngine()
        : this(EmbeddedRenderer.Shared.Value, null)
    {
    }

    /// <summary>
    /// Initializes a new <see cref="BloodPdfEngine"/> from a <c>bloodpdf.wasm</c> file path.
    /// </summary>
    public BloodPdfEngine(string wasmPath)
        : this(File.ReadAllBytes(wasmPath ?? throw new ArgumentNullException(nameof(wasmPath))))
    {
    }

    /// <summary>
    /// Initializes a new <see cref="BloodPdfEngine"/> from raw <c>bloodpdf.wasm</c> bytes.
    /// Verifies that the module has zero host imports before instantiation.
    /// </summary>
    public BloodPdfEngine(byte[] wasmBytes)
        : this(null, wasmBytes ?? throw new ArgumentNullException(nameof(wasmBytes)))
    {
    }

    private BloodPdfEngine(EmbeddedRenderer? renderer, byte[]? wasmBytes)
    {
        if (wasmBytes?.Length == 0)
            throw new BloodPdfException("bloodpdf.wasm bytes cannot be empty.");

        _shared = renderer != null;
        IsPrecompiled = renderer?.IsPrecompiled ?? false;
        WasmBytesLength = renderer?.WasmLength ?? wasmBytes!.Length;
        _engine = renderer?.Engine ?? new Engine();
        try
        {
            _module = renderer?.Module ?? Wasmtime.Module.FromBytes(_engine, "bloodpdf.wasm", wasmBytes!);

            HostImportCount = _module.Imports.Count;
            if (HostImportCount != 0)
            {
                var names = string.Join(", ", _module.Imports.Select(i => $"{i.ModuleName}.{i.Name}"));
                throw new BloodPdfException(
                    $"bloodpdf.wasm must have 0 host imports, found {HostImportCount}: {names}");
            }

            AbiVersion = Execute(() => GetInstance().AbiVersion);
        }
        catch
        {
            if (!_shared)
            {
                _module?.Dispose();
                _engine.Dispose();
            }
            throw;
        }
    }

    /// <summary>
    /// Persistently registers a TrueType (<c>.ttf</c>) font on this engine instance for UTF-8 text rendering.
    /// The engine keeps a private snapshot and reuses the parsed font while the Wasm instance stays warm.
    /// </summary>
    /// <param name="family">CSS font-family name (e.g. <c>"IBM Plex Sans"</c>).</param>
    /// <param name="ttfData">Raw TrueType font bytes.</param>
    /// <param name="weight">CSS numeric weight between 100 and 900 (default 400).</param>
    /// <param name="italic">Whether this font face is italic/oblique (default <see langword="false"/>).</param>
    /// <returns>Total number of registered fonts on this engine.</returns>
    public int RegisterFont(string family, byte[] ttfData, int weight = 400, bool italic = false)
    {
        if (string.IsNullOrWhiteSpace(family))
            throw new ArgumentException("Font registration requires a non-empty family name.", nameof(family));
        if (ttfData is null)
            throw new ArgumentNullException(nameof(ttfData));
        if (ttfData.Length == 0)
            throw new BloodPdfException($"Font \"{family}\" has empty TTF data.");

        return Execute(() =>
        {
            var snapshot = SnapshotFont(ttfData);
            var count = GetInstance().RegisterFont(family, snapshot, weight, italic);
            _fonts.Add((family, snapshot, weight, italic));
            return count;
        });
    }

    // Workers often register the same faces from different input buffers.
    // Reuse only exact, private copies. The bounded index owns no font bytes.
    private static readonly List<WeakReference<byte[]>> FontSnapshots = new();

    private static byte[] SnapshotFont(byte[] data)
    {
        lock (FontSnapshots)
        {
            for (var i = FontSnapshots.Count - 1; i >= 0; i--)
            {
                if (!FontSnapshots[i].TryGetTarget(out var existing))
                    FontSnapshots.RemoveAt(i);
                else if (data.AsSpan().SequenceEqual(existing))
                    return existing;
            }
            var copy = (byte[])data.Clone();
            if (FontSnapshots.Count == 32)
                FontSnapshots.RemoveAt(0);
            FontSnapshots.Add(new WeakReference<byte[]>(copy));
            return copy;
        }
    }

    /// <summary>Removes all persistently registered custom fonts.</summary>
    public void ClearFonts() => Execute(() =>
    {
        _instance?.ClearFonts();
        _fonts.Clear();
        return 0;
    });

    /// <summary>
    /// Persistently registers and pre-encodes an image (PNG/JPEG/BMP/GIF) on this engine instance.
    /// Reference it from HTML via <c>&lt;img src="name"&gt;</c> or <c>&lt;img src="bloodpdf://name"&gt;</c>.
    /// </summary>
    public int RegisterImage(string name, byte[] imageData)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Image registration requires a non-empty name.", nameof(name));
        if (imageData is null)
            throw new ArgumentNullException(nameof(imageData));
        if (imageData.Length == 0)
            throw new BloodPdfException($"Image \"{name}\" has empty data.");

        return Execute(() =>
        {
            var snapshot = (byte[])imageData.Clone();
            var count = GetInstance().RegisterImage(name, snapshot);
            _images[name.Trim()] = snapshot;
            return count;
        });
    }

    /// <summary>Clears registered images and cached decoded image streams.</summary>
    public void ClearImages() => Execute(() =>
    {
        _instance?.ClearImages();
        _images.Clear();
        return 0;
    });

    /// <summary>
    /// Persistently registers an embedded file attachment (<c>/EmbeddedFiles</c> + <c>/AF</c>) on this engine instance.
    /// </summary>
    public int RegisterAttachment(PdfAttachment attachment)
    {
        if (attachment is null)
            throw new ArgumentNullException(nameof(attachment));

        return Execute(() =>
        {
            var count = GetInstance().RegisterAttachment(attachment);
            _attachments.Add(attachment);
            return count;
        });
    }

    /// <summary>Clears all persistently registered embedded file attachments.</summary>
    public void ClearAttachments() => Execute(() =>
    {
        _instance?.ClearAttachments();
        _attachments.Clear();
        return 0;
    });

    /// <summary>Clears registered fonts, images, attachments, cached output and diagnostics.</summary>
    public void Reset() => Execute(() =>
    {
        _instance?.Reset();
        _fonts.Clear();
        _images.Clear();
        _attachments.Clear();
        return 0;
    });

    /// <summary>
    /// Renders an HTML document to deterministic PDF 1.7 bytes.
    /// </summary>
    public byte[] Render(string html, RenderOptions? options = null) =>
        RenderDetailed(html, options).Pdf;

    /// <summary>
    /// Renders an HTML document to deterministic PDF 1.7 bytes along with page count, timing, and warnings.
    /// </summary>
    public RenderResult RenderDetailed(string html, RenderOptions? options = null)
    {
        if (html is null)
            throw new ArgumentNullException(nameof(html));

        var sw = Stopwatch.StartNew();
        return Execute(() =>
        {
            var instance = GetInstance();
            var (pdf, pageCount, warnings) = instance.Render(html, options, _attachments);
            if (instance.IsOversized)
                DiscardStore();
            sw.Stop();
            return new RenderResult(pdf, pageCount, sw.Elapsed.TotalMilliseconds, warnings);
        }, nameof(Render));
    }

    private T Execute<T>(Func<T> action, [CallerMemberName] string operation = "")
    {
        lock (_gate)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(BloodPdfEngine));

            try
            {
                return action();
            }
            catch (WasmtimeException ex)
            {
                DiscardStore();
                throw new BloodPdfException($"Wasm runtime error during {operation}.", innerException: ex);
            }
            catch
            {
                DiscardStore();
                throw;
            }
        }
    }

    private WasmInstance GetInstance()
    {
        if (_instance != null)
            return _instance;

        _store = new Store(_engine);
        var instance = new WasmInstance(_engine, _store, _module);
        foreach (var font in _fonts)
            instance.RegisterFont(font.Family, font.Data, font.Weight, font.Italic);
        foreach (var image in _images)
            instance.RegisterImage(image.Key, image.Value);
        foreach (var att in _attachments)
            instance.RegisterAttachment(att);
        return _instance = instance;
    }

    // The store owns all guest allocations. After a trap even blood_free or
    // bloodpdf_destroy could re-enter a partially mutated heap.
    private void DiscardStore()
    {
        _instance = null;
        _store?.Dispose();
        _store = null;
    }

    /// <summary>
    /// Releases the underlying Wasm handle and Wasmtime runtime resources.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            DiscardStore();
            _fonts.Clear();
            _images.Clear();
            _attachments.Clear();
            if (!_shared)
            {
                _module.Dispose();
                _engine.Dispose();
            }
        }
    }
}
