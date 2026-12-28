using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Crimson.Providers.Ea;

internal sealed record EaCloudName(string Name, DateTimeOffset Created, DateTimeOffset Modified);

/// <summary>One stored object. Identical files share it, so it can have several names.</summary>
internal sealed record EaCloudFile(string Md5, long Size, IReadOnlyList<EaCloudName> Names)
{
    public string Href => FormattableString.Invariant($"content/{Size}-{Md5}");
}

/// <summary>What the cloud holds. <see cref="Snapshots"/> lists the IDs of every published state, oldest first.</summary>
internal sealed record EaCloudManifest(IReadOnlyList<EaCloudFile> Files, IReadOnlyList<string> Snapshots)
{
    private static readonly XNamespace s_namespace = "http://origin.com/cloudsaves/manifest";
    private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";
    public static EaCloudManifest Empty { get; } = new([], []);
    public string SnapshotId { get; } = CreateSnapshotId(Files.Select(file => file.Md5));

    /// <summary>EA identifies a state by its file contents alone; names and times do not count.</summary>
    public static string CreateSnapshotId(IEnumerable<string> md5) =>
        Convert.ToBase64String(MD5.HashData(Convert.FromHexString(string.Concat(md5.Distinct().Order(StringComparer.Ordinal)))));

    public static EaCloudManifest Parse(string xml)
    {
        var root = EaXml.Parse(xml, "manifest");
        return new EaCloudManifest(
            root.Elements().Where(element => element.Name.LocalName == "file").Select(ParseFile).ToArray(),
            root.Elements().Where(element => element.Name.LocalName == "snapshot").Select(element => element.Value).ToArray());
    }

    private static EaCloudFile ParseFile(XElement element)
    {
        var digest = new byte[MD5.HashSizeInBytes];
        if (!Convert.TryFromBase64String((string?)element.Attribute("md5") ?? "", digest, out var length) || length != digest.Length ||
            !long.TryParse((string?)element.Attribute("size"), NumberStyles.None, CultureInfo.InvariantCulture, out var size))
            throw new InvalidDataException("Invalid EA cloud save record.");
        var names = element.Elements().Where(child => child.Name.LocalName == "localName")
            .Select(child => new EaCloudName(child.Value.Trim(), Time(child, "created"), Time(child, "lastModified"))).ToArray();
        var file = new EaCloudFile(Convert.ToHexStringLower(digest), size, names);
        // The reference must be the content address: nothing else in the bucket is ever requested.
        return names.Length > 0 && (string?)element.Attribute("href") == file.Href
            ? file : throw new InvalidDataException("Invalid EA cloud save record.");
    }

    /// <summary>The EA app ends its UTC times with a doubled Z.</summary>
    private static DateTimeOffset Time(XElement element, string name) =>
        DateTimeOffset.TryParse(((string?)element.Attribute(name))?.TrimEnd('Z'), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value) ? value : DateTimeOffset.MinValue;

    public byte[] ToXml()
    {
        var root = new XElement(s_namespace + "manifest",
            Files.OrderBy(file => file.Href, StringComparer.Ordinal).Select(file => new XElement(s_namespace + "file",
                new XAttribute("md5", Convert.ToBase64String(Convert.FromHexString(file.Md5))),
                new XAttribute("href", file.Href), new XAttribute("size", file.Size),
                file.Names.Select(name => new XElement(s_namespace + "localName",
                    new XAttribute("created", Format(name.Created)), new XAttribute("lastModified", Format(name.Modified)), name.Name)))),
            Snapshots.Select(id => new XElement(s_namespace + "snapshot", id)));
        return Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"utf-8\"?>" + root.ToString(SaveOptions.DisableFormatting));
    }

    private static string Format(DateTimeOffset time) => time.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);
}

/// <summary>
/// EA's cloud save protocol. Its account service hands out a lock, the manifest address and signed storage requests; the bytes
/// live in S3. The account token only ever goes to the account service. Locks expire on their own after a few minutes.
/// </summary>
public sealed class EaCloudSync(EaApi api, HttpClient storage)
{
    private const string Service = "https://cloudsync.juno.ea.com/lock/";
    private const string LockHeader = "x-origin-sync-lock";
    private const int MaximumXmlBytes = 4 * 1024 * 1024;
    internal const int MaximumFileBytes = 128 * 1024 * 1024;

