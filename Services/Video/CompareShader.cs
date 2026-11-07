using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Elysium_Cast_IPTV.Services.Video;

/// <summary>Zoom insets of an exported before/after clip (normalized video coordinates).</summary>
/// <param name="X">Centre of the magnified region, 0..1 of the video width.</param>
/// <param name="Y">Centre of the magnified region, 0..1 of the video height.</param>
/// <param name="Factor">Magnification of the insets (nearest neighbour on the output pixel grid).</param>
/// <param name="InsetWidth">Width of each inset, 0..1 of the video width (same aspect as the video).</param>
/// <param name="InsetsTop">Insets along the top edge (bottom edge otherwise).</param>
/// <param name="LinePixels">Divider and border thickness in output pixels.</param>
public sealed record CompareZoom(double X, double Y, double Factor, double InsetWidth, bool InsetsTop, double LinePixels);

/// <summary>Runtime values of the comparison shaders (mpv <c>glsl-shader-opts</c>).</summary>
/// <param name="Split">Divider position, 0..1 of the displayed video width.</param>
/// <param name="FullRange">Source levels are full range (limited/TV range otherwise).</param>
/// <param name="Kr">Red luma coefficient of the source YCbCr matrix.</param>
/// <param name="Kb">Blue luma coefficient of the source YCbCr matrix.</param>
/// <param name="SourceScale">Pre-upscale ratio already applied to the decoded planes (d3d11vpp RTX VSR), 1 when none.</param>
/// <param name="ChromaLeft">Subsampled chroma is sited on the left luma sample (MPEG-2/4, H.264 and later).</param>
/// <param name="ChromaTop">Subsampled chroma is sited on the top luma row.</param>
public sealed record CompareParameters(double Split, bool FullRange, double Kr, double Kb, double SourceScale,
    bool ChromaLeft = true, bool ChromaTop = false, CompareZoom? Zoom = null);

/// <summary>
/// Generates the mpv user shaders of the before/after comparison. "Before" is
/// the source as a basic player shows it: the decoded YCbCr planes converted
/// with the source matrix and scaled bilinearly, without any ElyCast stage
/// (no GLSL upscaler or effect, no ELYCOLOR equalizer, no deband, no RTX VSR).
///
/// The capture shader must be the FIRST entry of <c>glsl-shaders</c>: its
/// LUMA/CHROMA passes then run before every other plane hook (FSR, CAS, NIS,
/// FSRCNNX, KrigBilateral) and see the raw planes. mpv applies the equalizer
/// in its YCbCr to RGB matrix and debands while reading the planes, so the
/// reconstruction from the saved planes excludes both; deband is re-applied
/// to the "after" side by an equivalent plane pass while mpv's own is off.
///
/// Every pass that shares a saved texture lives in one file: libplacebo
/// (vo=gpu-next) scopes saved textures to the file that saved them. The live
/// divider runs at SCALED, never OUTPUT: with frame mixing (paused redraws,
/// interpolation) gpu-next renders OUTPUT in a separate pass that no longer
/// sees the textures saved at MAIN. OUTPUT-stage effects (vibrance, adaptive
/// sharpen) are therefore wrapped to leave the "before" side untouched. The
/// export uses mpv's classic renderer (vf=gpu), where saved textures survive
/// until OUTPUT: its divider and zoom insets are drawn there, after every
/// effect, so both insets show the exact final pictures. Linear and sigmoid
/// scaling must be off while comparing so SCALED stays in the same gamma
/// space as the saved frame.
/// </summary>
public static class CompareShader
{
    public const string FilePrefix = "ElyCast_Compare";
    public const string SplitParam = "elycast_split";
    private const string OrigTexture = "ELYCAST_ORIG";

    /// <summary>Chroma siting flags (left, top) for an mpv <c>video-params/chroma-location</c> value; left when unknown.</summary>
    public static (bool Left, bool Top) Siting(string? location) => (location ?? "").ToLowerInvariant() switch
    {
        "mpeg1/jpeg" or "center" => (false, false),
        "top-left" => (true, true),
        "top" => (false, true),
        "bottom-left" => (true, false),
        "bottom" => (false, false),
        _ => (true, false),
    };

    /// <summary>Luma coefficients (Kr, Kb) for an mpv <c>video-params/colormatrix</c> value; BT.709 when unknown.</summary>
    public static (double Kr, double Kb) Coefficients(string? matrix) => (matrix ?? "").ToLowerInvariant() switch
    {
        "bt.601" or "bt.470m" or "bt.470bg" or "smpte-170m" => (0.299, 0.114),
        "smpte-240m" => (0.2122, 0.0865),
        "bt.2020-ncl" or "bt.2020-cl" or "bt.2100-pq" or "bt.2100-hlg" => (0.2627, 0.0593),
        "fcc" => (0.30, 0.11),
        _ => (0.2126, 0.0722),
    };

