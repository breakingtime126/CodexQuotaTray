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
