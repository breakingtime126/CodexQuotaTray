using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CodexQuota.Core;

namespace CodexQuota.Tray;

internal sealed class UpdateHealth : IDisposable
{
    private readonly System.Windows.Forms.Timer? _timer;
    private TrayUpdatePopup? _popup;
    internal UpdateHealth(TrayContext context, string? directory, string? nonce)
    {
        // Constructed with a nonce only after Program has validated the signed update launch.
        if (directory is null || nonce is null) return;
        var gate = new UpdateNotice();
        var elapsed = new Stopwatch();
        var version = typeof(UpdateHealth).Assembly.GetName().Version!;
        _timer = new System.Windows.Forms.Timer { Interval = 250 };
        _timer.Tick += (_, _) =>
        {
            if (!elapsed.IsRunning)
            {
                if (!context.IsTrayReady) return;
                try { UpdateTransaction.WriteNew(Path.Combine(directory, "healthy"), Encoding.UTF8.GetBytes(nonce)); }
                catch { _timer.Stop(); return; /* Helper handles missing health and rolls back. */ }
                elapsed.Start();
                return;
            }

            if (elapsed.Elapsed >= UpdateNotice.ConfirmationWait) { _timer.Stop(); return; }
            string status;
            try { status = Encoding.UTF8.GetString(UpdateTransaction.ReadBounded(Path.Combine(directory, "status.txt"), 256)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }
            if (!gate.TryTake(status, version, elapsed.Elapsed)) return;
            _timer.Stop();
            try
            {
                using var resource = typeof(UpdateHealth).Assembly.GetManifestResourceStream("CodexQuotaTray.ReleaseNotes");
                using var reader = resource is null ? null : new StreamReader(resource, Encoding.UTF8);
                var notes = UpdateNotice.Parse(reader?.ReadToEnd());
                _popup = new TrayUpdatePopup(version, notes, context.UpdateWorkArea);
                _popup.ShowForUpdate();
            }
            catch { _popup?.Dispose(); _popup = null; /* Cosmetic failure never affects the installed release. */ }
        };
        _timer.Start();
    }
    internal static bool Validate(string directory, string nonce)
    {
        try
        {
            directory = Path.GetFullPath(directory); UpdateTransaction.NoLinks(directory);
            var name = Path.GetFileName(directory);
            if (!name.StartsWith(UpdateTransaction.Prefix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(name.Substring(UpdateTransaction.Prefix.Length), "N", out _) ||
                !Guid.TryParseExact(nonce, "N", out _)) return false;
            var request = JsonSerializer.Deserialize<UpdateRequest>(UpdateTransaction.ReadBounded(Path.Combine(directory, "request.json"), 8192));
            if (request is null || request.Nonce != nonce) return false;
            var executable = Path.GetFullPath(Application.ExecutablePath);
            if (!string.Equals(executable, Path.Combine(Path.GetDirectoryName(directory)!, request.TargetName), StringComparison.OrdinalIgnoreCase)) return false;
            var manifest = UpdateManifest.ParseAndVerify(UpdateTransaction.ReadBounded(Path.Combine(directory, "update.json"), 32768), UpdateTrust.PublicKey, DateTimeOffset.UtcNow);
            manifest.VerifyFile(executable);
            return true;
        }
        catch { return false; }
    }
    public void Dispose() { _timer?.Stop(); _timer?.Dispose(); _popup?.Dispose(); }
}
