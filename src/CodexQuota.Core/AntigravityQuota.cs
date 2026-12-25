using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace CodexQuota.Core;

public enum AntigravityReadStatus { Ready, Connecting, NoQuota, MissingCli, Unavailable, Timeout, RateLimited, SignInRequired, Unsupported, CleanupUnconfirmed, Installing }
public sealed record AntigravityBucket(string Window, double? RemainingFraction, long? RemainingCount, DateTimeOffset? ResetsAt)
{
    public int? Percent => RemainingFraction is { } fraction ? (int)Math.Floor(fraction * 100) : null;
    public string Label => Window == "weekly" ? "周额度" : "5 小时额度";
    public string Display => Percent is { } percent ? percent.ToString(CultureInfo.InvariantCulture) + "%"
        : RemainingCount?.ToString(CultureInfo.InvariantCulture) ?? "—";
}
public sealed record AntigravityGroup(string Name, IReadOnlyList<AntigravityBucket> Buckets);
public sealed record AntigravityUsage(IReadOnlyList<AntigravityGroup> Groups)
{
    // Weekly windows are the summary; never substitute a 5-hour window or invent a percentage for counts.
    public int? TrayPercent
    {
        get
        {
            var weekly = Groups.SelectMany(group => group.Buckets).Where(bucket => bucket.Window == "weekly").ToArray();
            return weekly.Length == 0 || weekly.Length != Groups.Count || weekly.Any(bucket => bucket.Percent is null)
                ? null : weekly.Min(bucket => bucket.Percent!.Value);
        }
    }
    public bool IsExpired(DateTimeOffset now) => Groups.SelectMany(group => group.Buckets)
        .Any(bucket => bucket.ResetsAt is { } reset && reset <= now);
}
public sealed record AntigravityReadResult(AntigravityReadStatus Status, AntigravityUsage? Usage = null)
{
    public static string Explain(AntigravityReadStatus status) => status switch
    {
        AntigravityReadStatus.Ready => "",
        AntigravityReadStatus.Connecting => "正在读取额度…",
        AntigravityReadStatus.Installing => "正在安装官方 CLI…",
        AntigravityReadStatus.NoQuota => "当前账号未提供可显示的额度",
        AntigravityReadStatus.MissingCli => "已安装反重力，请安装或更新官方 agy CLI",
        AntigravityReadStatus.Timeout => "查询超时，稍后重试",
        AntigravityReadStatus.RateLimited => "服务限流，稍后重试",
        AntigravityReadStatus.SignInRequired => "请在反重力 CLI 登录后重试",
        AntigravityReadStatus.Unsupported => "额度格式不兼容，请更新 agy CLI",
        AntigravityReadStatus.CleanupUnconfirmed => "查询进程清理未确认，请退出后重开",
        _ => "读取失败，请检查 CLI 登录及网络"
    };
}

public sealed record AntigravityDisplayState(AntigravityReadStatus Status, AntigravityUsage? Usage = null, DateTimeOffset? LastSuccess = null)
{
    public AntigravityDisplayState Apply(AntigravityReadResult result, DateTimeOffset now) =>
        result.Status == AntigravityReadStatus.Ready && result.Usage is not null
            ? new(result.Status, result.Usage, now)
            : result.Status is AntigravityReadStatus.NoQuota or AntigravityReadStatus.SignInRequired or AntigravityReadStatus.MissingCli
                ? new(result.Status) : this with { Status = result.Status };
}

