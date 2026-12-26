using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Diagnostics;

namespace CodexQuota.Core;

/// <summary>Reads anonymous public reset information via one selected owned transport. No account or quota inputs.</summary>
public sealed class ResetFeedClient : IDisposable
{
    public static readonly Uri Endpoint = new("https://raw.githubusercontent.com/breakingtime126/CodexQuotaTray/reset-data/status.json");
    public static readonly Uri UpstreamEndpoint = new("https://codex-resets.com/api/v1/status");
    public static readonly Uri CloudflareEndpoint = new("https://codex-quota-reset-feed.huang-bch.workers.dev/status.json");
    internal static Uri GetEndpoint(ResetFeedSource source) => source switch
    {
        ResetFeedSource.Upstream => UpstreamEndpoint, ResetFeedSource.Cloudflare => CloudflareEndpoint,
        ResetFeedSource.Mirror => Endpoint, _ => throw new ArgumentOutOfRangeException(nameof(source))
    };
    internal static bool IsMirrorSource(ResetFeedSource source) => source is ResetFeedSource.Mirror or ResetFeedSource.Cloudflare;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(12);
    private readonly Func<string?, CancellationToken, Task<HttpResponseMessage>> _read;
    private readonly IDisposable _owner;
    private readonly TimeSpan _timeout;
    private readonly ResetFeedTransport _transport;
    private readonly Lazy<ResetFeedTransportDecision>? _transportChoice;
    private readonly bool _requireMirror;
    private readonly bool _requireUpstreamFreshness, _disableCache;
    private readonly ResetFeedClient[]? _sources;
    private readonly ResetFeedSource? _source;
    private DateTimeOffset _nextAllowedAt = DateTimeOffset.MinValue;
    private readonly Func<DateTimeOffset> _utcNow = () => DateTimeOffset.UtcNow;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ResetFeedSnapshot? _cache;
    private EntityTagHeaderValue? _etag;
    private int _disposed;

    public ResetFeedClient() : this(ResetFeedTransportSelection.Detect) { }
    internal ResetFeedClient(Func<ResetFeedTransportDecision> select) : this(CreateSources(select)) { }
    private static ResetFeedClient[] CreateSources(Func<ResetFeedTransportDecision> select)
    {
        var decision = new Lazy<ResetFeedTransportDecision>(select);
        var curl = new CurlResetFeedRunner();
        return new[] { CreateSource(ResetFeedSource.Upstream, decision, curl), CreateSource(ResetFeedSource.Cloudflare, decision, curl),
            CreateSource(ResetFeedSource.Mirror, decision, curl) };
    }

    // Each source gets its own bounded attempt. A fresh, fully parsed primary result always wins.
    internal ResetFeedClient(params ResetFeedClient[] sources)
    {
        if (sources.Length is < 2 or > 3) throw new ArgumentOutOfRangeException(nameof(sources));
        _sources = sources;
        _read = null!;
        _owner = sources[0];
        _timeout = DefaultTimeout;
    }

    internal static ResetFeedClient CreateSource(ResetFeedSource source, Lazy<ResetFeedTransportDecision> decision, CurlResetFeedRunner curl, Func<DateTimeOffset>? utcNow = null)
    {
        var runner = new PowerShellResetFeedRunner(AppDomain.CurrentDomain.BaseDirectory);
        var powerShell = new PowerShellResetFeedHandler(runner.FetchAsync, utcNow: utcNow, owner: runner, source: source);
        var selected = new ResetFeedSelectedHandler(decision, powerShell, new CurlResetFeedHandler(curl, source));
        return new ResetFeedClient(selected, transport: ResetFeedTransport.PowerShell7Json, requireMirror: IsMirrorSource(source), utcNow: utcNow,
            requireUpstreamFreshness: source == ResetFeedSource.Upstream, disableCache: true,
            endpoint: GetEndpoint(source), source: source, transportChoice: decision);
    }

    private ResetFeedTransportDecision? SelectedTransport => _transportChoice?.IsValueCreated == true ? _transportChoice.Value : null;

