using System;

namespace Crimson.Providers.Ea;

public sealed class EaContentPolicy : IProviderContentPolicy
{
    public string ProviderId => EaLauncherProvider.ProviderId;
    public Uri RequireArtworkUri(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && Secure(uri) &&
        (Domain(uri, "ea.com") || Domain(uri, "origin.com") || Domain(uri, "eaassets-a.akamaihd.net"))
            ? uri : throw new InvalidOperationException("Untrusted EA artwork destination.");

    internal static bool IsDownloadUri(Uri uri) => Secure(uri) &&
        (Domain(uri, "ea.com") || Domain(uri, "origin.com") || Domain(uri, "origin-a.akamaihd.net") ||
         Domain(uri, "origin-a.akamaihd.net.edgesuite.net"));

    /// <summary>Signed cloud save objects live in S3.</summary>
    internal static bool IsCloudStorageUri(Uri uri) => Secure(uri) && Domain(uri, "amazonaws.com");

    public static bool IsStoreUri(Uri uri) => Secure(uri) && (Domain(uri, "ea.com") || Domain(uri, "origin.com"));
    private static bool Secure(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo);
    private static bool Domain(Uri uri, string host) => uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase) ||
        uri.Host.EndsWith("." + host, StringComparison.OrdinalIgnoreCase);
}
