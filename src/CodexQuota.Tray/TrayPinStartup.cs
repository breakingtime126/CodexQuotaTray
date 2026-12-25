using System.Reflection;
using Microsoft.Win32;
using CodexQuota.Core;

namespace CodexQuota.Tray;

/// <summary>One bounded first-run/update check for both icons. A normal restart never reopens Settings for an already checked version.</summary>
internal static class TrayPinStartup
{
    private const string Settings = @"Software\CodexQuotaTray\TrayVisibility";
    private static readonly string Version = Assembly.GetExecutingAssembly().GetName().Version!.ToString(4);

    public static async Task<TrayVisibilityResult> RunAsync(Func<TrayPinTarget?[]> getTargets, CancellationToken token)
    {
        if (!TrayVisibilityNative.IsSupportedWindows10()) return new(TrayVisibilityStatus.UnsupportedPlatform);
        var lastResult = new TrayVisibilityResult(TrayVisibilityStatus.VersionAlreadyChecked);
        // Newly registered Explorer icons can be temporarily visible. Recheck once after settling,
        // without opening Settings for any icon that is already outside the overflow.
        var delays = new[] { 1800, 10000, 45000 };
        for (var pass = 0; pass < delays.Length; pass++)
        {
            await Task.Delay(delays[pass], token);
            var final = pass == delays.Length - 1;
            var targets = getTargets().Where(t => t.HasValue).Select(t => t!.Value).ToArray();
            var pending = targets.Where(t => !Checked(t.Guid)).ToArray();
            if (pending.Length == 0)
            {
                if (targets.Length == 2 || final) return lastResult;
                continue;
            }
            var positions = await Task.Run(() => pending.Select(t => (Target: t, Placement: TrayPinPlacementProbe.Get(t.Guid))).ToArray(), token);
            // If two unchecked icons exist and one may be in Explorer's temporary
            // 45-second visible phase, settle once and batch both in one Settings visit.
            if (!final && positions.Length == 2 &&
                positions.Any(p => p.Placement == TrayPinPlacement.Folded) &&
                positions.Any(p => p.Placement != TrayPinPlacement.Folded)) continue;
            var folded = new List<TrayPinTarget>(2);
            foreach (var (target, placement) in positions)
            {
                var decision = TrayPinPolicy.Decide(true, Checked(target.Guid), placement, final);
                if (decision == TrayPinDecision.Attempt && Claim(target.Guid)) folded.Add(target);
                else if (decision == TrayPinDecision.Skip && placement == TrayPinPlacement.Visible && Claim(target.Guid))
                {
                    if (lastResult.Status == TrayVisibilityStatus.VersionAlreadyChecked) lastResult = new(TrayVisibilityStatus.AlreadyVisible);
                }
            }
            if (folded.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                lastResult = await TrayVisibilityClient.TryPinAsync(folded, token);
                if (lastResult.Status == TrayVisibilityStatus.CleanupUnconfirmed) return lastResult;
            }
            else if (final && positions.Any(p => p.Placement == TrayPinPlacement.Unknown) &&
                lastResult.Status == TrayVisibilityStatus.VersionAlreadyChecked)
                lastResult = new(TrayVisibilityStatus.PinNotVerified);
        }
        return lastResult;
    }

    private static string Key(Guid guid) => guid.ToString("N");
    private static bool Checked(Guid guid)
    {
        try
        {
            using var settings = Registry.CurrentUser.OpenSubKey(Settings);
            return string.Equals(settings?.GetValue(Key(guid)) as string, Version, StringComparison.Ordinal);
        }
        catch (Exception) { return true; } // No reliable once-per-version state: do not alter Windows.
    }
    private static bool Claim(Guid guid)
    {
        if (!TrayPinPolicy.IsKnown(guid)) return false;
        try
        {
            using var settings = Registry.CurrentUser.CreateSubKey(Settings);
            if (settings is null || string.Equals(settings.GetValue(Key(guid)) as string, Version, StringComparison.Ordinal)) return false;
            settings.SetValue(Key(guid), Version, RegistryValueKind.String);
            return string.Equals(settings.GetValue(Key(guid)) as string, Version, StringComparison.Ordinal);
        }
        catch (Exception) { return false; }
    }
}
