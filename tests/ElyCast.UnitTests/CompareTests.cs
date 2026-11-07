using System.IO;
using Elysium_Cast_IPTV.Models;
using Elysium_Cast_IPTV.Services.Export;
using Elysium_Cast_IPTV.Services.Pipeline;
using Elysium_Cast_IPTV.Services.Video;
using Xunit;

namespace ElyCast.UnitTests;

public class CompareShaderTests
{
    private static readonly IReadOnlyList<KeyValuePair<string, string>> Deband = ShaderCatalog.DebandOptions(["deband"]);

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "ElyCast TV Player.csproj"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    [Fact]
    public void Capture_saves_the_raw_planes_before_rebuilding_the_source()
    {
        var text = CompareShader.BuildCapture(split: true, deband: null);
        var luma = text.IndexOf("//!SAVE ELYCAST_Y", StringComparison.Ordinal);
        var chroma = text.IndexOf("//!SAVE ELYCAST_C", StringComparison.Ordinal);
        var source = text.IndexOf("//!BIND ELYCAST_Y", StringComparison.Ordinal);
        var divider = text.IndexOf("//!HOOK SCALED", StringComparison.Ordinal);
        Assert.True(luma >= 0 && chroma > luma && source > chroma && divider > source);
        // Fallback for sources without YCbCr planes, then the reconstruction.
        Assert.Equal(2, CountOf(text, "//!SAVE ELYCAST_ORIG"));
        // The live divider never runs at OUTPUT (gpu-next frame mixing).
        Assert.DoesNotContain("//!HOOK OUTPUT", text);
    }

    [Fact]
    public void Parameters_precede_the_first_pass_without_descriptions()
    {
        var text = CompareShader.BuildCapture(split: true, deband: null);
        var firstHook = text.IndexOf("//!HOOK", StringComparison.Ordinal);
        foreach (var name in new[] { "elycast_split", "elycast_full", "elycast_kr", "elycast_kb", "elycast_vpp", "elycast_sitex", "elycast_sitey" })
        {
            var index = text.IndexOf("//!PARAM " + name, StringComparison.Ordinal);
            Assert.InRange(index, 0, firstHook);
        }
        // The classic renderer rejects "DYNAMIC" and //!DESC inside a parameter block.
        Assert.DoesNotContain("DYNAMIC", text);
        Assert.Contains("//!TYPE float", text);
    }

    [Fact]
    public void Export_capture_has_no_live_divider_and_the_overlay_runs_last_at_output()
    {
        Assert.DoesNotContain("//!HOOK SCALED", CompareShader.BuildCapture(split: false, deband: null));
        var overlay = CompareShader.BuildExportOverlay();
        Assert.Contains("//!HOOK OUTPUT", overlay);
        Assert.Contains("//!BIND ELYCAST_ORIG", overlay);
        Assert.Contains("//!PARAM elycast_zoom", overlay);
    }

    [Fact]
    public void Deband_moves_into_plane_passes_with_the_mpv_values()
    {
        var text = CompareShader.BuildCapture(split: true, Deband);
        Assert.Contains("//!HOOK LUMA\n//!HOOK CHROMA", text.Replace("\r\n", "\n"));
        // Anime deband: two iterations of range 20 (20, then 40).
        Assert.Contains("elycast_average(HOOKED_pos, 20.0, h)", text);
        Assert.Contains("elycast_average(HOOKED_pos, 40.0, h)", text);
        // Saved planes come first so the "before" side stays un-debanded.
        Assert.True(text.IndexOf("//!SAVE ELYCAST_C", StringComparison.Ordinal) <
                    text.IndexOf("ElyCast compare: deband", StringComparison.Ordinal));
    }

    [Fact]
    public void Output_effects_are_wrapped_to_the_after_side()
    {
        var vibrance = File.ReadAllText(Path.Combine(RepoRoot(), "Assets", "Shaders", "ElyCast_Vibrance.glsl"));
        var wrapped = CompareShader.WrapOutputEffect(vibrance);
        Assert.NotNull(wrapped);
        Assert.Contains("vec4 elycast_effect_hook()", wrapped);
        Assert.Contains("if (HOOKED_pos.x < elycast_split) return HOOKED_texOff(0);", wrapped);
        // A //!PARAM value runs until the next directive: no comment may follow it.
        var param = wrapped!.IndexOf("//!PARAM", StringComparison.Ordinal);
        Assert.Equal(wrapped.IndexOf("//!HOOK", param, StringComparison.Ordinal),
            wrapped.IndexOf("//!", wrapped.IndexOf("0.5", param, StringComparison.Ordinal), StringComparison.Ordinal));
    }

