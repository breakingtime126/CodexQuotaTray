using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexQuota.Core;

public enum AntigravityInstallStage { Preparing, Downloading, Verifying, Installing, Failed, SetupFailed, Complete }
public sealed record AntigravityInstallProgress(AntigravityInstallStage Stage, long Received = 0, long? Total = null, AntigravityInstallFailure Failure = AntigravityInstallFailure.None)
{
    public int? Percent => Total is > 0 ? (int?)Math.Min(99, Received * 100 / Total.Value) : null;
    public string Message => Stage switch
    {
        AntigravityInstallStage.Preparing => "正在准备下载官方 CLI…",
        AntigravityInstallStage.Downloading => "正在下载 CLI " + (Percent is { } percent ? percent + "%" : "…"),
        AntigravityInstallStage.Verifying => "下载完成，正在校验文件…",
        AntigravityInstallStage.Installing => "正在安装官方 CLI…",
        AntigravityInstallStage.SetupFailed => "CLI 已下载，终端环境配置失败",
        AntigravityInstallStage.Failed => Failure switch
        {
            AntigravityInstallFailure.CurlUnavailable => "系统缺少 curl，无法自动下载 CLI",
            AntigravityInstallFailure.DiskSpace => "磁盘空间不足，稍后自动重试",
            AntigravityInstallFailure.Checksum => "CLI 校验失败，稍后自动重试",
            AntigravityInstallFailure.Http => "官方服务器请求失败，稍后重试",
            AntigravityInstallFailure.Network or AntigravityInstallFailure.Timeout => "CLI 网络下载失败，稍后重试",
            _ => "CLI 下载失败，稍后自动重试"
        },
        _ => ""
    };
    public string Detail => Stage == AntigravityInstallStage.Downloading
        ? FormatSize(Received) + (Total is { } total ? " / " + FormatSize(total) : "") : "";
    private static string FormatSize(long bytes) => (bytes / 1048576d).ToString("0.0", CultureInfo.InvariantCulture) + " MiB";
}

public sealed record AntigravityInstallResult(AntigravityInstallStage Stage, string? CliPath = null,
    AntigravityInstallFailure Failure = AntigravityInstallFailure.None, int? CurlExit = null, int? HttpStatus = null);

internal sealed record AntigravityCliManifest(Uri Uri, string Sha512)
{
    internal static AntigravityCliManifest Parse(string json, string architecture)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        var version = root.GetProperty("version").GetString();
        var url = root.GetProperty("url").GetString();
        var hash = root.GetProperty("sha512").GetString();
        var suffix = architecture switch
        {
            "AMD64" => "windows-x64/cli_windows_x64.exe",
            "ARM64" => "windows-arm/cli_windows_arm64.exe",
            _ => throw new InvalidDataException("Unsupported architecture.")
        };
        if (version is null || !Regex.IsMatch(version, @"\A[0-9]+\.[0-9]+\.[0-9]+\z") ||
            url is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.Host != "storage.googleapis.com" || !uri.IsDefaultPort ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            !Regex.IsMatch(uri.AbsolutePath, @"\A/antigravity-public/antigravity-cli/" + Regex.Escape(version) + @"-[0-9]+/" + Regex.Escape(suffix) + @"\z") ||
            hash is null || !Regex.IsMatch(hash, @"\A[0-9a-fA-F]{128}\z"))
            throw new InvalidDataException("Invalid official CLI manifest.");
        return new(uri, hash);
    }
}

/// <summary>Installs the unmodified official CLI in Google's normal per-user agy/bin location, not a tray runtime.</summary>
public static class AntigravityCliInstaller
{
    internal const long MaximumBytes = 768L * 1024 * 1024;
    private const string ManifestRoot = "https://antigravity-cli-auto-updater-974169037036.us-central1.run.app/manifests/";

