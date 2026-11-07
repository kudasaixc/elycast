using System.Collections.Concurrent;
using System.IO;

namespace Elysium_Cast_IPTV.Services.Video;

/// <summary>
/// Writes the generated before/after comparison shaders to
/// <c>%LOCALAPPDATA%\ElyCast\cache\shaders</c>. Names are content-addressed
/// (mpv caches user shader files by path), each file is written once and
/// atomically, and a failure returns null so the caller keeps the plain chain.
/// </summary>
public static class CompareShaderFiles
{
    public static string Folder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ElyCast", "cache", "shaders");

    private static readonly ConcurrentDictionary<string, string?> Wrapped = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The capture shader; <paramref name="split"/> adds the live divider.</summary>
    public static string? Capture(bool split, IReadOnlyList<KeyValuePair<string, string>>? deband)
    {
        var text = CompareShader.BuildCapture(split, deband);
        return Write(CompareShader.FileName(split ? "live" : "capture", text), text);
    }

    /// <summary>The export divider and zoom insets (last chain entry).</summary>
    public static string? ExportOverlay()
    {
        var text = CompareShader.BuildExportOverlay();
        return Write(CompareShader.FileName("overlay", text), text);
    }

    /// <summary>
    /// The "after side only" variant of an OUTPUT-stage effect, or null when
    /// the shader does not need (or cannot take) the wrapper.
    /// </summary>
    public static string? WrappedEffect(string sourcePath)
    {
        DateTime stamp;
        try { stamp = File.GetLastWriteTimeUtc(sourcePath); }
        catch (Exception) { return null; }
        return Wrapped.GetOrAdd(sourcePath + "|" + stamp.Ticks, _ =>
        {
            try
            {
                var wrapped = CompareShader.WrapOutputEffect(File.ReadAllText(sourcePath));
                return wrapped == null ? null
                    : Write(CompareShader.WrappedFileName(Path.GetFileNameWithoutExtension(sourcePath), wrapped), wrapped);
            }
            catch (Exception ex)
            {
                DebugConsole.Warn("Before/after: could not prepare " + Path.GetFileName(sourcePath) + " (" + ex.Message + ").");
                return null;
            }
        });
    }

    private static string? Write(string fileName, string text)
    {
        var path = Path.Combine(Folder, fileName);
        try
        {
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(Folder);
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temp, text);
                File.Move(temp, path, overwrite: true);
            }
            return path.Replace('\\', '/');
        }
        catch (Exception ex)
        {
            DebugConsole.Warn("Before/after: could not write " + fileName + " (" + ex.Message + ").");
            return null;
        }
    }
}