public static class AntigravityUsageParser
{
    // Official agy usage --json, observed on the Windows 1.5.32 CLI.
    // Only command.data.groups/buckets are consumed; no identity, prose, token, or raw response is retained.
    public static AntigravityReadResult Parse(string json)
    {
        if (json.Length > 524288) return new(AntigravityReadStatus.Unsupported);
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 24 });
            var root = doc.RootElement;
            var status = String(root, "status");
            if (status is "UNAUTHENTICATED" or "AUTH_REQUIRED" or "NOT_SIGNED_IN")
                return new(AntigravityReadStatus.SignInRequired);
            if (status is "RESOURCE_EXHAUSTED" or "RATE_LIMITED")
                return new(AntigravityReadStatus.RateLimited);
            if (status != "SUCCESS") return new(AntigravityReadStatus.Unavailable);
            if (!Get(root, "command", out var command) || String(command, "name") != "usage" ||
                !Get(command, "data", out var data) || !Get(data, "groups", out var groups) ||
                groups.ValueKind != JsonValueKind.Array || groups.GetArrayLength() > 16)
                return new(AntigravityReadStatus.Unsupported);
            var result = new List<AntigravityGroup>();
            foreach (var group in groups.EnumerateArray())
            {
                var name = String(group, "name");
                if (string.IsNullOrWhiteSpace(name) || name!.Length > 80 || name!.Any(char.IsControl) ||
                    !Get(group, "buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array ||
                    buckets.GetArrayLength() > 16) return new(AntigravityReadStatus.Unsupported);
                var rows = new List<AntigravityBucket>();
                foreach (var bucket in buckets.EnumerateArray())
                {
                    var window = String(bucket, "window");
                    if (window is not ("weekly" or "5h")) continue;
                    if (rows.Any(row => row.Window == window)) return new(AntigravityReadStatus.Unsupported);
                    double? fraction = null;
                    long? count = null;
                    if (Get(bucket, "remaining_fraction", out var number) && number.ValueKind == JsonValueKind.Number &&
                        number.TryGetDouble(out var value) && !double.IsNaN(value) && !double.IsInfinity(value) && value >= 0 && value <= 1)
                        fraction = value;
                    if (Get(bucket, "remaining_count", out var countValue) && countValue.ValueKind == JsonValueKind.Number &&
                        countValue.TryGetInt64(out var countNumber) && countNumber >= 0) count = countNumber;
                    if (fraction is null && count is null) return new(AntigravityReadStatus.Unsupported);
                    DateTimeOffset? reset = null;
                    var raw = String(bucket, "reset_time");
                    if (raw is not null && (raw.EndsWith("Z", StringComparison.OrdinalIgnoreCase) ||
                        raw.Length >= 6 && (raw[raw.Length - 6] == '+' || raw[raw.Length - 6] == '-')) &&
                        DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
                        reset = at;
                    rows.Add(new(window!, fraction, count, reset));
                }
                if (rows.Count > 0)
                {
                    if (result.Any(item => item.Name == name)) return new(AntigravityReadStatus.Unsupported);
                    result.Add(new(name!, rows.OrderBy(row => row.Window == "5h" ? 0 : 1).ToArray()));
                }
            }
            return result.Count == 0 ? new(AntigravityReadStatus.NoQuota) : new(AntigravityReadStatus.Ready, new(result));
        }
        catch (JsonException) { return new(AntigravityReadStatus.Unsupported); }
    }
    private static bool Get(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value);
    }
    private static string? String(JsonElement element, string name) =>
        Get(element, name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

public sealed record AntigravityInstallation(bool? Present, string? CliPath, bool CanInstall = false);
public static class AntigravityLocator
{
    // The Windows installer uses LocalAppData/agy/bin. PATH also supports an explicitly installed CLI.
    // Never run a shell shim, an implicit current-directory command, or a network share.
    public static AntigravityInstallation Discover() => Discover(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        CurrentPath(), File.GetAttributes,
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Directory.EnumerateDirectories);
    private static string? CurrentPath()
    {
        // A desktop tray can run for days; new user installs update the registry PATH, not our inherited environment.
        try
        {
            return string.Join(";", new[]
            {
                Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
                Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine),
                Environment.GetEnvironmentVariable("PATH")
            }.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => Environment.ExpandEnvironmentVariables(value!)));
        }
        catch (Exception) { return Environment.GetEnvironmentVariable("PATH"); }
    }
    internal static AntigravityInstallation Discover(string local, string? path, Func<string, FileAttributes> attributes,
        string? home = null, string? programFiles = null, Func<string, string, IEnumerable<string>>? directoriesOf = null)
    {
        bool unknown = false;
        bool Exists(string file)
        {
            try { return (attributes(file) & FileAttributes.Directory) == 0; }
            catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or
                ArgumentException or NotSupportedException) { unknown = true; return false; }
        }
        bool LocalRoot(string root) => root.Length >= 3 && char.IsLetter(root[0]) && root[1] == ':' &&
            (root[2] == '\\' || root[2] == '/') && root.IndexOf('\0') < 0;
        var directories = new List<string>();
        if (LocalRoot(local)) directories.Add(Path.Combine(local, "agy", "bin"));
        foreach (var entry in (path ?? "").Split(';').Take(128))
        {
            var dir = entry.Trim().Trim('"');
            if (LocalRoot(dir) && !dir.Replace('\\', '/').Split('/').Any(part => part.Equals("WindowsApps", StringComparison.OrdinalIgnoreCase)))
                directories.Add(dir);
        }
        foreach (var dir in directories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string file;
            try { file = Path.Combine(dir, "agy.exe"); }
            catch (ArgumentException) { continue; }
            if (Exists(file)) return new(true, file);
        }
        if (LocalRoot(local))
            foreach (var folder in new[] { "antigravity", "Antigravity App", "antigravity-app" })
                if (Exists(Path.Combine(local, "Programs", folder, "Antigravity.exe"))) return new(true, null, !unknown);
        if (programFiles is not null && LocalRoot(programFiles))
            foreach (var folder in new[] { "antigravity", "Antigravity App", "antigravity-app" })
                if (Exists(Path.Combine(programFiles, folder, "Antigravity.exe"))) return new(true, null, !unknown);
        // VS Code extension ID comes from the official marketplace: Google.google-antigravity.
        // This is presence evidence only, not permission to run a bundled binary or read credentials.
        if (home is not null && LocalRoot(home) && directoriesOf is not null)
        {
            const string prefix = "google.google-antigravity-";
            foreach (var editor in new[] { ".vscode", ".vscode-insiders" })
            {
                try
                {
                    foreach (var extension in directoriesOf(Path.Combine(home, editor, "extensions"), prefix + "*").Take(256))
                    {
                        var name = Path.GetFileName(extension);
                        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                        var version = name.Substring(prefix.Length);
                        foreach (var platform in new[] { "-win32-x64", "-win32-arm64" })
                            if (version.EndsWith(platform, StringComparison.OrdinalIgnoreCase))
                                version = version.Substring(0, version.Length - platform.Length);
                        if (Version.TryParse(version, out _) && Exists(Path.Combine(extension, "package.json")))
                            return new(true, null, !unknown);
                    }
                }
                catch (DirectoryNotFoundException) { }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or
                    ArgumentException or NotSupportedException) { unknown = true; }
            }
        }
        return new(unknown ? (bool?)null : false, null);
    }
}