    internal sealed class Lock(EaSession session, string id, string manifestUrl)
    {
        public EaSession Session { get; } = session;
        public string Id { get; set; } = id;
        public string ManifestUrl { get; } = manifestUrl;
        public override string ToString() => "EA cloud save lock";
    }

    internal async Task<T> WithLockAsync<T>(EaSession session, string cloudId, bool write, Func<Lock, Task<T>> work, CancellationToken ct)
    {
        var held = await AcquireAsync(session, cloudId, write, ct);
        try { return await work(held); }
        finally { await ReleaseAsync(held); }
    }

    private async Task<Lock> AcquireAsync(EaSession session, string cloudId, bool write, CancellationToken ct)
    {
        using var response = await SendAccountAsync(session, HttpMethod.Post,
            (write ? "write/" : "read/") + Uri.EscapeDataString(session.Identity.UserId) + "/" + Uri.EscapeDataString(cloudId), null, null, ct);
        var document = EaXml.Parse(await ReadTextAsync(response, ct), "sync");
        var manifest = document.Elements().FirstOrDefault(element => element.Name.LocalName == "manifest")?.Value.Trim();
        if (LockId(response) is not { } id || string.IsNullOrEmpty(manifest))
            throw new InvalidDataException("EA returned no cloud save lock.");
        return new Lock(session, id, manifest);
    }

