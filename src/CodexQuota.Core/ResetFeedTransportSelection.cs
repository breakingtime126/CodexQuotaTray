using System.Diagnostics;
using System.Net.Http;

namespace CodexQuota.Core;

public enum ResetFeedTransportReason { Unknown, SuitablePowerShell, MissingPowerShell, PowerShellTooOld, PowerShellUnverified, PlatformUnsupported }
internal sealed record ResetFeedTransportDecision(ResetFeedTransport Transport, ResetFeedTransportReason Reason);

internal static class ResetFeedTransportSelection
{
    public static ResetFeedTransportDecision Detect() => Detect(Environment.OSVersion.Platform == PlatformID.Win32NT,
        () => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe"), ReadVersion);

    internal static ResetFeedTransportDecision Detect(bool windows, Func<string> candidate, Func<string, Version?> version)
    {
        ResetFeedTransportDecision PowerShell(ResetFeedTransportReason reason) => new(ResetFeedTransport.PowerShell7Json, reason);
        ResetFeedTransportDecision Curl(ResetFeedTransportReason reason) => new(ResetFeedTransport.WindowsCurl, reason);
        if (!windows) return PowerShell(ResetFeedTransportReason.PlatformUnsupported);
        try
        {
            var path = candidate();
            if (!Path.IsPathRooted(path)) return PowerShell(ResetFeedTransportReason.PowerShellUnverified);
            var installed = version(path);
            if (installed is null || installed.Major <= 0) return PowerShell(ResetFeedTransportReason.PowerShellUnverified);
            return installed < new Version(7, 5) ? Curl(ResetFeedTransportReason.PowerShellTooOld) : PowerShell(ResetFeedTransportReason.SuitablePowerShell);
        }
        catch (FileNotFoundException) { return Curl(ResetFeedTransportReason.MissingPowerShell); }
        catch (DirectoryNotFoundException) { return Curl(ResetFeedTransportReason.MissingPowerShell); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return PowerShell(ResetFeedTransportReason.PowerShellUnverified); }
    }

    private static Version? ReadVersion(string path)
    {
        // File.Exists silently converts access denial to false. Distinguish absence from denial.
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return null;
        var info = FileVersionInfo.GetVersionInfo(path);
        var file = info.FileMajorPart > 0 ? new Version(info.FileMajorPart, info.FileMinorPart) : null;
        var product = info.ProductMajorPart > 0 ? new Version(info.ProductMajorPart, info.ProductMinorPart) : null;
        if (file is not null && product is not null && file != product) return null;
        return file ?? product;
    }
}

/// <summary>Selection is made once, prior to network I/O, off the UI thread. No runtime retry via another executable.</summary>
internal sealed class ResetFeedSelectedHandler : HttpMessageHandler
{
    private readonly Lazy<ResetFeedTransportDecision> _decision;
    private readonly HttpMessageInvoker _powerShell, _curl;
    public ResetFeedSelectedHandler(Lazy<ResetFeedTransportDecision> decision, HttpMessageHandler powerShell, HttpMessageHandler curl)
    { _decision = decision; _powerShell = new(powerShell); _curl = new(curl); }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var decision = await Task.Run(() => _decision.Value, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return await (decision.Transport == ResetFeedTransport.WindowsCurl ? _curl : _powerShell).SendAsync(request, token).ConfigureAwait(false);
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) { _powerShell.Dispose(); _curl.Dispose(); }
        base.Dispose(disposing);
    }
}
