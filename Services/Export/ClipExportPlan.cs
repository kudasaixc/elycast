using System.Globalization;
using System.IO;
using Elysium_Cast_IPTV.Models;
using Elysium_Cast_IPTV.Services.Audio;
using Elysium_Cast_IPTV.Services.Pipeline;
using Elysium_Cast_IPTV.Services.Video;

namespace Elysium_Cast_IPTV.Services.Export;

/// <summary>Picture quality of an exported clip (encoder rate-control level).</summary>
public enum ClipQuality { Standard, High, Maximum }

/// <summary>Video format of an exported clip.</summary>
public enum ClipCodec { Av1, Hevc, H264 }

/// <summary>
/// How much of the computer an export may take. The encoders already saturate
/// their hardware (NVENC engine, or every CPU core for software encoders), so
/// only the priority and the hardware-encoder effort change the speed.
/// </summary>
public enum ClipResources { Background, Balanced, Maximum }

/// <summary>Corner of the mandatory ElyCast watermark.</summary>
public enum ClipWatermarkPosition { TopLeft, TopRight, BottomLeft, BottomRight }

/// <summary>
/// One clip export. <see cref="StartSeconds"/>/<see cref="EndSeconds"/> are
/// absolute media positions; null exports the whole source (a live recording).
/// <see cref="Source"/> may embed Xtream credentials and is never logged.
/// </summary>
public sealed record ClipExportRequest(
    string Source,
    string OutputPath,
    double? StartSeconds,
    double? EndSeconds,
    int OutputWidth,
    int OutputHeight,
    ClipQuality Quality,
    string? AudioTrackId = null,
    string? SubtitleTrackId = null,
    ClipCodec Codec = ClipCodec.Av1,
    ClipWatermarkPosition Watermark = ClipWatermarkPosition.BottomRight,
    ClipCompareExport? Compare = null,
    ClipResources Resources = ClipResources.Balanced);

/// <summary>
/// Before/after export: the source left of the middle, ElyCast right of it,
/// and two zoom insets of one region. The generated shader files and the
/// optional label strip (PNG of the full output width, drawn at
/// <see cref="LabelsY"/>) are prepared by the caller; <see cref="Parameters"/>
/// carries the source matrix and the zoom.
/// </summary>
public sealed record ClipCompareExport(string CaptureShader, string OverlayShader, CompareParameters Parameters,
    string? LabelsFile = null, int LabelsY = 0);

/// <summary>
/// WPF-free policy of the clip export: output geometry, default resolution,
/// file naming and the exact libmpv encoding options that reproduce the
/// playback pipeline (GLSL upscaler chain, scalers, deband, ELYCOLOR equalizer
/// and the ELYSOUND+ graph). The picture is rendered by mpv's own GPU renderer
/// through <c>vf=gpu</c>, so a shader chain behaves exactly as on screen: the
/// AI upscalers (Anime4K, FSRCNNX, NIS, FSR) fire whenever the output is
/// larger than the source. RTX VSR and NvOFFRUC are ELYCORE presentation
/// stages and are not part of an export.
/// </summary>
public static class ClipExportPlanner
{
    public static readonly int[] StandardHeights = [720, 1080, 1440, 2160];

    private static readonly double[] StandardAspects = [16.0 / 9.0, 4.0 / 3.0, 21.0 / 9.0, 1.85, 2.39];

    /// <summary>
    /// Encoders for a format, hardware first, ending with a software encoder
    /// of the same format that always opens. Measured on a 4K Anime4K clip:
    /// tuned 10-bit AV1 NVENC reaches the VMAF of the former H.264 export
    /// (within 1 point, far below a visible difference) at about half the
    /// bitrate; tuned HEVC at about 70%.
    /// </summary>
    public static IReadOnlyList<string> EncodersFor(ClipCodec codec) => codec switch
    {
        ClipCodec.Av1 => ["av1_nvenc", "av1_amf", "av1_qsv", "libsvtav1"],
        ClipCodec.Hevc => ["hevc_nvenc", "hevc_amf", "hevc_qsv", "libx265"],
        _ => ["h264_nvenc", "h264_amf", "h264_qsv", "libx264"]
    };

    /// <summary>AV1 and HEVC are encoded in 10 bits: less banding on anime gradients, better compression.</summary>
    public static bool IsTenBit(string encoder) => !encoder.StartsWith("h264", StringComparison.Ordinal) && encoder != "libx264";