    public static Task<AntigravityInstallResult> InstallAsync(IProgress<AntigravityInstallProgress> progress, CancellationToken token)
        => Task.Run(async () =>
        {
            var architecture = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432") ??
                Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") ?? "";
            var curl = new AntigravityCurlTransport();
            return await InstallCoreAsync(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), architecture,
                curl.ReadManifestAsync, curl.DownloadAsync, AntigravityLocator.Discover, ConfigureAsync, progress, token).ConfigureAwait(false);
        }, CancellationToken.None);

    internal static Task<AntigravityInstallResult> InstallCoreAsync(string local, string architecture, HttpClient http,
        Func<AntigravityInstallation> discover, Func<string, CancellationToken, Task<bool>> configure,
        IProgress<AntigravityInstallProgress> progress, CancellationToken token) =>
        InstallCoreAsync(local, architecture,
            (uri, _, ct) => ReadManifestAsync(http, uri, ct),
            (manifest, staged, p, ct) => DownloadWithHttpAsync(http, manifest, staged, p, ct),
            discover, configure, progress, token);

    internal static async Task<AntigravityInstallResult> InstallCoreAsync(string local, string architecture,
        Func<Uri, string, CancellationToken, Task<string>> readManifest,
        Func<AntigravityCliManifest, string, IProgress<AntigravityInstallProgress>, CancellationToken, Task> download,
        Func<AntigravityInstallation> discover, Func<string, CancellationToken, Task<bool>> configure,
        IProgress<AntigravityInstallProgress> progress, CancellationToken token)
    {
        string? staged = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        // The 320 MiB official package can take much longer than 20 minutes on a slow connection.
        // curl has a separate idle-transfer limit; keep a generous hard bound for the entire job.
        deadline.CancelAfter(TimeSpan.FromHours(6));
        var ct = deadline.Token;
        try
        {
            ct.ThrowIfCancellationRequested();
            var initial = discover();
            if (initial.CliPath is { } installed) return new(AntigravityInstallStage.Complete, installed);
            if (!initial.CanInstall || !Path.IsPathRooted(local) || string.IsNullOrWhiteSpace(local))
                return new(AntigravityInstallStage.Failed, Failure: AntigravityInstallFailure.DiscoveryUncertain);
            var platform = architecture switch { "AMD64" => "windows_amd64", "ARM64" => "windows_arm64", _ => null };
            if (platform is null) return new(AntigravityInstallStage.Failed, Failure: AntigravityInstallFailure.UnsupportedArchitecture);
            var bin = Path.Combine(local, "agy", "bin");
            var destination = Path.Combine(bin, "agy.exe");
            UpdateDownloadClient.RejectReparseAncestors(bin);
            Directory.CreateDirectory(bin);
            UpdateDownloadClient.RejectReparseAncestors(bin);
            CleanupOldStaging(bin);
            if (File.Exists(destination)) return new(AntigravityInstallStage.Complete, destination);
            progress.Report(new(AntigravityInstallStage.Preparing));
            var manifestJson = await readManifest(new Uri(ManifestRoot + platform + ".json"), bin, ct).ConfigureAwait(false);
            AntigravityCliManifest manifest;
            try { manifest = AntigravityCliManifest.Parse(manifestJson, architecture); }
            catch (Exception error) when (error is JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException)
            { throw new AntigravityInstallException(AntigravityInstallFailure.InvalidManifest); }
            var available = new DriveInfo(Path.GetPathRoot(bin)!).AvailableFreeSpace;
            if (available < 512L * 1024 * 1024) throw new AntigravityInstallException(AntigravityInstallFailure.DiskSpace);
            staged = Path.Combine(bin, ".codexquotatray-" + Guid.NewGuid().ToString("N") + ".download");
            await download(manifest, staged, progress, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            // Honor installations completed by the user's own installer while the download was running.
            var current = discover();
            if (current.CliPath is { } existing) return new(AntigravityInstallStage.Complete, existing);
            if (!current.CanInstall) return new(AntigravityInstallStage.Failed, Failure: AntigravityInstallFailure.DiscoveryUncertain);
            UpdateDownloadClient.RejectReparseAncestors(staged);
            UpdateDownloadClient.RejectReparseAncestors(destination);
            ct.ThrowIfCancellationRequested();
            progress.Report(new(AntigravityInstallStage.Installing));
            // File.Move never replaces an existing CLI. The verified payload is on the same volume.
            try { File.Move(staged, destination); }
            catch (IOException) when (File.Exists(destination))
            { return new(AntigravityInstallStage.Complete, destination); }
            staged = null;
            // Use the official binary's native environment setup. Preserve user aliases and global PATH.
            var configured = await configure(destination, ct).ConfigureAwait(false);
            return new(configured ? AntigravityInstallStage.Complete : AntigravityInstallStage.SetupFailed, destination);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return new(AntigravityInstallStage.Failed, Failure: AntigravityInstallFailure.Timeout); }
        catch (AntigravityInstallException error) { return new(AntigravityInstallStage.Failed, Failure: error.Failure, CurlExit: error.CurlExit, HttpStatus: error.HttpStatus); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return new(AntigravityInstallStage.Failed, Failure: AntigravityInstallFailure.FileAccess); }
        catch (Exception) { return new(AntigravityInstallStage.Failed, Failure: AntigravityInstallFailure.Unknown); }
        finally
        {
            if (staged is not null)
            {
                try { UpdateDownloadClient.RejectReparseAncestors(staged); File.Delete(staged); }
                catch (Exception) { /* Never remove anything other than this job's staging file. */ }
            }
        }
    }

    // Synthetic transport for the offline core tests; production always uses the official Windows curl route.
    private static async Task DownloadWithHttpAsync(HttpClient http, AntigravityCliManifest manifest, string staged,
        IProgress<AntigravityInstallProgress> progress, CancellationToken ct)
    {
        using var response = await http.GetAsync(manifest.Uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var abort = ct.Register(response.Dispose);
        var total = response.Content.Headers.ContentLength;
        if (total is <= 0 or > MaximumBytes) throw new InvalidDataException("Invalid download length.");
        using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        await DownloadAsync(stream, file, total, manifest.Sha512, progress, ct).ConfigureAwait(false);
        await file.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<string> ReadManifestAsync(HttpClient client, Uri uri, CancellationToken ct)
    {
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var abort = ct.Register(response.Dispose);
        using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var result = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
        {
            if (result.Length + read > 32768) throw new InvalidDataException("Manifest too large.");
            result.Write(buffer, 0, read);
        }
        return System.Text.Encoding.UTF8.GetString(result.ToArray());
    }

    internal static async Task DownloadAsync(Stream source, Stream target, long? total, string sha512,
        IProgress<AntigravityInstallProgress> progress, CancellationToken ct)
    {
        using var hash = SHA512.Create();
        var buffer = new byte[65536];
        long received = 0;
        var report = Stopwatch.StartNew();
        progress.Report(new(AntigravityInstallStage.Downloading, 0, total));
        int read;
        while ((read = await source.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            received += read;
            if (received > MaximumBytes || received > total) throw new InvalidDataException("Download size exceeded.");
            hash.TransformBlock(buffer, 0, read, buffer, 0);
            await target.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
            if (report.ElapsedMilliseconds >= 500)
            {
                progress.Report(new(AntigravityInstallStage.Downloading, received, total));
                report.Restart();
            }
        }
        if (received == 0 || total is { } expected && expected != received) throw new InvalidDataException("Incomplete download.");
        progress.Report(new(AntigravityInstallStage.Verifying, received, total));
        hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        if (!string.Equals(BitConverter.ToString(hash.Hash!).Replace("-", ""), sha512, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Official CLI checksum mismatch.");
    }

    private static async Task<bool> ConfigureAsync(string binary, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        using var process = new OwnedQuotaProcess(new ProcessStartInfo(binary, "install --skip-aliases")
        {
            WorkingDirectory = Path.GetDirectoryName(binary)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        });
        try
        {
            if (!process.Start()) return false;
            process.StandardInput.Close();
            var output = DiscardAsync(process.StandardOutput);
            var error = DiscardAsync(process.StandardError);
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var exit = process.ObserveExit();
                if (exit.RootExited && exit.TreeExited)
                {
                    await AsyncCompatibility.WaitAsync(Task.WhenAll(output, error), deadline.Token).ConfigureAwait(false);
                    // Native setup changes the user environment, not this already-running process.
                    return UserPathContains(Path.GetDirectoryName(binary)!);
                }
                await Task.Delay(100, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (Exception) { return false; }
        finally
        {
            try { if (process.HasOwnedProcess && !process.ObserveExit().TreeExited) process.RequestTermination(); }
            catch (Exception) { }
        }
    }

    private static bool UserPathContains(string bin)
    {
        try
        {
            var expected = Path.GetFullPath(bin).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            foreach (var entry in (Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) ?? "").Split(';'))
            {
                var path = Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'));
                if (Path.IsPathRooted(path) && string.Equals(Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar), expected, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch (Exception) { }
        return false;
    }

    private static void CleanupOldStaging(string bin)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(bin, ".codexquotatray-*").Take(96))
            {
                var name = Path.GetFileName(file);
                if (!Regex.IsMatch(name, @"\A\.codexquotatray-[0-9a-f]{32}\.(?:download(?:\.headers)?|manifest)\z") ||
                    DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromDays(1)) continue;
                UpdateDownloadClient.RejectReparseAncestors(file);
                File.Delete(file);
            }
        }
        catch (Exception) { }
    }

    private static async Task DiscardAsync(TextReader reader)
    {
        var buffer = new char[1024];
        try { while (await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false) > 0) { } }
        catch (Exception) { }
    }
}
