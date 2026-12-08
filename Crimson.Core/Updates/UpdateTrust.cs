using System;

namespace Crimson.Updates;

/// <summary>Updates may only come from GitHub over HTTPS, including its release asset CDN.</summary>
internal static class UpdateTrust
{
#if DEBUG
    /// <summary>Debug builds set this to point the updater at a local fake release server.</summary>
    public static bool AllowLoopback { get; set; }
#else
    public static bool AllowLoopback => false;
#endif

    public static bool IsTrusted(Uri? uri)
    {
        if (uri is not { IsAbsoluteUri: true }) return false;
        if (AllowLoopback && uri.IsLoopback && uri.Scheme is ("http" or "https") && string.IsNullOrEmpty(uri.UserInfo)) return true;
        if (uri.Scheme != Uri.UriSchemeHttps) return false;
        if (!uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        var host = uri.IdnHost;
        return host is "github.com" or "api.github.com" ||
            host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }
}
