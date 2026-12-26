using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.ComponentModel;

namespace CodexQuota.Core;

public enum ResetFeedStage { Waiting, Request, Headers, Body, Parse, Complete, Unknown }
public enum ResetFeedTransport { Unknown, Injected, PowerShell7Json, WindowsCurl }
public enum ResetFeedFailure
{
    None, HttpStatus, InvalidCache, MissingBody, BodyTooLarge, ContentType, InvalidSchema,
    Timeout, Cancelled, Dns, ProxyDns, Connect, Proxy, Tls, Transport, Io, Dependency,
    InvalidOperation, Unexpected, StaleData, FutureData, InvalidHttpResponse
}

/// <summary>Only closed labels and numbers. Never stores exception messages, response text, or addresses.</summary>
public sealed record ResetFeedDiagnostic(ResetFeedStage Stage, ResetFeedFailure Failure,
    int? HttpStatus, long ElapsedMilliseconds, int? NativeCode = null, WebExceptionStatus? WebStatus = null,
    ResetFeedTransport Transport = ResetFeedTransport.Unknown, ResetFeedFileFailure LocalFailure = ResetFeedFileFailure.None,
    int? ChildExitCode = null, ResetFeedExceptionType ExceptionType = ResetFeedExceptionType.None)
{
    public ResetFeedTransportReason TransportReason { get; init; }
    public static ResetFeedDiagnostic Unexpected(Exception error, long elapsedMilliseconds = 0) =>
        new(ResetFeedStage.Unknown, Classify(error), null, elapsedMilliseconds, NumericCode(error), WebStatusOf(error));

    public static ResetFeedFailure Classify(Exception error)
    {
        // Bound the chain, and classify by runtime type/code only, never by exception text.
        Exception? current = error;
        for (var depth = 0; current is not null && depth < 8; current = current.InnerException, depth++)
        {
            if (current is AuthenticationException) return ResetFeedFailure.Tls;
            if (current is FileNotFoundException or FileLoadException or BadImageFormatException or TypeLoadException or MissingMethodException)
                return ResetFeedFailure.Dependency;
            if (current is WebException web)
            {
                switch (web.Status)
                {
                    case WebExceptionStatus.NameResolutionFailure: return ResetFeedFailure.Dns;
                    case WebExceptionStatus.ProxyNameResolutionFailure: return ResetFeedFailure.ProxyDns;
                    case WebExceptionStatus.ConnectFailure: return ResetFeedFailure.Connect;
                    case WebExceptionStatus.TrustFailure:
                    case WebExceptionStatus.SecureChannelFailure: return ResetFeedFailure.Tls;
                    case WebExceptionStatus.RequestProhibitedByProxy: return ResetFeedFailure.Proxy;
                    case WebExceptionStatus.Timeout: return ResetFeedFailure.Timeout;
                }
            }
            if (current is SocketException socket)
                return socket.SocketErrorCode is SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData
                    ? ResetFeedFailure.Dns : ResetFeedFailure.Connect;
        }
        return error is HttpRequestException or WebException ? ResetFeedFailure.Transport :
            error is IOException ? ResetFeedFailure.Io :
            error is InvalidOperationException ? ResetFeedFailure.InvalidOperation : ResetFeedFailure.Unexpected;
    }

    public static int? NumericCode(Exception error)
    {
        Exception? current = error;
        for (var depth = 0; current is not null && depth < 8; current = current.InnerException, depth++)
            if (current is Win32Exception native) return native.NativeErrorCode;
        return error.HResult;
    }

    public static WebExceptionStatus? WebStatusOf(Exception error)
    {
        Exception? current = error;
        for (var depth = 0; current is not null && depth < 8; current = current.InnerException, depth++)
            if (current is WebException web) return web.Status;
        return null;
    }
}

