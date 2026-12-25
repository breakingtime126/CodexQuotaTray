using System.Globalization;

namespace CodexQuota.Core;

public enum TrayPinPlacement { Unknown, Visible, Folded }
public enum TrayPinDecision { Wait, Skip, Attempt }

/// <summary>Stable provider identities and a narrow command contract. No arbitrary target or path can be supplied.</summary>
public static class TrayPinPolicy
{
    public static readonly Guid Codex = new("c0da730b-8089-4679-9ce1-e44b70296f4b");
    public static readonly Guid Antigravity = new("21383da8-cae7-4763-9522-74f2d4d63eaf");
    public static bool IsKnown(Guid guid) => guid == Codex || guid == Antigravity;
    public const string HelperArgument = "--tray-pin-settings";
    public static string ToggleId(Guid guid) => guid.ToString("B").ToUpperInvariant() + "_ToggleSwitch";

    public static TrayPinDecision Decide(bool supported, bool checkedVersion, TrayPinPlacement placement, bool finalCheck)
    {
        if (!supported || checkedVersion) return TrayPinDecision.Skip;
        return placement switch
        {
            TrayPinPlacement.Folded => TrayPinDecision.Attempt,
            TrayPinPlacement.Visible when finalCheck => TrayPinDecision.Skip,
            _ => TrayPinDecision.Wait
        };
    }

    public static string Arguments(int parent, IReadOnlyList<TrayPinTarget> targets)
        => HelperArgument + " " + parent.ToString(CultureInfo.InvariantCulture) + " " +
            string.Join(" ", targets.Select(t => t.Window.ToString(CultureInfo.InvariantCulture) + " " + t.Guid.ToString("D")));

    public static bool TryParse(string[] args, out int parent, out TrayPinTarget[] targets)
    {
        parent = 0; targets = Array.Empty<TrayPinTarget>();
        if (args.Length is not (4 or 6) || args[0] != HelperArgument ||
            !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out parent) || parent <= 0) return false;
        var result = new List<TrayPinTarget>(2);
        for (var i = 2; i < args.Length; i += 2)
        {
            if (!long.TryParse(args[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var window) || window == 0 ||
                !Guid.TryParseExact(args[i + 1], "D", out var guid) || !IsKnown(guid) ||
                result.Any(t => t.Guid == guid || t.Window == window)) return false;
            result.Add(new TrayPinTarget(window, guid));
        }
        targets = result.ToArray(); return true;
    }
}
public readonly record struct TrayPinTarget(long Window, Guid Guid);
