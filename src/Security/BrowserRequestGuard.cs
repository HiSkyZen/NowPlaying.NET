namespace NowPlaying.NET.Security;

internal static class BrowserRequestGuard
{
    public static bool IsTrusted(HttpContext context, out string rejectionReason)
    {
        var fetchSite = context.Request.Headers["Sec-Fetch-Site"].ToString();
        if (string.Equals(fetchSite, "cross-site", StringComparison.OrdinalIgnoreCase))
        {
            rejectionReason = "cross-site browser request";
            return false;
        }

        var origin = context.Request.Headers["Origin"].ToString();
        if (string.IsNullOrWhiteSpace(origin))
        {
            // Native clients such as NSURLSession generally do not send Origin.
            rejectionReason = string.Empty;
            return true;
        }

        if (string.Equals(origin, "null", StringComparison.OrdinalIgnoreCase)
            || !Uri.TryCreate(origin, UriKind.Absolute, out var originUri)
            || (!string.Equals(originUri.Scheme, "http", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(originUri.Scheme, "https", StringComparison.OrdinalIgnoreCase)))
        {
            rejectionReason = "invalid browser origin";
            return false;
        }

        var requestPort = context.Request.Host.Port
            ?? (string.Equals(context.Request.Scheme, "https", StringComparison.OrdinalIgnoreCase) ? 443 : 80);
        var originPort = originUri.IsDefaultPort
            ? (string.Equals(originUri.Scheme, "https", StringComparison.OrdinalIgnoreCase) ? 443 : 80)
            : originUri.Port;

        var trusted = string.Equals(originUri.Scheme, context.Request.Scheme, StringComparison.OrdinalIgnoreCase)
                      && string.Equals(originUri.Host, context.Request.Host.Host, StringComparison.OrdinalIgnoreCase)
                      && originPort == requestPort;

        rejectionReason = trusted ? string.Empty : "browser origin does not match the requested host";
        return trusted;
    }
}
