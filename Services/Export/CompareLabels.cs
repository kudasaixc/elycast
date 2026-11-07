using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Elysium_Cast_IPTV.Services.Export;

/// <summary>
/// Label strip of a before/after export ("BEFORE" | "AFTER · ELYCAST" pills
/// on either side of the divider), rendered once by WPF into a transparent
/// PNG of the full output width and composited by libavfilter. mpv user
/// shaders cannot draw text; a strip keeps the per-frame overlay cheap.
/// Must run on a WPF thread (UI thread).
/// </summary>
public static class CompareLabels
{
    /// <summary>Renders the strip to <paramref name="path"/>; returns its height in pixels, 0 on failure.</summary>
    public static int Render(string path, int width, int height, double split, string before, string after,
        Brush beforeBrush, Brush afterBrush)
    {
        try
        {
            var fontSize = Math.Max(14, Math.Round(height * 0.026));
            var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
            FormattedText Text(string text, Brush brush) =>
                new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, fontSize, brush, 1.0);
            var beforeText = Text(before, beforeBrush);
            var afterText = Text(after, afterBrush);

            var padX = Math.Round(fontSize * 0.75);
            var padY = Math.Round(fontSize * 0.35);
            var gap = Math.Max(8, Math.Round(height * 0.012));
            var shadow = Math.Max(2, Math.Round(height / 360.0));
            var pillHeight = Math.Ceiling(Math.Max(beforeText.Height, afterText.Height) + padY * 2);
            var stripHeight = (int)Math.Ceiling(pillHeight + shadow * 4);
            var top = shadow * 2;
            var x = Math.Round(split * width);

            var fill = new SolidColorBrush(Color.FromArgb(205, 10, 8, 16));
            var shade = new SolidColorBrush(Color.FromArgb(90, 0, 0, 0));
            fill.Freeze();
            shade.Freeze();
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                void Pill(Rect rect, FormattedText text)
                {
                    var radius = rect.Height * 0.32;
                    var shadowRect = rect;
                    shadowRect.Offset(0, shadow);
                    dc.DrawRoundedRectangle(shade, null, shadowRect, radius, radius);
                    dc.DrawRoundedRectangle(fill, null, rect, radius, radius);
                    dc.DrawText(text, new Point(rect.X + padX, rect.Y + (rect.Height - text.Height) / 2));
                }
                Pill(new Rect(x - gap - beforeText.Width - padX * 2, top, beforeText.Width + padX * 2, pillHeight), beforeText);
                Pill(new Rect(x + gap, top, afterText.Width + padX * 2, pillHeight), afterText);
            }

            var bitmap = new RenderTargetBitmap(width, stripHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            using (var stream = File.Create(temp)) encoder.Save(stream);
            File.Move(temp, path, overwrite: true);
            return stripHeight;
        }
        catch (Exception ex)
        {
            DebugConsole.Warn("Clip export: comparison labels could not be rendered (" + ex.Message + ").");
            return 0;
        }
    }
}
