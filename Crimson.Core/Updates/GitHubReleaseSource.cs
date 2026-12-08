using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Crimson.Utils;

namespace Crimson.Updates;

/// <summary>Finds the latest stable GitHub release that carries a portable ZIP and its checksum list.</summary>
public sealed partial class GitHubReleaseSource : IUpdateSource
{
    public const string ChecksumsAssetName = "SHA256SUMS.txt";
    private const int MaxResponseBytes = 2 * 1024 * 1024;
    private const int MaxNotesLength = 8000;

    private readonly HttpClient _http;
    private readonly string _repository;
    private readonly Uri _apiBase;

    /// <param name="apiBase">Overrides <c>https://api.github.com</c>; only debug builds pass one, to reach a local fake server.</param>
    public GitHubReleaseSource(HttpClient http, string repository, Uri? apiBase = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentException.ThrowIfNullOrWhiteSpace(repository);
        if (!RepositoryPattern().IsMatch(repository))
            throw new ArgumentException("Expected an owner/name repository.", nameof(repository));
        _http = http;
        _repository = repository;
        _apiBase = apiBase ?? new Uri("https://api.github.com");
    }

    public static string ArchiveNameFor(ReleaseVersion version) => $"Crimson-{version}-win-x64.zip";

    public async Task<UpdateRelease?> GetLatestAsync(CancellationToken cancellationToken)
    {
        using var response = await UpdateHttp.GetTrustedAsync(
            _http, new Uri(_apiBase, $"/repos/{_repository}/releases/latest"), "application/vnd.github+json", cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var json = await UpdateHttp.ReadBoundedAsync(response.Content, MaxResponseBytes, cancellationToken).ConfigureAwait(false);
        return Parse(json, _repository);
    }

    internal static UpdateRelease? Parse(byte[] json, string repository)
    {
        var release = JsonSerializer.Deserialize(json, CrimsonJsonContext.Default.GitHubRelease);
        if (release is null || release.Draft || release.Prerelease) return null;
        if (!ReleaseVersion.TryParse(release.TagName, out var version)) return null;

        var archiveName = ArchiveNameFor(version);
        var archive = FindAsset(release.Assets, archiveName);
        var checksums = FindAsset(release.Assets, ChecksumsAssetName);
        if (archive is null || checksums is null) return null;
        if (archive.Size <= 0 || archive.Size > UpdateDownloader.MaxArchiveBytes) return null;
        if (!TryTrusted(archive.Url, out var archiveUrl) || !TryTrusted(checksums.Url, out var checksumsUrl)) return null;

        var page = TryTrusted(release.PageUrl, out var pageUrl)
            ? pageUrl
            : new Uri($"https://github.com/{repository}/releases/tag/{Uri.EscapeDataString(release.TagName!)}");
        var notes = ToPlainText(release.Body ?? string.Empty);
        if (notes.Length > MaxNotesLength) notes = notes[..MaxNotesLength].TrimEnd() + "…";
        return new UpdateRelease(version, notes, page, archiveName, archiveUrl, archive.Size, checksumsUrl);
    }

    /// <summary>Release notes are Markdown; Settings shows them as plain text, so drop the markers that would otherwise show.</summary>
    internal static string ToPlainText(string markdown)
    {
        var lines = new List<string>();
        foreach (var raw in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd().Replace("**", string.Empty).Replace("`", string.Empty);
            var heading = HeadingMarker().Match(line);
            if (heading.Success) line = line[heading.Length..];
            else if (line.StartsWith("- ", StringComparison.Ordinal)) line = "• " + line[2..];
            if (line.Length == 0 && lines.Count > 0 && lines[^1].Length == 0) continue;
            lines.Add(line);
        }
        return string.Join('\n', lines).Trim();
    }

    [GeneratedRegex(@"^#{1,6}\s+")]
    private static partial Regex HeadingMarker();

    private static GitHubAsset? FindAsset(IEnumerable<GitHubAsset>? assets, string name) =>
        assets?.FirstOrDefault(asset => string.Equals(asset.Name, name, StringComparison.Ordinal));

    private static bool TryTrusted(string? text, out Uri uri)
    {
        uri = null!;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var parsed) || !UpdateTrust.IsTrusted(parsed)) return false;
        uri = parsed;
        return true;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")]
    private static partial Regex RepositoryPattern();
}

internal sealed class GitHubRelease
{
    [JsonPropertyName("tag_name")] public string? TagName { get; set; }
    [JsonPropertyName("html_url")] public string? PageUrl { get; set; }
    [JsonPropertyName("body")] public string? Body { get; set; }
    [JsonPropertyName("draft")] public bool Draft { get; set; }
    [JsonPropertyName("prerelease")] public bool Prerelease { get; set; }
    [JsonPropertyName("assets")] public List<GitHubAsset>? Assets { get; set; }
}

internal sealed class GitHubAsset
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("browser_download_url")] public string? Url { get; set; }
}

internal static class UpdateHttp
{
    private const int MaxRedirects = 5;

    /// <summary>
    /// GETs <paramref name="url"/> and follows redirects by hand, so no request is ever sent to a host that
    /// <see cref="UpdateTrust"/> does not accept. Returns the first non-redirect response, whatever its status.
    /// </summary>
    public static async Task<HttpResponseMessage> GetTrustedAsync(
        HttpClient http, Uri url, string? accept, CancellationToken cancellationToken)
    {
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("Crimson-Updater");
            if (accept is not null) request.Headers.Accept.ParseAdd(accept);
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                return response;

            var location = response.Headers.Location;
            response.Dispose();
            if (location is null) throw new UpdateVerificationException("The server redirected without saying where.");
            url = location.IsAbsoluteUri ? location : new Uri(url, location);
            if (!UpdateTrust.IsTrusted(url)) throw new UpdateVerificationException("The download was redirected away from GitHub.");
        }
        throw new UpdateVerificationException("The download was redirected too many times.");
    }

    /// <summary>Reads a response body, refusing to buffer more than <paramref name="limit"/> bytes.</summary>
    public static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > limit)
            throw new UpdateVerificationException("The response is larger than expected.");
        await using var source = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await source.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > limit)
                throw new UpdateVerificationException("The response is larger than expected.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
