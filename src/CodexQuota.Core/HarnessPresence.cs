namespace CodexQuota.Core;

/// <summary>Each installed provider owns its own presence state. An inconclusive probe cannot remove an icon.</summary>
public readonly record struct HarnessPresence(bool Present, bool HasObservation = false)
{
    public HarnessPresence Observe(bool? detected) => detected is bool known
        ? new(known, true) : HasObservation ? this : new(false, true);
}