    /// <summary>
    /// Default export height: the persisted upscaling target when set; with a
    /// GLSL upscaler, at least 2x the source (capped to 4K, never below 1080p)
    /// so the chain actually engages; otherwise the source height.
    /// </summary>
    public static int DefaultHeight(int sourceHeight, Settings settings)
    {
        if (settings.UpscaleTargetHeight > 0)
            return Math.Min(settings.UpscaleTargetHeight, 2160);
        if (sourceHeight <= 0)
            return 1080;
        if (ShaderCatalog.IsShaderMethod(settings.UpscaleMethod) && sourceHeight < 2160)
            return StandardHeights.FirstOrDefault(h => h >= Math.Max(1080, sourceHeight * 2), 2160);
        return Math.Min(Even(sourceHeight), 2160);
    }

    /// <summary>Even output size for the display aspect of the source (16:9 when unknown).</summary>
    public static (int Width, int Height) OutputSize(int displayWidth, int displayHeight, int targetHeight)
    {
        var height = Even(Math.Clamp(targetHeight, 144, 4320));
        var aspect = displayWidth > 0 && displayHeight > 0 ? displayWidth / (double)displayHeight : 16.0 / 9.0;
        // 854x480 and similar sources are rounded 16:9: snap to the standard
        // ratio so a 1080p export is 1920 wide, not 1922.
        foreach (var standard in StandardAspects)
            if (Math.Abs(aspect / standard - 1) < 0.01) { aspect = standard; break; }
        var width = Even((int)Math.Round(height * aspect));
        return (Math.Max(2, width), height);
    }

    public static string FormatTime(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{t.Minutes}:{t.Seconds:00}");
    }