public static class AntigravityQuotaClient
{
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(20);
    // Native ownership is the same private job/stdio boundary used by Codex, but the command
    // and lifetime are independent. No account credentials are read and no prompt is sent.
    public static Task<AntigravityReadResult> ReadAsync(string path, CancellationToken stop) =>
        Task.Run(() => ReadCoreAsync(path, stop), CancellationToken.None);
    private static async Task<AntigravityReadResult> ReadCoreAsync(string path, CancellationToken stop)
    {
        if (stop.IsCancellationRequested) return new(AntigravityReadStatus.Unavailable);
        var info = new ProcessStartInfo(path, "usage --json")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        using var process = new OwnedQuotaProcess(info);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(QueryTimeout);
        Task<string>? output = null, error = null;
        var result = new AntigravityReadResult(AntigravityReadStatus.Unavailable);
        try
        {
            if (!process.Start()) return result;
            output = ReadBoundedAsync(process.StandardOutput, 524288, deadline.Token);
            error = ReadBoundedAsync(process.StandardError, 65536, deadline.Token);
            var streams = Task.WhenAll(output, error);
            await AsyncCompatibility.WaitAsync(streams, deadline.Token).ConfigureAwait(false);
            OwnedProcessExit exit;
            do
            {
                exit = process.ObserveExit();
                if (exit.RootExited) break;
                await Task.Delay(50, deadline.Token).ConfigureAwait(false);
            } while (true);
            // The process exit code and structured success must both agree.
            var parsed = AntigravityUsageParser.Parse(await output.ConfigureAwait(false));
            result = exit.ExitCode == 0 ? parsed
                : parsed.Status is AntigravityReadStatus.RateLimited or AntigravityReadStatus.SignInRequired ? parsed : result;
        }
        catch (OperationCanceledException) { result = new(stop.IsCancellationRequested ? AntigravityReadStatus.Unavailable : AntigravityReadStatus.Timeout); }
        catch (InvalidDataException) { result = new(AntigravityReadStatus.Unsupported); }
        catch (Exception) { /* Do not log raw stderr or exceptions containing paths/account data. */ }
        finally
        {
            if (process.HasOwnedProcess)
            {
                try
                {
                    var exit = process.ObserveExit();
                    if (!exit.TreeExited) process.RequestTermination();
                    var cleanup = Stopwatch.StartNew();
                    while ((!exit.TreeExited || !exit.RootExited) && cleanup.Elapsed < TimeSpan.FromSeconds(3))
                    {
                        await Task.Delay(50).ConfigureAwait(false);
                        exit = process.ObserveExit();
                    }
                    if (!exit.TreeExited || !exit.RootExited)
                        result = new(AntigravityReadStatus.CleanupUnconfirmed);
                }
                catch (Exception) { result = new(AntigravityReadStatus.CleanupUnconfirmed); }
            }
            // Observe faults even if cancellation won the race. Disposing the private job closes pipes.
            Observe(output);
            Observe(error);
        }
        return result;
    }
    private static void Observe(Task? task)
    {
        if (task is not null) _ = task.ContinueWith(failed => { _ = failed.Exception; },
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
    private static async Task<string> ReadBoundedAsync(TextReader reader, int maximum, CancellationToken token)
    {
        var builder = new StringBuilder();
        var buffer = new char[4096];
        while (true)
        {
            var read = await AsyncCompatibility.ReadAsync(reader, buffer, token).ConfigureAwait(false);
            if (read == 0) return builder.ToString();
            if (builder.Length + read > maximum) throw new InvalidDataException("Output limit.");
            builder.Append(buffer, 0, read);
        }
    }
}
