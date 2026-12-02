namespace CodexQuota.Core;

public sealed record UpdateNote(string Heading, string Detail);

/// <summary>Optional UI hint; it does not participate in the updater rollback handshake.</summary>
public sealed class UpdateNotice
{
    public static readonly TimeSpan Duration = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan ConfirmationWait = TimeSpan.FromSeconds(8);
    public const int PreviewLimit = 3;
    private bool _shown;

    public bool TryTake(string? status, Version version, TimeSpan elapsed)
    {
        if (_shown || elapsed >= ConfirmationWait || status != SuccessStatus(version)) return false;
        _shown = true;
        return true;
    }

    public static string SuccessStatus(Version version) => "更新成功 " + version;

    public static UpdateNote[] Parse(string? notes)
    {
        var result = new List<UpdateNote>();
        foreach (var row in (notes ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = row.Split('|');
            if (parts.Length != 2) continue;
            var heading = parts[0].Trim();
            var detail = parts[1].Trim();
            if (heading.Length is < 1 or > 14 || detail.Length is < 1 or > 240 ||
                heading.Any(char.IsControl) || detail.Any(char.IsControl)) continue;
            result.Add(new(heading, detail));
            if (result.Count == 30) break;
        }
        return result.ToArray();
    }

    public static bool HasMore(int available, bool textClipped) => available > PreviewLimit || textClipped;
}
