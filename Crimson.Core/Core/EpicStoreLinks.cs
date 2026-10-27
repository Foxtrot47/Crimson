using System;
using System.Linq;
using Crimson.Models;

namespace Crimson.Core;

public static class EpicStoreLinks
{
    private static readonly Uri StoreUri = new("https://store.epicgames.com/");

    public static Uri? ForGame(Game? game)
    {
        if (game is null) return null;
        var slug = game.Metadata?.CustomAttributes?.ComEpicgamesAppProductSlug?.Value?.Trim().Trim('/');
        if (slug?.EndsWith("/home", StringComparison.OrdinalIgnoreCase) == true)
            slug = slug[..^5];
        if (IsProductSlug(slug)) return CreateProductUri(slug!);
        return string.IsNullOrWhiteSpace(game.AppTitle) ? null : CreateSearchUri(game.AppTitle);
    }

    private static bool IsProductSlug(string? slug) =>
        !string.IsNullOrWhiteSpace(slug) && slug.Length <= 256 &&
        slug.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    public static Uri CreateSearchUri(string query)
    {
        var escapedQuery = Uri.EscapeDataString(query.Trim());
        return new Uri(StoreUri, $"en-US/browse?q={escapedQuery}&sortBy=relevancy&sortDir=DESC&count=40");
    }

    public static Uri CreateProductUri(string productSlug)
    {
        var escapedSlug = Uri.EscapeDataString(productSlug.Trim('/'));
        return new Uri(StoreUri, $"en-US/p/{escapedSlug}");
    }

    /// <summary>
    /// True for the launcher hand-off the store triggers after a purchase or "Install": the
    /// com.epicgames.launcher scheme or the installer download endpoint.
    /// </summary>
    public static bool IsLauncherRequest(Uri uri)
    {
        if (uri.Scheme.Equals("com.epicgames.launcher", StringComparison.OrdinalIgnoreCase))
            return true;

        return uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
               uri.Host.EndsWith(".ol.epicgames.com", StringComparison.OrdinalIgnoreCase) &&
               uri.AbsolutePath.Contains("/launcher/api/installer/download/", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsLauncherRequest(string rawUri) =>
        Uri.TryCreate(rawUri, UriKind.Absolute, out var uri) && IsLauncherRequest(uri);

    public static string? GetQueryParameter(Uri uri, string name)
    {
        foreach (var parameter in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = parameter.Split('=', 2);
            if (Uri.UnescapeDataString(parts[0]).Equals(name, StringComparison.OrdinalIgnoreCase))
                return parts.Length == 2 ? Uri.UnescapeDataString(parts[1]) : string.Empty;
        }

        return null;
    }

    /// <summary>Returns the slug from a store product URL (…/p/{slug}), or null.</summary>
    public static string? GetProductSlug(Uri? uri)
    {
        if (uri is null)
            return null;

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (segments[i].Equals("p", StringComparison.OrdinalIgnoreCase))
                return Uri.UnescapeDataString(segments[i + 1]);
        }

        return null;
    }
}
