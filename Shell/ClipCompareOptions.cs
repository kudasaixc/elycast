using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Elysium_Cast_IPTV.Infrastructure;
using Elysium_Cast_IPTV.Models;
using Elysium_Cast_IPTV.Services;
using Elysium_Cast_IPTV.Services.Export;
using Elysium_Cast_IPTV.Services.Playback;
using Elysium_Cast_IPTV.Services.Video;

namespace Elysium_Cast_IPTV.Shell;

/// <summary>
/// Before/after section of the clip export card: the switch, the frame
/// preview with the zoomed region (click to move it, Auto picks the most
/// detailed area through <see cref="ZoomPointFinder"/>), the magnification,
/// and the preparation of the shaders and label strip for
/// <see cref="ClipExportPlanner"/>. Owned by <see cref="ClipExportController"/>.
/// </summary>
internal sealed class ClipCompareOptions
{
    private readonly MainWindow _view;
    private readonly PlaybackSession _session;

    // Source description captured with the card (the capture shader rebuilds
    // the untouched picture from its planes with it).
    private string _matrix = "", _levels = "", _siting = "";
    private double _aspect = 16.0 / 9.0;
    private PlayItem? _item;
    // Zoomed region centre, normalized video coordinates.
    private double _zoomX = 0.5, _zoomY = 0.5;
    private PlayItem? _previewItem;
    private bool _capturingFrame;

    public ClipCompareOptions(MainWindow view, PlaybackSession session)
    {
        _view = view;
        _session = session;
        foreach (var factor in new[] { 2, 3, 4 })
            _view.ClipZoomCombo.Items.Add(new ComboBoxItem { Content = LocalizationService.Format("Zoom ×{0}", factor), Tag = factor });
        _view.ClipZoomCombo.SelectedIndex = 1;
        _view.ClipZoomFrame.SizeChanged += (_, _) => UpdateMarker();
    }

    public bool Requested => _view.ClipCompareSwitch.IsChecked == true;

    private static string CacheFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ElyCast", "cache");

    private double ZoomFactor => _view.ClipZoomCombo.SelectedItem is ComboBoxItem { Tag: int factor } ? factor : 3;

    // Side of the zoomed region, normalized (same value on both axes: the
    // insets keep the video's aspect). Mirrors ClipExportPlanner.CompareZoomFor.
    private double RegionSize => ClipExportPlanner.CompareZoomFor(_zoomX, _zoomY, ZoomFactor, 1080).InsetWidth / ZoomFactor;

    /// <summary>Card opened on <paramref name="item"/>: remembers the source; a new media resets the zoom.</summary>
    public void Capture(PlayItem item, bool changed, MpvHwndBackend? mpv, int displayWidth, int displayHeight)
    {
        _item = item;
        _matrix = mpv?.GetOption("video-params/colormatrix") ?? "";
        _levels = mpv?.GetOption("video-params/colorlevels") ?? "";
        _siting = mpv?.GetOption("video-params/chroma-location") ?? "";
        _aspect = displayWidth > 0 && displayHeight > 0 ? displayWidth / (double)displayHeight : 16.0 / 9.0;
        if (!changed) return;
        _zoomX = _zoomY = 0.5;
        _previewItem = null;
        _view.ClipZoomPreview.Source = null;
    }

    public void Render(bool exporting)
    {
        _view.ClipCompareSwitch.IsEnabled = _view.ClipZoomCombo.IsEnabled = _view.ClipZoomFrame.IsEnabled = !exporting;
        _view.ClipComparePanel.Visibility = Requested ? Visibility.Visible : Visibility.Collapsed;
        UpdateMarker();
    }

    /// <summary>Switch toggled: the first time for this media, picks the most detailed area.</summary>
    public void OnToggled()
    {
        _view.ClipComparePanel.Visibility = Requested ? Visibility.Visible : Visibility.Collapsed;
        UpdateMarker();
        if (Requested && !ReferenceEquals(_previewItem, _item))
            AsyncExtensions.FireAndLog(AutoZoomAsync, "Clip export (zoom point)");
    }

    public void OnZoomFactorChanged() => UpdateMarker();

    /// <summary>Click on the preview: the zoomed region is centred there.</summary>
    public void PickZoomPoint(MouseButtonEventArgs e)
    {
        var frame = _view.ClipZoomFrame;
        if (frame.ActualWidth <= 0 || frame.ActualHeight <= 0) return;
        var p = e.GetPosition(frame);
        _zoomX = Math.Clamp(p.X / frame.ActualWidth, 0, 1);
        _zoomY = Math.Clamp(p.Y / frame.ActualHeight, 0, 1);
        UpdateMarker();
        e.Handled = true;
    }

