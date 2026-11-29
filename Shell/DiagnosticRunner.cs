using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Threading;
using Elysium_Cast_IPTV.Infrastructure;
using Elysium_Cast_IPTV.Models;
using Elysium_Cast_IPTV.Services;
using Elysium_Cast_IPTV.Services.Audio;
using Elysium_Cast_IPTV.Services.Export;
using Elysium_Cast_IPTV.Services.Playback;
using Elysium_Cast_IPTV.Services.Video;

namespace Elysium_Cast_IPTV.Shell;

/// <summary>
/// Opt-in automated smoke/performance hooks driven by environment variables
/// (<c>ELYCAST_DIAGNOSTIC_FILE</c>, <c>..._ELYSOUND_SWEEP</c>, <c>..._PIPELINE_SWEEP</c>,
/// <c>..._COMPARE</c> = divider position or <c>sweep</c>).
/// Never active in a normal startup.
/// </summary>
internal sealed class DiagnosticRunner
{
    private readonly Dispatcher _dispatcher;
    private readonly PlaybackSession _session;
    private readonly PlaybackController _playback;
    private readonly ConnectionController _connection;
    private readonly CompareController _compare;
    private readonly ClipExportController _clip;

    public DiagnosticRunner(Dispatcher dispatcher, PlaybackSession session, PlaybackController playback, ConnectionController connection,
        CompareController compare, ClipExportController clip)
    {
        _compare = compare;
        _clip = clip;
        _dispatcher = dispatcher;
        _session = session;
        _playback = playback;
        _connection = connection;
    }

    public void StartIfRequested()
    {
        var path = Environment.GetEnvironmentVariable("ELYCAST_DIAGNOSTIC_FILE");
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!File.Exists(path))
        {
            DebugConsole.Warn("Diagnostic playback: file not found.");
            return;
        }

