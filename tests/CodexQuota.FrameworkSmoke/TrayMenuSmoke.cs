global using System.Windows.Forms;
global using System.Drawing;
using CodexQuota.Tray;
using CodexQuota.Core;

namespace CodexQuota.FrameworkSmoke;

/// <summary>Synthetic native menu only: no TrayContext, updater, registry writes, accounts or network.</summary>
internal static class TrayMenuSmoke
{
    internal static int Run()
    {
        var count = 0;
        void Check(bool value, string name)
        {
            if (!value) throw new InvalidDataException("FAIL " + name);
            count++; Console.WriteLine("PASS menu " + name);
        }
        var notes = UpdateNotice.Parse("自动用卡|提前 10 分钟\n来源回退|核对后切换\n有限重试|失败后重试\n新气泡|展示更多");
        var cardVersion = new Version(0, 2, 45, 0);
        var workArea = new Rectangle(0, 0, 960, 680);
        foreach (var themeMode in new[] { ThemePreference.Light, ThemePreference.Dark })
        {
            WindowsAppTheme.Select(themeMode);
            using var card = new TrayUpdatePopup(cardVersion, notes, workArea);
            using var shortCard = new TrayUpdatePopup(cardVersion, notes.Take(2).ToArray(), workArea);
            card.PrepareLayout(); shortCard.PrepareLayout();
            using var bitmap = new Bitmap(card.Width, card.Height);
            using var graphics = Graphics.FromImage(bitmap);
            Check(card.Size == shortCard.Size && workArea.Contains(card.Bounds), "update card fixed geometry " + themeMode);
            Check(card.Region is { } rounded && !rounded.IsVisible(0, 0) && rounded.IsVisible(card.Width / 2, card.Height / 2),
                "update card clipped rounded corners " + themeMode);
            Check(card.PaintCard(graphics), "overflow exposes More " + themeMode);
            graphics.Flush();
            if (!SystemInformation.HighContrast)
                Check((bitmap.GetPixel(bitmap.Width / 2, 8).R < 100) == (themeMode == ThemePreference.Dark),
                    "update card renders theme surface " + themeMode);
            Check(!shortCard.PaintCard(graphics), "short notes do not expose More " + themeMode);
        }
        foreach (var themeMode in new[] { ThemePreference.Light, ThemePreference.Dark })
        {
            WindowsAppTheme.Select(themeMode);
            const string raw = "自动使用重置卡：测试\r\nround=123 status=Ready";
            var largeArea = new Rectangle(0, 0, 1600, 1000);
            using var detail = new TrayDocumentDialog(largeArea, "已更新至 0.2.46.0", notes);
            using var diagnosticDialog = new TrayDocumentDialog(largeArea, "0.2.46.0", raw);
            detail.PrepareLayout(); diagnosticDialog.PrepareLayout();
            Check(detail.Width >= 700 && detail.Height >= 490 && diagnosticDialog.Width > detail.Width &&
                diagnosticDialog.Height > detail.Height && largeArea.Contains(diagnosticDialog.Bounds), "roomy document layouts " + themeMode);
            Check(detail.Region is { } rounded && !rounded.IsVisible(0, 0) && rounded.IsVisible(detail.Width / 2, detail.Height / 2),
                "document sheets have rounded corners " + themeMode);
            Check(detail.Document.ReadOnly && detail.Document.Text.Contains("展示更多") && detail.CopyButton is null,
                "update details preserve all notes " + themeMode);
            Check(diagnosticDialog.Document.ReadOnly && diagnosticDialog.Document.Text.Replace("\r", "") == raw.Replace("\r", "") &&
                diagnosticDialog.CopyButton?.Text == "复制全部", "diagnostics preserve exact content and clipboard affordance " + themeMode);
            if (!SystemInformation.HighContrast)
                Check((diagnosticDialog.Document.BackColor.R < 100) == (themeMode == ThemePreference.Dark), "document theme follows preference " + themeMode);
        }
        // Render the production cards for both providers without starting a tray, CLI or account.
        var sampleNow = new DateTimeOffset(2030, 1, 5, 8, 0, 0, TimeSpan.Zero);
        var usage = new AntigravityUsage(new[]
        {
            new AntigravityGroup("Gemini Models", new[]
            {
                new AntigravityBucket("5h", .84, null, sampleNow.AddHours(3)),
                new AntigravityBucket("weekly", .20, null, sampleNow.AddDays(2))
            }),
            new AntigravityGroup("Claude and GPT models", new[]
            {
                new AntigravityBucket("5h", .08, null, sampleNow.AddHours(4)),
                new AntigravityBucket("weekly", 0, null, null)
            })
        });
        foreach (var mode in new[] { ThemePreference.Light, ThemePreference.Dark })
        {
            var dark = mode == ThemePreference.Dark;
            WindowsAppTheme.Select(mode);
            var model = AntigravityHoverContent.Create(usage, sampleNow, AntigravityReadStatus.Ready, sampleNow);
            var size = new Size(HoverCardLayout.PixelWidth(1), HoverCardLayout.PixelHeight(model, 1, 680));
            using var agCard = HoverCardRenderer.Render(model, size, 1, 0, darkMode: dark, textPainter: new NativeHoverTextPainter());
            Check(agCard.Width == size.Width && agCard.Height == size.Height, "Antigravity card layout " + mode);
            Check(agCard.GetPixel(0, 0).A < 255, "Antigravity has rounded transparent corners " + mode);
            const int x = 40, firstBar = 109, secondBar = 172, thirdBar = 264;
            var blue = dark ? Color.FromArgb(93,173,255) : Color.FromArgb(36,112,212);
            Check(agCard.GetPixel(x, firstBar).ToArgb() == blue.ToArgb(), "Antigravity healthy blue " + mode);
            Check(agCard.GetPixel(x, secondBar).ToArgb() == HoverCardRenderer.ToneColor(HoverTone.Amber, true, dark).ToArgb(),
                "Antigravity warning amber " + mode);
            // 8% still fills more than x - (Shadow + Padding) logical pixels.
            Check(agCard.GetPixel(x, thirdBar).ToArgb() == HoverCardRenderer.ToneColor(HoverTone.Red, true, dark).ToArgb(),
                "Antigravity depleted red " + mode);
            var progress = new AntigravityInstallProgress(AntigravityInstallStage.Downloading, 102L * 1048576, 320L * 1048576);
            var downloading = AntigravityHoverContent.Create(null, null, AntigravityReadStatus.Installing, sampleNow, progress);
            var downloadSize = new Size(HoverCardLayout.PixelWidth(1), HoverCardLayout.PixelHeight(downloading, 1, 680));
            using var downloadCard = HoverCardRenderer.Render(downloading, downloadSize, 1, 0,
                darkMode: dark, textPainter: new NativeHoverTextPainter());
            var progressY = (int)(HoverCardLayout.Shadow + HoverCardLayout.HeaderHeight + 30 + 24);
            Check(downloadCard.GetPixel(x, progressY).ToArgb() == blue.ToArgb(), "Antigravity download progress bar " + mode);
            Check(downloadCard.GetPixel(200, progressY).ToArgb() != blue.ToArgb(), "Antigravity unfilled download progress " + mode);
            Check(downloadCard.Height == downloadSize.Height && downloading.AccessibleText.Contains("102.0 MiB"),
                "Antigravity download progress layout and accessible text " + mode);
            var old = HoverCardModel.Create(QuotaState.Initial, sampleNow, OutputSpeedView.Create(null, sampleNow, pendingWork: true));
            using var codexCard = HoverCardRenderer.Render(old,
                new Size(HoverCardLayout.PixelWidth(1), HoverCardLayout.PixelHeight(old, 1, 680)), 1, 0,
                darkMode: dark, textPainter: new NativeHoverTextPainter());
            Check(old.Antigravity is null && old.OutputSpeed is not null && codexCard.Height > 0, "Codex existing card and TPS renderer " + mode);
        }
        WindowsAppTheme.Select(ThemePreference.System);
        using var root = new TrayContextMenuStrip { Renderer = new TrayMenuRenderer(), ShowItemToolTips = true };
        var settings = new ToolStripMenuItem("设置");
        var help = new ToolStripMenuItem("帮助与诊断");
        var refresh = new ToolStripMenuItem("立即刷新");
        var source = new ToolStripMenuItem("数据来源");
        var sourceWarning = new ToolStripMenuItem("来源提示") { Visible = false };
        var theme = new ToolStripMenuItem("主题");
        var themeWarning = new ToolStripMenuItem("主题提示") { Visible = false };
        var startup = new ToolStripMenuItem("开机启动") { Checked = true, Enabled = false };
        var startupWarning = new ToolStripMenuItem("启动提示") { Visible = false };
        var autoReset = new ToolStripMenuItem("自动使用重置卡") { Checked = true, CheckOnClick = false };
        var autoUpdate = new ToolStripMenuItem("自动更新") { Checked = true, CheckOnClick = false, Enabled = false };
        var diagnostics = new ToolStripMenuItem("查看连接诊断…");
        var latest = new ToolStripMenuItem("上次重置原文") { Visible = false };
        var forecast = new ToolStripMenuItem("预计重置原文") { Enabled = false };
        var about = new ToolStripMenuItem("关于 / 许可");
        var check = new ToolStripMenuItem("检查更新") { Enabled = false };
        var exit = new ToolStripMenuItem("退出");
        source.DropDown = new TraySubmenuStrip(root);
        theme.DropDown = new TraySubmenuStrip(root);
        var autoSource = new ToolStripMenuItem("自动") { Checked = true };
        var darkTheme = new ToolStripMenuItem("深色") { Checked = true };
        source.DropDownItems.Add(autoSource);
        theme.DropDownItems.Add(darkTheme);
        var actions = new Dictionary<ToolStripMenuItem, int>();
        foreach (var item in new[] { refresh, autoReset, autoUpdate, diagnostics, latest, forecast, about, check, exit, autoSource, darkTheme })
        {
            actions.Add(item, 0);
            item.Click += (_, _) => actions[item]++;
        }
        TrayMenuLayout.Compose(root, settings, help, refresh, source, sourceWarning, theme, themeWarning,
            startup, startupWarning, autoReset, autoUpdate, diagnostics, latest, forecast, about, check, exit);
        Check(root.Items.Count == 6 && root.Items.OfType<ToolStripMenuItem>().Count() == 5, "five top-level items and one separator");
        Check(root.Items.Cast<ToolStripItem>().SequenceEqual(new ToolStripItem[] { refresh, settings, help, check, root.Items[4], exit }) &&
            root.Items[4] is ToolStripSeparator, "root order is refresh settings help check separator exit");
        Check(settings.DropDownItems.Cast<ToolStripItem>().SequenceEqual(new ToolStripItem[]
            { source, sourceWarning, theme, themeWarning, startup, startupWarning, autoReset, autoUpdate }), "settings retain each original item");
        Check(help.DropDownItems.Cast<ToolStripItem>().SequenceEqual(new ToolStripItem[] { diagnostics, latest, forecast, about }), "help retains all diagnostics and optional links");
        Check(!latest.Available && !sourceWarning.Available && !themeWarning.Available && !startupWarning.Available, "optional absent rows remain hidden");
        Check(!forecast.Enabled && !startup.Enabled && startup.Checked, "disabled link and startup check remain unchanged");
        Check(!autoUpdate.Enabled && !check.Enabled, "updater busy/commit disabled state survives moving live items");
        autoUpdate.Enabled = true; check.Enabled = true;
        Check(autoReset.Checked && autoUpdate.Checked && !autoReset.CheckOnClick && !autoUpdate.CheckOnClick, "toggle state stays controller-owned");
        foreach (var group in new[] { settings, help, source, theme })
        {
            Check(group.DropDown is TraySubmenuStrip, group.Text + " uses native themed submenu");
            var dropDown = (ToolStripDropDownMenu)group.DropDown;
            Check(ReferenceEquals(dropDown.Renderer, root.Renderer) && dropDown.ShowCheckMargin && !dropDown.ShowImageMargin && dropDown.ShowItemToolTips,
                group.Text + " preserves renderer checks and tooltip support");
            Check(dropDown.AutoClose, group.Text + " retains native dismissal");
        }
        Check(source.Owner == settings.DropDown && theme.Owner == settings.DropDown, "nested choices attach to Settings");
        Check(autoSource.Owner == source.DropDown && autoSource.Checked, "source policy selection survives nesting");
        Check(darkTheme.Owner == theme.DropDown && darkTheme.Checked, "theme selection survives nesting");
        foreach (var item in new[] { refresh, autoReset, autoUpdate, diagnostics, about, check, exit, autoSource, darkTheme })
        {
            item.PerformClick();
            Check(actions[item] == 1, item.Text + " original action fires exactly once");
        }
        Check(autoReset.Checked && autoUpdate.Checked, "clicks do not silently toggle before controller approval");
        forecast.PerformClick();
        Check(actions[forecast] == 0, "disabled forecast does not invoke its action");
        latest.Visible = true; latest.PerformClick();
        Check(latest.Available && actions[latest] == 1, "new valid latest link becomes reachable");
        var drops = new[] { settings.DropDown, help.DropDown, source.DropDown, theme.DropDown };
        root.Dispose();
        Check(drops.All(dropDown => dropDown.IsDisposed), "root disposal releases every explicit submenu");
        var directory = Path.Combine(Path.GetTempPath(), "cqt-menu-preference-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "auto-reset.json");
            var store = new AutoResetPreferenceStore(path);
            Check(store.Load().Enabled && !File.Exists(path), "net48 missing preference defaults on without writing");
            foreach (var enabled in new[] { false, true, false })
            {
                Check(store.Save(enabled).Status == AutoResetPreferenceStatus.Saved, "net48 explicit choice saves atomically");
                Check(store.Load().Enabled == enabled, "net48 saved choice survives load");
            }
            File.WriteAllText(path, "corrupt");
            Check(!store.Load().Enabled && store.Load().Status == AutoResetPreferenceStatus.Invalid, "net48 corrupt preference fails closed");
            var blocked = new AutoResetPreferenceStore(Path.Combine(path, "auto-reset.json")).Load();
            Check(!blocked.Enabled && blocked.Status == AutoResetPreferenceStatus.ReadFailed, "net48 blocked ancestor fails closed");
        }
        finally { Directory.Delete(directory, true); }
        Console.WriteLine($"{count} native menu/preference assertions passed.");
        return 0;
    }
}
