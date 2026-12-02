namespace CodexQuota.Core;

public enum AutoResetStage
{
    MissingAccount, FallbackUnverified, FallbackMatched, PreflightStarted, PreflightFailed,
    AttemptSaved, RequestWritten, Reset, AlreadyRedeemed, NothingToReset, NoCredit,
    Unsupported, RateLimited, OutcomeUnknown, RecheckFailed, StoreFailed
}

public sealed record AutoResetDiagnostic(QuotaDataSource Source, Version? Version, AutoResetStage Stage, int Attempt)
{
    public string FormatSafe() => $"autoReset source={Source} version={Version?.ToString() ?? "unknown"} stage={Stage} attempt={Math.Min(3, Math.Max(0, Attempt))}";
}

/// <summary>In-memory, sequential evidence for one Auto read. Never persists account or card IDs.</summary>
public sealed class AutoResetRound
{
    internal bool NeedsFallback { get; private set; }
    internal AutoResetRoutingIdentity? Identity { get; private set; }
    private ResetCard? _target;

    internal void RequireFallback(ResetCard card, AutoResetRoutingIdentity? identity)
    {
        if (NeedsFallback) return;
        _target = card;
        Identity = identity;
        NeedsFallback = true;
    }

    internal bool IsTarget(ResetCard card) => _target is { } target &&
        card.Id == target.Id && card.ExpiresAt == target.ExpiresAt;

    internal void FinishFallback() => NeedsFallback = false;
}

internal sealed record AutoResetRoutingIdentity(string Workspace, string User);