    /// <summary>
    /// The capture shader (first chain entry). <paramref name="split"/> adds the
    /// live divider at SCALED; the export omits it and draws the comparison with
    /// <see cref="BuildExportOverlay"/> instead.
    /// </summary>
    public static string BuildCapture(bool split, IReadOnlyList<KeyValuePair<string, string>>? deband)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// ElyCast before/after comparison: capture of the untouched source (generated, part of ElyCast).");
        sb.AppendLine();
        Param(sb, SplitParam, 0.0, 1.0, 0.5);
        Param(sb, "elycast_full", 0.0, 1.0, 0.0);
        Param(sb, "elycast_kr", 0.0, 1.0, 0.2126);
        Param(sb, "elycast_kb", 0.0, 1.0, 0.0722);
        Param(sb, "elycast_vpp", 1.0, 8.0, 1.0);
        Param(sb, "elycast_sitex", 0.0, 1.0, 1.0);
        Param(sb, "elycast_sitey", 0.0, 1.0, 0.0);

        // Raw planes, before every other plane hook of the chain.
        sb.AppendLine("""
            //!HOOK LUMA
            //!BIND HOOKED
            //!SAVE ELYCAST_Y
            //!DESC ElyCast compare: source luma
            vec4 hook() { return HOOKED_texOff(0); }

            //!HOOK CHROMA
            //!BIND HOOKED
            //!SAVE ELYCAST_C
            //!DESC ElyCast compare: source chroma
            vec4 hook() { return HOOKED_texOff(0); }

            """);

        if (deband != null) AppendDeband(sb, deband);

        // Fallback "before" for sources without YCbCr planes (RGB, grey):
        // the MAIN frame as decoded. The reconstruction below replaces it
        // whenever both planes were saved.
        sb.AppendLine($$"""
            //!HOOK MAIN
            //!BIND HOOKED
            //!SAVE {{OrigTexture}}
            //!DESC ElyCast compare: source frame
            vec4 hook() { return HOOKED_texOff(0); }

            //!HOOK MAIN
            //!BIND HOOKED
            //!BIND ELYCAST_Y
            //!BIND ELYCAST_C
            //!SAVE {{OrigTexture}}
            //!WIDTH ELYCAST_Y.w
            //!HEIGHT ELYCAST_Y.h
            //!DESC ElyCast compare: source frame from the raw planes

            // RTX VSR through d3d11vpp enlarges the planes before mpv sees them:
            // rebuild the source grid by averaging each source pixel footprint,
            // then interpolate it bilinearly like an unprocessed upscale.
            vec4 elycast_y(vec2 pos) {
                if (elycast_vpp < 1.01) return ELYCAST_Y_tex(pos);
                vec2 s = ELYCAST_Y_size / elycast_vpp;
                vec2 f = pos * s - 0.5;
                vec2 i = floor(f);
                vec2 t = f - i;
                vec4 a = ELYCAST_Y_tex((i + vec2(0.5, 0.5)) / s);
                vec4 b = ELYCAST_Y_tex((i + vec2(1.5, 0.5)) / s);
                vec4 c = ELYCAST_Y_tex((i + vec2(0.5, 1.5)) / s);
                vec4 d = ELYCAST_Y_tex((i + vec2(1.5, 1.5)) / s);
                return mix(mix(a, b, t.x), mix(c, d, t.x), t.y);
            }

            // Subsampled chroma is sited on the left (and for some formats top)
            // luma sample: shift the lookup so colour edges stay where the
            // luma edges are, as mpv's own chroma scaler does.
            vec4 elycast_c(vec2 pos) {
                vec2 ratio = ELYCAST_C_size / ELYCAST_Y_size;
                pos += vec2(elycast_sitex, elycast_sitey) * (0.5 - 0.5 * ratio) * ELYCAST_C_pt;
                if (elycast_vpp < 1.01) return ELYCAST_C_tex(pos);
                vec2 s = ELYCAST_C_size / elycast_vpp;
                vec2 f = pos * s - 0.5;
                vec2 i = floor(f);
                vec2 t = f - i;
                vec4 a = ELYCAST_C_tex((i + vec2(0.5, 0.5)) / s);
                vec4 b = ELYCAST_C_tex((i + vec2(1.5, 0.5)) / s);
                vec4 c = ELYCAST_C_tex((i + vec2(0.5, 1.5)) / s);
                vec4 d = ELYCAST_C_tex((i + vec2(1.5, 1.5)) / s);
                return mix(mix(a, b, t.x), mix(c, d, t.x), t.y);
            }

            vec4 hook() {
                float y = elycast_y(HOOKED_pos).x;
                vec2 c = elycast_c(HOOKED_pos).xy;
                float luma, cb, cr;
                if (elycast_full > 0.5) {
                    luma = y;
                    cb = c.x - 0.5;
                    cr = c.y - 0.5;
                } else {
                    luma = (y - 16.0 / 255.0) * (255.0 / 219.0);
                    cb = (c.x - 128.0 / 255.0) * (255.0 / 224.0);
                    cr = (c.y - 128.0 / 255.0) * (255.0 / 224.0);
                }
                float kr = elycast_kr;
                float kb = elycast_kb;
                float r = luma + 2.0 * (1.0 - kr) * cr;
                float b = luma + 2.0 * (1.0 - kb) * cb;
                float g = (luma - kr * r - kb * b) / (1.0 - kr - kb);
                return vec4(r, g, b, 1.0);
            }

            """);

