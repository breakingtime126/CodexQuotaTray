using System.Net;
using System.Net.Http;

namespace CodexQuota.Core;

internal enum TrustedSystemCurlFailure
{
    None, UnsafePath, ProxyCredentialsPresent, ProxyRouteUnsupported, ProxyInspectionFailed, EnvironmentUnsupported
}

internal sealed class TrustedSystemCurlException(TrustedSystemCurlFailure failure) : IOException("System curl is unavailable or unsafe.")
{
    public TrustedSystemCurlFailure Failure { get; } = failure;
}

/// <summary>Fixed inbox curl and anonymous route validation shared by public reads and signed updates.</summary>
internal static class TrustedSystemCurl
{
    // First argument disables .curlrc. No redirect, auth, alternate protocol, TLS or proxy overrides.
    // The Schannel controls prevent automatic user-certificate selection even on older supported builds.
    public static List<string> BaseArguments() => new()
    {
        "-q", "--silent", "--show-error", "--globoff", "--no-location", "--max-redirs", "0",
        "--proto", "=https", "--proto-redir", "=https", "--no-netrc",
        "--no-ssl-auto-client-cert", "--no-proxy-ssl-auto-client-cert", "--suppress-connect-headers"
    };

    public static string? Resolve()
    {
        if (Environment.OSVersion.Platform != PlatformID.Win32NT) return null;
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        if (!Path.IsPathRooted(system)) throw new TrustedSystemCurlException(TrustedSystemCurlFailure.UnsafePath);
        try
        {
            RejectReparseAncestors(system);
            var path = Path.Combine(system, "curl.exe");
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new TrustedSystemCurlException(TrustedSystemCurlFailure.UnsafePath);
            return path;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { throw new TrustedSystemCurlException(TrustedSystemCurlFailure.UnsafePath); }
    }

    private static void RejectReparseAncestors(string path)
    {
        for (string? current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new TrustedSystemCurlException(TrustedSystemCurlFailure.UnsafePath);
    }

    // Windows curl consumes proxy environment variables, not arbitrary OS PAC/WinHTTP rules.
    // Only proceed if the existing effective/system route exactly equals the route curl will use.
    // Do not set --proxy, --noproxy, certificate or environment overrides. Unknown routes fail closed.
    public static TrustedSystemCurlFailure ValidateProxy(Uri destination)
    {
        try
        {
#pragma warning disable SYSLIB0014 // Inspect proxy configuration only, no WebRequest network operation.
            var system = WebRequest.GetSystemWebProxy();
#if NETFRAMEWORK
            var effective = WebRequest.DefaultWebProxy;
#else
            var effective = HttpClient.DefaultProxy;
#endif
#pragma warning restore SYSLIB0014
            return ValidateProxy(destination, system, effective, Environment.GetEnvironmentVariable);
        }
        catch (Exception) { return TrustedSystemCurlFailure.ProxyInspectionFailed; }
    }

    internal static TrustedSystemCurlFailure ValidateProxy(Uri destination, IWebProxy? system, IWebProxy? effective,
        Func<string, string?> readEnvironment)
    {
        try
        {
            if (!destination.IsAbsoluteUri || destination.Scheme != Uri.UriSchemeHttps || destination.UserInfo.Length != 0)
                return TrustedSystemCurlFailure.ProxyRouteUnsupported;
            // Refuse ambient TLS logging/custom trust/backend instructions rather than alter them.
            foreach (var name in new[] { "SSLKEYLOGFILE", "QLOGDIR", "CURL_SSL_BACKEND", "CURL_CA_BUNDLE", "SSL_CERT_FILE", "SSL_CERT_DIR" })
                if (!string.IsNullOrWhiteSpace(readEnvironment(name))) return TrustedSystemCurlFailure.EnvironmentUnsupported;
            if (system?.Credentials is not null || effective?.Credentials is not null)
                return TrustedSystemCurlFailure.ProxyCredentialsPresent;
            string? GetEnv(string name)
            {
                var value = readEnvironment(name.ToLowerInvariant());
                return string.IsNullOrEmpty(value) ? readEnvironment(name) : value;
            }
            // Credentials in any inherited HTTP proxy URI are never sent by this operation.
            var https = GetEnv("HTTPS_PROXY");
            var all = GetEnv("ALL_PROXY");
            foreach (var candidate in new[] { GetEnv("HTTP_PROXY"), https, all })
                if (!string.IsNullOrWhiteSpace(candidate) && candidate!.IndexOf('@') >= 0)
                    return TrustedSystemCurlFailure.ProxyCredentialsPresent;
            var proxyText = string.IsNullOrEmpty(https) ? all : https;
            Uri? curlRoute = null;
            if (!string.IsNullOrEmpty(proxyText))
            {
                if (!TryParseProxy(proxyText!, out curlRoute)) return TrustedSystemCurlFailure.ProxyRouteUnsupported;
                var bypass = GetEnv("NO_PROXY");
                if (!string.IsNullOrWhiteSpace(bypass))
                {
                    foreach (var item in bypass!.Split(','))
                    {
                        var token = item.Trim();
                        if (token.Length == 0) continue;
                        if (token == "*") { curlRoute = null; continue; }
                        if (token.StartsWith(".", StringComparison.Ordinal)) token = token.Substring(1);
                        // Support ordinary domain/host tokens. Unknown patterns or CIDR are not guessed.
                        if (token.Length == 0 || token.Any(c => !(char.IsLetterOrDigit(c) || c is '-' or '.')))
                            return TrustedSystemCurlFailure.ProxyRouteUnsupported;
                        if (destination.IdnHost.Equals(token, StringComparison.OrdinalIgnoreCase) ||
                            destination.IdnHost.EndsWith("." + token, StringComparison.OrdinalIgnoreCase)) curlRoute = null;
                    }
                }
            }
            if (!TrySystemRoute(system, destination, out var systemRoute) || !TrySystemRoute(effective, destination, out var effectiveRoute))
                return TrustedSystemCurlFailure.ProxyRouteUnsupported;
            return Same(curlRoute, systemRoute) && Same(curlRoute, effectiveRoute)
                ? TrustedSystemCurlFailure.None : TrustedSystemCurlFailure.ProxyRouteUnsupported;
        }
        catch (Exception) { return TrustedSystemCurlFailure.ProxyInspectionFailed; }
    }

    private static bool TryParseProxy(string value, out Uri? uri)
    {
        uri = null;
        if (value.Length > 2048 || value.Any(char.IsWhiteSpace) || value.Contains("%") || value.Contains("\\")) return false;
        var raw = value.Contains("://") ? value : "http://" + value;
        var authority = raw.Substring(raw.IndexOf("://", StringComparison.Ordinal) + 3).TrimEnd('/');
        var port = authority.Substring(authority.LastIndexOf(':') + 1);
        // curl's implicit proxy-port rules are not the same as Uri's. Require explicit port.
        if (!int.TryParse(port, out var number) || number is < 1 or > 65535 || authority.IndexOf(':') < 0 ||
            !Uri.TryCreate(raw, UriKind.Absolute, out var parsed) || !IsAnonymousProxy(parsed)) return false;
        uri = parsed;
        return true;
    }

    private static bool TrySystemRoute(IWebProxy? proxy, Uri destination, out Uri? route)
    {
        route = null;
        if (proxy is null) return true;
        var resolved = proxy.GetProxy(destination);
        var bypassed = proxy.IsBypassed(destination);
        if (bypassed) return resolved is null || resolved == destination;
        if (resolved is null || resolved == destination || !IsAnonymousProxy(resolved)) return false;
        route = resolved;
        return true;
    }

    private static bool IsAnonymousProxy(Uri uri) => uri.IsAbsoluteUri && uri.Scheme is "http" or "https" &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.AbsolutePath == "/";
    private static bool Same(Uri? left, Uri? right) => left is null || right is null ? left is null && right is null :
        left.Scheme == right.Scheme && left.IdnHost.Equals(right.IdnHost, StringComparison.OrdinalIgnoreCase) && left.Port == right.Port;
}
