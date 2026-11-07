namespace Elysium_Cast_IPTV.Services.Pipeline;

/// <summary>
/// Session state of the live before/after comparison: on/off and the divider
/// position (0..1 of the displayed video width). Deliberately not persisted:
/// the comparison is a demonstration tool, every start shows the real picture.
/// <see cref="VideoPipeline.ApplyCompare"/> applies it to the backend.
/// </summary>
public sealed class CompareMode
{
    public const double DefaultSplit = 0.5;

    public bool Enabled { get; private set; }
    public double Split { get; private set; } = DefaultSplit;

    /// <summary>Raised when the state or the divider changed.</summary>
    public event Action? Changed;

    public void SetEnabled(bool enabled)
    {
        if (Enabled == enabled) return;
        Enabled = enabled;
        if (enabled) Split = DefaultSplit;
        Changed?.Invoke();
    }

    public void SetSplit(double split)
    {
        split = Math.Clamp(double.IsFinite(split) ? split : DefaultSplit, 0, 1);
        if (Math.Abs(split - Split) < 0.0005) return;
        Split = split;
        Changed?.Invoke();
    }
}
