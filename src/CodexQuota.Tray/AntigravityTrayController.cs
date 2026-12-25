using CodexQuota.Core;

namespace CodexQuota.Tray;

/// <summary>Owns the second native icon, its own read cadence and local state. Never touches Codex quota or reset cards.</summary>
internal sealed class AntigravityTrayController : IDisposable
{
    private readonly NativeTrayIcon _tray = new(new Guid("21383da8-cae7-4763-9522-74f2d4d63eaf"));
    private readonly TrayContextMenuStrip _menu;
    private readonly ToolStripMenuItem _refresh = new("立即刷新");
    private readonly ToolStripMenuItem _theme = new("主题");
    private readonly Dictionary<ThemePreference, ToolStripMenuItem> _themeItems = new();
    private readonly ToolStripMenuItem _startup = new("开机启动");
    private readonly ToolStripMenuItem _autoUpdate = new("自动更新");
    private readonly ToolStripMenuItem _checkUpdate = new("检查更新");
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 100 };
    private readonly CancellationTokenSource _stop = new();
    private readonly string? _codexPath;
    private readonly Func<int> _iconSize;
    private readonly Action<bool?> _codexPresence;
    private readonly Func<ThemePreference> _getTheme;
    private readonly ToolStripMenuItem _sharedStartup, _sharedAutoUpdate, _sharedCheckUpdate;
    private Task _work = Task.CompletedTask, _visibility = Task.CompletedTask, _codexProbe = Task.CompletedTask;
    private HarnessPresence _presence;
    private bool _present => _presence.Present;
    private bool _stopping, _disposed, _visibilityAttempted, _cleanupBlocked;
    private string? _cliPath;
    private AntigravityDisplayState _display = new(AntigravityReadStatus.MissingCli);
    private DateTimeOffset? _lastAttempt;
    private AntigravityUsage? Snapshot => _display.Usage;
    private DateTimeOffset? LastSuccess => _display.LastSuccess;
    private AntigravityReadStatus Status => _display.Status;
    private DateTimeOffset _retryAfter = DateTimeOffset.MinValue;
    private long _elapsedMs;
    private int _failures;
    private int _installFailures;
    private bool _installing;
    private DateTimeOffset _installRetryAfter = DateTimeOffset.MinValue;
    private AntigravityInstallProgress? _installProgress;
    private AntigravityInstallStage? _lastInstallStage;
    private Icon? _icon;
    private (int?, bool, int)? _rendered;

    public AntigravityTrayController(string? codexPath, Action<bool?> codexPresence, Func<int> iconSize,
        Func<ThemePreference> getTheme, Action<ThemePreference> setTheme,
        ToolStripMenuItem startup, ToolStripMenuItem autoUpdate, ToolStripMenuItem checkUpdate,
        Action<TrayContextMenuStrip> diagnostics, Func<Task> exit, Action hideCodexHover)
    {
        _codexPath = codexPath; _codexPresence = codexPresence; _iconSize = iconSize; _getTheme = getTheme;
        _sharedStartup = startup; _sharedAutoUpdate = autoUpdate; _sharedCheckUpdate = checkUpdate;
        _menu = new TrayContextMenuStrip
        {
            ShowImageMargin = false, ShowCheckMargin = true, ShowItemToolTips = true,
            Font = new Font("Microsoft YaHei UI", 9.5f), Renderer = new TrayMenuRenderer(), DropShadowEnabled = true
        };
        _theme.DropDown = new TraySubmenuStrip(_menu);
        foreach (var preference in new[] { ThemePreference.System, ThemePreference.Light, ThemePreference.Dark })
        {
            var choice = new ToolStripMenuItem(preference.DisplayName());
            choice.Click += (_, _) => setTheme(preference);
            _themeItems.Add(preference, choice);
            _theme.DropDownItems.Add(choice);
        }
        var settings = new ToolStripMenuItem("设置") { DropDown = new TraySubmenuStrip(_menu) };
        settings.DropDownItems.AddRange(new ToolStripItem[] { _theme, _startup, _autoUpdate });
        var help = new ToolStripMenuItem("帮助与诊断");
        help.Click += (_, _) => diagnostics(_menu);
        var quit = new ToolStripMenuItem("退出");
        quit.Click += async (_, _) => await exit();
        _refresh.Click += (_, _) => Begin();
        _startup.Click += (_, _) => startup.PerformClick();
        _autoUpdate.Click += (_, _) => autoUpdate.PerformClick();
        _checkUpdate.Click += (_, _) => checkUpdate.PerformClick();
        _menu.Items.AddRange(new ToolStripItem[] { _refresh, settings, help, _checkUpdate, new ToolStripSeparator(), quit });
        _menu.Opening += (_, _) =>
        {
            RefreshTheme();
            _refresh.Enabled = _work.IsCompleted && !_cleanupBlocked && _cliPath is not null && DateTimeOffset.UtcNow >= _retryAfter;
            _refresh.Text = _installing ? "正在安装官方 CLI…" : _work.IsCompleted ? "立即刷新" : "正在刷新…";
            if (_cleanupBlocked) _refresh.Text = "查询清理未确认，请退出后重开";
            _startup.Enabled = startup.Enabled; _startup.Text = startup.Text; _startup.Checked = startup.Checked;
            _autoUpdate.Enabled = autoUpdate.Enabled; _autoUpdate.Checked = autoUpdate.Checked;
            _checkUpdate.Enabled = checkUpdate.Enabled; _checkUpdate.Text = checkUpdate.Text;
        };
        _tray.ContextMenuStrip = _menu;
        _tray.DoubleClick += (_, _) => Begin();
        _tray.HoverEntered += (_, _) => hideCodexHover();
        _tray.EnvironmentChanged += (_, _) => RefreshTheme();
        // Resume does not override a live CLI query or a service cooldown.
        _tray.ClockOrResumeChanged += (_, _) => Begin();
        _timer.Tick += (_, _) => Begin();
        _timer.Start();
    }

    public bool IsReady => _tray.TryGetVisibilityIdentity(out _, out _);
    public Rectangle WorkArea => _tray.UpdateWorkArea();
    public void HideHover() => _tray.HideHover();
    public string Diagnostic => "Antigravity（独立只读来源）：present=" + _present +
        " cliPresent=" + (_cliPath is not null) + " status=" + Status +
        " installStage=" + (_lastInstallStage?.ToString() ?? "None") +
        " elapsedMs=" + _elapsedMs + " groups=" + (Snapshot?.Groups.Count ?? 0) +
        " lastAttemptUtc=" + (_lastAttempt?.ToString("O") ?? "none") +
        " lastSuccessUtc=" + (LastSuccess?.ToString("O") ?? "none");

    private void Begin()
    {
        if (_stopping || !_work.IsCompleted) return;
        _timer.Stop();
        if (_codexProbe.IsCompleted) _codexProbe = ProbeCodexAsync(_stop.Token);
        _work = PollAsync();
    }

    private async Task ProbeCodexAsync(CancellationToken token)
    {
        try
        {
            var detected = await Task.Run(() => CliLocator.ProbeInstalled(_codexPath), token);
            if (!_stopping) _codexPresence(detected);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { if (!_stopping) _codexPresence(null); }
    }

    private async Task PollAsync()
    {
        var start = DateTimeOffset.UtcNow;
        var token = _stop.Token;
        try
        {
            // Metadata-only probes, without invoking a Codex backend or hashing its desktop image.
            var detected = await Task.Run(AntigravityLocator.Discover, token);
            if (_stopping) return;
            _presence = _presence.Observe(detected.Present);
            if (detected.Present == false)
            {
                _cliPath = null;
                _installProgress = null;
                _installFailures = 0; _installRetryAfter = DateTimeOffset.MinValue;
                _display = new(AntigravityReadStatus.MissingCli);
                _tray.Visible = false;
                return;
            }
            if (detected.Present == true)
            {
                if (!string.Equals(_cliPath, detected.CliPath, StringComparison.OrdinalIgnoreCase))
                {
                    _retryAfter = DateTimeOffset.MinValue; _failures = 0;
                    _display = new(detected.CliPath is null ? AntigravityReadStatus.MissingCli : AntigravityReadStatus.Connecting);
                }
                _cliPath = detected.CliPath;
                if (_cliPath is not null) _installProgress = null;
            }
            // Unknown presence is not proof of uninstall. Do not launch an uncertain path.
            if (!_present) return;
            if (_cliPath is null && !_cleanupBlocked) _display = new(AntigravityReadStatus.MissingCli);
            Render();
            if (!_tray.Visible)
            {
                _tray.Visible = true;
                if (!_visibilityAttempted) { _visibilityAttempted = true; _visibility = TryVisibilityAsync(token); }
            }
            if (detected.CanInstall && _cliPath is null && !_cleanupBlocked &&
                DateTimeOffset.UtcNow >= _installRetryAfter)
            {
                _installing = true;
                _display = new(AntigravityReadStatus.Installing);
                _installProgress = new(AntigravityInstallStage.Preparing);
                try { Render(); } catch (Exception) { }
                var progress = new Progress<AntigravityInstallProgress>(value =>
                {
                    if (_stopping || !_installing) return;
                    _lastInstallStage = value.Stage; _installProgress = value;
                    try { Render(); } catch (Exception) { }
                });
                AntigravityInstallResult install;
                try { install = await AntigravityCliInstaller.InstallAsync(progress, token); }
                finally { _installing = false; }
                if (_stopping) return;
                _lastInstallStage = install.Stage;
                if (install.CliPath is { } installed)
                {
                    _installProgress = null;
                    _cliPath = installed;
                    _installFailures = 0;
                    _installRetryAfter = DateTimeOffset.MinValue;
                    _display = new(AntigravityReadStatus.Connecting);
                    _retryAfter = DateTimeOffset.MinValue;
                }
                else
                {
                    _installProgress = new(AntigravityInstallStage.Failed);
                    _display = new(AntigravityReadStatus.MissingCli);
                    _installFailures = Math.Min(4, _installFailures + 1);
                    _installRetryAfter = DateTimeOffset.UtcNow.AddMinutes(15 * (1 << (_installFailures - 1)));
                }
                Render();
            }
            if (detected.Present != true || _cliPath is null || _cleanupBlocked ||
                DateTimeOffset.UtcNow < _retryAfter) return;
            _lastAttempt = DateTimeOffset.UtcNow;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var result = await AntigravityQuotaClient.ReadAsync(_cliPath, token);
            if (_stopping) return;
            _elapsedMs = clock.ElapsedMilliseconds;
            _display = _display.Apply(result, DateTimeOffset.UtcNow);
            if (result.Status == AntigravityReadStatus.Ready && result.Usage is not null)
            {
                _failures = 0;
                _retryAfter = DateTimeOffset.MinValue;
            }
            else
            {
                // A temporary transport failure must not turn a known value into zero.
                // Explicit absence/login changes, unlike a timeout, invalidate the snapshot.
                if (result.Status == AntigravityReadStatus.CleanupUnconfirmed) _cleanupBlocked = true;
                _failures = Math.Min(4, _failures + 1);
                var delay = result.Status is AntigravityReadStatus.RateLimited or AntigravityReadStatus.Unsupported or AntigravityReadStatus.SignInRequired
                    ? 300 : Math.Min(300, 30 * (1 << (_failures - 1)));
                _retryAfter = DateTimeOffset.UtcNow.AddSeconds(delay);
            }
            Render();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!_stopping && _present)
            {
                _display = _display.Apply(new(AntigravityReadStatus.Unavailable), DateTimeOffset.UtcNow);
                _retryAfter = DateTimeOffset.UtcNow.AddMinutes(1);
                try { Render(); } catch (Exception) { /* A native rendering failure must not stop future probes. */ }
            }
        }
        finally
        {
            if (!_stopping)
            {
                // One start-based cadence for all triggers; neither hover nor opening a menu reads quota.
                _timer.Interval = (int)Math.Max(100, Math.Min(30_000, (RefreshPolicy.NormalInterval - (DateTimeOffset.UtcNow - start)).TotalMilliseconds));
                _timer.Start();
            }
        }
    }

    private async Task TryVisibilityAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(500, token);
            if (!_stopping && _tray.TryGetVisibilityIdentity(out var window, out var id))
                await TrayVisibilityClient.TryMakeVisibleAsync(window, id, token);
        }
        catch (Exception) { /* The OS controls final taskbar placement. */ }
    }

    public void RefreshTheme()
    {
        if (_stopping) return;
        WindowsAppTheme.Refresh();
        _menu.BackColor = SystemInformation.HighContrast ? SystemColors.Menu : TrayMenuPainter.SurfaceColor(WindowsAppTheme.IsDark);
        _menu.ForeColor = SystemInformation.HighContrast ? SystemColors.MenuText : TrayMenuPainter.InkColor(WindowsAppTheme.IsDark);
        foreach (var choice in _themeItems) choice.Value.Checked = choice.Key == _getTheme();
        _theme.Text = "主题：" + _getTheme().DisplayName();
        foreach (var menu in _menu.Items.OfType<ToolStripMenuItem>().Select(item => item.DropDown).OfType<TraySubmenuStrip>()
            .Concat(new[] { _theme.DropDown }.OfType<TraySubmenuStrip>()))
        { menu.BackColor = _menu.BackColor; menu.ForeColor = _menu.ForeColor; }
        _menu.Invalidate(true);
        Render();
    }

    private void Render()
    {
        if (!_present || _stopping) return;
        var now = DateTimeOffset.UtcNow;
        var percent = Snapshot?.TrayPercent;
        var stale = LastSuccess is null || Status != AntigravityReadStatus.Ready ||
            now - LastSuccess >= TimeSpan.FromMinutes(10) || Snapshot?.IsExpired(now) == true;
        var size = _iconSize();
        var key = (percent, stale, size);
        if (_rendered != key)
        {
            var raster = TrayIconRasterizer.RenderFrame(size, percent, percent, stale, antigravity: true);
            using var data = new MemoryStream(TrayIconRasterizer.EncodeIcoFrame(raster));
            using var source = new Icon(data, new Size(size, size));
            var replacement = (Icon)source.Clone();
            _tray.Icon = replacement;
            var previous = _icon; _icon = replacement; previous?.Dispose();
            _rendered = key;
        }
        _tray.SetHoverContent(AntigravityHoverContent.Create(Snapshot, LastSuccess, Status, now,
            _installProgress ?? (_lastInstallStage == AntigravityInstallStage.SetupFailed && Status == AntigravityReadStatus.Ready
                ? new AntigravityInstallProgress(AntigravityInstallStage.SetupFailed) : null)));
        _tray.EnsureVisible();
    }

    public async Task StopAsync()
    {
        if (_stopping) return;
        _stopping = true;
        _timer.Stop();
        _stop.Cancel();
        _tray.Visible = false;
        await Task.WhenAny(Task.WhenAll(_work, _codexProbe), Task.Delay(27000));
        await Task.WhenAny(_visibility, Task.Delay(7000));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stopping = true;
        _timer.Stop(); _stop.Cancel();
        _timer.Dispose(); _tray.Dispose(); _icon?.Dispose();
        var font = _menu.Font;
        _menu.Dispose(); font.Dispose(); _stop.Dispose();
    }
}
