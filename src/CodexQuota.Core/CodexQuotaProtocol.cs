namespace CodexQuota.Core;

public static class CodexQuotaProtocol
{
    public static async Task<QuotaRead> ReadAsync(JsonRpcConnection rpc, TimeSpan requestTimeout, CancellationToken token)
        => await ReadAsync(rpc, requestTimeout, token, null).ConfigureAwait(false);

    internal static async Task<QuotaRead> ReadAsync(JsonRpcConnection rpc, TimeSpan requestTimeout, CancellationToken token,
        Action<CliStage, Version?>? progress, AutoResetCreditController? autoReset = null,
        AutoResetRound? resetRound = null, Action<AutoResetStage, int>? resetTrace = null)
    {
        progress?.Invoke(CliStage.Initialize, null);
        var clientInfo = new { name = "codex_quota_tray", title = "Codex Quota Tray",
            version = typeof(CodexQuotaProtocol).Assembly.GetName().Version?.ToString() ?? "unknown" };
        // workspaceRouting on account/read is experimental on current official app-server.
        // Request the response field only in sessions that may check Auto reset fallback.
        var initializeParams = autoReset?.Enabled == true && resetRound is not null
            ? (object)new { clientInfo, capabilities = new { experimentalApi = true } }
            : new { clientInfo };
        var initialize = await rpc.RequestAsync("initialize", initializeParams, requestTimeout, token).ConfigureAwait(false);
        var version = CliDiagnostic.ReadVersion(initialize);
        progress?.Invoke(CliStage.Initialize, version);
        await rpc.NotifyAsync("initialized", new { }, token).ConfigureAwait(false);
        // Quota-only RPC surface. The official backend owns its login and may refresh/persist
        // that managed login; this is not an authentication-storage read-only guarantee.
        // The quota snapshot itself owns the plan; an absent plan remains unknown.
        progress?.Invoke(CliStage.RateLimitsRead, version);
        var result = await rpc.RequestAsync("account/rateLimits/read", new { }, requestTimeout, token).ConfigureAwait(false);
        var mutation = autoReset?.MutationSequence;
        if (autoReset is not null)
            result = await autoReset.ProcessAsync(rpc, result, requestTimeout, token, resetRound, resetTrace).ConfigureAwait(false);
        var selection = QuotaParser.ReadSelection(result);
        if (!selection.IsValid) return new(ReadStatus.ProtocolError, Selection: selection);
        // Detailed credits are included by default. Mutations exist only in the explicitly
        // enabled controller, which returns an authoritative post-operation snapshot.
        return new(selection.Active is null ? ReadStatus.NoQuotaWindow : ReadStatus.Ready, selection.Active, selection,
            ResetCards.Parse(result))
        {
            ProbeNextResetSource = resetRound?.NeedsFallback == true,
            ResetMutationAttempted = mutation.HasValue && mutation != autoReset?.MutationSequence
        };
    }
}
