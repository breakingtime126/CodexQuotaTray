using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace CodexQuota.Core;

internal sealed class CurlResetFeedHandler(CurlResetFeedRunner runner, ResetFeedSource source) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (request.Method != HttpMethod.Get || request.RequestUri != ResetFeedClient.GetEndpoint(source) || request.Content is not null ||
            request.Headers.Authorization is not null || request.Headers.Contains("Proxy-Authorization") || request.Headers.Contains("Cookie") ||
            request.Headers.IfNoneMatch.Count != 0) throw new ResetFeedFileException(ResetFeedFileFailure.OutputInvalid);
        return runner.FetchAsync(source, token);
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) runner.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>One shared owned-process slot across all fixed sources, with no temporary files or credentials.</summary>
internal sealed class CurlResetFeedRunner : IDisposable
{
    internal const int HeaderLimit = 32768;
    private const int CaptureLimit = HeaderLimit + ResetFeedParser.MaximumBodyBytes;
    private readonly Func<string?> _resolve;
    private readonly Func<Uri, TrustedSystemCurlFailure> _proxyGuard;
    private readonly Func<ProcessStartInfo, IOwnedQuotaProcess> _processFactory;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly CancellationTokenSource _stop = new();
    private int _inFlight, _disposed;

    internal CurlResetFeedRunner() : this(TrustedSystemCurl.Resolve, TrustedSystemCurl.ValidateProxy, start => new OwnedQuotaProcess(start)) { }
    internal CurlResetFeedRunner(Func<string?> resolve, Func<Uri, TrustedSystemCurlFailure> proxyGuard,
        Func<ProcessStartInfo, IOwnedQuotaProcess> processFactory, Func<DateTimeOffset>? utcNow = null)
    { _resolve = resolve; _proxyGuard = proxyGuard; _processFactory = processFactory; _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow); }

    internal Task<HttpResponseMessage> FetchAsync(ResetFeedSource source, CancellationToken token) =>
        Task.Run(() => FetchCoreAsync(source, token), token);

    private async Task<HttpResponseMessage> FetchCoreAsync(ResetFeedSource source, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _inFlight, 1, 0) != 0) throw Error(ResetFeedFileFailure.CleanupPending);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        deadline.CancelAfter(ResetFeedClient.DefaultTimeout);
        IOwnedQuotaProcess? process = null;
        Task pipes = Task.CompletedTask;
        var phase = ResetFeedFileFailure.SetupFailed;
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _disposed) != 0) throw new OperationCanceledException(deadline.Token);
            var destination = ResetFeedClient.GetEndpoint(source);
            var curl = _resolve();
            if (curl is null) throw Error(ResetFeedFileFailure.MissingCurl);
            if (!Path.IsPathRooted(curl)) throw Error(ResetFeedFileFailure.UnsafeCurlPath);
            var proxy = _proxyGuard(destination);
            if (proxy != TrustedSystemCurlFailure.None) throw Error(proxy switch
            {
                TrustedSystemCurlFailure.ProxyCredentialsPresent => ResetFeedFileFailure.ProxyCredentialsPresent,
                TrustedSystemCurlFailure.ProxyRouteUnsupported => ResetFeedFileFailure.ProxyRouteUnsupported,
                TrustedSystemCurlFailure.EnvironmentUnsupported => ResetFeedFileFailure.CurlEnvironmentUnsupported,
                _ => ResetFeedFileFailure.ProxyInspectionFailed
            });
            deadline.Token.ThrowIfCancellationRequested();
            phase = ResetFeedFileFailure.LaunchFailed;
            process = _processFactory(CreateStartInfo(curl, source));
            if (!process.Start()) throw Error(ResetFeedFileFailure.LaunchFailed);
            process.StandardInput.Close();
            if (process.StandardOutput is not StreamReader output) throw Error(ResetFeedFileFailure.SetupFailed);
            var payload = ReadBoundedAsync(output.BaseStream, deadline.Token);
            pipes = Task.WhenAll(payload, DiscardAsync(process.StandardError));
            phase = ResetFeedFileFailure.ReadFailed;
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (payload.IsFaulted || payload.IsCanceled) await payload.ConfigureAwait(false);
                var exit = process.ObserveExit();
                if (exit.RootExited && exit.TreeExited && exit.ExitCode is { } code)
                {
                    await AsyncCompatibility.WaitAsync(pipes, deadline.Token).ConfigureAwait(false);
                    deadline.Token.ThrowIfCancellationRequested();
                    return Decode(source, payload.Result, code, _utcNow());
                }
                await Task.Delay(50, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (ResetFeedFileException) { throw; }
        catch (TrustedSystemCurlException) { throw Error(ResetFeedFileFailure.UnsafeCurlPath); }
        catch (CurlOutputLimitException) { throw Error(ResetFeedFileFailure.OutputTooLarge, stage: ResetFeedStage.Body); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            throw new ResetFeedFileException(phase == ResetFeedFileFailure.LaunchFailed &&
                (error is UnauthorizedAccessException || error is Win32Exception { NativeErrorCode: 5 }) ? ResetFeedFileFailure.LaunchDenied : phase,
                ResetFeedDiagnostic.NumericCode(error));
        }
        finally
        {
            try
            {
                if (process?.HasOwnedProcess == true)
                    await BackendCleanupCoordinator.WaitAsync(process, null, pipes, _stop.Token, BackendCleanupOptions.Default, (_, _) => { }).ConfigureAwait(false);
            }
            catch (BackendCleanupUnconfirmedException) when (_stop.IsCancellationRequested) { }
            finally { process?.Dispose(); Interlocked.Exchange(ref _inFlight, 0); }
        }
    }

    internal static ProcessStartInfo CreateStartInfo(string curl, ResetFeedSource source)
    {
        var args = TrustedSystemCurl.BaseArguments();
        args.AddRange(new[] { "--request", "GET", "--connect-timeout", "8", "--max-time", "8", "--max-filesize",
            ResetFeedParser.MaximumBodyBytes.ToString(CultureInfo.InvariantCulture), "--include", "--output", "-",
            "--header", "Accept: application/json", "--header", "Cache-Control: no-cache, max-age=0", "--header", "Pragma: no-cache",
            "--header", "Accept-Encoding: identity", "--user-agent", "CodexQuotaTray/0.2.53", "--", ResetFeedClient.GetEndpoint(source).AbsoluteUri });
        return new ProcessStartInfo(curl, string.Join(" ", args.Select(StartupCommand.QuoteArgument)))
        {
            WorkingDirectory = Path.GetDirectoryName(curl)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
    }

    private sealed class CurlOutputLimitException : IOException { }
    private static async Task<byte[]> ReadBoundedAsync(Stream stream, CancellationToken token)
    {
        using var memory = new MemoryStream();
        var buffer = new byte[4096]; int count;
        while ((count = await stream.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) > 0)
        {
            if (memory.Length + count > CaptureLimit) throw new CurlOutputLimitException();
            memory.Write(buffer, 0, count);
        }
        return memory.ToArray();
    }
    private static async Task DiscardAsync(TextReader reader)
    {
        var buffer = new char[1024];
        while (await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false) != 0) { }
    }

    // Headers are carried on stdout with body; curl suppresses CONNECT proxy headers and never follows redirects.
    internal static HttpResponseMessage Decode(ResetFeedSource source, byte[] payload, int exitCode, DateTimeOffset now)
    {
        if (payload.Length > CaptureLimit) throw Error(ResetFeedFileFailure.OutputTooLarge, exitCode, stage: ResetFeedStage.Body);
        int index = 0, status = 0; Dictionary<string, string>? headers = null;
        try
        {
            for (var blocks = 0; blocks < 4; blocks++)
            {
                var end = FindHeaderEnd(payload, index);
                if (end < 0 || end + 4 > HeaderLimit) throw new FormatException();
                var text = Encoding.GetEncoding(28591).GetString(payload, index, end - index);
                var lines = text.Split(new[] { "\r\n" }, StringSplitOptions.None);
                var first = lines[0].Split(' ');
                if (first.Length < 2 || first[0] is not ("HTTP/1.0" or "HTTP/1.1" or "HTTP/2" or "HTTP/3") ||
                    first[1].Length != 3 || !int.TryParse(first[1], NumberStyles.None, CultureInfo.InvariantCulture, out status) || status is < 100 or > 599 ||
                    lines[0].Any(char.IsControl)) throw new FormatException();
                headers = new(StringComparer.OrdinalIgnoreCase);
                foreach (var line in lines.Skip(1))
                {
                    var separator = line.IndexOf(':');
                    if (separator < 1 || line.Any(c => char.IsControl(c) && c != '\t')) throw new FormatException();
                    var name = line.Substring(0, separator);
                    if (name.Any(c => !((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || "!#$%&'*+-.^_`|~".Contains(c))))
                        throw new FormatException();
                    if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase) || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("Retry-After", StringComparison.OrdinalIgnoreCase))
                    {
                        if (headers.ContainsKey(name)) throw new FormatException();
                        headers.Add(name, line.Substring(separator + 1).Trim());
                    }
                }
                index = end + 4;
                if (status >= 200) break;
                if (status == 101) throw new FormatException();
            }
            if (headers is null || status < 200) throw new FormatException();
        }
        catch (FormatException)
        {
            if (exitCode is not 0) throw ExitFailure(exitCode);
            throw Error(ResetFeedFileFailure.OutputInvalid, exitCode, stage: ResetFeedStage.Headers);
        }
        // Non-success bodies are never exposed. A parsed 429 is sufficient for a valid Retry-After.
        if (status != 200)
        {
            var response = new HttpResponseMessage((HttpStatusCode)status);
            if (status == 429 && headers.TryGetValue("Retry-After", out var value) && value.Length <= 128 &&
                RetryConditionHeaderValue.TryParse(value, out var retry) && retry is not null)
            {
                var delay = retry.Delta ?? (retry.Date is { } date ? date - now : TimeSpan.Zero);
                if (delay >= TimeSpan.Zero && delay <= TimeSpan.FromDays(7)) response.Headers.RetryAfter = retry;
            }
            return response;
        }
        if (exitCode != 0) throw ExitFailure(exitCode, status);
        if (!headers.TryGetValue("Content-Type", out var rawType) || rawType.Length > 256 ||
            !MediaTypeHeaderValue.TryParse(rawType, out var type) || type is null ||
            !(string.Equals(type.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
              source == ResetFeedSource.Mirror && string.Equals(type.MediaType, "text/plain", StringComparison.OrdinalIgnoreCase)) ||
            type.CharSet is { Length: > 0 } charset && !charset.Trim('"').Equals("utf-8", StringComparison.OrdinalIgnoreCase))
            throw Error(ResetFeedFileFailure.ContentType, exitCode, status, ResetFeedStage.Headers);
        if (headers.TryGetValue("Content-Encoding", out var encoding) && !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase))
            throw Error(ResetFeedFileFailure.ContentType, exitCode, status, ResetFeedStage.Headers);
        var count = payload.Length - index;
        if (count > ResetFeedParser.MaximumBodyBytes) throw Error(ResetFeedFileFailure.OutputTooLarge, exitCode, status, ResetFeedStage.Body);
        if (headers.TryGetValue("Content-Length", out var rawLength))
        {
            if (!long.TryParse(rawLength, NumberStyles.None, CultureInfo.InvariantCulture, out var length))
                throw Error(ResetFeedFileFailure.OutputInvalid, exitCode, status, ResetFeedStage.Headers);
            if (length > ResetFeedParser.MaximumBodyBytes) throw Error(ResetFeedFileFailure.OutputTooLarge, exitCode, status, ResetFeedStage.Body);
            if (length != count || headers.ContainsKey("Transfer-Encoding"))
                throw Error(ResetFeedFileFailure.OutputInvalid, exitCode, status, ResetFeedStage.Body);
        }
        if (headers.TryGetValue("Transfer-Encoding", out var transfer) && !transfer.Equals("chunked", StringComparison.OrdinalIgnoreCase))
            throw Error(ResetFeedFileFailure.OutputInvalid, exitCode, status, ResetFeedStage.Headers);
        var body = new byte[count]; Array.Copy(payload, index, body, 0, count);
        try { _ = new UTF8Encoding(false, true).GetString(body); }
        catch (DecoderFallbackException) { throw Error(ResetFeedFileFailure.ParseFailed, exitCode, status, ResetFeedStage.Parse); }
        var success = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        success.Content.Headers.ContentType = new("application/json"); // Same normalized body contract as the PS file protocol.
        return success;
    }
    private static int FindHeaderEnd(byte[] bytes, int start)
    {
        for (var i = start; i + 3 < bytes.Length && i + 4 <= HeaderLimit; i++)
            if (bytes[i] == 13 && bytes[i + 1] == 10 && bytes[i + 2] == 13 && bytes[i + 3] == 10) return i;
        return -1;
    }
    private static ResetFeedFileException ExitFailure(int exitCode, int? http = null) => Error(exitCode switch
    {
        28 => ResetFeedFileFailure.RequestTimeout, 63 => ResetFeedFileFailure.OutputTooLarge, _ => ResetFeedFileFailure.FetchFailed
    }, exitCode, http, exitCode == 63 ? ResetFeedStage.Body : ResetFeedStage.Request);
    private static ResetFeedFileException Error(ResetFeedFileFailure failure, int? exit = null, int? http = null, ResetFeedStage? stage = null) =>
        new(failure, childExitCode: exit, httpStatus: http, stage: stage);
    public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) _stop.Cancel(); }
}
