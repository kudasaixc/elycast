using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using System.Windows.Threading;
using Elysium_Cast_IPTV.Services;
using Elysium_Cast_IPTV.Services.Pipeline;
using Elysium_Cast_IPTV.Services.Playback;
using Elysium_Cast_IPTV.Services.Video;

namespace Elysium_Cast_IPTV.Shell;

/// <summary>
/// Live before/after comparison of the player: the OSD toggle, the divider
/// drawn over the video picture (line, draggable grip, Before/After labels)
/// and the drag gesture. The picture itself is split by mpv's shader and
/// ELYCORE (<see cref="VideoPipeline.ApplyCompare"/>); this controller only
/// keeps the WPF divider aligned with the displayed video rectangle.
/// </summary>
internal sealed class CompareController
{
    private const double GripWidth = 44;

    private readonly MainWindow _view;
    private readonly PlaybackSession _session;
    private readonly VideoPipeline _pipeline;
    private readonly DispatcherTimer _layoutTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private bool _dragging;
    private bool _shown;
    private Rect _content;

    public CompareController(MainWindow view, PlaybackSession session, VideoPipeline pipeline, PlaybackController playback)
    {
        _view = view;
        _session = session;
        _pipeline = pipeline;
        _pipeline.Compare.Changed += Apply;
        playback.MediaStateChanged += Apply;
        // The video aspect is known a moment after the file opened, and the
        // stage resizes with the window: keep the divider on the picture.
        _layoutTimer.Tick += (_, _) => Layout();
        _view.OverlayRoot.SizeChanged += (_, _) => Layout();
    }

    private CompareMode State => _pipeline.Compare;

    public bool IsEnabled => State.Enabled;

    public void Toggle() => State.SetEnabled(!State.Enabled);

    public void SetEnabled(bool enabled) => State.SetEnabled(enabled);

    public void SetSplit(double split) => State.SetSplit(split);

    /// <summary>True when the pointer event happened on the divider (no click-to-pause).</summary>
    public bool Contains(DependencyObject? source)
    {
        for (var current = source; current != null; current = System.Windows.Media.VisualTreeHelper.GetParent(current))
            if (ReferenceEquals(current, _view.CompareGrip)) return true;
        return false;
    }

    /// <summary>Applies the state to the backend and updates the OSD button and divider.</summary>
    public void Apply()
    {
        _shown = _pipeline.ApplyCompare();
        var available = _pipeline.CompareAvailable;
        _view.CompareBtn.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        _view.CompareBtnIcon.SetResourceReference(Shape.StrokeProperty, State.Enabled ? "AccentBBrush" : "TextBrush");
        _view.CompareBtn.ToolTip = LocalizationService.T(State.Enabled
            ? "Hide the before/after comparison"
            : "Compare with and without the ElyCast enhancements");
        _view.CompareLayer.Visibility = _shown ? Visibility.Visible : Visibility.Collapsed;
        if (_shown) _layoutTimer.Start();
        else
        {
            _layoutTimer.Stop();
            EndDrag();
        }
        Layout();
    }

    // Displayed video rectangle inside the stage (letterbox/pillarbox aware),
    // in OverlayRoot coordinates (the overlay window covers VideoStage).
    private void Layout()
    {
        if (!_shown) return;
        var width = _view.OverlayRoot.ActualWidth;
        var height = _view.OverlayRoot.ActualHeight;
        if (width <= 0 || height <= 0) return;
        var aspect = _session.Backend is MpvHwndBackend mpv ? mpv.CompareDisplayAspect : 0;
        _content = aspect <= 0 ? new Rect(0, 0, width, height)
            : width / height > aspect
                ? new Rect((width - height * aspect) / 2, 0, height * aspect, height)
                : new Rect(0, (height - width / aspect) / 2, width, width / aspect);

        var x = _content.Left + State.Split * _content.Width;
        var line = _view.CompareLine;
        line.Height = _content.Height;
        Canvas.SetLeft(line, x - line.Width / 2);
        Canvas.SetTop(line, _content.Top);

        var grip = _view.CompareGrip;
        grip.Width = GripWidth;
        grip.Height = _content.Height;
        Canvas.SetLeft(grip, x - GripWidth / 2);
        Canvas.SetTop(grip, _content.Top);

        PlaceLabel(_view.CompareBeforeLabel, x, before: true);
        PlaceLabel(_view.CompareAfterLabel, x, before: false);
    }

    // Labels sit at the top of the picture on either side of the line and
    // disappear when their side becomes too narrow to hold them.
    private void PlaceLabel(FrameworkElement label, double x, bool before)
    {
        label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = label.DesiredSize;
        const double gap = 12;
        var room = before ? x - _content.Left : _content.Right - x;
        label.Visibility = room >= size.Width + gap * 2 ? Visibility.Visible : Visibility.Hidden;
        Canvas.SetLeft(label, before ? x - gap - size.Width : x + gap);
        Canvas.SetTop(label, _content.Top + 18);
    }

    /// <summary>Diagnostics: renders the WPF overlay (divider, labels, OSD) to a PNG file.</summary>
    public bool SaveOverlaySnapshot(string path)
    {
        var root = _view.OverlayRoot;
        if (root.ActualWidth <= 0 || root.ActualHeight <= 0) return false;
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
            (int)Math.Ceiling(root.ActualWidth), (int)Math.Ceiling(root.ActualHeight), 96, 96,
            System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var stream = System.IO.File.Create(path);
        encoder.Save(stream);
        return true;
    }

    // ============ DRAG ============
    public void BeginDrag(MouseButtonEventArgs e)
    {
        if (!_shown) return;
        _dragging = _view.CompareGrip.CaptureMouse();
        MoveTo(e.GetPosition(_view.CompareLayer).X);
        e.Handled = true;
    }

    public void Drag(MouseEventArgs e)
    {
        if (!_dragging) return;
        MoveTo(e.GetPosition(_view.CompareLayer).X);
        e.Handled = true;
    }

    public void EndDrag(MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        EndDrag();
        e.Handled = true;
    }

    /// <summary>Capture lost (window deactivated, popup): the drag ends where it was.</summary>
    public void OnLostCapture() => _dragging = false;

    private void EndDrag()
    {
        if (!_dragging) return;
        _dragging = false;
        _view.CompareGrip.ReleaseMouseCapture();
    }

    private void MoveTo(double x)
    {
        if (_content.Width <= 0) return;
        State.SetSplit((x - _content.Left) / _content.Width);
    }
}
