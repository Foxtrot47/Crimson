using System;

namespace Crimson.Providers.Ubisoft;

/// <summary>
/// Only Ubisoft's own storefront may be opened as a store page: <see cref="UbisoftLibrary.GetStorePageUri"/>
/// forwards a URL the Ubisoft Connect GraphQL gateway reported, and the embedded store page checks any
/// caller-supplied destination before navigating to it.
/// </summary>
public static class UbisoftStorePolicy
{
    public static bool IsAllowedStoreUri(Uri uri) =>
        uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 &&
        (string.Equals(uri.Host, "store.ubisoft.com", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(uri.Host, "store.ubi.com", StringComparison.OrdinalIgnoreCase));
}