    /// <summary>Internal synthetic-response seam only. No built-in direct network handler exists.</summary>
    internal ResetFeedClient(HttpMessageHandler handler, TimeSpan? timeout = null,
        ResetFeedTransport transport = ResetFeedTransport.Injected, bool requireMirror = false, Func<DateTimeOffset>? utcNow = null,
        bool requireUpstreamFreshness = false, bool disableCache = false, Uri? endpoint = null, ResetFeedSource? source = null,
        Lazy<ResetFeedTransportDecision>? transportChoice = null)
    {
        _timeout = timeout ?? DefaultTimeout;
        _transport = transport;
        _requireMirror = requireMirror;
        _requireUpstreamFreshness = requireUpstreamFreshness;
        _disableCache = disableCache;
        _source = source;
        _transportChoice = transportChoice;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        if (_timeout <= TimeSpan.Zero || _timeout > TimeSpan.FromMinutes(2)) throw new ArgumentOutOfRangeException(nameof(timeout));
        var invoker = new HttpMessageInvoker(handler, disposeHandler: true);
        _owner = invoker;
        _read = async (etag, token) =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint ?? Endpoint);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, MaxAge = TimeSpan.Zero };
            request.Headers.Pragma.ParseAdd("no-cache");
            if (etag is not null) request.Headers.IfNoneMatch.ParseAdd(etag);
            return await invoker.SendAsync(request, token).ConfigureAwait(false);
        };
    }

    public async Task<ResetFeedReadResult> FetchAsync(CancellationToken cancellationToken = default)
    {
        if (_sources is not null)
        {
            using var total = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            total.CancelAfter(TimeSpan.FromSeconds(_sources.Length * 12));
            var enteredChain = false;
            var observations = new List<ResetFeedSourceObservation>();
            var attempted = new List<ResetFeedSource>();
            ResetFeedReadResult Complete(ResetFeedReadResult result, ResetFeedSourceDisposition rest)
            {
                foreach (var node in _sources)
                    if (node._source is { } kind && !observations.Any(value => value.Source == kind)) observations.Add(new(kind, rest));
                return result with { AttemptedSources = attempted.ToArray(), SourceObservations = observations.ToArray() };
            }
            ResetFeedReadResult Stopped()
            {
                var decision = _sources[0].SelectedTransport;
                var cancelled = cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0;
                return Complete(new(cancelled ? ResetFeedReadStatus.Cancelled : ResetFeedReadStatus.Timeout, Diagnostic:
                    new(ResetFeedStage.Waiting, cancelled ? ResetFeedFailure.Cancelled : ResetFeedFailure.Timeout, null, 0,
                        Transport: decision?.Transport ?? ResetFeedTransport.PowerShell7Json) { TransportReason = decision?.Reason ?? ResetFeedTransportReason.Unknown }), ResetFeedSourceDisposition.Stopped);
            }
            try
            {
                if (Volatile.Read(ref _disposed) != 0) return Stopped();
                await _gate.WaitAsync(total.Token).ConfigureAwait(false);
                enteredChain = true;
                if (Volatile.Read(ref _disposed) != 0) return Stopped();
                ResetFeedReadResult? last = null;
                foreach (var source in _sources)
                {
                    var read = await source.FetchAsync(total.Token).ConfigureAwait(false);
                    if (read.Source is { } readSource)
                    {
                        var observation = ResetFeedDiagnosticText.Observe(readSource, read, source._utcNow());
                        observations.Add(observation);
                        if (observation.Disposition == ResetFeedSourceDisposition.Attempted) attempted.Add(readSource);
                    }
                    last = read;
                    if (total.IsCancellationRequested) return Stopped();
                    if (last.IsSuccess) return Complete(last, ResetFeedSourceDisposition.NotNeeded);
                    if (last.Status == ResetFeedReadStatus.Cancelled) return Complete(last, ResetFeedSourceDisposition.Stopped);
                    if (last.Diagnostic?.LocalFailure is ResetFeedFileFailure.MissingPowerShell or ResetFeedFileFailure.MissingCurl or
                        ResetFeedFileFailure.UnsafeCurlPath or ResetFeedFileFailure.CurlEnvironmentUnsupported or
                        ResetFeedFileFailure.LaunchDenied or ResetFeedFileFailure.LaunchFailed or
                        ResetFeedFileFailure.OutputWriteDenied or ResetFeedFileFailure.OutputWriteFailed or ResetFeedFileFailure.ScriptMismatch or
                        ResetFeedFileFailure.CleanupPending or ResetFeedFileFailure.ProxyCredentialsPresent or
                        ResetFeedFileFailure.ProxyInspectionFailed or ResetFeedFileFailure.SetupFailed)
                        return Complete(last, ResetFeedSourceDisposition.SharedFailure);
                }
                return Complete(last!, ResetFeedSourceDisposition.Stopped);
            }
            catch (OperationCanceledException) { return Stopped(); }
            finally { if (enteredChain) _gate.Release(); }
        }
        var clock = Stopwatch.StartNew();
        var stage = ResetFeedStage.Waiting;
        int? httpStatus = null;
        ResetFeedReadResult Finish(ResetFeedReadStatus status, ResetFeedSnapshot? snapshot = null,
            TimeSpan? retry = null, ResetFeedFailure failure = ResetFeedFailure.None, int? code = null,
            WebExceptionStatus? webStatus = null, ResetFeedFileFailure local = ResetFeedFileFailure.None,
            int? childExit = null, ResetFeedExceptionType exceptionType = ResetFeedExceptionType.None)
        {
            var decision = SelectedTransport;
            return new(status, snapshot, retry, new(stage, failure, httpStatus, clock.ElapsedMilliseconds, code, webStatus,
                decision?.Transport ?? _transport, local, childExit, exceptionType) { TransportReason = decision?.Reason ?? ResetFeedTransportReason.Unknown }) { Source = _source };
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        var entered = false;
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                return Finish(ResetFeedReadStatus.Cancelled, failure: ResetFeedFailure.Cancelled);
            await _gate.WaitAsync(deadline.Token).ConfigureAwait(false);
            entered = true;
            var now = _utcNow();
            if (now < _nextAllowedAt)
                return Finish(ResetFeedReadStatus.RateLimited, retry: _nextAllowedAt - now);
            stage = ResetFeedStage.Request;
            var pendingResponse = _read(_disableCache ? null : _etag?.ToString(), deadline.Token);
            try { await AsyncCompatibility.WaitAsync(pendingResponse, deadline.Token).ConfigureAwait(false); }
            catch
            {
                // A test/custom handler can ignore cancellation. Dispose any eventual response.
                _ = pendingResponse.ContinueWith(task =>
                {
                    if (task.Status == TaskStatus.RanToCompletion) task.Result.Dispose();
                    else _ = task.Exception;
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }
            using var response = await pendingResponse.ConfigureAwait(false);
            stage = ResetFeedStage.Headers;
            httpStatus = (int)response.StatusCode;
            if (response.StatusCode == HttpStatusCode.NotModified)
                return !_disableCache && _cache is not null && _etag is not null &&
                    (!_requireMirror || _cache.UpstreamSuccessAtUtc is { } success && ResetFeedMirror.IsFresh(success, _utcNow())) &&
                    (response.Headers.ETag is not { } responseTag || responseTag.Tag == _etag.Tag)
                    ? Finish(ResetFeedReadStatus.NotModified, _cache)
                    : Finish(ResetFeedReadStatus.InvalidResponse, failure: ResetFeedFailure.InvalidCache);
            if ((int)response.StatusCode == 429)
            {
                var retry = RetryDelay(response.Headers.RetryAfter);
                if (retry is { } delay)
                {
                    var at = _utcNow();
                    _nextAllowedAt = delay > DateTimeOffset.MaxValue - at ? DateTimeOffset.MaxValue : at + delay;
                }
                return Finish(ResetFeedReadStatus.RateLimited, retry: retry, failure: ResetFeedFailure.HttpStatus);
            }
            if (response.StatusCode != HttpStatusCode.OK)
                return Finish(ResetFeedReadStatus.HttpError, failure: ResetFeedFailure.HttpStatus);
            if (response.Content is null)
                return Finish(ResetFeedReadStatus.InvalidResponse, failure: ResetFeedFailure.MissingBody);
            if (response.Content.Headers.ContentLength > ResetFeedParser.MaximumBodyBytes)
                return Finish(ResetFeedReadStatus.InvalidResponse, failure: ResetFeedFailure.BodyTooLarge);
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (mediaType is not null && !mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase))
                return Finish(ResetFeedReadStatus.InvalidResponse, failure: ResetFeedFailure.ContentType);
            stage = ResetFeedStage.Body;
            var pendingStream = response.Content.ReadAsStreamAsync();
            try { await AsyncCompatibility.WaitAsync(pendingStream, deadline.Token).ConfigureAwait(false); }
            catch
            {
                _ = pendingStream.ContinueWith(task =>
                {
                    if (task.Status == TaskStatus.RanToCompletion) task.Result.Dispose();
                    else _ = task.Exception;
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }
            using var stream = await pendingStream.ConfigureAwait(false);
            using var body = new MemoryStream();
            var buffer = new byte[4096];
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                // Bound even a stream implementation that ignores its cancellation argument.
                var pending = stream.ReadAsync(buffer, 0, buffer.Length, deadline.Token);
                await AsyncCompatibility.WaitAsync(pending, deadline.Token).ConfigureAwait(false);
                var count = await pending.ConfigureAwait(false);
                if (count == 0) break;
                if (body.Length + count > ResetFeedParser.MaximumBodyBytes)
                    return Finish(ResetFeedReadStatus.InvalidResponse, failure: ResetFeedFailure.BodyTooLarge);
                body.Write(buffer, 0, count);
            }
            stage = ResetFeedStage.Parse;
            ResetFeedSnapshot? snapshot;
            var freshnessFailure = ResetFeedFailure.None;
            if (!(_requireMirror ? ResetFeedMirror.TryParse(body.ToArray(), _utcNow(), out snapshot, out freshnessFailure) :
                ResetFeedParser.TryParse(body.ToArray(), out snapshot)))
                return Finish(ResetFeedReadStatus.InvalidResponse, failure: freshnessFailure == ResetFeedFailure.None ? ResetFeedFailure.InvalidSchema : freshnessFailure);
            if (_requireUpstreamFreshness)
            {
                if (!ResetFeedMirror.IsFresh(snapshot!.GeneratedAt, _utcNow()))
                    return Finish(ResetFeedReadStatus.InvalidResponse, failure: snapshot.GeneratedAt - _utcNow() > ResetFeedMirror.FutureTolerance ? ResetFeedFailure.FutureData : ResetFeedFailure.StaleData);
                // Direct API age is its own generated_at, not the mirror's upstream success timestamp.
                snapshot = snapshot with { DirectGeneratedAtUtc = snapshot.GeneratedAt };
            }
            _cache = snapshot;
            var etag = response.Headers.ETag;
            _etag = !_disableCache && etag is not null && etag.ToString().Length <= 256 ? etag : null;
            stage = ResetFeedStage.Complete;
            return Finish(ResetFeedReadStatus.Success, snapshot);
        }
        catch (OperationCanceledException)
        {
            return cancellationToken.IsCancellationRequested
                ? Finish(ResetFeedReadStatus.Cancelled, failure: ResetFeedFailure.Cancelled)
                : Finish(ResetFeedReadStatus.Timeout, failure: ResetFeedFailure.Timeout);
        }
        catch (ResetFeedFileException error)
        {
            httpStatus = error.HttpStatus;
            stage = error.Stage ?? stage;
            var invalid = error.Failure is ResetFeedFileFailure.OutputInvalid or ResetFeedFileFailure.OutputStale or
                ResetFeedFileFailure.OutputTooLarge or ResetFeedFileFailure.ParseFailed or ResetFeedFileFailure.ContentType;
            return Finish(error.Failure == ResetFeedFileFailure.RequestTimeout ? ResetFeedReadStatus.Timeout :
                invalid ? ResetFeedReadStatus.InvalidResponse : ResetFeedReadStatus.NetworkError,
                failure: error.Failure == ResetFeedFileFailure.RequestTimeout ? ResetFeedFailure.Timeout :
                    error.Failure == ResetFeedFileFailure.OutputTooLarge ? ResetFeedFailure.BodyTooLarge :
                    error.Failure == ResetFeedFileFailure.ContentType ? ResetFeedFailure.ContentType :
                    invalid ? error.Failure == ResetFeedFileFailure.OutputInvalid && error.Stage is ResetFeedStage.Headers or ResetFeedStage.Body ? ResetFeedFailure.InvalidHttpResponse : ResetFeedFailure.InvalidSchema :
                    (SelectedTransport?.Transport ?? _transport) == ResetFeedTransport.WindowsCurl && error.Failure == ResetFeedFileFailure.FetchFailed
                        ? CurlFailure(error.ChildExitCode) : error.Failure is ResetFeedFileFailure.ProxyRouteUnsupported or ResetFeedFileFailure.ProxyCredentialsPresent or ResetFeedFileFailure.ProxyInspectionFailed
                        ? ResetFeedFailure.Proxy : ResetFeedFailure.Transport,
                code: error.NativeCode, local: error.Failure, childExit: error.ChildExitCode, exceptionType: error.ExceptionType);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException)
        {
            return Finish(ResetFeedReadStatus.NetworkError, failure: ResetFeedDiagnostic.Classify(error),
                code: ResetFeedDiagnostic.NumericCode(error), webStatus: ResetFeedDiagnostic.WebStatusOf(error));
        }
        finally
        {
            if (entered) _gate.Release();
        }
    }

    private static ResetFeedFailure CurlFailure(int? code) => code switch
    {
        5 => ResetFeedFailure.ProxyDns, 6 => ResetFeedFailure.Dns, 7 => ResetFeedFailure.Connect,
        35 or 51 or 58 or 60 or 77 or 83 or 90 or 91 => ResetFeedFailure.Tls, _ => ResetFeedFailure.Transport
    };

    private TimeSpan? RetryDelay(RetryConditionHeaderValue? retry)
    {
        var delay = retry?.Delta ?? (retry?.Date is { } date ? date - _utcNow() : (TimeSpan?)null);
        return delay is null ? null : delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _owner.Dispose();
            if (_sources is not null) foreach (var source in _sources.Skip(1)) source.Dispose();
        }
        // Do not dispose the semaphore while a cancelled request may still unwind.
    }
}
