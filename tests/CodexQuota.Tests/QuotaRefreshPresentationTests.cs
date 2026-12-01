using CodexQuota.Core;

internal static class QuotaRefreshPresentationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 2, 6, 13, TimeSpan.Zero);
    private const QuotaDataSource Cli = QuotaDataSource.Cli;
    private const QuotaDataSource Desktop = QuotaDataSource.Desktop;
    private static readonly QuotaState Known = QuotaState.Initial.Apply(
        new(ReadStatus.Ready, new(42, Now.AddHours(2), 300)), Now);

    private static AutoSourceDiagnostic Failed(QuotaDataSource source, ReadStatus status) =>
        new(QuotaDataSource.Auto, source, AutoSourceStage.AttemptFailed, status);

    public static void Register(Action<string, Action> test)
    {
        test("retained quota: auto fallback failure keeps original view, data source and successful time", () =>
        {
            var presentation = new QuotaRefreshPresentation();
            presentation.Complete(Known, Cli, Array.Empty<AutoSourceDiagnostic>(), 0);
            var failed = QuotaState.Initial.Apply(new(ReadStatus.Unavailable), Now.AddMinutes(1));
            presentation.Complete(failed, Desktop, new[] { Failed(Cli, ReadStatus.Timeout), Failed(Desktop, failed.Status) }, 0);
            Check.True(presentation.TryGetRetained(0, out var retained));
            Check.True(ReferenceEquals(Known, retained));
            Check.Equal<QuotaDataSource?>(Cli, presentation.Source);
            Check.Equal(ReadStatus.Unavailable, failed.Status);
            Check.Null(failed.Quota); // Operational account state/scheduling remains untouched.
            var at = Now.AddMinutes(1);
            var expected = HoverCardModel.Create(Known, at);
            var actual = HoverCardModel.Create(retained!, at);
            Check.Equal(expected.Header, actual.Header);
            Check.Equal(expected.QuotaRefresh, actual.QuotaRefresh);
            Check.Equal("", actual.Status);
        });

        test("retained quota: fixed source timeout and active refresh keep successful view until next success", () =>
        {
            var presentation = new QuotaRefreshPresentation();
            presentation.Complete(Known, Cli, Array.Empty<AutoSourceDiagnostic>(), 0);
            var failed = Known.Apply(new(ReadStatus.Timeout), Now.AddMinutes(1));
            presentation.Complete(failed, Cli, Array.Empty<AutoSourceDiagnostic>(), 0);
            Check.True(presentation.TryGetRetained(0, out var retained));
            Check.Equal(Now, retained!.LastSuccess);
            // A refresh starting/in-flight does not complete a read or replace the cache.
            Check.True(presentation.TryGetRetained(0, out var inFlight));
            Check.True(ReferenceEquals(retained, inFlight));
            var recoveryTime = Now.AddMinutes(2);
            var refreshed = Known.Apply(new(ReadStatus.Ready, new(90, null, 300)), recoveryTime);
            presentation.Complete(refreshed, Desktop, Array.Empty<AutoSourceDiagnostic>(), 0);
            Check.False(presentation.TryGetRetained(0, out _));
            presentation.Complete(QuotaState.Initial.Apply(new(ReadStatus.Timeout), recoveryTime.AddSeconds(30)),
                Desktop, Array.Empty<AutoSourceDiagnostic>(), 0);
            Check.True(presentation.TryGetRetained(0, out var latest));
            Check.Equal(recoveryTime, latest!.LastSuccess);
            Check.Equal(90, latest.Quota!.DisplayPercent);
        });

        test("retained quota: no successful data, source change, or account invalidation never shows old values", () =>
        {
            var presentation = new QuotaRefreshPresentation();
            var timedOut = QuotaState.Initial.Apply(new(ReadStatus.Timeout), Now);
            presentation.Complete(timedOut, Cli, Array.Empty<AutoSourceDiagnostic>(), 0);
            Check.False(presentation.TryGetRetained(0, out _));
            Check.Contains("超时", HoverCardModel.Create(timedOut, Now).Status);
            presentation.Complete(Known, Cli, Array.Empty<AutoSourceDiagnostic>(), 0);
            presentation.Complete(timedOut, Desktop, new[] {
                Failed(Cli, ReadStatus.CredentialsExpired), Failed(Desktop, ReadStatus.Timeout) }, 0);
            Check.False(presentation.TryGetRetained(0, out _));
            Check.Null(presentation.Source);
            presentation.Complete(Known, Cli, Array.Empty<AutoSourceDiagnostic>(), 0);
            presentation.Clear();
            presentation.Complete(timedOut, Desktop, new[] { Failed(Cli, ReadStatus.Timeout) }, 0);
            Check.False(presentation.TryGetRetained(0, out _));
        });

        test("retained quota: cached data ages normally and unrelated auth response does not replace it after timeout", () =>
        {
            var presentation = new QuotaRefreshPresentation();
            var expiresSoon = QuotaState.Initial.Apply(new(ReadStatus.Ready, new(42, Now.AddMinutes(2), 300)), Now);
            presentation.Complete(expiresSoon, Cli, Array.Empty<AutoSourceDiagnostic>(), 0);
            var failed = QuotaState.Initial.Apply(new(ReadStatus.NotSignedIn), Now.AddMinutes(1));
            presentation.Complete(failed, Desktop, new[] {
                Failed(Cli, ReadStatus.Timeout), Failed(Desktop, ReadStatus.NotSignedIn) }, 0);
            Check.True(presentation.TryGetRetained(0, out var retained));
            var due = HoverCardModel.Create(retained!, Now.AddMinutes(2));
            Check.True(due.Header.IsStale);
            Check.Equal(42, due.Header.Percent);
            Check.Equal(Now, retained!.LastSuccess);
        });
        test("retained quota: a post-consume read failure never restores an old reset-card inventory", () =>
        {
            var presentation = new QuotaRefreshPresentation();
            var cards = new ResetCards(ResetCardDataStatus.CountOnly, 1, Array.Empty<ResetCard>());
            var withCard = Known with { ResetCards = cards, ResetCardsLastSuccess = Now };
            presentation.Complete(withCard, Cli, Array.Empty<AutoSourceDiagnostic>(), 3);
            var failed = withCard.Apply(new(ReadStatus.Timeout), Now.AddMinutes(1));
            presentation.Complete(failed, Cli, Array.Empty<AutoSourceDiagnostic>(), 4);
            Check.True(presentation.TryGetRetained(4, out var restored));
            Check.True(presentation.RetainedCardsUnconfirmed(4));
            Check.Null(restored!.ResetCards);
            Check.Null(restored.ResetCardsLastSuccess);
            Check.Equal(Now, restored.LastSuccess);
            Check.Equal(42, restored.Quota!.DisplayPercent);
            Check.Equal("", HoverCardModel.Create(restored, Now.AddMinutes(1)).CardCount);
        });
    }
}