    /// <summary>Grabs the current frame and centres the zoom on its most detailed area.</summary>
    public async Task AutoZoomAsync()
    {
        if (await CaptureFrameAsync() is not { } frame) return;
        var gray = new FormatConvertedBitmap(frame, PixelFormats.Gray8, null, 0);
        int width = gray.PixelWidth, height = gray.PixelHeight;
        var pixels = new byte[width * height];
        gray.CopyPixels(pixels, width, 0);
        var region = RegionSize;
        (_zoomX, _zoomY) = await Task.Run(() => ZoomPointFinder.Find(pixels, width, height, region, region));
        UpdateMarker();
    }

    /// <summary>Diagnostics: switch state and zoom point.</summary>
    public string Describe(bool requested) => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"compare={requested}, zoom point {_zoomX:0.000},{_zoomY:0.000} x{ZoomFactor:0}, preview={_view.ClipZoomPreview.Source != null}");

    // The decoded source frame (no shader, no OSD), through the playing mpv.
    private async Task<BitmapSource?> CaptureFrameAsync()
    {
        if (_capturingFrame || _session.Backend is not MpvHwndBackend mpv || !_session.HasMedia ||
            !ReferenceEquals(_session.Current, _item))
            return null;
        _capturingFrame = true;
        var path = Path.Combine(CacheFolder, "compare-frame.png");
        try
        {
            Directory.CreateDirectory(CacheFolder);
            if (!await Task.Run(() => mpv.Screenshot(path, "video")) || !File.Exists(path) ||
                !ReferenceEquals(_session.Backend, mpv))
                return null;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            image.DecodePixelWidth = 480;
            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();
            _view.ClipZoomPreview.Source = image;
            _previewItem = _item;
            return image;
        }
        catch (Exception ex)
        {
            DebugConsole.Warn("Clip export: the current frame could not be captured (" + ex.Message + ").");
            return null;
        }
        finally
        {
            _capturingFrame = false;
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException) { }
        }
    }

    // Preview at the video's display aspect; the marker is the zoomed region
    // with the same clamping as the export shader.
    private void UpdateMarker()
    {
        var frame = _view.ClipZoomFrame;
        if (frame.ActualWidth > 0)
        {
            var height = Math.Round(frame.ActualWidth / _aspect);
            if (Math.Abs(frame.Height - height) > 0.5) frame.Height = height;
        }
        var marker = _view.ClipZoomMarker;
        var width = frame.ActualWidth;
        var frameHeight = double.IsNaN(frame.Height) ? frame.ActualHeight : frame.Height;
        if (width <= 0 || frameHeight <= 0) { marker.Visibility = Visibility.Collapsed; return; }
        var region = RegionSize;
        var cx = Math.Clamp(_zoomX, region / 2, 1 - region / 2);
        var cy = Math.Clamp(_zoomY, region / 2, 1 - region / 2);
        marker.Width = Math.Max(4, region * width);
        marker.Height = Math.Max(4, region * frameHeight);
        Canvas.SetLeft(marker, (cx - region / 2) * width);
        Canvas.SetTop(marker, (cy - region / 2) * frameHeight);
        marker.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Shader files and label strip of a before/after export (UI thread: the
    /// labels are rendered by WPF). Null when a file cannot be written.
    /// </summary>
    public ClipCompareExport? Prepare(int width, int height, Settings settings, out string? labelsFile)
    {
        labelsFile = null;
        var capture = CompareShaderFiles.Capture(split: false, ShaderCatalog.DebandOptions(settings.VideoEffects));
        var overlay = CompareShaderFiles.ExportOverlay();
        if (capture == null || overlay == null) return null;

        var zoom = ClipExportPlanner.CompareZoomFor(_zoomX, _zoomY, ZoomFactor, height);
        var (kr, kb) = CompareShader.Coefficients(_matrix);
        var (left, top) = CompareShader.Siting(_siting);
        var parameters = new CompareParameters(0.5, string.Equals(_levels, "full", StringComparison.OrdinalIgnoreCase),
            kr, kb, 1, left, top, zoom);

        var path = Path.Combine(CacheFolder, $"compare-labels-{Guid.NewGuid():N}.png");
        var afterBrush = Application.Current.TryFindResource("AccentSoftBrush") as Brush ?? Brushes.White;
        var stripHeight = CompareLabels.Render(path, width, height, 0.5,
            LocalizationService.T("BEFORE"), LocalizationService.T("AFTER · ELYCAST"), Brushes.White, afterBrush);
        if (stripHeight > 0) labelsFile = path;
        return new ClipCompareExport(capture, overlay, parameters, labelsFile,
            stripHeight > 0 ? ClipExportPlanner.CompareLabelsY(zoom, height, stripHeight) : 0);
    }
}