public enum ResetFeedSourceDisposition { Attempted, RetryAfterSkipped, NotNeeded, SharedFailure, Stopped }
public enum ResetFeedDataParse { NotReached, Failed, Expired, Passed, RevalidatedCache }
public enum ResetFeedHiddenReason { NotRead, ReadFailed, None, GeneratedTimeAhead, EmptyFeed, LatestTimeAhead, ForecastTimeAhead, ForecastExpired, NoEligibleRows, DataExpired }
public enum ResetFeedLatestReason { NotRead, ReadFailed, Visible, GeneratedTimeAhead, NotProvided, LatestTimeAhead, NotRendered, DataExpired }
public sealed record ResetFeedSourceObservation(ResetFeedSource Source, ResetFeedSourceDisposition Disposition,
    ResetFeedReadStatus? Status = null, ResetFeedDiagnostic? Diagnostic = null, ResetFeedDataParse Parse = ResetFeedDataParse.NotReached,
    ResetFeedHiddenReason HiddenReason = ResetFeedHiddenReason.NotRead, ResetFeedLatestReason LatestReason = ResetFeedLatestReason.NotRead);

public sealed record ResetFeedAttemptDiagnostic(long Attempt, DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt = null, ResetFeedReadResult? Result = null);

/// <summary>Replaced atomically by the UI thread. Current and last completed are never combined.</summary>
public sealed record ResetFeedDiagnosticSnapshot(ResetFeedAttemptDiagnostic? Current,
    ResetFeedAttemptDiagnostic? LastCompleted, DateTimeOffset? NextPollAt)
{
    public static readonly ResetFeedDiagnosticSnapshot Initial = new(null, null, null);
}

public static class ResetFeedDiagnosticText
{
    public static string Format(ResetFeedDiagnosticSnapshot snapshot, ResetFeedPresentation presentation,
        DateTimeOffset now)
    {
        var lines = new List<string> { "公共重置信息（独立匿名请求；打开此窗口不发起请求）：" };
        lines.Add(snapshot.Current is { } current
            ? "resetFeed current attempt=" + Number(current.Attempt) + " status=InFlight started=" + Time(current.StartedAt)
            : "resetFeed current status=" + (snapshot.LastCompleted is null ? "NotStarted" : "Idle"));
        if (snapshot.LastCompleted is { } completed)
        {
            var result = completed.Result;
            var diagnostic = result?.Diagnostic;
            lines.Add("resetFeed completed attempt=" + Number(completed.Attempt) +
                " started=" + Time(completed.StartedAt) + " completed=" + Time(completed.CompletedAt) +
                " status=" + (result is null ? "Unknown" : Label(result.Status)) +
                " stage=" + (diagnostic is null ? "Unknown" : Label(diagnostic.Stage)) +
                " failure=" + (diagnostic is null ? "Unknown" : Label(diagnostic.Failure)) +
                " http=" + (diagnostic?.HttpStatus is >= 100 and <= 599 ? Number(diagnostic.HttpStatus.Value) : "Unknown") +
                " elapsedMs=" + (diagnostic is null ? "Unknown" : Number(Math.Max(0, Math.Min(120000, diagnostic.ElapsedMilliseconds)))) +
                " code=" + (diagnostic?.NativeCode is { } code ? code.ToString(CultureInfo.InvariantCulture) : "None") +
                " webStatus=" + (diagnostic?.WebStatus is { } webStatus ? Label(webStatus) : "None") +
                " transport=" + (diagnostic is null ? "Unknown" : Label(diagnostic.Transport)) +
                " local=" + (diagnostic is null ? "None" : Label(diagnostic.LocalFailure)) +
                " childExit=" + (diagnostic?.ChildExitCode is { } childExit ? childExit.ToString(CultureInfo.InvariantCulture) : "None") +
                " exceptionType=" + (diagnostic is null ? "None" : Label(diagnostic.ExceptionType)) +
                " source=" + (result?.Source is { } source ? Label(source) : "Unknown") +
                " attempted=" + (result?.AttemptedSources is { Count: > 0 } sources ? string.Join(",", sources.Take(3).Select(Label)) : "None") +
                " transportReason=" + (diagnostic is null ? "Unknown" : Label(diagnostic.TransportReason)));
            if (result?.SourceObservations is { Count: > 0 } observations)
            {
                lines.Add("resetFeed scope=LastCompletedRoundOnly");
                foreach (var observation in observations.Take(3))
                {
                    var sourceDiagnostic = observation.Diagnostic;
                    lines.Add("resetFeed source=" + Label(observation.Source) + " disposition=" + Label(observation.Disposition) +
                        " status=" + (observation.Status is { } sourceStatus ? Label(sourceStatus) : "NotRun") +
                        " requestEvidence=" + RequestEvidence(sourceDiagnostic) +
                        " stage=" + (sourceDiagnostic is null ? "NotRun" : Label(sourceDiagnostic.Stage)) +
                        " failure=" + (sourceDiagnostic is null ? "None" : Label(sourceDiagnostic.Failure)) +
                        " http=" + (sourceDiagnostic?.HttpStatus is >= 100 and <= 599 ? Number(sourceDiagnostic.HttpStatus.Value) : "Unknown") +
                        " elapsedMs=" + (sourceDiagnostic is null ? "None" : Number(Math.Max(0, Math.Min(120000, sourceDiagnostic.ElapsedMilliseconds)))) +
                        " code=" + (sourceDiagnostic?.NativeCode is { } sourceCode ? sourceCode.ToString(CultureInfo.InvariantCulture) : "None") +
                        " transport=" + (sourceDiagnostic is null ? "Unknown" : Label(sourceDiagnostic.Transport)) +
                        " transportReason=" + (sourceDiagnostic is null ? "Unknown" : Label(sourceDiagnostic.TransportReason)) +
                        " local=" + (sourceDiagnostic is null ? "None" : Label(sourceDiagnostic.LocalFailure)) +
                        " childExit=" + (sourceDiagnostic?.ChildExitCode is { } sourceExit ? sourceExit.ToString(CultureInfo.InvariantCulture) : "None") +
                        " webStatus=" + (sourceDiagnostic?.WebStatus is { } sourceWeb ? Label(sourceWeb) : "None") +
                        " exceptionType=" + (sourceDiagnostic is null ? "None" : Label(sourceDiagnostic.ExceptionType)) +
                        " parse=" + Label(observation.Parse) + " hiddenReason=" + Label(observation.HiddenReason) + " latestReason=" + Label(observation.LatestReason));
                }
            }
            lines.Add("resetFeed data parse=" + Label(ParseState(result)) +
                " latestPresent=" + Flag(result?.Snapshot?.LatestReset is not null) +
                " scheduledPresent=" + Flag(result?.Snapshot?.ScheduledReset is not null) +
                " watchPresent=" + Flag(result?.Snapshot?.ActiveWatch is not null) +
                " latestVisible=" + Flag(presentation.Latest is not null) +
                " forecastVisible=" + Flag(presentation.Forecast is not null) +
                " hiddenReason=" + HiddenReason(result, presentation, now) +
                " latestReason=" + LatestReason(result, presentation, now));
        }
        else lines.Add("resetFeed completed status=None");
        lines.Add("resetFeed nextPoll=" + (snapshot.Current is not null ? "AfterCurrent" : Time(snapshot.NextPollAt)));
        return string.Join("\r\n", lines);
    }