    /// <summary>Parses "18:30", "1:02:03", "95" or "95.5" into seconds.</summary>
    public static bool TryParseTime(string? text, out double seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Split(':');
        if (parts.Length > 3) return false;
        double total = 0;
        for (var i = 0; i < parts.Length; i++)
        {
            if (!double.TryParse(parts[i].Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value < 0)
                return false;
            // Minutes and seconds fields of a clock time stay below 60.
            if (i > 0 && value >= 60) return false;
            total = total * 60 + value;
        }
        seconds = total;
        return true;
    }

    /// <summary>A unique, filesystem-safe "Title 18-00 to 21-00 1080p.mp4" path (optional suffix before the extension).</summary>
    public static string OutputPath(string folder, string title, double? start, double? end, int height, string? suffix = null)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string((title ?? "").Select(c => invalid.Contains(c) ? ' ' : c).ToArray()).Trim();
        if (clean.Length > 80) clean = clean[..80].Trim();
        if (clean.Length == 0) clean = "ElyCast clip";

        var range = start is { } s && end is { } e
            ? $" {FormatTime(s).Replace(':', '-')} to {FormatTime(e).Replace(':', '-')}"
            : " " + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture);
        var stem = $"{clean}{range} {height}p" + (string.IsNullOrWhiteSpace(suffix) ? "" : " " + suffix.Trim());
        var path = Path.Combine(folder, stem + ".mp4");
        for (var i = 2; File.Exists(path); i++)
            path = Path.Combine(folder, $"{stem} ({i}).mp4");
        return path;
    }

    /// <summary>Short description of the enhancements an export will apply.</summary>
    public static IReadOnlyList<string> DescribePipeline(Settings settings)
    {
        var parts = new List<string>();
        var shaders = ShaderCatalog.Describe(string.Join(";", ShaderCatalog.ChainFor(settings.UpscaleMethod, settings.UpscaleSharpen, settings.VideoEffects)));
        if (!string.IsNullOrEmpty(shaders)) parts.Add(shaders);
        if (settings.VideoEffects.Contains("deband")) parts.Add("Anime deband");
        var color = ElyColorCatalog.Active(settings);
        if (!color.Id.Equals("off", StringComparison.OrdinalIgnoreCase)) parts.Add(color.Name);
        if (settings.ElySoundEnabled) parts.Add(ElySoundProfiles.Active(settings).Name);
        return parts;
    }

    /// <summary>
    /// Ordered libmpv options (set before mpv_initialize) for one encoding
    /// attempt with <paramref name="encoder"/>.
    /// </summary>
    public static IReadOnlyList<KeyValuePair<string, string>> BuildOptions(ClipExportRequest request, Settings settings, string encoder)
    {
        var options = new List<KeyValuePair<string, string>>();
        void Set(string name, string value) => options.Add(new(name, value));

        // Never let libmpv print or persist the source: it can embed credentials.
        Set("terminal", "no");
        Set("config", "no");
        Set("ytdl", "no");
        Set("idle", "no");
        Set("o", request.OutputPath);
        Set("of", "mp4");
        Set("ofopts", "movflags=+faststart");
        Set("ovc", encoder);
        Set("ovcopts", EncoderOptions(encoder, request.Quality, request.Resources));
        Set("oac", "aac");
        Set("oacopts", "b=" + (request.Quality == ClipQuality.Standard ? "192k" : "256k"));
        Set("ocopy-metadata", "no");
        if (request.StartSeconds is { } start) Set("start", Seconds(start));
        if (request.EndSeconds is { } end) Set("end", Seconds(end));
        if (!string.IsNullOrWhiteSpace(request.AudioTrackId)) Set("aid", request.AudioTrackId);
        // Burned in by the GPU renderer at the output size, so text stays
        // sharp in an upscaled clip. mpv numbers embedded and auto-loaded
        // external tracks the same way as the playback instance (same
        // sub-auto policy), so the playing track id selects the same track.
        Set("sid", string.IsNullOrWhiteSpace(request.SubtitleTrackId) ? "no" : request.SubtitleTrackId);

        // Copy-back decoding: vf=gpu runs its own offscreen GPU context and
        // takes system-memory frames.
        Set("hwdec", "auto-copy");

        // Same renderer configuration as MpvHwndBackend.ConfigureGpuDefaults,
        // without the display-only frame pacing options.
        Set("profile", "gpu-hq");
        Set("cscale", "ewa_lanczossoft");
        Set("dscale", "mitchell");
        var compare = request.Compare;
        // Comparison: mpv's deband moves into the capture shader (the
        // "before" side must not be debanded) and linear-light scaling stays
        // off so both sides are composited in the same gamma space.
        Set("deband", compare == null ? "yes" : "no");
        var method = settings.UpscaleMethod;
        foreach (var (name, value) in ShaderCatalog.DebandOptions(settings.VideoEffects)) Set(name, value);
        var chain = ShaderCatalog.ChainFor(method, settings.UpscaleSharpen, settings.VideoEffects)
            .Select(ShaderCatalog.PathFor).Where(File.Exists).Select(p => p.Replace('\\', '/'));
        if (compare != null)
        {
            chain = new[] { compare.CaptureShader }.Concat(chain).Append(compare.OverlayShader)
                .Select(p => p.Replace('\\', '/'));
            Set("linear-downscaling", "no");
            Set("linear-upscaling", "no");
            Set("sigmoid-upscaling", "no");
            Set("glsl-shader-opts", CompareShader.Options(compare.Parameters));
        }
        Set("glsl-shaders", string.Join(";", chain));
        // "none" maps to bilinear on screen to save GPU; an export is offline,
        // so keep a clean neutral scaler instead of a blurry one.
        Set("scale", method == "none" ? "ewa_lanczos" : ShaderCatalog.IsShaderMethod(method) ? "ewa_lanczossharp" : method);

        var color = ElyColorCatalog.Active(settings);
        Set("saturation", color.Saturation.ToString(CultureInfo.InvariantCulture));
        Set("brightness", color.Brightness.ToString(CultureInfo.InvariantCulture));
        Set("contrast", color.Contrast.ToString(CultureInfo.InvariantCulture));
        Set("gamma", color.Gamma.ToString(CultureInfo.InvariantCulture));
        Set("hue", color.Hue.ToString(CultureInfo.InvariantCulture));

        // Exactly the output size: the shader WHEN conditions see the same
        // OUTPUT/LUMA ratio as a window of that size. 4:2:0 keeps the file
        // playable everywhere (vf=gpu otherwise emits 4:4:4).
        // The watermark is composited on the final RGB frame, before the 4:2:0
        // conversion, so it is never resampled by the upscalers.
        var watermark = compare?.LabelsFile is { } labels
            ? LabelsGraph(labels, compare.LabelsY) +
              WatermarkGraph(WatermarkFile, request.OutputWidth, request.OutputHeight, request.Watermark, input: "labelled")
            : WatermarkGraph(WatermarkFile, request.OutputWidth, request.OutputHeight, request.Watermark);
        Set("vf", string.Create(CultureInfo.InvariantCulture,
            $"gpu=w={request.OutputWidth}:h={request.OutputHeight},lavfi=graph=%{System.Text.Encoding.UTF8.GetByteCount(watermark)}%{watermark},format={(IsTenBit(encoder) ? "yuv420p10" : "yuv420p")}"));

        // The clip is always stereo AAC, so the stereo ELYSOUND+ topology
        // (with its width stage) is the one that matches the output.
        Set("audio-channels", "stereo");
        if (settings.ElySoundEnabled)
        {
            var values = ElySoundGraph.Resolve(ElySoundProfiles.Active(settings), settings.ElySoundVirtualSurround, stereo: true);
            Set("af", $"@{ElySoundController.MpvLabel}:lavfi=[{ElySoundGraph.BuildTopology(true, values)}]");
        }
        return options;
    }

    /// <summary>The ElyCast logo every export carries, materialized from ElyCast.dll by <see cref="WatermarkAsset"/>.</summary>
    public static string WatermarkFile => WatermarkAsset.FilePath;

    /// <summary>Persisted corner name ("bottom-right"...) to its position; unknown values fall back to bottom right.</summary>
    public static ClipWatermarkPosition ParseWatermarkPosition(string? value) => value switch
    {
        "top-left" => ClipWatermarkPosition.TopLeft,
        "top-right" => ClipWatermarkPosition.TopRight,
        "bottom-left" => ClipWatermarkPosition.BottomLeft,
        _ => ClipWatermarkPosition.BottomRight
    };

    public static string WatermarkSetting(ClipWatermarkPosition position) => position switch
    {
        ClipWatermarkPosition.TopLeft => "top-left",
        ClipWatermarkPosition.TopRight => "top-right",
        ClipWatermarkPosition.BottomLeft => "bottom-left",
        _ => "bottom-right"
    };

    /// <summary>
    /// libavfilter graph compositing the logo in a corner: 14% of the frame
    /// width, a margin of 3% of the frame height on both sides (identical at
    /// 720p and in 4K, clear of the picture edge), 60% opacity, and a soft
    /// dark shadow so the white logo stays legible on bright scenes.
    /// </summary>
    public static string WatermarkGraph(string logoPath, int width, int height, ClipWatermarkPosition position, string input = "in")
    {
        var logoWidth = Math.Max(48, (int)Math.Round(width * 0.14) & ~1);
        var margin = Math.Max(8, (int)Math.Round(height * 0.03));
        var x = position is ClipWatermarkPosition.TopLeft or ClipWatermarkPosition.BottomLeft ? $"{margin}" : $"W-w-{margin}";
        var y = position is ClipWatermarkPosition.TopLeft or ClipWatermarkPosition.TopRight ? $"{margin}" : $"H-h-{margin}";
        var shadow = Math.Max(1, height / 540);
        var file = GraphPath(logoPath);
        return string.Create(CultureInfo.InvariantCulture,
            $"movie={file},format=rgba,scale={logoWidth}:-1,split[logo][shade];" +
            $"[shade]colorchannelmixer=rr=0:gg=0:bb=0:aa=0.35,boxblur={shadow * 2}:1[shadow];" +
            $"[logo]colorchannelmixer=aa=0.6[mark];" +
            $"[{input}][shadow]overlay=x={x}+{shadow}:y={y}+{shadow}[shaded];" +
            $"[shaded][mark]overlay=x={x}:y={y}[out]");
    }

    /// <summary>The comparison's label strip, composited before the watermark (graph prefix ending in [labelled]).</summary>
    public static string LabelsGraph(string labelsPath, int y) => string.Create(CultureInfo.InvariantCulture,
        $"movie={GraphPath(labelsPath)},format=rgba[labels];[in][labels]overlay=x=0:y={Math.Max(0, y)}[labelled];");

    /// <summary>
    /// Zoom of a before/after export: insets of 30% of the width on the half
    /// of the frame the zoomed region is not in (the labels take the other
    /// edge), divider and borders of 2 px at 1080p, scaled with the height.
    /// </summary>
    public static CompareZoom CompareZoomFor(double x, double y, double factor, int outputHeight) =>
        new(Math.Clamp(x, 0, 1), Math.Clamp(y, 0, 1), Math.Clamp(factor, 1, 8), 0.30,
            InsetsTop: y > 0.5, LinePixels: Math.Max(2, Math.Round(outputHeight / 540.0)));

    /// <summary>Top edge of the label strip: opposite to the insets, 4% of the height from the frame edge.</summary>
    public static int CompareLabelsY(CompareZoom zoom, int outputHeight, int stripHeight)
    {
        var margin = (int)Math.Round(outputHeight * 0.04);
        return zoom.InsetsTop ? Math.Max(0, outputHeight - margin - stripHeight) : margin;
    }

    /// <summary>Persisted resource level ("background", "balanced", "maximum"); unknown values fall back to balanced.</summary>
    public static ClipResources ParseResources(string? value) => value switch
    {
        "background" => ClipResources.Background,
        "maximum" => ClipResources.Maximum,
        _ => ClipResources.Balanced
    };

    public static string ResourcesSetting(ClipResources resources) => resources switch
    {
        ClipResources.Background => "background",
        ClipResources.Maximum => "maximum",
        _ => "balanced"
    };

    /// <summary>
    /// Priority class of the process while it exports. Background leaves the
    /// CPU and the GPU queue to the other applications first; Maximum keeps the
    /// export at full speed while the computer is busy with something else.
    /// </summary>
    public static System.Diagnostics.ProcessPriorityClass PriorityFor(ClipResources resources) => resources switch
    {
        ClipResources.Background => System.Diagnostics.ProcessPriorityClass.BelowNormal,
        ClipResources.Maximum => System.Diagnostics.ProcessPriorityClass.High,
        _ => System.Diagnostics.ProcessPriorityClass.Normal
    };

    // Filter arguments: quoted at graph level, ':' escaped at option level.
    private static string GraphPath(string path) => "'" + path.Replace('\\', '/').Replace(":", "\\:") + "'";

    public static string EncoderOptions(string encoder, ClipQuality quality, ClipResources resources = ClipResources.Balanced)
    {
        var level = (int)quality;
        // Offline export: slowest NVENC preset, adaptive quantization, lookahead
        // and full-resolution multipass cost encode time, not file quality.
        // Maximum drops to p5 without multipass: measured on a 4K Anime4K
        // export (RTX 3060 Ti), 1.25x faster, same file size and VMAF within
        // 0.07 point, which reaches the speed of the render pipeline itself.
        var nvenc = (resources == ClipResources.Maximum ? "preset=p5,multipass=disabled" : "preset=p7,multipass=fullres") +
                    ",tune=hq,rc=vbr,b=0,spatial-aq=1,temporal-aq=1,rc-lookahead=32,b_ref_mode=middle";
        var h264Preset = resources == ClipResources.Maximum ? 4 : 5 + level;
        return encoder switch
        {
            "av1_nvenc" => $"{nvenc},cq={new[] { 36, 32, 28 }[level]}",
            "hevc_nvenc" => $"{nvenc},cq={new[] { 28, 25, 22 }[level]},profile=main10",
            "av1_amf" => $"usage=transcoding,quality=quality,rc=cqp,qp_i={new[] { 120, 100, 84 }[level]},qp_p={new[] { 130, 110, 94 }[level]}",
            "hevc_amf" => $"usage=transcoding,quality=quality,rc=cqp,qp_i={new[] { 25, 22, 19 }[level]},qp_p={new[] { 27, 24, 21 }[level]},profile=main10",
            "av1_qsv" or "hevc_qsv" => $"preset=slower,global_quality={new[] { 27, 24, 21 }[level]}",
            // Presets 7 and 8 of the SVT-AV1 bundled with libmpv (4.1.0-180)
            // emit corrupted 64x64 superblocks for a frame or two (flat grey
            // squares, worst before scene cuts); preset 6 is clean on the
            // same frames and even smaller. This is the AV1 path of every GPU
            // without an AV1 hardware encoder (RTX 30 and older).
            "libsvtav1" => $"preset=6,crf={new[] { 36, 32, 28 }[level]}",
            "libx265" => $"preset=medium,crf={new[] { 24, 21, 18 }[level]}",
            "h264_nvenc" => $"preset=p{h264Preset},tune=hq,rc=vbr,cq={new[] { 23, 19, 16 }[level]},b=0,profile=high",
            "h264_amf" => $"quality=quality,rc=cqp,qp_i={new[] { 22, 18, 15 }[level]},qp_p={new[] { 24, 20, 17 }[level]},profile=high",
            "h264_qsv" => $"preset=slower,global_quality={new[] { 23, 19, 16 }[level]},profile=high",
            _ => $"preset={(level == 0 ? "medium" : "slow")},crf={new[] { 21, 18, 15 }[level]},profile=high"
        };
    }

    private static string Seconds(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static int Even(int value) => value + (value & 1);
}
