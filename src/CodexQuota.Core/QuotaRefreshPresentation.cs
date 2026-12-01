namespace CodexQuota.Core;

/// <summary>Last successful view for this user-selected source generation, separate from read and reset-card policy.</summary>
public sealed class QuotaRefreshPresentation
{
    private QuotaState? _lastSuccess;
    private QuotaState? _quotaOnly;
    private long _mutationSequence;
    private bool _retaining;
    public QuotaDataSource? Source { get; private set; }

    public bool TryGetRetained(long mutationSequence, out QuotaState? snapshot)
    {
        // Once a consume request may have been sent, do not redisplay the historical
        // inventory as current. Wait for a fresh read; preserve the quota itself.
        snapshot = !_retaining ? null : mutationSequence == _mutationSequence ? _lastSuccess : _quotaOnly;
        return snapshot is not null;
    }

    public bool RetainedCardsUnconfirmed(long mutationSequence) =>
        _retaining && mutationSequence != _mutationSequence;

    public void Clear()
    {
        _lastSuccess = null;
        _quotaOnly = null;
        _retaining = false;
        Source = null;
    }

    public static bool CanInvalidate(AutoSourceDiagnostic attempt) =>
        attempt.Stage == AutoSourceStage.AttemptFailed && QuotaState.InvalidatesSnapshot(attempt.Status);

    public bool ObserveInvalidation(AutoSourceDiagnostic attempt)
    {
        if (Source is null || attempt.Source != Source || !CanInvalidate(attempt)) return false;
        Clear();
        return true;
    }

    public void Complete(QuotaState result, QuotaDataSource? resultSource,
        IReadOnlyList<AutoSourceDiagnostic> attempts, long mutationSequence)
    {
        if (result.Status == ReadStatus.Ready && result.Quota is not null && result.LastSuccess is not null &&
            resultSource is not null)
        {
            _lastSuccess = result;
            _quotaOnly = result with { ResetCards = null, ResetCardsLastSuccess = null };
            _mutationSequence = mutationSequence;
            Source = resultSource;
            _retaining = false;
            return;
        }

        if (_lastSuccess is null) return;
        foreach (var attempt in attempts)
            if (ObserveInvalidation(attempt)) return;

        if (Source == resultSource && QuotaState.InvalidatesSnapshot(result.Status))
        {
            Clear();
            return;
        }

        // An unrelated fallback may have no account/window at all. Its response must not
        // replace the last success from the source that timed out. The result still drives
        // diagnostics, refresh scheduling and any automated reset independently.
        _retaining = (Source == resultSource || resultSource is null) && IsTemporary(result.Status) ||
            attempts.Any(item => item.Stage == AutoSourceStage.AttemptFailed &&
                item.Source == Source && IsTemporary(item.Status));
        if (!_retaining) Clear();
    }

    private static bool IsTemporary(ReadStatus status) =>
        status is ReadStatus.Timeout or ReadStatus.Unavailable or ReadStatus.RateLimited;
}
