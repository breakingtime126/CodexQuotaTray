using System.Diagnostics;
using System.Text;
using CodexQuota.Core;

static class UpdateDownloadTests
{
    public static void Register(Action<string, Action> test, Action<string, Func<Task>> asyncTest)
    {
        test("update transport: prefer installed PS7 and fall back only to system PS5.1", () =>
        {
            using var files = new TempDirectory();
            var programFiles = Path.Combine(files.Path, "Program Files");
            var system = Path.Combine(files.Path, "Windows", "System32");
            var modern = Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe");
            var inbox = Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe");
            Check.Equal(modern, UpdateDownloadClient.SelectPowerShell(programFiles, system, _ => true));
            Check.Equal(inbox, UpdateDownloadClient.SelectPowerShell(programFiles, system, path => path == inbox));
            Check.Throws<FileNotFoundException>(() => UpdateDownloadClient.SelectPowerShell(programFiles, system, _ => false));
            Check.Throws<InvalidDataException>(() => UpdateDownloadClient.SelectPowerShell("relative", system, _ => true));
        });
        test("update transport: native curl selected only when installed PS7 absent, before network request", () =>
        {
            using var files = new TempDirectory();
            var pf = Path.Combine(files.Path, "Program Files");
            var system = Path.Combine(files.Path, "System32");
            var ps7 = Path.Combine(pf, "PowerShell", "7", "pwsh.exe");
            var ps51 = Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe");
            var curl = Path.Combine(system, "curl.exe");
            Check.Equal(ps7, UpdateDownloadClient.SelectTransport(pf, system, p => p == ps7, () => throw new TestFailure("Must not resolve curl after PS7 selected")));
            Check.Equal(curl, UpdateDownloadClient.SelectTransport(pf, system, p => p == ps51, () => curl));
            Check.Equal(ps51, UpdateDownloadClient.SelectTransport(pf, system, p => p == ps51, () => null));
            Check.Throws<FileNotFoundException>(() => UpdateDownloadClient.SelectTransport(pf, system, _ => false, () => null));
            Check.Throws<UnauthorizedAccessException>(() => UpdateDownloadClient.SelectTransport(pf, system,
                _ => throw new UnauthorizedAccessException(), () => throw new TestFailure("Denied is not missing")));
        });
        test("update diagnostics: exact numeric denied record, untrusted output never copied", () =>
        {
            var diag = UpdateTransportDiagnostic.FromPowerShell(UpdateTransport.WindowsPowerShell51, "CQT_UPDATE_DIAG_V1 Request AccessDenied 0 10013\n", 1);
            Check.Equal(UpdateTransportFailure.AccessDenied, diag.Failure);
            Check.Equal(10013, diag.NativeCode!.Value);
            Check.Equal(UpdateTransportStage.Request, diag.Stage);
            Check.Equal(UpdateTransportFailure.Process, UpdateTransportDiagnostic.FromPowerShell(UpdateTransport.PowerShell7, "https://example.invalid/?token=private", 1).Failure);
            Check.False(UpdateTransportDiagnostic.FromPowerShell(UpdateTransport.PowerShell7, "https://example.invalid/?token=private", 1).ToString().Contains("private"));
        });
        test("update curl: redirect parser uses final block, rejects duplicate or untrusted target", () =>
        {
            var current = UpdateCurlTransport.Endpoint(null);
            var target = "https://release-assets.githubusercontent.com/example?temporary=1";
            var next = UpdateCurlTransport.ParseRedirect("HTTP/1.1 200 Connection established\r\n\r\nHTTP/2 302\r\nLocation: " + target + "\r\n\r\n", 302, current);
            Check.Equal(target, next!.AbsoluteUri); Check.True(UpdateCurlTransport.IsAllowed(next));
            Check.Null(UpdateCurlTransport.ParseRedirect("HTTP/2 302\r\nLocation: " + target + "\r\nLocation: " + target + "\r\n\r\n", 302, current));
            Check.False(UpdateCurlTransport.IsAllowed(new Uri("https://example.invalid/update")));
            Check.False(UpdateCurlTransport.IsAllowed(new Uri("https://github.com/unrelated/repo/releases/download/v1/a")));
            Check.False(UpdateCurlTransport.IsAllowed(new Uri("http://github.com/breakingtime126/CodexQuotaTray/releases/latest/download/update.json")));
        });
        asyncTest("update curl: real download client follows only approved redirects and keeps staged bytes bounded", async () =>
        {
            using var files = new TempDirectory();
            var curl = Path.Combine(files.Path, "curl.exe"); File.WriteAllText(curl, "fixture");
            var staging = Path.Combine(files.Path, "staging");
            var calls = 0;
            using var client = new UpdateDownloadClient(staging, () => curl, () => throw new TestFailure("No PowerShell"),
                start =>
                {
                    calls++;
                    Check.False(start.UseShellExecute); Check.True(start.Arguments.StartsWith(StartupCommand.QuoteArgument("-q") + " ", StringComparison.Ordinal));
                    Check.False(start.Arguments.Contains("--location")); Check.False(start.Arguments.Contains("--noproxy"));
                    var folder = Directory.GetDirectories(staging).Single();
                    var header = Path.Combine(folder, "download.headers");
                    var output = Path.Combine(folder, "download.bin");
                    if (calls == 1)
                    {
                        Check.True(start.Arguments.Contains("releases/latest/download/update.json"));
                        File.WriteAllText(header, "HTTP/2 302\r\nLocation: https://release-assets.githubusercontent.com/example?temporary=1\r\n\r\n");
                        File.WriteAllText(output, "redirect");
                        return new FakeProcess { StandardOutput = new StringReader("302") };
                    }
                    Check.True(start.Arguments.Contains("https://release-assets.githubusercontent.com/example"));
                    File.WriteAllText(header, "HTTP/2 200\r\n\r\n");
                    File.WriteAllText(output, "signed fixture");
                    return new FakeProcess { StandardOutput = new StringReader("200") };
                }, () => true, _ => true);
            Check.Equal("signed fixture", Encoding.UTF8.GetString(await client.FetchManifestAsync(CancellationToken.None)));
            Check.Equal(UpdateTransport.WindowsCurl, client.LastTransport);
            Check.Equal(2, calls);
            Check.Equal(0, Directory.GetDirectories(staging).Length);
        });
        asyncTest("update curl: disallowed system proxy route stops before launching, no transport retry", async () =>
        {
            using var files = new TempDirectory();
            var curl = Path.Combine(files.Path, "curl.exe"); File.WriteAllText(curl, "fixture");
            using var client = new UpdateDownloadClient(Path.Combine(files.Path, "staging"), () => curl,
                () => throw new TestFailure("No PowerShell"), _ => throw new TestFailure("No network request"), () => true, _ => false);
            var error = await Check.ThrowsAsync<UpdateTransportException>(client.FetchManifestAsync(CancellationToken.None));
            Check.Equal(UpdateTransportFailure.Proxy, error.Diagnostic.Failure);
        });
        asyncTest("update curl: rejects untrusted redirect and never follows", async () =>
        {
            using var files = new TempDirectory();
            var curl = Path.Combine(files.Path, "curl.exe"); File.WriteAllText(curl, "fixture");
            var staging = Path.Combine(files.Path, "staging"); var calls = 0;
            using var client = new UpdateDownloadClient(staging, () => curl, () => throw new TestFailure("No PowerShell"),
                _ =>
                {
                    calls++; var folder = Directory.GetDirectories(staging).Single();
                    File.WriteAllText(Path.Combine(folder, "download.headers"), "HTTP/2 302\r\nLocation: https://example.invalid/file\r\n\r\n");
                    return new FakeProcess { StandardOutput = new StringReader("302") };
                }, () => true, _ => true);
            await Check.ThrowsAsync<UpdateTransportException>(client.FetchManifestAsync(CancellationToken.None));
            Check.Equal(1, calls);
        });
        test("update transport: embedded script uses PS5.1-compatible body API and scoped TLS", () =>
        {
            using var stream = typeof(UpdateDownloadClient).Assembly.GetManifestResourceStream("CodexQuota.Update.ps1")!;
            Check.True(stream is not null);
            using var reader = new StreamReader(stream!);
            var script = reader.ReadToEnd();
            Check.True(script.Contains("Add-Type -AssemblyName System.Net.Http", StringComparison.Ordinal));
            Check.True(script.Contains("ReadAsStreamAsync()", StringComparison.Ordinal));
            Check.False(script.Contains("ReadAsStreamAsync($deadline.Token)", StringComparison.Ordinal));
            Check.True(script.Contains("[Net.WebRequest]::DefaultWebProxy", StringComparison.Ordinal));
            Check.True(script.Contains("$handler.SslProtocols = [Security.Authentication.SslProtocols]::Tls12", StringComparison.Ordinal));
            Check.False(script.Contains("ServerCertificateCustomValidationCallback", StringComparison.Ordinal));
            Check.False(script.Contains("::SecurityProtocol =", StringComparison.Ordinal));
            Check.False(script.Contains("Authorization", StringComparison.Ordinal));
        });
        asyncTest("update transport: fresh bounded manifest and command keep the approved PS policy", async () =>
        {
            using var files = new TempDirectory();
            var pwsh = Path.Combine(files.Path, "pwsh.exe"); File.WriteAllText(pwsh, "fixture");
            var launches = 0;
            using var client = new UpdateDownloadClient(Path.Combine(files.Path, "staging"), () => pwsh,
                () => Encoding.UTF8.GetBytes("# Never executed."), start =>
                {
                    launches++;
                    Check.False(start.UseShellExecute);
                    Check.True(start.RedirectStandardInput && start.RedirectStandardOutput && start.RedirectStandardError);
                    Check.True(start.Arguments.Contains(" -Operation manifest", StringComparison.Ordinal));
                    Check.False(start.Arguments.Contains("ExecutionPolicy", StringComparison.OrdinalIgnoreCase));
                    Check.False(start.Arguments.Contains("-Command", StringComparison.OrdinalIgnoreCase));
                    Check.Equal(new ProcessStartInfo(pwsh).Environment.Count, start.Environment.Count);
                    File.WriteAllText(Path.Combine(start.WorkingDirectory, "download.bin"), "manifest fixture");
                    return new FakeProcess();
                }, () => true);
            Check.Equal("manifest fixture", Encoding.UTF8.GetString(await client.FetchManifestAsync(CancellationToken.None)));
            Check.Equal(1, launches);
            Check.Equal(0, Directory.GetDirectories(Path.Combine(files.Path, "staging")).Length);
        });
        asyncTest("update transport: failed child never accepts stale-looking output", async () =>
        {
            using var files = new TempDirectory();
            var pwsh = Path.Combine(files.Path, "pwsh.exe"); File.WriteAllText(pwsh, "fixture");
            using var client = new UpdateDownloadClient(Path.Combine(files.Path, "staging"), () => pwsh,
                () => Encoding.UTF8.GetBytes("# Never executed."), start =>
                {
                    File.WriteAllText(Path.Combine(start.WorkingDirectory, "download.bin"), "stale");
                    return new FakeProcess { ExitCode = 1 };
                }, () => true);
            await Check.ThrowsAsync<IOException>(client.FetchManifestAsync(CancellationToken.None));
            Check.Equal(0, Directory.GetDirectories(Path.Combine(files.Path, "staging")).Length);
        });
        asyncTest("update transport: oversize manifest rejected and asset uses four-part release tag", async () =>
        {
            using var files = new TempDirectory();
            var pwsh = Path.Combine(files.Path, "pwsh.exe"); File.WriteAllText(pwsh, "fixture");
            var isAsset = false;
            using var client = new UpdateDownloadClient(Path.Combine(files.Path, "staging"), () => pwsh,
                () => Encoding.UTF8.GetBytes("# Never executed."), start =>
                {
                    isAsset = start.Arguments.EndsWith(" -Operation asset -Version 0.2.34.0", StringComparison.Ordinal);
                    File.WriteAllBytes(Path.Combine(start.WorkingDirectory, "download.bin"), new byte[isAsset ? 2 : UpdateDownloadClient.MaximumManifestBytes + 1]);
                    return new FakeProcess();
                }, () => true);
            await Check.ThrowsAsync<InvalidDataException>(client.FetchManifestAsync(CancellationToken.None));
            var asset = await client.FetchAssetAsync(new Version(0, 2, 34, 0), CancellationToken.None);
            Check.True(isAsset); Check.True(File.Exists(asset));
            client.DeleteOwnedDownload(asset);
            Check.False(File.Exists(asset));
        });
        asyncTest("update transport: cancellation stops only its retained owner and rejects concurrent run", async () =>
        {
            using var files = new TempDirectory();
            var pwsh = Path.Combine(files.Path, "pwsh.exe"); File.WriteAllText(pwsh, "fixture");
            var process = new FakeProcess { Exited = false };
            using var cancellation = new CancellationTokenSource();
            using var client = new UpdateDownloadClient(Path.Combine(files.Path, "staging"), () => pwsh,
                () => Encoding.UTF8.GetBytes("# Never executed."), _ => process, () => true);
            var pending = client.FetchManifestAsync(cancellation.Token);
            await process.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Check.ThrowsAsync<InvalidOperationException>(client.FetchManifestAsync(CancellationToken.None));
            cancellation.Cancel();
            await Check.ThrowsAsync<OperationCanceledException>(pending);
            Check.True(process.Terminated); Check.True(process.Disposed);
        });
        test("update transport: missing version component and cleanup traversal rejected", () =>
        {
            using var files = new TempDirectory();
            using var client = new UpdateDownloadClient(files.Path);
            Check.Throws<ArgumentException>(() => client.FetchAssetAsync(new Version(0, 2, 34), CancellationToken.None));
            var unrelated = Path.Combine(files.Path, "do-not-delete"); File.WriteAllText(unrelated, "keep");
            client.DeleteOwnedDownload(unrelated);
            Check.True(File.Exists(unrelated));
        });
    }
    private sealed class FakeProcess : IOwnedQuotaProcess
    {
        public int ExitCode { get; set; }
        public bool Exited { get; set; } = true;
        public bool Terminated { get; private set; }
        public bool Disposed { get; private set; }
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Start() { Started.TrySetResult(true); return true; }
        public bool HasOwnedProcess => Started.Task.IsCompleted;
        public CliStartOperation StartOperation => CliStartOperation.ManagedProcessStart;
        public TextReader StandardOutput { get; set; } = new StringReader("");
        public TextReader StandardError { get; } = new StringReader("");
        public TextWriter StandardInput { get; } = new StringWriter();
        public void RequestTermination() { Terminated = true; Exited = true; }
        public OwnedProcessExit ObserveExit() => new(Exited, Exited, Exited ? ExitCode : null);
        public void Dispose() { Disposed = true; StandardOutput.Dispose(); StandardError.Dispose(); StandardInput.Dispose(); }
    }
}