    [Fact]
    public void Plane_and_multi_texture_shaders_are_not_wrapped()
    {
        Assert.Null(CompareShader.WrapOutputEffect(File.ReadAllText(Path.Combine(RepoRoot(), "Assets", "Shaders", "CAS.glsl"))));
        Assert.Null(CompareShader.WrapOutputEffect("//!HOOK OUTPUT\n//!BIND HOOKED\n//!SAVE X\nvec4 hook() { return HOOKED_tex(HOOKED_pos); }"));
    }

    [Fact]
    public void Options_are_culture_invariant_and_clamped()
    {
        var previous = Thread.CurrentThread.CurrentCulture;
        Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("fr-FR");
        try
        {
            var text = CompareShader.Options(new CompareParameters(1.4, true, 0.299, 0.114, 2, ChromaLeft: false));
            Assert.Equal("elycast_split=1,elycast_full=1,elycast_kr=0.299,elycast_kb=0.114,elycast_vpp=2,elycast_sitex=0,elycast_sitey=0", text);
            var zoom = CompareShader.Options(new CompareParameters(0.5, false, 0.2126, 0.0722, 1,
                Zoom: new CompareZoom(0.25, 0.75, 3, 0.3, true, 2)));
            Assert.EndsWith(",elycast_zx=0.25,elycast_zy=0.75,elycast_zoom=3,elycast_inset=0.3,elycast_top=1,elycast_line=2", zoom);
        }
        finally { Thread.CurrentThread.CurrentCulture = previous; }
    }

    [Theory]
    [InlineData("bt.601", 0.299, 0.114)]
    [InlineData("bt.709", 0.2126, 0.0722)]
    [InlineData("bt.2020-ncl", 0.2627, 0.0593)]
    [InlineData("", 0.2126, 0.0722)]
    public void Matrices_map_to_luma_coefficients(string matrix, double kr, double kb) =>
        Assert.Equal((kr, kb), CompareShader.Coefficients(matrix));

    [Theory]
    [InlineData("mpeg2/4/h264", true, false)]
    [InlineData("mpeg1/jpeg", false, false)]
    [InlineData("top-left", true, true)]
    [InlineData(null, true, false)]
    public void Chroma_locations_map_to_siting(string? location, bool left, bool top) =>
        Assert.Equal((left, top), CompareShader.Siting(location));

    [Fact]
    public void File_names_follow_the_content()
    {
        var a = CompareShader.FileName("live", "a");
        Assert.Equal(a, CompareShader.FileName("live", "a"));
        Assert.NotEqual(a, CompareShader.FileName("live", "b"));
        Assert.True(CompareShader.IsCompareFile("C:/x/" + a));
        Assert.StartsWith("ElyCast_Vibrance.compare-", CompareShader.WrappedFileName("ElyCast_Vibrance", "x"));
        // Generated files never show up in the HUD's shader summary.
        Assert.Equal("Anime4K", ShaderCatalog.Describe("C:/x/" + a + ";C:/s/Anime4K_Restore_CNN_M.glsl"));
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + 1, StringComparison.Ordinal))
            count++;
        return count;
    }
}

public class ZoomPointFinderTests
{
    private static byte[] Flat(int w, int h, byte value = 90) => Enumerable.Repeat(value, w * h).ToArray();

    [Fact]
    public void The_most_detailed_area_is_found()
    {
        const int w = 320, h = 180;
        var luma = Flat(w, h);
        // Checkerboard detail around (0.7, 0.3).
        for (var y = 40; y < 70; y++)
            for (var x = 210; x < 240; x++)
                luma[y * w + x] = (byte)(((x + y) & 1) == 0 ? 20 : 230);
        var (cx, cy) = ZoomPointFinder.Find(luma, w, h, 0.1, 0.1);
        Assert.InRange(cx, 0.62, 0.78);
        Assert.InRange(cy, 0.2, 0.42);
    }

    [Fact]
    public void A_flat_frame_keeps_the_centre() =>
        Assert.Equal((0.5, 0.5), ZoomPointFinder.Find(Flat(160, 90), 160, 90, 0.1, 0.1));