    private async Task ReleaseAsync(Lock held)
    {
        try
        {
            using var response = await SendAccountAsync(held.Session, HttpMethod.Delete,
                "delete/" + Uri.EscapeDataString(held.Session.Identity.UserId), held, null, CancellationToken.None);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        {
            // The lock expires on its own, and what was synced under it is already complete.
        }
    }

    internal async Task<EaCloudManifest> GetManifestAsync(Lock held, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, StorageUri(held.ManifestUrl));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var response = await SendStorageAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound && IsMissingObject(await ReadTextAsync(response, ct))) return EaCloudManifest.Empty;
        RequireSuccess(response);
        return EaCloudManifest.Parse(await ReadTextAsync(response, ct));
    }

    private static bool IsMissingObject(string error) =>
        EaXml.Parse(error, "Error").Elements().Any(element => element.Name.LocalName == "Code" && element.Value == "NoSuchKey");

    internal async Task<byte[]> DownloadAsync(Lock held, EaCloudFile file, CancellationToken ct)
    {
        if (file.Size > MaximumFileBytes) throw new InvalidDataException("An EA cloud save is too large.");
        using var request = await AuthorizeAsync(held, HttpMethod.Get, file.Href, null, null, ct);
        using var response = await SendStorageAsync(request, ct);
        RequireSuccess(response);
        var bytes = await ReadBytesAsync(response, MaximumFileBytes, checked((int)file.Size), ct);
        if (bytes.Length != file.Size || Convert.ToHexStringLower(MD5.HashData(bytes)) != file.Md5)
            throw new InvalidDataException("An EA cloud save does not match its manifest.");
        return bytes;
    }

    internal async Task UploadAsync(Lock held, EaCloudFile file, byte[] bytes, CancellationToken ct)
    {
        var compressed = Compress(bytes);
        using var content = new ByteArrayContent(compressed);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Headers.ContentEncoding.Add("gzip");
        await PutAsync(held, file.Href, content, Convert.ToBase64String(MD5.HashData(compressed)), ct);
    }

    /// <summary>Makes uploaded files current. Until then the previous state stays in place.</summary>
    internal async Task PublishAsync(Lock held, EaCloudManifest manifest, CancellationToken ct)
    {
        using var content = new ByteArrayContent(manifest.ToXml());
        content.Headers.ContentType = new MediaTypeHeaderValue("text/xml");
        await PutAsync(held, "/manifest.xml", content, null, ct);
    }

    private async Task PutAsync(Lock held, string resource, HttpContent content, string? md5, CancellationToken ct)
    {
        using var request = await AuthorizeAsync(held, HttpMethod.Put, resource, content, md5, ct);
        using var response = await SendStorageAsync(request, ct);
        RequireSuccess(response);
    }

    private async Task<HttpRequestMessage> AuthorizeAsync(Lock held, HttpMethod method, string resource, HttpContent? content, string? md5,
        CancellationToken ct)
    {
        var body = new XElement("requests", new XElement("request", new XAttribute("id", "0"),
            new XElement("verb", method.Method), new XElement("resource", resource),
            md5 is null ? null : new XElement("md5", md5),
            content is null ? null : new XElement("content-type", content.Headers.ContentType!.MediaType)));
        using var response = await SendAccountAsync(held.Session, HttpMethod.Put,
            "authorize/" + Uri.EscapeDataString(held.Session.Identity.UserId), held, body, ct);
        held.Id = LockId(response) ?? held.Id;
        var granted = EaXml.Parse(await ReadTextAsync(response, ct), "authorizations").Elements()
            .Where(element => element.Name.LocalName == "request").ToArray();
        if (granted.Length != 1) throw new InvalidDataException("EA did not authorize one cloud save request.");
        var request = new HttpRequestMessage(method,
            StorageUri(granted[0].Elements().FirstOrDefault(element => element.Name.LocalName == "url")?.Value)) { Content = content };
        foreach (var header in granted[0].Descendants().Where(element => element.Name.LocalName == "header"))
            AddHeader(request, (string?)header.Attribute("key") ?? "", (string?)header.Attribute("value") ?? "");
        return request;
    }

    private static void AddHeader(HttpRequestMessage request, string name, string value)
    {
        if (request.Headers.TryAddWithoutValidation(name, value) || request.Content is not { } content) return;
        content.Headers.Remove(name);
        content.Headers.TryAddWithoutValidation(name, value);
    }

    private async Task<HttpResponseMessage> SendAccountAsync(EaSession session, HttpMethod method, string path, Lock? held, XElement? body,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, Service + path);
        request.Headers.TryAddWithoutValidation("X-Origin-AuthToken", session.Tokens.AccessToken);
        if (held is not null) request.Headers.TryAddWithoutValidation(LockHeader, held.Id);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body.ToString(SaveOptions.DisableFormatting)));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("text/xml");
        }
        var response = await api.SendAsync(request, ct);
        try { RequireSuccess(response); }
        catch { response.Dispose(); throw; }
        return response;
    }

    private async Task<HttpResponseMessage> SendStorageAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try { return await storage.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException) { throw new HttpRequestException("EA's cloud storage could not be reached."); }
    }

    private static Uri StorageUri(string? value) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) && EaContentPolicy.IsCloudStorageUri(uri)
            ? uri : throw new InvalidDataException("Unexpected EA cloud save destination.");

    private static string? LockId(HttpResponseMessage response) =>
        response.Headers.TryGetValues(LockHeader, out var values) ? values.FirstOrDefault(value => value.Length > 0) : null;

    private static void RequireSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode) throw new EaApiException(response.StatusCode);
    }

    private static async Task<string> ReadTextAsync(HttpResponseMessage response, CancellationToken ct) =>
        Encoding.UTF8.GetString(await ReadBytesAsync(response, MaximumXmlBytes, MaximumXmlBytes, ct)).TrimStart('\uFEFF');

    /// <summary>EA's own client stores save files and the manifest compressed.</summary>
    private static async Task<byte[]> ReadBytesAsync(HttpResponseMessage response, int maximumTransfer, int size, CancellationToken ct)
    {
        await response.Content.LoadIntoBufferAsync(maximumTransfer, ct);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        return response.Content.Headers.ContentEncoding.Contains("gzip", StringComparer.OrdinalIgnoreCase) ? Decompress(bytes, size) : bytes;
    }

    private static byte[] Compress(byte[] bytes)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal)) gzip.Write(bytes);
        return output.ToArray();
    }

    /// <summary>Reads one byte past the expected size at most, so a wrong object fails the size check instead of filling memory.</summary>
    private static byte[] Decompress(byte[] compressed, int size)
    {
        using var gzip = new GZipStream(new MemoryStream(compressed), CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int read;
        while (output.Length <= size && (read = gzip.Read(buffer, 0, (int)Math.Min(buffer.Length, size + 1L - output.Length))) > 0)
            output.Write(buffer, 0, read);
        return output.ToArray();
    }
}
