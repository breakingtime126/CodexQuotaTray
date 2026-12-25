using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace CodexQuota.Core;

public enum AntigravityInstallFailure
{
    None, DiscoveryUncertain, UnsupportedArchitecture, DiskSpace, CurlUnavailable,
    ProcessStart, Network, Http, TransferIncomplete, InvalidManifest, Checksum, FileAccess, Timeout, Unknown
}

internal sealed class AntigravityInstallException : IOException
{
    public AntigravityInstallFailure Failure { get; }
    public int? CurlExit { get; }
    public int? HttpStatus { get; }
    public AntigravityInstallException(AntigravityInstallFailure failure, int? curlExit = null, int? httpStatus = null)
        : base(failure.ToString()) { Failure = failure; CurlExit = curlExit; HttpStatus = httpStatus; }
}

internal sealed record AntigravityCurlRequest(Uri Uri, string Output, long Limit, bool Head = false,
    long Offset = 0, long? Total = null, IProgress<AntigravityInstallProgress>? Progress = null);
internal sealed record AntigravityCurlResult(int ExitCode, int? HttpStatus)
{
    public bool Succeeded(int status) => ExitCode == 0 && HttpStatus == status;
    // Retry transient network interruptions only. Do not switch transport or retry policy/permission refusals.
    public bool Retryable => HttpStatus is 408 or >= 500 and <= 599 ||
        (HttpStatus is null or 0 or 200 or 206 && ExitCode is 18 or 28 or 52 or 55 or 56 or 92);
    public AntigravityInstallException Error() =>
        new(HttpStatus is >= 400 ? AntigravityInstallFailure.Http : AntigravityInstallFailure.Network,
            ExitCode, HttpStatus is > 0 ? HttpStatus : null);
}

/// <summary>Google's documented Windows CMD installer uses system curl. No shell, PATH search, Git, custom proxy or TLS overrides.</summary>
internal sealed class AntigravityCurlTransport
{
    private const int HeaderLimit = 32768;
    private readonly Func<AntigravityCurlRequest, CancellationToken, Task<AntigravityCurlResult>> _run;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    internal AntigravityCurlTransport() : this(RunAsync, Task.Delay) { }
    internal AntigravityCurlTransport(Func<AntigravityCurlRequest, CancellationToken, Task<AntigravityCurlResult>> run,
        Func<TimeSpan, CancellationToken, Task> delay) { _run = run; _delay = delay; }

    internal async Task<string> ReadManifestAsync(Uri uri, string bin, CancellationToken ct)
    {
        var path = Path.Combine(bin, ".codexquotatray-" + Guid.NewGuid().ToString("N") + ".manifest");
        try
        {
            Reserve(path);
            var result = await _run(new(uri, path, HeaderLimit), ct).ConfigureAwait(false);
            if (!result.Succeeded(200)) throw result.Error();
            return ReadSmall(path);
        }
        finally { DeleteOwn(path); }
    }

