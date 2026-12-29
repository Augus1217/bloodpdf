using System.Diagnostics;
using System.Text;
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
    private readonly Store _store;
    private readonly Instance _instance;
    private readonly Memory _memory;

    private readonly Func<int, int, int> _bloodAlloc;
    private readonly Action<int, int> _bloodFree;
    private readonly Func<int> _abiVersion;
    private readonly Func<long> _create;
    private readonly Func<long, int> _destroy;
    private readonly Func<long, int> _reset;
    private readonly Func<long, int> _clearFonts;
    private readonly Function _registerFont;
    private readonly Function _registerImage;
    private readonly Func<long, int> _clearImages;
    private readonly Function _setPageTemplates;
    private readonly Function _render;
    private readonly Func<long, int> _outputLen;
    private readonly Func<long, int, int, int> _copyOutput;
    private readonly Func<long, int> _freeOutput;
    private readonly Func<long, int> _pageCount;
    private readonly Func<long, int> _warningsLen;
    private readonly Func<long, int, int, int> _copyWarnings;
    private readonly Func<long, int> _errorLen;
    private readonly Func<long, int, int, int> _copyError;

    private long _handle;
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

            _store = new Store(_engine);
            using var linker = new Linker(_engine);
            _instance = linker.Instantiate(_store, _module);

            _memory = _instance.GetMemory("memory")
                ?? throw new BloodPdfException("bloodpdf.wasm is missing exported memory.");

            _bloodAlloc = RequireFunc<int, int, int>("blood_alloc");
            _bloodFree = RequireAction<int, int>("blood_free");
            _abiVersion = RequireFunc<int>("bloodpdf_abi_version");
            _create = RequireFunc<long>("bloodpdf_create");
            _destroy = RequireFunc<long, int>("bloodpdf_destroy");
            _reset = RequireFunc<long, int>("bloodpdf_reset");
            _clearFonts = RequireFunc<long, int>("bloodpdf_clear_fonts");
            _registerFont = RequireFunction("bloodpdf_register_font");
            _registerImage = RequireFunction("bloodpdf_register_image");
            _clearImages = RequireFunc<long, int>("bloodpdf_clear_images");
            _setPageTemplates = RequireFunction("bloodpdf_set_page_templates");
            _render = RequireFunction("bloodpdf_render");
            _outputLen = RequireFunc<long, int>("bloodpdf_output_len");
            _copyOutput = RequireFunc<long, int, int, int>("bloodpdf_copy_output");
            _freeOutput = RequireFunc<long, int>("bloodpdf_free_output");
            _pageCount = RequireFunc<long, int>("bloodpdf_page_count");
            _warningsLen = RequireFunc<long, int>("bloodpdf_warnings_len");
            _copyWarnings = RequireFunc<long, int, int, int>("bloodpdf_copy_warnings");
            _errorLen = RequireFunc<long, int>("bloodpdf_error_len");
            _copyError = RequireFunc<long, int, int, int>("bloodpdf_copy_error");

            var ctors = _instance.GetAction("__wasm_call_ctors");
            ctors?.Invoke();

            AbiVersion = _abiVersion();
            _handle = _create();
            if (_handle == 0)
                throw new BloodPdfException("bloodpdf_create() failed to allocate engine handle.");
        }
        catch
        {
            _store?.Dispose();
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
    /// Registered fonts are reused across subsequent <see cref="Render"/> calls with zero re-copy overhead.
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

        var normalizedWeight = Math.Clamp(weight, 100, 900);
        var familyBytes = Encoding.UTF8.GetBytes(family.Trim());

        lock (_gate)
        {
            EnsureNotDisposed();

            var famSlice = WriteBytes(familyBytes);
            var dataSlice = WriteBytes(ttfData);
            try
            {
                var rc = Convert.ToInt32(_registerFont.Invoke(
                    _handle,
                    famSlice.Ptr,
                    famSlice.Len,
                    normalizedWeight,
                    italic ? 1 : 0,
                    dataSlice.Ptr,
                    dataSlice.Len));

                if (rc < 0)
                {
                    var message = ReadError(_handle);
                    throw new BloodPdfException(
                        string.IsNullOrEmpty(message) ? $"bloodpdf_register_font failed ({rc})" : message,
                        rc);
                }

                return rc;
            }
            catch (WasmtimeException ex)
            {
                throw new BloodPdfException("Wasm runtime error during RegisterFont.", -1, null, ex);
            }
            finally
            {
                FreeSlice(dataSlice);
                FreeSlice(famSlice);
            }
        }
    }

    /// <summary>
    /// Removes all persistently registered custom fonts from this engine instance.
    /// </summary>
    public void ClearFonts()
    {
        lock (_gate)
        {
            EnsureNotDisposed();
            var rc = _clearFonts(_handle);
            if (rc < 0)
                throw new BloodPdfException($"bloodpdf_clear_fonts failed ({rc})", rc);
        }
    }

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

        var nameBytes = Encoding.UTF8.GetBytes(name.Trim());

        lock (_gate)
        {
            EnsureNotDisposed();

            var nameSlice = WriteBytes(nameBytes);
            var dataSlice = WriteBytes(imageData);
            try
            {
                var rc = Convert.ToInt32(_registerImage.Invoke(
                    _handle,
                    nameSlice.Ptr,
                    nameSlice.Len,
                    dataSlice.Ptr,
                    dataSlice.Len));

                if (rc < 0)
                {
                    var message = ReadError(_handle);
                    throw new BloodPdfException(
                        string.IsNullOrEmpty(message) ? $"bloodpdf_register_image failed ({rc})" : message,
                        rc);
                }

                return rc;
            }
            catch (WasmtimeException ex)
            {
                throw new BloodPdfException("Wasm runtime error during RegisterImage.", -1, null, ex);
            }
            finally
            {
                FreeSlice(dataSlice);
                FreeSlice(nameSlice);
            }
        }
    }

    /// <summary>
    /// Clears all registered named images and cached decoded image streams from this engine instance.
    /// </summary>
    public void ClearImages()
    {
        lock (_gate)
        {
            EnsureNotDisposed();
            var rc = _clearImages(_handle);
            if (rc < 0)
                throw new BloodPdfException($"bloodpdf_clear_images failed ({rc})", rc);
        }
    }

    /// <summary>
    /// Resets this engine instance, clearing registered fonts, cached output, and diagnostics.
    /// </summary>
    public void Reset()
    {
        lock (_gate)
        {
            EnsureNotDisposed();
            var rc = _reset(_handle);
            if (rc < 0)
                throw new BloodPdfException($"bloodpdf_reset failed ({rc})", rc);
        }
    }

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
        var pageW = options?.PageSize?.WidthPt ?? 0.0;
        var pageH = options?.PageSize?.HeightPt ?? 0.0;
        var margin = options?.Margin ?? PageMargin.Default;
        // bloodpdf_render uses bit 1 to disable compression.
        var renderFlags = (options?.Landscape == true ? 1 : 0) | (options?.Tagged == true ? 4 : 0);

        lock (_gate)
        {
            EnsureNotDisposed();

            (int Ptr, int Len) htmlSlice = default, cssSlice = default, headerSlice = default, footerSlice = default;
            try
            {
                htmlSlice = WriteUtf8(html);
                cssSlice = WriteUtf8(options?.Css);
                headerSlice = WriteUtf8(options?.HeaderTemplate);
                footerSlice = WriteUtf8(options?.FooterTemplate);
                if (headerSlice.Len > 0 || footerSlice.Len > 0)
                {
                    var set = Convert.ToInt32(_setPageTemplates.Invoke(
                        _handle, headerSlice.Ptr, headerSlice.Len, footerSlice.Ptr, footerSlice.Len));
                    if (set < 0)
                        throw new BloodPdfException($"bloodpdf_set_page_templates failed ({set})", set);
                }

                var rc = Convert.ToInt32(_render.Invoke(
                    _handle,
                    htmlSlice.Ptr,
                    htmlSlice.Len,
                    cssSlice.Ptr,
                    cssSlice.Len,
                    pageW,
                    pageH,
                    margin.TopPt,
                    margin.RightPt,
                    margin.BottomPt,
                    margin.LeftPt,
                    renderFlags));

                if (rc < 0)
                {
                    var errMsg = ReadError(_handle);
                    var errWarnings = ReadWarnings(_handle);
                    throw new BloodPdfException(
                        string.IsNullOrEmpty(errMsg) ? $"bloodpdf_render failed ({rc})" : errMsg,
                        rc,
                        errWarnings);
                }

                var outLen = _outputLen(_handle);
                var pageCount = _pageCount(_handle);
                var warnings = ReadWarnings(_handle);

                byte[] pdf;
                if (outLen > 0)
                {
                    var outPtr = _bloodAlloc(outLen, 16);
                    if (outPtr == 0)
                        throw new BloodPdfException($"Wasm blood_alloc({outLen}) failed for PDF output.");

                    try
                    {
                        var copied = _copyOutput(_handle, outPtr, outLen);
                        if (copied < 0)
                            throw new BloodPdfException($"bloodpdf_copy_output failed ({copied})", copied);

                        pdf = new byte[copied];
                        _memory.GetSpan((long)(uint)outPtr, copied).CopyTo(pdf);
                    }
                    finally
                    {
                        _bloodFree(outPtr, outLen);
                    }
                }
                else
                {
                    pdf = Array.Empty<byte>();
                }

                _freeOutput(_handle);

                sw.Stop();
                return new RenderResult(pdf, pageCount, sw.Elapsed.TotalMilliseconds, warnings);
            }
            catch (WasmtimeException ex)
            {
                throw new BloodPdfException("Wasm runtime error during Render.", -1, null, ex);
            }
            finally
            {
                FreeSlice(footerSlice);
                FreeSlice(headerSlice);
                FreeSlice(cssSlice);
                FreeSlice(htmlSlice);
            }
        }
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
            if (_handle != 0)
            {
                try
                {
                    _destroy(_handle);
                }
                catch
                {
                    // Ignore Wasm traps during disposal.
                }
                _handle = 0;
            }

            _store.Dispose();
            if (!_shared)
            {
                _module.Dispose();
                _engine.Dispose();
            }
        }
    }

    private void EnsureNotDisposed()
    {
        if (_disposed || _handle == 0)
            throw new ObjectDisposedException(nameof(BloodPdfEngine));
    }

    private (int Ptr, int Len) WriteUtf8(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return (0, 0);

        var len = Encoding.UTF8.GetByteCount(value);
        var ptr = _bloodAlloc(len, 16);
        if (ptr == 0)
            throw new BloodPdfException($"Wasm blood_alloc({len}) failed.");

        Encoding.UTF8.GetBytes(value.AsSpan(), _memory.GetSpan((long)(uint)ptr, len));
        return (ptr, len);
    }

    private (int Ptr, int Len) WriteBytes(byte[] bytes)
    {
        if (bytes.Length == 0)
            return (0, 0);

        var ptr = _bloodAlloc(bytes.Length, 16);
        if (ptr == 0)
            throw new BloodPdfException($"Wasm blood_alloc({bytes.Length}) failed.");

        bytes.AsSpan().CopyTo(_memory.GetSpan((long)(uint)ptr, bytes.Length));
        return (ptr, bytes.Length);
    }

    private void FreeSlice((int Ptr, int Len) slice)
    {
        if (slice.Ptr != 0 && slice.Len > 0)
            _bloodFree(slice.Ptr, slice.Len);
    }

    private string ReadError(long handle)
    {
        var len = _errorLen(handle);
        if (len <= 0)
            return string.Empty;

        var ptr = _bloodAlloc(len, 16);
        if (ptr == 0)
            return string.Empty;

        try
        {
            var copied = _copyError(handle, ptr, len);
            if (copied <= 0)
                return string.Empty;

            return Encoding.UTF8.GetString(_memory.GetSpan((long)(uint)ptr, copied));
        }
        finally
        {
            _bloodFree(ptr, len);
        }
    }

    private IReadOnlyList<string> ReadWarnings(long handle)
    {
        var len = _warningsLen(handle);
        if (len <= 0)
            return Array.Empty<string>();

        var ptr = _bloodAlloc(len, 16);
        if (ptr == 0)
            return Array.Empty<string>();

        try
        {
            var copied = _copyWarnings(handle, ptr, len);
            if (copied <= 0)
                return Array.Empty<string>();

            var text = Encoding.UTF8.GetString(_memory.GetSpan((long)(uint)ptr, copied));
            return text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        finally
        {
            _bloodFree(ptr, len);
        }
    }

    private Function RequireFunction(string name) =>
        _instance.GetFunction(name)
            ?? throw new BloodPdfException($"bloodpdf.wasm is missing required export: {name}");

    private Func<TResult> RequireFunc<TResult>(string name) where TResult : struct =>
        _instance.GetFunction<TResult>(name)
            ?? throw new BloodPdfException($"bloodpdf.wasm is missing required export: {name}");

    private Func<T1, TResult> RequireFunc<T1, TResult>(string name) where TResult : struct =>
        _instance.GetFunction<T1, TResult>(name)
            ?? throw new BloodPdfException($"bloodpdf.wasm is missing required export: {name}");

    private Func<T1, T2, TResult> RequireFunc<T1, T2, TResult>(string name) where TResult : struct =>
        _instance.GetFunction<T1, T2, TResult>(name)
            ?? throw new BloodPdfException($"bloodpdf.wasm is missing required export: {name}");

    private Func<T1, T2, T3, TResult> RequireFunc<T1, T2, T3, TResult>(string name) where TResult : struct =>
        _instance.GetFunction<T1, T2, T3, TResult>(name)
            ?? throw new BloodPdfException($"bloodpdf.wasm is missing required export: {name}");

    private Action<T1, T2> RequireAction<T1, T2>(string name) =>
        _instance.GetAction<T1, T2>(name)
            ?? throw new BloodPdfException($"bloodpdf.wasm is missing required export: {name}");
}
