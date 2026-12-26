using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace CodexQuota.Core;

/// <summary>System curl, fixed GitHub release feed. Every redirect is checked before another request.</summary>
internal sealed class UpdateCurlTransport
{
    private const int HeaderLimit = 32768;
    private static readonly string[] Hosts = { "github.com", "release-assets.githubusercontent.com", "objects.githubusercontent.com", "github-releases.githubusercontent.com" };
    private readonly Func<ProcessStartInfo, IOwnedQuotaProcess> _processFactory;
    private readonly Func<Uri, bool> _routeAllowed;

    internal UpdateCurlTransport(Func<ProcessStartInfo, IOwnedQuotaProcess> processFactory, Func<Uri, bool> routeAllowed)
    { _processFactory = processFactory; _routeAllowed = routeAllowed; }

    internal static Uri Endpoint(Version? version) => version is null
        ? new("https://github.com/breakingtime126/CodexQuotaTray/releases/latest/download/update.json")
        : new("https://github.com/breakingtime126/CodexQuotaTray/releases/download/v" + version.ToString(4) + "/CodexQuotaTray.exe");

    internal static bool IsAllowed(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 && Hosts.Contains(uri.DnsSafeHost, StringComparer.OrdinalIgnoreCase) &&
        (!uri.DnsSafeHost.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
         uri.AbsolutePath.StartsWith("/breakingtime126/CodexQuotaTray/releases/", StringComparison.Ordinal));

    internal static string BuildArguments(Uri uri, string output, string headers, int limit)
    {
        var args = TrustedSystemCurl.BaseArguments();
        args.AddRange(new[] { "--connect-timeout", "20", "--max-time", "120", "--max-filesize", limit.ToString(CultureInfo.InvariantCulture),
            "--user-agent", "CodexQuotaTray-Updater/1", "--header", "Cache-Control: no-cache",
            "--output", output, "--dump-header", headers, "--write-out", "%{http_code}", "--", uri.AbsoluteUri });
        return string.Join(" ", args.Select(StartupCommand.QuoteArgument));
    }

    private static UpdateTransportException Failure(UpdateTransportStage stage, UpdateTransportFailure failure,
        int? status = null, int? exit = null) => new(new(UpdateTransport.WindowsCurl, stage, failure, status, ChildExit: exit));

    internal async Task<string> FetchAsync(string curl, string folder, Version? version, CancellationToken ct)
    {
        var uri = Endpoint(version);
        var output = Path.Combine(folder, "download.bin");
        var headers = Path.Combine(folder, "download.headers");
        var limit = version is null ? UpdateDownloadClient.MaximumManifestBytes : UpdateDownloadClient.MaximumAssetBytes;
        try
        {
            for (var redirects = 0; redirects <= 5; redirects++)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsAllowed(uri)) throw Failure(UpdateTransportStage.Setup, UpdateTransportFailure.InvalidResponse);
                if (!_routeAllowed(uri)) throw Failure(UpdateTransportStage.Setup, UpdateTransportFailure.Proxy);
                Reserve(output); Reserve(headers);
                var (exit, status) = await RunAsync(curl, uri, output, headers, limit, ct).ConfigureAwait(false);
                if (exit != 0) throw Failure(UpdateTransportStage.Request, Classify(exit, status), status, exit);
                if (status == 200)
                {
                    var length = new FileInfo(output).Length;
                    if (length <= 0 || length > limit) throw Failure(UpdateTransportStage.Body, UpdateTransportFailure.InvalidResponse, status, exit);
                    return output;
                }
                if (status is 301 or 302 or 303 or 307 or 308 && redirects < 5)
                {
                    var next = ParseRedirect(ReadHeaders(headers), status.Value, uri);
                    if (next is null || !IsAllowed(next)) throw Failure(UpdateTransportStage.Headers, UpdateTransportFailure.InvalidResponse, status, exit);
                    Delete(output); Delete(headers);
                    uri = next;
                    continue;
                }
                throw Failure(UpdateTransportStage.Headers, UpdateTransportFailure.Http, status, exit);
            }
            throw Failure(UpdateTransportStage.Headers, UpdateTransportFailure.InvalidResponse);
        }
        finally { Delete(headers); }
    }

    private static UpdateTransportFailure Classify(int exit, int? status) =>
        status is >= 400 ? UpdateTransportFailure.Http : exit switch
        {
            5 or 6 => UpdateTransportFailure.Dns,
            28 => UpdateTransportFailure.Timeout,
            35 or 51 or 60 or 77 => UpdateTransportFailure.Tls,
            23 or 26 => UpdateTransportFailure.FileAccess,
            63 => UpdateTransportFailure.InvalidResponse,
            _ => UpdateTransportFailure.Network
        };

    internal static Uri? ParseRedirect(string rawHeaders, int status, Uri current)
    {
        // Ignore earlier CONNECT/interim blocks. Reject ambiguity and folded headers.
        var lines = rawHeaders.Replace("\r\n", "\n").Split('\n');
        var start = Array.FindLastIndex(lines, s => s.StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase));
        if (start < 0 || lines[start].Split(' ').Length < 2 ||
            !int.TryParse(lines[start].Split(' ')[1], NumberStyles.None, CultureInfo.InvariantCulture, out var headerStatus) ||
            headerStatus != status) return null;
        string? location = null;
        for (var i = start + 1; i < lines.Length && lines[i].Length != 0; i++)
        {
            var line = lines[i];
            if (line[0] is ' ' or '\t') return null;
            if (!line.StartsWith("Location:", StringComparison.OrdinalIgnoreCase)) continue;
            if (location is not null) return null;
            location = line.Substring(9).Trim();
        }
        return location is { Length: > 0 and <= 8192 } && !location.Any(char.IsControl) &&
            Uri.TryCreate(current, location, out var next) ? next : null;
    }

    private async Task<(int Exit, int? Status)> RunAsync(string curl, Uri uri, string output, string headers, int limit, CancellationToken ct)
    {
        UpdateDownloadClient.RejectReparseAncestors(curl);
        using var process = _processFactory(new ProcessStartInfo(curl, BuildArguments(uri, output, headers, limit))
        {
            WorkingDirectory = Path.GetDirectoryName(curl)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        });
        Task<string>? stdout = null, stderr = null;
        try
        {
            if (!process.Start()) throw Failure(UpdateTransportStage.Setup, UpdateTransportFailure.Process);
            process.StandardInput.Close();
            stdout = DrainAsync(process.StandardOutput, 16);
            stderr = DrainAsync(process.StandardError, 0);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                UpdateDownloadClient.RejectReparseAncestors(output);
                UpdateDownloadClient.RejectReparseAncestors(headers);
                if (new FileInfo(output).Length > limit || new FileInfo(headers).Length > HeaderLimit)
                    throw Failure(UpdateTransportStage.Body, UpdateTransportFailure.InvalidResponse);
                var exit = process.ObserveExit();
                if (exit.RootExited && exit.TreeExited && exit.ExitCode is { } code)
                {
                    await AsyncCompatibility.WaitAsync(Task.WhenAll(stdout, stderr), ct).ConfigureAwait(false);
                    var status = int.TryParse(stdout.Result.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 100 and <= 599 ? n : (int?)null;
                    return (code, status);
                }
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (process.HasOwnedProcess && !process.ObserveExit().TreeExited)
            {
                process.RequestTermination();
                var until = Stopwatch.StartNew();
                while (until.Elapsed < TimeSpan.FromSeconds(5) && !process.ObserveExit().TreeExited)
                    await Task.Delay(50).ConfigureAwait(false);
            }
            if (stdout is not null && stderr is not null)
                await Task.WhenAny(Task.WhenAll(stdout, stderr), Task.Delay(1000)).ConfigureAwait(false);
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
    private static void Reserve(string path)
    {
        UpdateDownloadClient.RejectReparseAncestors(path);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }
    private static string ReadHeaders(string path)
    {
        UpdateDownloadClient.RejectReparseAncestors(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length <= 0 || file.Length > HeaderLimit) throw Failure(UpdateTransportStage.Headers, UpdateTransportFailure.InvalidResponse);
        using var reader = new StreamReader(file, Encoding.ASCII);
        return reader.ReadToEnd();
    }
    private static void Delete(string path)
    {
        UpdateDownloadClient.RejectReparseAncestors(path);
        File.Delete(path);
    }
}