    [Fact]
    public void Edges_are_ignored()
    {
        const int w = 320, h = 180;
        var luma = Flat(w, h);
        // A busy "channel logo" in the corner, inside the ignored margin.
        for (var y = 0; y < 9; y++)
            for (var x = 0; x < 18; x++)
                luma[y * w + x] = (byte)(((x + y) & 1) == 0 ? 0 : 255);
        Assert.Equal((0.5, 0.5), ZoomPointFinder.Find(luma, w, h, 0.1, 0.1));
    }
}

public class CompareExportPlanTests
{
    private static ClipCompareExport Compare(string? labels = "C:/cache/labels.png") => new(
        "C:/cache/ElyCast_Compare_capture-1.glsl", "C:/cache/ElyCast_Compare_overlay-1.glsl",
        new CompareParameters(0.5, false, 0.2126, 0.0722, 1, Zoom: ClipExportPlanner.CompareZoomFor(0.3, 0.7, 3, 1080)),
        labels, 40);

    private static Dictionary<string, string> Options(ClipCompareExport? compare) =>
        ClipExportPlanner.BuildOptions(
            new ClipExportRequest("C:/media/a.mkv", "C:/out/a.mp4", 0, 10, 1920, 1080, ClipQuality.High, Compare: compare),
            new Settings(), "libx264").ToDictionary(o => o.Key, o => o.Value);

    [Fact]
    public void Comparison_wraps_the_chain_and_moves_deband_into_the_shader()
    {
        var options = Options(Compare());
        var chain = options["glsl-shaders"].Split(';');
        Assert.EndsWith("ElyCast_Compare_capture-1.glsl", chain[0]);
        Assert.EndsWith("ElyCast_Compare_overlay-1.glsl", chain[^1]);
        Assert.Equal("no", options["deband"]);
        Assert.Equal("no", options["linear-downscaling"]);
        Assert.Equal("no", options["sigmoid-upscaling"]);
        Assert.Contains("elycast_zoom=3", options["glsl-shader-opts"]);
        Assert.Contains("elycast_top=1", options["glsl-shader-opts"]);
        // Labels first, then the mandatory watermark on top of them.
        var vf = options["vf"];
        Assert.Contains("movie='C\\:/cache/labels.png'", vf);
        Assert.True(vf.IndexOf("[labelled]", StringComparison.Ordinal) < vf.IndexOf("watermark", StringComparison.OrdinalIgnoreCase) ||
                    vf.Contains("[labelled][shadow]overlay", StringComparison.Ordinal));
    }

    [Fact]
    public void A_plain_export_is_unchanged()
    {
        var options = Options(null);
        Assert.Equal("yes", options["deband"]);
        Assert.False(options.ContainsKey("glsl-shader-opts"));
        Assert.Contains("[in][shadow]overlay", options["vf"]);
    }

    [Fact]
    public void Insets_avoid_the_zoomed_region_and_labels_take_the_other_edge()
    {
        var low = ClipExportPlanner.CompareZoomFor(0.4, 0.8, 3, 2160);
        Assert.True(low.InsetsTop);
        Assert.Equal(4, low.LinePixels);
        Assert.Equal(2160 - 86 - 100, ClipExportPlanner.CompareLabelsY(low, 2160, 100));
        var high = ClipExportPlanner.CompareZoomFor(0.4, 0.2, 3, 1080);
        Assert.False(high.InsetsTop);
        Assert.Equal(43, ClipExportPlanner.CompareLabelsY(high, 1080, 60));
    }

    [Fact]
    public void Comparison_clips_get_a_suffix() =>
        Assert.EndsWith(" 1080p before-after.mp4",
            ClipExportPlanner.OutputPath(Path.GetTempPath(), "Clip", 0, 10, 1080, "before-after"));
}

public class CompareModeTests
{
    [Fact]
    public void Enabling_starts_from_the_middle_and_moves_are_clamped()
    {
        var mode = new CompareMode();
        var changes = 0;
        mode.Changed += () => changes++;
        mode.SetSplit(0.2);
        mode.SetEnabled(true);
        Assert.Equal(CompareMode.DefaultSplit, mode.Split);
        mode.SetSplit(4);
        Assert.Equal(1, mode.Split);
        mode.SetSplit(1);
        Assert.Equal(3, changes);
    }
}
