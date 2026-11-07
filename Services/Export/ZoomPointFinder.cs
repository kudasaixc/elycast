namespace Elysium_Cast_IPTV.Services.Export;

/// <summary>
/// Picks the zoomed area of a before/after export: the window with the most
/// fine detail (sum of luma gradients) in a greyscale frame, slightly biased
/// towards the centre, away from the frame edges where letterboxing, channel
/// logos and tickers sit. WPF-free: the caller supplies the 8-bit luma plane.
/// </summary>
public static class ZoomPointFinder
{
    /// <summary>Fraction of each edge ignored (letterbox, logos, tickers).</summary>
    public const double EdgeMargin = 0.06;

    /// <param name="luma">Row-major 8-bit luma, <paramref name="width"/> × <paramref name="height"/>.</param>
    /// <param name="regionWidth">Zoomed region width, 0..1 of the frame width.</param>
    /// <param name="regionHeight">Zoomed region height, 0..1 of the frame height.</param>
    /// <returns>Centre of the most detailed region in normalized coordinates; the centre of the frame when it is flat.</returns>
    public static (double X, double Y) Find(byte[] luma, int width, int height, double regionWidth, double regionHeight)
    {
        if (width < 8 || height < 8 || luma.Length < width * height) return (0.5, 0.5);

        // Integral image of |dx| + |dy|.
        var integral = new long[(width + 1) * (height + 1)];
        for (var y = 0; y < height; y++)
        {
            long row = 0;
            for (var x = 0; x < width; x++)
            {
                var i = y * width + x;
                var gx = x + 1 < width ? Math.Abs(luma[i + 1] - luma[i]) : 0;
                var gy = y + 1 < height ? Math.Abs(luma[i + width] - luma[i]) : 0;
                row += gx + gy;
                integral[(y + 1) * (width + 1) + x + 1] = integral[y * (width + 1) + x + 1] + row;
            }
        }

        var w = Math.Clamp((int)Math.Round(regionWidth * width), 2, width);
        var h = Math.Clamp((int)Math.Round(regionHeight * height), 2, height);
        var x0 = (int)(EdgeMargin * width);
        var y0 = (int)(EdgeMargin * height);
        var x1 = Math.Max(x0, width - (int)(EdgeMargin * width) - w);
        var y1 = Math.Max(y0, height - (int)(EdgeMargin * height) - h);
        var stepX = Math.Max(1, w / 4);
        var stepY = Math.Max(1, h / 4);

        double best = 0;
        var bestCentre = (X: 0.5, Y: 0.5);
        for (var y = y0; y <= y1; y += stepY)
        {
            for (var x = x0; x <= x1; x += stepX)
            {
                var sum = integral[(y + h) * (width + 1) + x + w] - integral[y * (width + 1) + x + w]
                        - integral[(y + h) * (width + 1) + x] + integral[y * (width + 1) + x];
                var cx = (x + w / 2.0) / width;
                var cy = (y + h / 2.0) / height;
                var d2 = ((cx - 0.5) * (cx - 0.5) + (cy - 0.5) * (cy - 0.5)) / 0.5;
                var score = sum * (1.0 - 0.35 * d2);
                if (score > best)
                {
                    best = score;
                    bestCentre = (cx, cy);
                }
            }
        }
        // A flat picture (black frame, title card) has nothing to show.
        return best < w * h * 2.0 ? (0.5, 0.5) : bestCentre;
    }
}
