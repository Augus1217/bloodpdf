using Xunit;

namespace BloodPdf.Tests;

public sealed class StoreRecyclingTests
{
    // A small zero-import guest makes memory growth and traps deterministic.
    // PageCount reports renders on this instance. Output bytes count font and
    // image registrations, so a warm render must not replay them.
    private static BloodPdfEngine CreateEngine() => new(Wasmtime.Module.ConvertText("""
        (module
          (memory (export "memory") 1)
          (global $renders (mut i32) (i32.const 0))
          (func (export "blood_alloc") (param i32 i32) (result i32) i32.const 16)
          (func (export "blood_free") (param i32 i32))
          (func (export "bloodpdf_abi_version") (result i32) i32.const 1)
          (func (export "bloodpdf_create") (result i64) i64.const 1)
          (func (export "bloodpdf_destroy") (export "bloodpdf_reset")
                (export "bloodpdf_clear_fonts") (export "bloodpdf_clear_images")
                (export "bloodpdf_free_output") (export "bloodpdf_error_len")
                (export "bloodpdf_warnings_len") (param i64) (result i32) i32.const 0)
          (func (export "bloodpdf_copy_error") (export "bloodpdf_copy_warnings")
                (param i64 i32 i32) (result i32) i32.const 0)
          (func (export "bloodpdf_set_page_templates") (param i64 i32 i32 i32 i32) (result i32) i32.const 0)
          (func (export "bloodpdf_register_font") (param i64 i32 i32 i32 i32 i32 i32) (result i32)
            (drop (memory.grow (i32.const 127))) ;; 8 MiB including the initial page
            (i32.store8 (i32.const 0) (i32.add (i32.load8_u (i32.const 0)) (i32.const 1)))
            i32.const 1)
          (func (export "bloodpdf_register_image") (param i64 i32 i32 i32 i32) (result i32)
            (i32.store8 (i32.const 1) (i32.add (i32.load8_u (i32.const 1)) (i32.const 1)))
            i32.const 1)
          (func (export "bloodpdf_render") (param i64 i32) (param $len i32)
                (param i32 i32 f64 f64 f64 f64 f64 f64 i32) (result i32)
            (global.set $renders (i32.add (global.get $renders) (i32.const 1)))
            (if (i32.eqz (local.get $len)) (then unreachable))
            (drop (memory.grow (local.get $len)))
            i32.const 0)
          (func (export "bloodpdf_page_count") (param i64) (result i32) global.get $renders)
          (func (export "bloodpdf_output_len") (param i64) (result i32) i32.const 2)
          (func (export "bloodpdf_copy_output") (param i64 i32 i32) (result i32)
            (memory.copy (local.get 1) (i32.const 0) (i32.const 2))
            i32.const 2))
        """));

    [Theory]
    [InlineData(false, 255)] // One initial 64 KiB page plus 255 pages = 16 MiB.
    [InlineData(true, 160)]  // 8 MiB after registration plus 160 pages = 18 MiB.
    public void RecyclesOnlyAboveTheFirstRenderLimit(bool registerFont, int pagesToLimit)
    {
        using var engine = CreateEngine();
        if (registerFont)
            engine.RegisterFont("Test", new byte[] { 1 });

        var first = engine.RenderDetailed(new string('x', pagesToLimit));
        Assert.Equal(1, first.PageCount);
        var overLimit = engine.RenderDetailed("x");
        Assert.Equal(2, overLimit.PageCount);
        Assert.Equal(first.Pdf, overLimit.Pdf);
        var fresh = engine.RenderDetailed("x");
        Assert.Equal(1, fresh.PageCount);
        Assert.Equal(first.Pdf, fresh.Pdf);
    }

    [Fact]
    public void TrapDiscardsGuestAndReplaysOnlyCurrentRegistrations()
    {
        using var engine = CreateEngine();
        engine.RegisterFont("Test", new byte[] { 1 });
        engine.RegisterImage("icon", new byte[] { 2 });
        engine.RegisterImage(" icon ", new byte[] { 3 });

        var error = Assert.Throws<BloodPdfException>(() => engine.Render(""));
        Assert.IsType<Wasmtime.TrapException>(error.InnerException);
        var fresh = engine.RenderDetailed("x");
        Assert.Equal(1, fresh.PageCount);
        Assert.Equal(new byte[] { 1, 1 }, fresh.Pdf);
        Assert.Equal(fresh.Pdf, engine.Render("x"));

        Assert.Throws<BloodPdfException>(() => engine.Render(""));
        engine.ClearImages();
        Assert.Equal(new byte[] { 1, 0 }, engine.Render("x"));
        Assert.Throws<BloodPdfException>(() => engine.Render(""));
        engine.ClearFonts();
        Assert.Equal(new byte[] { 0, 0 }, engine.Render("x"));

        engine.RegisterFont("Test", new byte[] { 1 });
        engine.RegisterImage("icon", new byte[] { 2 });
        Assert.Throws<BloodPdfException>(() => engine.Render(""));
        engine.Reset();
        Assert.Equal(new byte[] { 0, 0 }, engine.Render("x"));
    }
}