    internal async Task DownloadAsync(AntigravityCliManifest manifest, string staged,
        IProgress<AntigravityInstallProgress> progress, CancellationToken ct)
    {
        var header = staged + ".headers";
        long total;
        try
        {
            Reserve(header);
            var response = await _run(new(manifest.Uri, header, HeaderLimit, Head: true), ct).ConfigureAwait(false);
            if (!response.Succeeded(200)) throw response.Error();
            total = ParseLength(ReadSmall(header));
        }
        finally { DeleteOwn(header); }
        if (new DriveInfo(Path.GetPathRoot(staged)!).AvailableFreeSpace < total + 16L * 1024 * 1024)
            throw new AntigravityInstallException(AntigravityInstallFailure.DiskSpace);
        Reserve(staged);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            UpdateDownloadClient.RejectReparseAncestors(staged);
            var offset = new FileInfo(staged).Length;
            if (offset < 0 || offset > total)
                throw new AntigravityInstallException(AntigravityInstallFailure.TransferIncomplete);
            if (offset == total) break; // A disconnect after the last byte still requires the full digest.
            progress.Report(new(AntigravityInstallStage.Downloading, offset, total));
            var response = await _run(new(manifest.Uri, staged, total, Offset: offset, Total: total, Progress: progress), ct)
                .ConfigureAwait(false);
            var length = new FileInfo(staged).Length;
            if (length < offset || length > total)
                throw new AntigravityInstallException(AntigravityInstallFailure.TransferIncomplete);
            if (response.Succeeded(offset == 0 ? 200 : 206) && length == total) break;
            if (length == total && response.Retryable) break;
            if (!response.Retryable || attempt == 3) throw response.ExitCode == 0
                ? new AntigravityInstallException(AntigravityInstallFailure.TransferIncomplete, response.ExitCode, response.HttpStatus)
                : response.Error();
            // Retain verified-by-final-hash partial bytes for bounded retries in this job.
            await _delay(TimeSpan.FromSeconds(10 * (1 << attempt)), ct).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
        if (new FileInfo(staged).Length != total)
            throw new AntigravityInstallException(AntigravityInstallFailure.TransferIncomplete);
        progress.Report(new(AntigravityInstallStage.Verifying, total, total));
        UpdateDownloadClient.RejectReparseAncestors(staged);
        using var input = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var hash = System.Security.Cryptography.SHA512.Create();
        var buffer = new byte[65536];
        int read;
        while ((read = await input.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            hash.TransformBlock(buffer, 0, read, buffer, 0);
        }
        hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        if (!string.Equals(BitConverter.ToString(hash.Hash!).Replace("-", ""), manifest.Sha512, StringComparison.OrdinalIgnoreCase))
            throw new AntigravityInstallException(AntigravityInstallFailure.Checksum);
    }

    internal static long ParseLength(string headers)
    {
        // CONNECT proxies may prepend a separate response. Only the final HTTP block is relevant.
        var final = headers.Replace("\r\n", "\n").Split('\n');
        long? length = null;
        var lastResponse = Array.FindLastIndex(final, line => line.StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase));
        if (lastResponse < 0) throw new AntigravityInstallException(AntigravityInstallFailure.TransferIncomplete);
        foreach (var line in final.Skip(lastResponse + 1))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                if (!long.TryParse(line.Substring(15).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
                    value <= 0 || value > AntigravityCliInstaller.MaximumBytes || (length is { } prior && prior != value))
                    throw new AntigravityInstallException(AntigravityInstallFailure.TransferIncomplete);
                length = value;
            }
        }
        return length ?? throw new AntigravityInstallException(AntigravityInstallFailure.TransferIncomplete);
    }

    private static void Reserve(string path)
    {
        UpdateDownloadClient.RejectReparseAncestors(path);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }
    private static string ReadSmall(string path)
    {
        UpdateDownloadClient.RejectReparseAncestors(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is <= 0 or > HeaderLimit)
            throw new AntigravityInstallException(AntigravityInstallFailure.TransferIncomplete);
        using var reader = new StreamReader(file, Encoding.UTF8);
        return reader.ReadToEnd();
    }
    private static void DeleteOwn(string path)
    {
        try { UpdateDownloadClient.RejectReparseAncestors(path); File.Delete(path); }
        catch (Exception) { }
    }

    internal static string BuildArguments(AntigravityCurlRequest request)
    {
        // -q MUST be first: never read .curlrc, which can add arbitrary destinations/options.
        // No redirects, SSH, file://, TLS downgrades or proxy overrides. Preserve the normal user's network environment.
        var args = new List<string> { "-q", "--silent", "--show-error", "--fail", "--proto", "=https",
            "--connect-timeout", "30", "--speed-limit", "1", "--speed-time", "120",
            "--max-time", request.Total is null ? "150" : "21600",
            "--output", request.Output, "--write-out", "%{http_code}" };
        // curl also applies --max-filesize to a HEAD response's advertised *payload* length.
        // HEAD has no body; the process monitor separately bounds the actual header file.
        if (request.Head) args.Add("--head");
        else { args.Add("--max-filesize"); args.Add(request.Limit.ToString(CultureInfo.InvariantCulture)); }
        if (request.Offset > 0) { args.Add("--continue-at"); args.Add(request.Offset.ToString(CultureInfo.InvariantCulture)); }
        args.Add("--"); args.Add(request.Uri.AbsoluteUri);
        return string.Join(" ", args.Select(StartupCommand.QuoteArgument));
    }

    private static async Task<AntigravityCurlResult> RunAsync(AntigravityCurlRequest request, CancellationToken ct)
    {
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        if (!Path.IsPathRooted(system) || Environment.OSVersion.Platform != PlatformID.Win32NT)
            throw new AntigravityInstallException(AntigravityInstallFailure.CurlUnavailable);
        var curl = Path.Combine(system, "curl.exe");
        if (!File.Exists(curl)) throw new AntigravityInstallException(AntigravityInstallFailure.CurlUnavailable);
        UpdateDownloadClient.RejectReparseAncestors(curl);
        UpdateDownloadClient.RejectReparseAncestors(request.Output);
        using var process = new OwnedQuotaProcess(new ProcessStartInfo(curl, BuildArguments(request))
        {
            WorkingDirectory = system, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        });
        Task<string>? output = null, error = null;
        try
        {
            if (!process.Start()) throw new AntigravityInstallException(AntigravityInstallFailure.ProcessStart);
            process.StandardInput.Close();
            output = DrainAsync(process.StandardOutput, 16);
            error = DrainAsync(process.StandardError, 0);
            var report = Stopwatch.StartNew();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                UpdateDownloadClient.RejectReparseAncestors(request.Output);
                var length = new FileInfo(request.Output).Length;
                if (length > request.Limit)
                    throw new AntigravityInstallException(AntigravityInstallFailure.TransferIncomplete);
                if (report.ElapsedMilliseconds >= 500)
                {
                    request.Progress?.Report(new(AntigravityInstallStage.Downloading, length, request.Total));
                    report.Restart();
                }
                var exit = process.ObserveExit();
                if (exit.RootExited && exit.TreeExited && exit.ExitCode is { } code)
                {
                    await AsyncCompatibility.WaitAsync(Task.WhenAll(output, error), ct).ConfigureAwait(false);
                    var status = int.TryParse(output.Result.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : (int?)null;
                    return new(code, status);
                }
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            try
            {
                if (process.HasOwnedProcess && !process.ObserveExit().TreeExited)
                {
                    process.RequestTermination();
                    var until = Stopwatch.StartNew();
                    while (until.Elapsed < TimeSpan.FromSeconds(3) && !process.ObserveExit().TreeExited)
                        await Task.Delay(50).ConfigureAwait(false);
                }
            }
            catch (Exception) { }
        }
    }

    private static async Task<string> DrainAsync(TextReader reader, int limit)
    {
        var text = new StringBuilder();
        var buffer = new char[256];
        int read;
        while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) != 0)
            if (text.Length < limit) text.Append(buffer, 0, Math.Min(read, limit - text.Length));
        return text.ToString();
    }
}
