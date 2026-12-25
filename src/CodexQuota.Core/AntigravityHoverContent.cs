using System.Globalization;

namespace CodexQuota.Core;

public sealed record AntigravityHoverBucket(string Label, string Value, double? Fraction, string Reset, string Relative, bool Stale);
public sealed record AntigravityHoverGroup(string Name, IReadOnlyList<AntigravityHoverBucket> Buckets);
public sealed record AntigravityHoverContent(IReadOnlyList<AntigravityHoverGroup> Groups, AntigravityInstallProgress? Install = null)
{
    public static HoverCardModel Create(AntigravityUsage? usage, DateTimeOffset? lastSuccess,
        AntigravityReadStatus status, DateTimeOffset now, AntigravityInstallProgress? install = null)
    {
        var stale = status != AntigravityReadStatus.Ready || lastSuccess is null || now - lastSuccess >= TimeSpan.FromMinutes(10);
        var groups = (usage?.Groups ?? Array.Empty<AntigravityGroup>()).Select(group =>
            new AntigravityHoverGroup(group.Name switch { "Gemini Models" => "Gemini", "Claude and GPT models" => "Claude / GPT", _ => group.Name },
            group.Buckets.Select(bucket =>
            {
                var at = bucket.ResetsAt?.ToLocalTime();
                var reset = at?.ToString(at.Value.Year == now.ToLocalTime().Year ? "M月dd日 HH:mm" : "yyyy/M/dd HH:mm", CultureInfo.InvariantCulture) ?? "时间未知";
                var expired = bucket.ResetsAt is { } due && due <= now;
                var relative = bucket.ResetsAt is { } target ? expired ? "重置时刻已过" : HoverCardModel.RelativeDuration(target, now) + "后重置" : "";
                return new AntigravityHoverBucket(bucket.Label, bucket.Display, bucket.RemainingFraction, reset, relative, stale || expired);
            }).ToArray())).ToArray();
        var message = install?.Message ?? AntigravityReadResult.Explain(status);
        if (message.Length == 0 && (stale || usage?.IsExpired(now) == true)) message = "数据过期，等待刷新";
        var refresh = lastSuccess?.ToLocalTime();
        var refreshed = refresh?.ToString(refresh.Value.Date == now.ToLocalTime().Date ? "HH:mm" :
            refresh.Value.Year == now.ToLocalTime().Year ? "M/dd HH:mm" : "yyyy/M/dd HH:mm", CultureInfo.InvariantCulture) ?? "";
        var accessible = "Google Antigravity 额度\n" + string.Join("\n", groups.Select(group =>
            group.Name + "\n" + string.Join("\n", group.Buckets.Select(bucket =>
                bucket.Label + " " + bucket.Value + " " + bucket.Relative + " " + bucket.Reset + (bucket.Stale ? "（上次数据）" : ""))))) +
            "\n" + message + (install?.Detail is { Length: > 0 } detail ? "\n" + detail : "") + "\n" + (refreshed.Length > 0 ? "更新于 " + refreshed : "尚未更新");
        var header = new HoverQuota("周额度", usage?.TrayPercent, "", stale, HoverTone.Neutral);
        return new(Array.Empty<HoverQuota>(), header, "", Array.Empty<HoverTicket>(), "", false, message, refreshed, accessible)
            { Antigravity = new(groups, install), QuotaRefresh = refreshed };
    }
}