        // A short dispatcher delay lets backend creation settle before opening the media.
        _session.Connected = true;
        _connection.GoToPlayer();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            var backend = _session.Backend;
            if (backend == null) return;
            DebugConsole.Info("Diagnostic playback: local file.");
            _playback.Play(PlayItem.FromLocalFile(path), persistHistory: false);
            ElySoundSweepAsync().Forget("Diagnostic ELYSOUND+ sweep");
            PipelineSweepAsync().Forget("Diagnostic pipeline sweep");
            LogStatsAsync(backend).Forget("Diagnostic statistics");
            CommandsAsync().Forget("Diagnostic console commands");
            CompareAsync().Forget("Diagnostic before/after comparison");
            ExportAsync().Forget("Diagnostic clip export");
        };
        timer.Start();
    }

    private static bool Requested(string variable) =>
        string.Equals(Environment.GetEnvironmentVariable(variable), "1", StringComparison.Ordinal);

    private async Task PipelineSweepAsync()
    {
        if (!Requested("ELYCAST_DIAGNOSTIC_PIPELINE_SWEEP")) return;
        if (_session.Backend is not MpvHwndBackend { IsElyCoreRenderer: true } backend) return;

        await Task.Delay(1800);
        static string Snapshot(MpvHwndBackend current, ElyFlowRendererInterop.RendererState state) =>
            current.GetElyCoreVsrAuditSnapshot() + Environment.NewLine +
            $"ELYCORE target rebuilds: {state.TargetRebuilds}{Environment.NewLine}" +
            $"ELYCORE FRUC effective: {state.FrucInitialized != 0}{Environment.NewLine}" +
            $"ELYCORE frames presented: {state.FramesPresented}";

        DebugConsole.Info("Diagnostic pipeline initial:\n" + Snapshot(backend, ElyFlowRendererInterop.GetState()));
        backend.ConfigureElyCoreVsr(false);
        await Task.Delay(700);
        DebugConsole.Info("Diagnostic pipeline VSR off:\n" + Snapshot(backend, ElyFlowRendererInterop.GetState()));
        backend.ConfigureElyCoreVsr(true);
        await Task.Delay(900);
        DebugConsole.Info("Diagnostic pipeline VSR on:\n" + Snapshot(backend, ElyFlowRendererInterop.GetState()));
        backend.ConfigureElyCoreVsr(false);
        await Task.Delay(700);
        DebugConsole.Info("Diagnostic pipeline VSR off #2:\n" + Snapshot(backend, ElyFlowRendererInterop.GetState()));
        backend.ConfigureElyCoreVsr(true);
        await Task.Delay(900);
        DebugConsole.Info("Diagnostic pipeline VSR on #2:\n" + Snapshot(backend, ElyFlowRendererInterop.GetState()));
        backend.ConfigureElyCoreFruc(false);
        await Task.Delay(500);
        DebugConsole.Info("Diagnostic pipeline FRUC off:\n" + Snapshot(backend, ElyFlowRendererInterop.GetState()));
        backend.ConfigureElyCoreFruc(true);
        await Task.Delay(3600);
        DebugConsole.Info("Diagnostic pipeline VSR+FRUC:\n" + Snapshot(backend, ElyFlowRendererInterop.GetState()));
    }

    // ELYCAST_DIAGNOSTIC_EXPORT="start,end[,compare][,background|balanced|maximum]"
    // (seconds): one export through the clip card, logged with its output path.
    private async Task ExportAsync()
    {
        var spec = Environment.GetEnvironmentVariable("ELYCAST_DIAGNOSTIC_EXPORT")?.Split(',');
        if (spec is not { Length: >= 2 } ||
            !double.TryParse(spec[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var start) ||
            !double.TryParse(spec[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var end))
            return;
        await Task.Delay(6000);
        var extras = spec.Skip(2).Select(s => s.Trim()).ToList();
        var resources = extras.FirstOrDefault(s => s is "background" or "balanced" or "maximum");
        var output = await _clip.ExportForDiagnosticsAsync(start, end, extras.Contains("compare"),
            resources == null ? null : ClipExportPlanner.ParseResources(resources));
        DebugConsole.Info("Diagnostic export finished: " + (output ?? "no output"));
    }

    // ELYCAST_DIAGNOSTIC_COMMANDS="upscale anime4k-fast;elycolor elycolor-film":
    // console commands run in order once playback started (clean runs only
    // change in-memory settings: saves are suppressed).
    private async Task CommandsAsync()
    {
        var commands = Environment.GetEnvironmentVariable("ELYCAST_DIAGNOSTIC_COMMANDS");
        if (string.IsNullOrWhiteSpace(commands)) return;
        await Task.Delay(800);
        foreach (var line in commands.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try { DebugConsole.Info("Diagnostic command '" + line + "': " + DebugConsole.Execute(line)); }
            catch (Exception ex) { DebugConsole.Warn("Diagnostic command '" + line + "' failed: " + ex.Message); }
            await Task.Delay(400);
        }
    }

    // Before/after: a fixed divider, or a sweep that times every divider move.
    private async Task CompareAsync()
    {
        var value = Environment.GetEnvironmentVariable("ELYCAST_DIAGNOSTIC_COMPARE");
        if (string.IsNullOrWhiteSpace(value)) return;
        await Task.Delay(1500);
        _compare.SetEnabled(true);
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var split))
        {
            _compare.SetSplit(split);
            DebugConsole.Info($"Diagnostic before/after: divider at {split:0.00}.");
            await SnapshotAsync("compare");
            return;
        }
        if (value == "steps")
        {
            // Fixed divider positions, 4 s apart, for external captures.
            var positions = (Environment.GetEnvironmentVariable("ELYCAST_DIAGNOSTIC_COMPARE_STEPS") ?? "0,0.35,1")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (var i = 0; i < positions.Length; i++)
            {
                if (!double.TryParse(positions[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var position)) continue;
                _compare.SetSplit(position);
                DebugConsole.Info($"Diagnostic before/after step {i}: divider at {positions[i]}.");
                await SnapshotAsync("step" + i);
                await Task.Delay(1500);
            }
            DebugConsole.Info("Diagnostic before/after steps done.");
            return;
        }
        if (value != "sweep") return;
        await Task.Delay(1500);
        var stopwatch = new Stopwatch();
        double worst = 0, total = 0;
        const int steps = 120;
        for (var i = 0; i <= steps; i++)
        {
            stopwatch.Restart();
            _compare.SetSplit(0.1 + 0.8 * i / steps);
            stopwatch.Stop();
            total += stopwatch.Elapsed.TotalMilliseconds;
            worst = Math.Max(worst, stopwatch.Elapsed.TotalMilliseconds);
            await Task.Delay(16);
        }
        DebugConsole.Info(string.Create(CultureInfo.InvariantCulture,
            $"Diagnostic before/after sweep: {steps + 1} divider moves, {total / (steps + 1):0.00} ms average, {worst:0.00} ms worst."));
        _compare.SetSplit(0.5);
    }

    // ELYCAST_DIAGNOSTIC_SNAPSHOT=<folder>: what mpv renders (with the
    // comparison) and the WPF overlay, without reading the screen.
    private async Task SnapshotAsync(string name)
    {
        var folder = Environment.GetEnvironmentVariable("ELYCAST_DIAGNOSTIC_SNAPSHOT");
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return;
        await Task.Delay(3000);
        var mpvOk = _session.Backend is MpvHwndBackend mpv && mpv.Screenshot(Path.Combine(folder, name + "-mpv.png"), "window");
        var overlayOk = _compare.SaveOverlaySnapshot(Path.Combine(folder, name + "-overlay.png"));
        DebugConsole.Info($"Diagnostic snapshot '{name}': mpv={mpvOk}, overlay={overlayOk}.");
    }

    private async Task ElySoundSweepAsync()
    {
        if (!Requested("ELYCAST_DIAGNOSTIC_ELYSOUND_SWEEP")) return;
        if (_session.Backend is not IElySoundBackend dsp) return;

        await Task.Delay(1200);
        foreach (var profile in ElySoundCatalog.BuiltIn)
        {
            if (_session.Backend is not IElySoundBackend current || !ReferenceEquals(current, dsp)) return;
            var before = _session.Backend.PositionMs;
            var stopwatch = Stopwatch.StartNew();
            var result = dsp.ApplyElySound(profile, enabled: true, virtualSurround: true);
            stopwatch.Stop();
            var after = _session.Backend.PositionMs;
            DebugConsole.Info($"Diagnostic ELYSOUND+ {profile.Id}: applied={result.Applied}, pending={result.Pending}, " +
                              $"commande={stopwatch.Elapsed.TotalMilliseconds:0.0} ms, position {before}->{after} ms (delta={after - before} ms), {result.Message}");
            await Task.Delay(350);
        }

        var backend = _session.Backend;
        if (backend?.HasMedia == true)
        {
            backend.Pause();
            var pausedAt = backend.PositionMs;
            await Task.Delay(300);
            var pausedApply = dsp.ApplyElySound(ElySoundCatalog.BuiltIn[1], enabled: true, virtualSurround: false);
            var pausedAfter = backend.PositionMs;
            DebugConsole.Info($"Diagnostic ELYSOUND+ pause: applied={pausedApply.Applied}, position {pausedAt}->{pausedAfter} ms");
            backend.Resume();
            await Task.Delay(300);
            var beforeSeek = backend.PositionMs;
            backend.SeekRelative(1000);
            await Task.Delay(300);
            DebugConsole.Info($"Playback pause/resume/seek diagnostic: before={beforeSeek} ms, after={backend.PositionMs} ms");
        }
    }

    private async Task LogStatsAsync(IVideoBackend expectedBackend)
    {
        await Task.Delay(TimeSpan.FromSeconds(5));
        await _dispatcher.InvokeAsync(() =>
        {
            if (!ReferenceEquals(_session.Backend, expectedBackend)) return;
            var stats = expectedBackend.GetStats();
            DebugConsole.Info(string.Create(CultureInfo.InvariantCulture,
                $"Renderer diagnostic: source={stats.SourceWidth}x{stats.SourceHeight}, output={stats.OutputWidth}x{stats.OutputHeight}, FPS={stats.Fps:0.###}, displayed={stats.DisplayedFrames}, dropped={stats.DroppedFrames}, pipeline={stats.Shaders}"));
        });
    }
}