    internal static ResetFeedSourceObservation Observe(ResetFeedSource source, ResetFeedReadResult result, DateTimeOffset now)
    {
        var disposition = result.Diagnostic?.Stage == ResetFeedStage.Waiting
            ? result.Status == ResetFeedReadStatus.RateLimited ? ResetFeedSourceDisposition.RetryAfterSkipped : ResetFeedSourceDisposition.Stopped
            : ResetFeedSourceDisposition.Attempted;
        var view = ResetFeedPresentation.Create(result, now);
        return new(source, disposition, result.Status, result.Diagnostic, ParseState(result), HiddenReason(result, view, now), LatestReason(result, view, now));
    }
    private static string RequestEvidence(ResetFeedDiagnostic? diagnostic) => diagnostic is null ? "NotRun" :
        diagnostic.Stage == ResetFeedStage.Waiting ? "NotStarted" : diagnostic.HttpStatus is >= 100 and <= 599 ? "HttpResponseReceived" :
        diagnostic.LocalFailure is ResetFeedFileFailure.MissingPowerShell or ResetFeedFileFailure.MissingCurl or ResetFeedFileFailure.UnsafeCurlPath or
            ResetFeedFileFailure.ProxyRouteUnsupported or ResetFeedFileFailure.ProxyCredentialsPresent or ResetFeedFileFailure.ProxyInspectionFailed or
            ResetFeedFileFailure.CurlEnvironmentUnsupported or ResetFeedFileFailure.LaunchDenied or ResetFeedFileFailure.LaunchFailed or
            ResetFeedFileFailure.ScriptMismatch or ResetFeedFileFailure.CleanupPending ? "StoppedLocally" : "NoHttpResponse";
    private static ResetFeedDataParse ParseState(ResetFeedReadResult? result) => result?.Status == ResetFeedReadStatus.NotModified
        ? ResetFeedDataParse.RevalidatedCache : result?.IsSuccess == true ? ResetFeedDataParse.Passed : result?.Diagnostic?.Failure switch
        {
            ResetFeedFailure.InvalidSchema or ResetFeedFailure.FutureData => ResetFeedDataParse.Failed, ResetFeedFailure.StaleData => ResetFeedDataParse.Expired, _ => ResetFeedDataParse.NotReached
        };

