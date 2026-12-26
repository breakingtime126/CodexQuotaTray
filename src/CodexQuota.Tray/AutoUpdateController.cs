using System.Diagnostics;
using System.Reflection;
using CodexQuota.Core;
using Microsoft.Win32;

namespace CodexQuota.Tray;

/// <summary>Fixed publisher, opt-out automatic update. Network failure never blocks quota operation.</summary>
internal sealed class AutoUpdateController : IDisposable
{
    private const string Settings = @"Software\CodexQuotaTray";
    private readonly ToolStripMenuItem _automatic = new("自动更新") { CheckOnClick = false };
    private readonly ToolStripMenuItem _check = new("检查更新");
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = UpdateCheckSchedule.StartupDelayMilliseconds };
    private readonly CancellationTokenSource _stop = new();
    private readonly string? _cli;
    private readonly Func<Task> _exit;
    private bool _busy, _disposed;
    private DateTimeOffset _nextCheck = DateTimeOffset.MinValue;
    private DateTimeOffset? _startedAt, _completedAt;
    private string _currentStage = "None", _lastStage = "None", _lastOutcome = "NotStarted";
    private Version? _observedVersion, _lastVersion;
    private UpdateTransport _lastTransport;
    private UpdateTransportDiagnostic? _lastTransportFailure;
    private string _lastError = "None";

    internal string Diagnostic =>
        "自动更新（只显示最近一轮；打开此窗口不发起请求）：\r\n" +
        $"update enabled={_automatic.Checked} current={(_busy ? _currentStage : "Idle")} started={Local(_busy ? _startedAt : null)} nextCheck={(_busy ? "AfterCurrent" : _nextCheck == DateTimeOffset.MinValue ? "Startup" : Local(_nextCheck))}\r\n" +
        $"update completed={Local(_completedAt)} outcome={_lastOutcome} stage={_lastStage} remoteVersion={_lastVersion?.ToString() ?? "None"} transport={_lastTransport} error={_lastError}" +
        (_lastTransportFailure is { } diagnostic ? "\r\nupdate transfer " + diagnostic : "");
    private static string Local(DateTimeOffset? value) => value?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", System.Globalization.CultureInfo.InvariantCulture) ?? "None";

    internal ToolStripMenuItem AutomaticItem => _automatic;
    internal ToolStripMenuItem CheckItem => _check;

    public AutoUpdateController(string? cli, Func<Task> exit)
    {
        _cli = cli; _exit = exit;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(Settings);
            _automatic.Checked = UpdateCheckSchedule.IsAutomaticEnabled(key?.GetValue("AutoUpdateEnabled"));
        }
        catch { _automatic.Checked = false; _check.ToolTipText = "无法读取自动更新设置，自动更新暂未开启。"; }
        _automatic.Click += (_, _) =>
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(Settings) ?? throw new IOException();
                key.SetValue("AutoUpdateEnabled", _automatic.Checked ? 0 : 1, RegistryValueKind.DWord);
                _automatic.Checked = !_automatic.Checked;
                if (_automatic.Checked) _nextCheck = DateTimeOffset.MinValue;
            }
            catch { MessageBox.Show("无法保存自动更新设置。", "Codex 更新", MessageBoxButtons.OK, MessageBoxIcon.Information); }
        };
        _check.Click += async (_, _) => await CheckAsync(manual: true);
        _timer.Tick += async (_, _) =>
        {
            if (UpdateCheckSchedule.IsDue(_automatic.Checked, DateTimeOffset.UtcNow, _nextCheck)) await CheckAsync(manual: false);
        };
        _timer.Start();
    }

    private async Task CheckAsync(bool manual)
    {
        if (_busy || _disposed) return;
        _busy = true; _check.Enabled = false; _check.Text = "正在检查更新…";
        string? staging = null;
        var handedOff = false;
        _startedAt = DateTimeOffset.UtcNow;
        _currentStage = "Setup";
        _observedVersion = null;
        var outcome = "Failed";
        var errorLabel = "None";
        UpdateTransportDiagnostic? transportFailure = null;
        UpdateDownloadClient? download = null;
        try
        {
            _currentStage = "PrivilegeCheck";
            UpdateTransaction.RequireUnelevated();
            _currentStage = "TrustCheck";
            if (!UpdateTrust.IsConfigured) throw new InvalidOperationException("更新签名尚未配置，暂不自动安装。");
            _currentStage = "Staging";
            var target = Path.GetFullPath(Application.ExecutablePath);
            UpdateTransaction.NoLinks(target);
            UpdateCleanup.KeepLatestRollback(target);
            var root = Path.GetDirectoryName(target)!;
            staging = Path.Combine(root, UpdateTransaction.Prefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            UpdateTransaction.NoLinks(staging);
            using var downloader = download = new UpdateDownloadClient(staging);
            _currentStage = "ManifestDownload";
            var envelope = await downloader.FetchManifestAsync(_stop.Token);
            _currentStage = "ManifestVerify";
            var manifest = UpdateManifest.ParseAndVerify(envelope, UpdateTrust.PublicKey, DateTimeOffset.UtcNow);
            _observedVersion = manifest.Version;
            var current = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0, 0);
            if (!manifest.IsNewerThan(current))
            {
                outcome = "UpToDate";
                _check.ToolTipText = "";
                if (manual) MessageBox.Show("当前已是最新版本。", "Codex 更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            using (var key = Registry.CurrentUser.OpenSubKey(Settings))
                if (key?.GetValue("UpdateFailedVersion") as string == manifest.Version.ToString())
                {
                    outcome = "Suppressed";
                    throw new InvalidOperationException("该版本上次启动失败，已保留旧版。等待下一版本后自动重试。");
                }
            _check.Text = "正在下载 " + manifest.Version + "…";
            _currentStage = "AssetDownload";
            var candidate = await downloader.FetchAssetAsync(manifest.Version, _stop.Token);
            _currentStage = "AssetVerify";
            manifest.VerifyFile(candidate);
            var installCandidate = Path.Combine(staging, "CodexQuotaTray.exe");
            File.Move(candidate, installCandidate);
            candidate = installCandidate;
            var version = FileVersionInfo.GetVersionInfo(candidate);
            if (version.OriginalFilename != "CodexQuotaTray.exe" || !Version.TryParse(version.FileVersion, out var fileVersion) || fileVersion != manifest.Version)
                throw new InvalidDataException("更新文件版本或程序标识不一致。");
            UpdateTransaction.WriteNew(Path.Combine(staging, "update.json"), envelope);
            _stop.Token.ThrowIfCancellationRequested();
            // Opt-out during download cancels automatic application; manual checks intentionally update.
            if (!manual && !_automatic.Checked) { outcome = "OptedOut"; return; }
            _currentStage = "PrepareReplacement";
            _automatic.Enabled = false; // Commit window: no misleading opt-out while the helper takes ownership.
            using var helper = await UpdateTransaction.PrepareAsync(staging, target, _cli, _stop.Token);
            handedOff = true;
            outcome = "HandedOff";
            _check.ToolTipText = "";
            _timer.Stop();
            _check.Text = "正在自动更新并重启…";
            await _exit();
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { outcome = "Cancelled"; }
        catch (Exception error)
        {
            transportFailure = (error as UpdateTransportException)?.Diagnostic;
            if (transportFailure is null && error is System.ComponentModel.Win32Exception native)
                transportFailure = new(download?.LastTransport ?? UpdateTransport.Unknown, UpdateTransportStage.Setup,
                    native.NativeErrorCode == 5 || native.NativeErrorCode == 10013 ? UpdateTransportFailure.AccessDenied : UpdateTransportFailure.Process,
                    NativeCode: native.NativeErrorCode);
            errorLabel = transportFailure is not null ? "Transport" : error switch
            {
                UnauthorizedAccessException => "AccessDenied", OperationCanceledException => "Timeout",
                InvalidDataException => "InvalidData", FileNotFoundException => "MissingDependency",
                IOException => "Io", InvalidOperationException => "InvalidOperation",
                PlatformNotSupportedException => "UnsupportedPlatform", _ => "Unknown"
            };
            _check.ToolTipText = error.Message;
            if (manual && !_disposed) MessageBox.Show("更新未完成，继续使用当前版本。\n" + error.Message,
                "Codex 更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        finally
        {
            _completedAt = DateTimeOffset.UtcNow;
            _lastOutcome = outcome;
            _lastStage = _currentStage;
            _lastVersion = _observedVersion;
            _lastTransport = download?.LastTransport ?? UpdateTransport.Unknown;
            _lastTransportFailure = transportFailure;
            _lastError = errorLabel;
            _nextCheck = UpdateCheckSchedule.AfterCheck(_completedAt.Value);
            try { using var key = Registry.CurrentUser.CreateSubKey(Settings); key?.SetValue("UpdateLastCheckUtc", DateTimeOffset.UtcNow.ToString("O")); } catch { }
            if (!handedOff && staging is not null)
            {
                // Only our fresh transaction directory, never a recursive sweep of user data.
                UpdateCleanup.DeleteKnown(staging);
            }
            _busy = false;
            if (!_disposed) { _automatic.Enabled = true; _check.Enabled = true; _check.Text = "检查更新"; }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; _timer.Stop(); _timer.Dispose(); _stop.Cancel();
        // Async download may still observe the token; token source is deliberately not disposed here.
    }
}