        if (split)
        {
            sb.AppendLine($$"""
                //!HOOK SCALED
                //!BIND HOOKED
                //!BIND {{OrigTexture}}
                //!DESC ElyCast compare: before/after divider
                vec4 hook() {
                    vec4 after = HOOKED_texOff(0);
                    if (HOOKED_pos.x >= {{SplitParam}}) return after;
                    return vec4({{OrigTexture}}_tex(HOOKED_pos).rgb, after.a);
                }
                """);
        }
        return sb.ToString();
    }

    /// <summary>
    /// The export comparison, last chain entry (OUTPUT, classic renderer):
    /// before | after divider, a thin line, the outlined region and two zoom
    /// insets of that same region, "before" left of the line, "after" right.
    /// </summary>
    public static string BuildExportOverlay()
    {
        var sb = new StringBuilder();
        sb.AppendLine("// ElyCast before/after comparison: export divider and zoom insets (generated, part of ElyCast).");
        sb.AppendLine();
        Param(sb, SplitParam, 0.0, 1.0, 0.5);
        Param(sb, "elycast_zx", 0.0, 1.0, 0.5);
        Param(sb, "elycast_zy", 0.0, 1.0, 0.5);
        Param(sb, "elycast_zoom", 1.0, 16.0, 3.0);
        Param(sb, "elycast_inset", 0.05, 0.45, 0.30);
        Param(sb, "elycast_top", 0.0, 1.0, 0.0);
        Param(sb, "elycast_line", 1.0, 16.0, 2.0);
        sb.AppendLine($$"""
            //!HOOK OUTPUT
            //!BIND HOOKED
            //!BIND {{OrigTexture}}
            //!DESC ElyCast compare: divider and zoom insets

            // Distance in output pixels outside a rectangle (negative inside).
            float elycast_outside(vec2 pos, vec2 centre, vec2 half_size) {
                vec2 d = (abs(pos - centre) - half_size) * HOOKED_size;
                return max(d.x, d.y);
            }

            vec4 elycast_before(vec2 pos) { return vec4({{OrigTexture}}_tex(pos).rgb, 1.0); }

            vec4 hook() {
                vec2 pos = HOOKED_pos;
                float s = {{SplitParam}};
                float line = elycast_line;
                vec4 after = HOOKED_texOff(0);
                vec4 color = pos.x < s ? elycast_before(pos) : after;

                float zoom = max(elycast_zoom, 1.0);
                vec2 inset = vec2(elycast_inset);
                vec2 region = inset / zoom;
                vec2 rc = clamp(vec2(elycast_zx, elycast_zy), region * 0.5, vec2(1.0) - region * 0.5);
                vec2 r0 = rc - region * 0.5;

                // Region outline on the main picture.
                float rd = elycast_outside(pos, rc, region * 0.5);
                if (rd >= 0.0 && rd < line) color = vec4(0.92, 0.92, 0.92, 1.0);

                // Divider.
                if (abs(pos.x - s) * HOOKED_size.x < line * 0.5) color = vec4(0.92, 0.92, 0.92, 1.0);

                // Insets on either side of the divider.
                float gap = 0.012;
                float margin = 0.05;
                float iy = elycast_top > 0.5 ? margin : 1.0 - margin - inset.y;
                vec2 left0 = vec2(clamp(s - gap - inset.x, 0.01, 1.0 - inset.x), iy);
                vec2 right0 = vec2(clamp(s + gap, 0.0, 0.99 - inset.x), iy);
                for (int k = 0; k < 2; k++) {
                    vec2 o = k == 0 ? left0 : right0;
                    vec2 c = o + inset * 0.5;
                    float d = elycast_outside(pos, c, inset * 0.5);
                    if (d < 0.0) {
                        vec2 q = r0 + (pos - o) / inset * region;
                        vec2 qp = (floor(q * HOOKED_size) + 0.5) * HOOKED_pt;
                        color = k == 0 ? elycast_before(qp) : HOOKED_tex(qp);
                    } else if (d < line) {
                        color = vec4(0.92, 0.92, 0.92, 1.0);
                    } else if (d < line + 3.0 * line) {
                        color.rgb *= mix(0.45, 1.0, (d - line) / (3.0 * line));
                    }
                }
                return color;
            }
            """);
        return sb.ToString();
    }

    private static readonly Regex HookLine = new(@"^//!HOOK\s+(\S+)\s*$", RegexOptions.Multiline);
    private static readonly Regex HookFunction = new(@"\bvec4\s+hook\s*\(\s*\)", RegexOptions.Multiline);

    /// <summary>
    /// Live comparison variant of an OUTPUT-stage effect (vibrance, adaptive
    /// sharpen): the effect runs after the SCALED divider, so its passes are
    /// limited to the "after" side. Null when the shader has no OUTPUT pass or
    /// cannot be wrapped safely (compute or multi-texture passes, a parameter
    /// block, several hook functions): it then applies to both sides as before.
    /// </summary>
    public static string? WrapOutputEffect(string text)
    {
        var hooks = HookLine.Matches(text).Select(m => m.Groups[1].Value).ToList();
        if (!hooks.Contains("OUTPUT")) return null;
        if (hooks.Any(h => h != "OUTPUT")) return null;
        if (text.Contains("//!COMPUTE", StringComparison.Ordinal) || text.Contains("//!SAVE", StringComparison.Ordinal) ||
            text.Contains("//!PARAM", StringComparison.Ordinal) || text.Contains("//!TEXTURE", StringComparison.Ordinal))
            return null;
        if (HookFunction.Matches(text).Count != hooks.Count) return null;

        var wrapped = HookFunction.Replace(text, "vec4 elycast_effect_hook()");
        var sb = new StringBuilder();
        sb.AppendLine("// ElyCast before/after comparison: the effect below only touches the \"after\" side (generated).");
        sb.AppendLine();
        // Each pass ends right before the next //!HOOK header: append the
        // wrapper to every pass body. The parameter block goes right before
        // the first pass: a //!PARAM value runs until the next directive, so
        // the original header comments must not follow it.
        var passes = Regex.Split(wrapped, @"(?=^//!HOOK\s)", RegexOptions.Multiline);
        var paramWritten = false;
        foreach (var pass in passes)
        {
            if (pass.StartsWith("//!HOOK", StringComparison.Ordinal) && !paramWritten)
            {
                Param(sb, SplitParam, 0.0, 1.0, 0.5);
                paramWritten = true;
            }
            sb.Append(pass.TrimEnd());
            sb.AppendLine();
            if (pass.StartsWith("//!HOOK", StringComparison.Ordinal))
            {
                sb.AppendLine($$"""

                    vec4 hook() {
                        if (HOOKED_pos.x < {{SplitParam}}) return HOOKED_texOff(0);
                        return elycast_effect_hook();
                    }

                    """);
            }
        }
        return sb.ToString();
    }

    /// <summary>mpv <c>glsl-shader-opts</c> value for the capture (and export overlay) parameters.</summary>
    public static string Options(CompareParameters p)
    {
        var values = new List<(string, double)>
        {
            (SplitParam, Math.Clamp(p.Split, 0, 1)),
            ("elycast_full", p.FullRange ? 1 : 0),
            ("elycast_kr", p.Kr),
            ("elycast_kb", p.Kb),
            ("elycast_vpp", Math.Clamp(p.SourceScale, 1, 8)),
            ("elycast_sitex", p.ChromaLeft ? 1 : 0),
            ("elycast_sitey", p.ChromaTop ? 1 : 0),
        };
        if (p.Zoom is { } z)
        {
            values.Add(("elycast_zx", Math.Clamp(z.X, 0, 1)));
            values.Add(("elycast_zy", Math.Clamp(z.Y, 0, 1)));
            values.Add(("elycast_zoom", Math.Clamp(z.Factor, 1, 16)));
            values.Add(("elycast_inset", Math.Clamp(z.InsetWidth, 0.05, 0.45)));
            values.Add(("elycast_top", z.InsetsTop ? 1 : 0));
            values.Add(("elycast_line", Math.Clamp(z.LinePixels, 1, 16)));
        }
        return string.Join(",", values.Select(v => v.Item1 + "=" + v.Item2.ToString("0.#####", CultureInfo.InvariantCulture)));
    }

    /// <summary>Content-addressed file name: mpv caches user shader files by path, so a changed text needs a new name.</summary>
    public static string FileName(string kind, string text)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12].ToLowerInvariant();
        return $"{FilePrefix}_{kind}-{hash}.glsl";
    }

    /// <summary>Name of a wrapped effect: keeps the original prefix so the HUD still recognizes the effect.</summary>
    public static string WrappedFileName(string baseName, string text)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12].ToLowerInvariant();
        return $"{baseName}.compare-{hash}.glsl";
    }

    /// <summary>True for a generated comparison file (excluded from the HUD's shader summary).</summary>
    public static bool IsCompareFile(string fileName) =>
        Path.GetFileName(fileName).StartsWith(FilePrefix, StringComparison.OrdinalIgnoreCase);

    // Parameter blocks without //!DESC: the classic renderer rejects it there.
    private static void Param(StringBuilder sb, string name, double min, double max, double value)
    {
        sb.AppendLine("//!PARAM " + name);
        sb.AppendLine("//!TYPE float");
        sb.AppendLine("//!MINIMUM " + min.ToString("0.0###", CultureInfo.InvariantCulture));
        sb.AppendLine("//!MAXIMUM " + max.ToString("0.0###", CultureInfo.InvariantCulture));
        sb.AppendLine(value.ToString("0.0###", CultureInfo.InvariantCulture));
        sb.AppendLine();
    }

    /// <summary>
    /// mpv's deband (iterative stochastic averaging + grain, per plane) for the
    /// "after" side while mpv's own deband is off, with the same option values.
    /// </summary>
    private static void AppendDeband(StringBuilder sb, IReadOnlyList<KeyValuePair<string, string>> options)
    {
        double Get(string name, double fallback) =>
            options.FirstOrDefault(o => o.Key == name) is { Value: { } v } &&
            double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;
        var iterations = (int)Math.Clamp(Get("deband-iterations", 1), 1, 16);
        var threshold = Get("deband-threshold", 48);
        var range = Get("deband-range", 16);
        var grain = Get("deband-grain", 32);
        string F(double v) => v.ToString("0.0#######", CultureInfo.InvariantCulture);

        sb.AppendLine("""
            //!HOOK LUMA
            //!HOOK CHROMA
            //!BIND HOOKED
            //!DESC ElyCast compare: deband (after side)
            float elycast_mod289(float x) { return x - floor(x * (1.0 / 289.0)) * 289.0; }
            float elycast_permute(float x) { return elycast_mod289((34.0 * x + 1.0) * x); }
            float elycast_rand(float x) { return fract(x * (1.0 / 41.0)); }

            vec4 elycast_average(vec2 pos, float range, inout float h) {
                float dist = elycast_rand(h) * range; h = elycast_permute(h);
                float dir = elycast_rand(h) * 6.2831853; h = elycast_permute(h);
                vec2 o = dist * vec2(cos(dir), sin(dir)) * HOOKED_pt;
                return (HOOKED_tex(pos + vec2(o.x, o.y)) + HOOKED_tex(pos + vec2(-o.y, o.x)) +
                        HOOKED_tex(pos + vec2(-o.x, -o.y)) + HOOKED_tex(pos + vec2(o.y, -o.x))) * 0.25;
            }

            vec4 hook() {
                vec3 m = vec3(HOOKED_pos, random) + vec3(1.0);
                float h = elycast_permute(elycast_permute(elycast_permute(m.x) + m.y) + m.z);
                vec4 color = HOOKED_texOff(0);
                vec4 avg, diff;
            """);
        for (var i = 1; i <= iterations; i++)
        {
            sb.AppendLine($"    avg = elycast_average(HOOKED_pos, {F(i * range)}, h);");
            sb.AppendLine("    diff = abs(color - avg);");
            sb.AppendLine($"    color = mix(avg, color, vec4(greaterThan(diff, vec4({F(threshold / (i * 16384.0))}))));");
        }
        sb.AppendLine($$"""
                vec3 noise;
                noise.x = elycast_rand(h); h = elycast_permute(h);
                noise.y = elycast_rand(h); h = elycast_permute(h);
                noise.z = elycast_rand(h); h = elycast_permute(h);
                color.xyz += {{F(grain / 8192.0)}} * (noise - vec3(0.5));
                return color;
            }

            """);
    }
}
