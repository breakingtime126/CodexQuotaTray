using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using CodexQuota.Core;

internal static class AntigravityInstallTests
{
    private const string DownloadUrl = "https://storage.googleapis.com/antigravity-public/antigravity-cli/1.6.4-4620199824064512/windows-x64/cli_windows_x64.exe";
    private static readonly byte[] Payload = Enumerable.Range(0, 100_000).Select(i => (byte)(i % 251)).ToArray();
    private static readonly string Hash = Convert.ToHexString(SHA512.HashData(Payload));
    private static string Manifest(string url = DownloadUrl, string? hash = null) =>
        System.Text.Json.JsonSerializer.Serialize(new { version = "1.6.4", url, sha512 = hash ?? Hash });

    private sealed class Recorder : IProgress<AntigravityInstallProgress>
    {
        public readonly List<AntigravityInstallProgress> Events = new();
        public void Report(AntigravityInstallProgress value) => Events.Add(value);
    }
    private sealed class CancelOnDownload : IProgress<AntigravityInstallProgress>
    {
        private readonly CancellationTokenSource _cancel;
        public CancelOnDownload(CancellationTokenSource cancel) => _cancel = cancel;
        public void Report(AntigravityInstallProgress value)
        { if (value.Stage == AntigravityInstallStage.Downloading) _cancel.Cancel(); }
    }
    private sealed class FixtureHttp : HttpMessageHandler
    {
        private readonly string _manifest;
        private readonly byte[] _payload;
        public readonly List<Uri> Requests = new();
        public FixtureHttp(string manifest, byte[] payload) { _manifest = manifest; _payload = payload; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri!.AbsolutePath.EndsWith(".json", StringComparison.Ordinal)
                    ? new StringContent(_manifest) : new ByteArrayContent(_payload)
            });
        }
    }

    public static void Register(Action<string, Action> test, Action<string, Func<Task>> asyncTest)
    {
        test("AGY curl: fixed HTTPS-only native arguments and strict response size", () =>
        {
            var args = AntigravityCurlTransport.BuildArguments(new(new Uri(DownloadUrl), "C:\\Temp path\\part", 100000, Offset: 1000, Total: 100000));
            Check.True(args.StartsWith("\"-q\"", StringComparison.Ordinal));
            Check.True(args.Contains("\"--continue-at\" \"1000\"") && args.Contains("\"--proto\" \"=https\""));
            Check.True(!args.Contains("--insecure") && !args.Contains("--location") && !args.Contains("--proxy"));
            var head = AntigravityCurlTransport.BuildArguments(new(new Uri(DownloadUrl), "header", 32768, Head: true));
            Check.True(head.Contains("--head") && !head.Contains("--max-filesize"));
            Check.Equal(100000L, AntigravityCurlTransport.ParseLength("HTTP/1.1 200 Connection established\r\nContent-Length: 0\r\n\r\nHTTP/2 200 OK\r\nContent-Length: 100000\r\n\r\n"));
            foreach (var bad in new[] { "HTTP/2 200\nContent-Length: 0", "HTTP/2 200\nContent-Length: 100000\nContent-Length: 100001", "HTTP/2 200\nContent-Length: 9999999999", "Content-Length: 100000" })
            {
                var rejected = false;
                try { _ = AntigravityCurlTransport.ParseLength(bad); } catch (AntigravityInstallException) { rejected = true; }
                Check.True(rejected, bad);
            }
            Check.True(!new AntigravityCurlResult(22, 403).Retryable);
            Check.True(!new AntigravityCurlResult(22, 429).Retryable);
            Check.True(!new AntigravityCurlResult(7, 0).Retryable);
            Check.True(new AntigravityCurlResult(18, 200).Retryable);
        });
        asyncTest("AGY curl: interrupted native download resumes without restarting and complete verified file is installed", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "agy-curl-fixture-" + Guid.NewGuid().ToString("N"));
            try
            {
                var offsets = new List<long>();
                var transport = new AntigravityCurlTransport(async (request, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (request.Uri.AbsolutePath.EndsWith(".json", StringComparison.Ordinal))
                    {
                        File.WriteAllText(request.Output, Manifest());
                        return new(0, 200);
                    }
                    if (request.Head)
                    {
                        File.WriteAllText(request.Output, "HTTP/2 200 OK\r\nContent-Length: " + Payload.Length + "\r\n\r\n");
                        return new(0, 200);
                    }
                    offsets.Add(request.Offset);
                    using var stream = new FileStream(request.Output, request.Offset == 0 ? FileMode.Create : FileMode.Append);
                    var count = request.Offset == 0 ? 35000 : Payload.Length - (int)request.Offset;
                    await stream.WriteAsync(Payload, (int)request.Offset, count, ct);
                    return request.Offset == 0 ? new(18, 200) : new(0, 206);
                }, (_, _) => Task.CompletedTask);
                var progress = new Recorder();
                var result = await AntigravityCliInstaller.InstallCoreAsync(root, "AMD64",
                    transport.ReadManifestAsync, transport.DownloadAsync, () => new(true, null, true),
                    (binary, _) => { Check.True(File.ReadAllBytes(binary).SequenceEqual(Payload)); return Task.FromResult(true); },
                    progress, CancellationToken.None);
                Check.Equal(AntigravityInstallStage.Complete, result.Stage);
                Check.True(offsets.SequenceEqual(new long[] { 0, 35000 }));
                Check.True(progress.Events.Any(p => p.Stage == AntigravityInstallStage.Downloading && p.Received == 35000));
                Check.True(progress.Events.Any(p => p.Stage == AntigravityInstallStage.Verifying));
                Check.Equal(1, Directory.GetFiles(Path.GetDirectoryName(result.CliPath!)!).Length);
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        });
        asyncTest("AGY curl: HTTP denial is not retried or installed; numeric diagnostic survives", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "agy-curl-denial-" + Guid.NewGuid().ToString("N"));
            try
            {
                var attempts = 0;
                var transport = new AntigravityCurlTransport((request, _) =>
                {
                    if (request.Uri.AbsolutePath.EndsWith(".json", StringComparison.Ordinal))
                    { File.WriteAllText(request.Output, Manifest()); return Task.FromResult(new AntigravityCurlResult(0, 200)); }
                    if (request.Head)
                    { File.WriteAllText(request.Output, "HTTP/2 200\nContent-Length: " + Payload.Length); return Task.FromResult(new AntigravityCurlResult(0, 200)); }
                    attempts++;
                    return Task.FromResult(new AntigravityCurlResult(22, 403));
                }, (_, _) => throw new Exception("Policy denial must not retry."));
                var result = await AntigravityCliInstaller.InstallCoreAsync(root, "AMD64",
                    transport.ReadManifestAsync, transport.DownloadAsync, () => new(true, null, true),
                    (_, _) => throw new Exception("Must not configure"), new Recorder(), CancellationToken.None);
                Check.Equal(1, attempts);
                Check.Equal(AntigravityInstallFailure.Http, result.Failure);
                Check.Equal<int?>(22, result.CurlExit);
                Check.Equal<int?>(403, result.HttpStatus);
                Check.Null(result.CliPath);
                Check.Equal(0, Directory.GetFiles(Path.Combine(root, "agy", "bin")).Length);
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        });
        asyncTest("AGY curl: damaged resumed bytes fail SHA512; no executable survives", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "agy-curl-damaged-" + Guid.NewGuid().ToString("N"));
            try
            {
                var transport = new AntigravityCurlTransport((request, _) =>
                {
                    if (request.Uri.AbsolutePath.EndsWith(".json", StringComparison.Ordinal))
                        File.WriteAllText(request.Output, Manifest());
                    else if (request.Head)
                        File.WriteAllText(request.Output, "HTTP/2 200\nContent-Length: " + Payload.Length);
                    else File.WriteAllBytes(request.Output, new byte[Payload.Length]);
                    return Task.FromResult(new AntigravityCurlResult(0, 200));
                }, (_, _) => Task.CompletedTask);
                var result = await AntigravityCliInstaller.InstallCoreAsync(root, "AMD64",
                    transport.ReadManifestAsync, transport.DownloadAsync, () => new(true, null, true),
                    (_, _) => throw new Exception("Must not configure"), new Recorder(), CancellationToken.None);
                Check.Equal(AntigravityInstallFailure.Checksum, result.Failure);
                Check.Null(result.CliPath);
                Check.Equal(0, Directory.GetFiles(Path.Combine(root, "agy", "bin")).Length);
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        });
        asyncTest("AGY curl: app shutdown cancels transfer and removes owned partial file", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "agy-curl-cancel-" + Guid.NewGuid().ToString("N"));
            try
            {
                using var stop = new CancellationTokenSource();
                var transport = new AntigravityCurlTransport((request, ct) =>
                {
                    if (request.Uri.AbsolutePath.EndsWith(".json", StringComparison.Ordinal))
                        File.WriteAllText(request.Output, Manifest());
                    else if (request.Head)
                        File.WriteAllText(request.Output, "HTTP/2 200\nContent-Length: " + Payload.Length);
                    else
                    {
                        File.WriteAllBytes(request.Output, new byte[123]);
                        stop.Cancel(); ct.ThrowIfCancellationRequested();
                    }
                    return Task.FromResult(new AntigravityCurlResult(0, 200));
                }, (_, _) => Task.CompletedTask);
                var cancelled = false;
                try
                {
                    await AntigravityCliInstaller.InstallCoreAsync(root, "AMD64",
                        transport.ReadManifestAsync, transport.DownloadAsync, () => new(true, null, true),
                        (_, _) => throw new Exception("Must not configure"), new Recorder(), stop.Token);
                }
                catch (OperationCanceledException) { cancelled = true; }
                Check.True(cancelled);
                Check.Equal(0, Directory.GetFiles(Path.Combine(root, "agy", "bin")).Length);
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        });
        test("AGY installer: exact Google HTTPS manifest, platform and checksum", () =>
        {
            Check.Equal(DownloadUrl, AntigravityCliManifest.Parse(Manifest(), "AMD64").Uri.AbsoluteUri);
            var arm = DownloadUrl.Replace("windows-x64/cli_windows_x64.exe", "windows-arm/cli_windows_arm64.exe");
            Check.Equal(arm, AntigravityCliManifest.Parse(Manifest(arm), "ARM64").Uri.AbsoluteUri);
            foreach (var url in new[] { DownloadUrl.Replace("https:", "http:"), DownloadUrl.Replace("storage.googleapis.com", "example.com"),
                DownloadUrl + "?x=1", DownloadUrl.Replace("windows-x64", "windows-arm"), DownloadUrl.Replace("/1.6.4-", "/1.6.3-") })
            {
                var rejected = false;
                try { _ = AntigravityCliManifest.Parse(Manifest(url), "AMD64"); } catch (InvalidDataException) { rejected = true; }
                Check.True(rejected, url);
            }
            var invalidHash = false;
            try { _ = AntigravityCliManifest.Parse(Manifest(hash: "wrong"), "AMD64"); } catch (InvalidDataException) { invalidHash = true; }
            Check.True(invalidHash);
        });
        test("AGY installer: progress shows size and percentage, never 100% before verification", () =>
        {
            var p = new AntigravityInstallProgress(AntigravityInstallStage.Downloading, 80 * 1048576, 320 * 1048576);
            Check.Equal<int?>(25, p.Percent);
            Check.True(p.Message.Contains("25%") && p.Detail == "80.0 MiB / 320.0 MiB");
            Check.Equal<int?>(99, (p with { Received = p.Total!.Value }).Percent);
            Check.Null((p with { Total = null }).Percent);
            var model = AntigravityHoverContent.Create(null, null, AntigravityReadStatus.Installing, DateTimeOffset.UtcNow, p);
            Check.Equal(p, model.Antigravity!.Install);
            Check.True(model.AccessibleText.Contains("25%") && model.AccessibleText.Contains("80.0 MiB"));
            Check.True(HoverCardLayout.ContentHeight(model) > HoverCardLayout.ContentHeight(AntigravityHoverContent.Create(
                null, null, AntigravityReadStatus.MissingCli, DateTimeOffset.UtcNow)));
        });
        asyncTest("AGY installer: no download when absent, uncertain or independent CLI already exists", async () =>
        {
            foreach (var present in new[] { new AntigravityInstallation(false,null), new AntigravityInstallation(null,null),
                new AntigravityInstallation(true,null), new AntigravityInstallation(true,"existing.exe") })
            {
                using var handler = new FixtureHttp(Manifest(), Payload);
                using var http = new HttpClient(handler);
                var result = await AntigravityCliInstaller.InstallCoreAsync(Path.GetTempPath(), "AMD64", http,
                    () => present, (_, _) => throw new Exception("Must not configure."), new Recorder(), CancellationToken.None);
                Check.Equal(0, handler.Requests.Count);
                Check.Equal(present.CliPath, result.CliPath);
            }
        });
        asyncTest("AGY installer: verified payload reaches official directory exactly once and configures it", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "agy-fixture-" + Guid.NewGuid().ToString("N"));
            try
            {
                using var handler = new FixtureHttp(Manifest(), Payload);
                using var http = new HttpClient(handler);
                var path = Path.Combine(root, "agy", "bin", "agy.exe");
                var configured = 0;
                var progress = new Recorder();
                var result = await AntigravityCliInstaller.InstallCoreAsync(root, "AMD64", http,
                    () => File.Exists(path) ? new(true, path) : new(true, null, true),
                    (binary, _) => { Check.Equal(path, binary); Check.True(File.ReadAllBytes(binary).SequenceEqual(Payload)); configured++; return Task.FromResult(true); },
                    progress, CancellationToken.None);
                Check.Equal(AntigravityInstallStage.Complete, result.Stage);
                Check.Equal(path, result.CliPath);
                Check.Equal(2, handler.Requests.Count);
                Check.Equal(1, configured);
                Check.True(progress.Events.Select(p => p.Stage).SequenceEqual(new[] { AntigravityInstallStage.Preparing,
                    AntigravityInstallStage.Downloading, AntigravityInstallStage.Verifying, AntigravityInstallStage.Installing }));
                var second = await AntigravityCliInstaller.InstallCoreAsync(root, "AMD64", http,
                    () => new(true, path), (_, _) => throw new Exception("Must not configure again."), progress, CancellationToken.None);
                Check.Equal(path, second.CliPath); Check.Equal(2, handler.Requests.Count); Check.Equal(1, configured);
                Check.Equal(1, Directory.GetFiles(Path.GetDirectoryName(path)!).Length);
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        });
        asyncTest("AGY installer: bad checksum never activates and staging is removed", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "agy-fixture-" + Guid.NewGuid().ToString("N"));
            try
            {
                using var handler = new FixtureHttp(Manifest(hash: new string('0',128)), Payload);
                using var http = new HttpClient(handler);
                var result = await AntigravityCliInstaller.InstallCoreAsync(root, "AMD64", http,
                    () => new(true, null, true), (_, _) => throw new Exception("Must not configure."),
                    new Recorder(), CancellationToken.None);
                Check.Equal(AntigravityInstallStage.Failed, result.Stage);
                Check.Null(result.CliPath);
                Check.Equal(0, Directory.GetFiles(Path.Combine(root, "agy", "bin")).Length);
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        });
        asyncTest("AGY installer: cancellation during download leaves no executable or partial file", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "agy-fixture-" + Guid.NewGuid().ToString("N"));
            try
            {
                using var handler = new FixtureHttp(Manifest(), Payload);
                using var http = new HttpClient(handler);
                using var cancel = new CancellationTokenSource();
                var cancelled = false;
                try
                {
                    await AntigravityCliInstaller.InstallCoreAsync(root, "AMD64", http, () => new(true, null, true),
                        (_, _) => throw new Exception("Must not configure."), new CancelOnDownload(cancel), cancel.Token);
                }
                catch (OperationCanceledException) { cancelled = true; }
                Check.True(cancelled);
                Check.Equal(0, Directory.GetFiles(Path.Combine(root, "agy", "bin")).Length);
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        });
        asyncTest("AGY installer: native setup failure keeps verified CLI but does not report setup success", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "agy-fixture-" + Guid.NewGuid().ToString("N"));
            try
            {
                using var handler = new FixtureHttp(Manifest(), Payload);
                using var http = new HttpClient(handler);
                var result = await AntigravityCliInstaller.InstallCoreAsync(root, "AMD64", http, () => new(true, null, true),
                    (_, _) => Task.FromResult(false), new Recorder(), CancellationToken.None);
                Check.Equal(AntigravityInstallStage.SetupFailed, result.Stage);
                Check.True(File.ReadAllBytes(result.CliPath!).SequenceEqual(Payload));
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        });
        asyncTest("AGY installer: independent install arriving during download wins without replacement", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "agy-fixture-" + Guid.NewGuid().ToString("N"));
            try
            {
                using var handler = new FixtureHttp(Manifest(), Payload);
                using var http = new HttpClient(handler);
                var calls = 0;
                var result = await AntigravityCliInstaller.InstallCoreAsync(root, "AMD64", http,
                    () => ++calls == 1 ? new(true, null, true) : new(true, "user-installed.exe"),
                    (_, _) => throw new Exception("Must not configure."), new Recorder(), CancellationToken.None);
                Check.Equal("user-installed.exe", result.CliPath);
                Check.Equal(0, Directory.GetFiles(Path.Combine(root, "agy", "bin")).Length);
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        });
    }
}
