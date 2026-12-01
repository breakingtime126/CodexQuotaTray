namespace CodexQuota.Core;

/// <summary>Tracks a single popup session per pointer entry.</summary>
public sealed class HoverRefreshGate
{
    public bool IsInside { get; private set; }
    public bool Enter()
    {
        if (IsInside) return false;
        IsInside = true;
        return true;
    }
    public void ObservePointer(bool inside)
    {
        if (!inside) IsInside = false;
    }
    public void Leave() => IsInside = false;
}
