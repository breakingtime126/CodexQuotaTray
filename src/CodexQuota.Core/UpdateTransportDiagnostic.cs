using System.Globalization;

namespace CodexQuota.Core;

public enum UpdateTransport { Unknown, PowerShell7, WindowsPowerShell51, WindowsCurl }
public enum UpdateTransportFailure { Unknown, Http, AccessDenied, Dns, Tls, Timeout, Network, Proxy, InvalidResponse, Process, FileAccess }
public enum UpdateTransportStage { Unknown, Setup, Request, Headers, Body, Write }

/// <summary>Fixed labels and numeric codes only. Never includes URLs, paths or raw process output.</summary>
public sealed record UpdateTransportDiagnostic(UpdateTransport Transport, UpdateTransportStage Stage,
    UpdateTransportFailure Failure, int? HttpStatus = null, int? NativeCode = null, int? ChildExit = null)
{
    public override string ToString() => $"transport={Transport} stage={Stage} failure={Failure} http={Number(HttpStatus)} code={Number(NativeCode)} childExit={Number(ChildExit)}";
    private static string Number(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "None";

    internal static UpdateTransportDiagnostic FromPowerShell(UpdateTransport transport, string output, int exit)
    {
        // Exactly one short protocol record, not raw stderr or PowerShell error messages.
        var fields = output.Trim().Split(' ');
        if (fields.Length == 5 && fields[0] == "CQT_UPDATE_DIAG_V1" &&
            Enum.TryParse<UpdateTransportStage>(fields[1], false, out var stage) && Enum.IsDefined(typeof(UpdateTransportStage), stage) &&
            Enum.TryParse<UpdateTransportFailure>(fields[2], false, out var failure) && Enum.IsDefined(typeof(UpdateTransportFailure), failure) &&
            int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var status) && (status == 0 || status is >= 100 and <= 599) &&
            int.TryParse(fields[4], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var native))
            return new(transport, stage, failure, status == 0 ? null : status, native == 0 ? null : native, exit);
        return new(transport, UpdateTransportStage.Unknown, UpdateTransportFailure.Process, ChildExit: exit);
    }
}

public sealed class UpdateTransportException : IOException
{
    public UpdateTransportDiagnostic Diagnostic { get; }
    public UpdateTransportException(UpdateTransportDiagnostic diagnostic) :
        base("更新下载未完成；" + diagnostic.ToString()) { Diagnostic = diagnostic; }
}