    private static ResetFeedHiddenReason HiddenReason(ResetFeedReadResult? result, ResetFeedPresentation presentation, DateTimeOffset now)
    {
        if (result is null) return ResetFeedHiddenReason.NotRead;
        if (!result.IsSuccess) return result.Diagnostic?.Failure switch { ResetFeedFailure.StaleData => ResetFeedHiddenReason.DataExpired, ResetFeedFailure.FutureData => ResetFeedHiddenReason.GeneratedTimeAhead, _ => ResetFeedHiddenReason.ReadFailed };
        if (presentation.IsVisible) return ResetFeedHiddenReason.None;
        var data = result.Snapshot!;
        if (data.GeneratedAt > now && data.GeneratedAt - now > ResetFeedPresentation.AllowedClockSkew)
            return ResetFeedHiddenReason.GeneratedTimeAhead;
        if (data.UpstreamSuccessAtUtc is { } mirror && !ResetFeedMirror.IsFresh(mirror, now) || data.DirectGeneratedAtUtc is { } direct && !ResetFeedMirror.IsFresh(direct, now)) return ResetFeedHiddenReason.DataExpired;
        if (data.LatestReset is null && data.ScheduledReset is null && data.ActiveWatch is null) return ResetFeedHiddenReason.EmptyFeed;
        if (data.LatestReset?.AnnouncedAt > now) return ResetFeedHiddenReason.LatestTimeAhead;
        if (data.ScheduledReset is { } scheduled)
            return scheduled.AnnouncedAt > now && scheduled.AnnouncedAt - now > ResetFeedPresentation.AllowedClockSkew
                ? ResetFeedHiddenReason.ForecastTimeAhead : ResetFeedHiddenReason.ForecastExpired;
        if (data.ActiveWatch is { } watch) return watch.ExpiresAt <= now ? ResetFeedHiddenReason.ForecastExpired : ResetFeedHiddenReason.ForecastTimeAhead;
        return ResetFeedHiddenReason.NoEligibleRows;
    }

    private static ResetFeedLatestReason LatestReason(ResetFeedReadResult? result, ResetFeedPresentation presentation, DateTimeOffset now)
    {
        if (result is null) return ResetFeedLatestReason.NotRead;
        if (!result.IsSuccess) return result.Diagnostic?.Failure switch { ResetFeedFailure.StaleData => ResetFeedLatestReason.DataExpired, ResetFeedFailure.FutureData => ResetFeedLatestReason.GeneratedTimeAhead, _ => ResetFeedLatestReason.ReadFailed };
        if (presentation.Latest is not null) return ResetFeedLatestReason.Visible;
        var data = result.Snapshot!;
        if (data.GeneratedAt > now && data.GeneratedAt - now > ResetFeedPresentation.AllowedClockSkew)
            return ResetFeedLatestReason.GeneratedTimeAhead;
        if (data.UpstreamSuccessAtUtc is { } mirror && !ResetFeedMirror.IsFresh(mirror, now) || data.DirectGeneratedAtUtc is { } direct && !ResetFeedMirror.IsFresh(direct, now)) return ResetFeedLatestReason.DataExpired;
        if (data.LatestReset is null) return ResetFeedLatestReason.NotProvided;
        return data.LatestReset.AnnouncedAt > now ? ResetFeedLatestReason.LatestTimeAhead : ResetFeedLatestReason.NotRendered;
    }

    private static string Label<T>(T value) where T : struct, Enum =>
        Enum.IsDefined(typeof(T), value) ? value.ToString() : "Unknown";
    private static string Number(long value) => Math.Max(0, value).ToString(CultureInfo.InvariantCulture);
    private static string Flag(bool value) => value ? "true" : "false";
    private static string Time(DateTimeOffset? value) =>
        value?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture) ?? "None";
}
