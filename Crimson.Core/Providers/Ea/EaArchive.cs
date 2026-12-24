using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Crimson.Providers.Ea;

internal sealed class EaRangeStream(
    HttpClient http, EaDownloadDescriptor descriptor, Func<CancellationToken, Task<EaDownloadDescriptor>> renew,
    CancellationToken ct, Action<int>? transferred = null, Action? waitForResume = null) : Stream
{
    private const int BlockSize = 1024 * 1024;
    private const int Attempts = 3;
    internal static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(1);
    private readonly Dictionary<long, byte[]> _blocks = [];
    private readonly long _length = descriptor.ArchiveSize;
    private EaDownloadDescriptor _descriptor = descriptor;
    private long _position;
    private long _fetched;
    public long MaximumBytes { get; set; } = 64L * 1024 * 1024;
    /// <summary>Covers the whole request, body included, so a stalled CDN cannot hang the job.</summary>
    internal TimeSpan RequestTimeout { get; init; } = DefaultRequestTimeout;
    internal TimeSpan RetryDelay { get; init; } = DefaultRetryDelay;
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;
    public override long Position { get => _position; set => Seek(value, SeekOrigin.Begin); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer)
    {
        ct.ThrowIfCancellationRequested();
        waitForResume?.Invoke();
        var count = (int)Math.Min(buffer.Length, Length - _position);
        var read = 0;
        while (read < count)
        {
            ct.ThrowIfCancellationRequested();
            waitForResume?.Invoke();
            var index = _position / BlockSize;
            if (!_blocks.TryGetValue(index, out var block))
            {
                var start = index * BlockSize;
                var end = Math.Min(Length, start + BlockSize) - 1;
                if (end - start + 1 > MaximumBytes - _fetched)
                    throw new InvalidDataException("EA package metadata exceeds the read limit.");
                block = Fetch(start, end).GetAwaiter().GetResult();
                _fetched += block.Length;
                transferred?.Invoke(block.Length);
                if (_blocks.Count >= 16) _blocks.Remove(_blocks.Keys.First());
                _blocks[index] = block;
            }
            var within = (int)(_position % BlockSize);
            var take = Math.Min(count - read, block.Length - within);
            block.AsSpan(within, take).CopyTo(buffer[read..]);
            _position += take;
            read += take;
        }
        return read;
    }

    private async Task<byte[]> Fetch(long start, long end)
    {
        var renewed = false;
        for (var attempt = 1; ; attempt++)
        {
            if (!EaContentPolicy.IsDownloadUri(_descriptor.Uri)) throw new InvalidDataException("Untrusted EA download destination.");
            byte[]? bytes;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(RequestTimeout);
                bytes = await Request(start, end, deadline.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or IOException or OperationCanceledException)
            {
                // A deadline or dropped connection is a network failure, never the caller's cancellation. The inner
                // exception is dropped because its message can carry the signed download URL.
                if (attempt >= Attempts) throw new HttpRequestException("The EA package could not be downloaded.");
                await Task.Delay(RetryDelay * attempt, ct).ConfigureAwait(false);
                continue;
            }
            if (bytes is not null) return bytes;
            if (renewed) throw new HttpRequestException("The EA package URL could not be renewed.");
            renewed = true;
            attempt--;
            _descriptor = await renew(ct).ConfigureAwait(false);
            if (_descriptor.ArchiveSize != Length) throw new InvalidDataException("The EA package changed during download.");
        }
    }

    /// <summary>The requested range, or null when the signed URL was refused and must be renewed.</summary>
    private async Task<byte[]?> Request(long start, long end, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _descriptor.Uri);
        request.Headers.Range = new RangeHeaderValue(start, end);
        request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        request.Headers.TryAddWithoutValidation("User-Agent", EaApi.UserAgent);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return null;
        if (response.StatusCode is HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError)
            throw new HttpRequestException("The EA CDN is unavailable.", null, response.StatusCode);
        if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentEncoding.Count != 0 ||
            !IsRequestedRange(response.Content.Headers.ContentRange, start, end))
            throw new InvalidDataException("The EA CDN returned an invalid byte range.");
        var bytes = new byte[checked((int)(end - start + 1))];
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        var extra = new byte[1];
        if (await stream.ReadAsync(extra, token).ConfigureAwait(false) != 0)
            throw new InvalidDataException("The EA CDN returned too many bytes.");
        return bytes;
    }

    private bool IsRequestedRange(ContentRangeHeaderValue? range, long start, long end) =>
        range is { Unit: "bytes" } && range.From == start && range.To == end && range.Length == Length;

    public override long Seek(long offset, SeekOrigin origin)
    {
        var position = checked(origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        });
        if (position < 0 || position > Length) throw new IOException("Invalid EA archive seek.");
        return _position = position;
    }
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>Archive directory metadata that outlives the archive stream.</summary>
internal sealed record EaArchiveEntry(string FullName, int ExternalAttributes, long Length, long CompressedLength);

internal sealed class EaArchive : IDisposable
{
    private readonly EaRangeStream _stream;
    public ZipArchive Zip { get; }
    public EaManifest Manifest { get; }
    public string ManifestPath { get; }

    public EaArchive(EaRangeStream stream, EaOffer offer)
    {
        _stream = stream;
        Zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        try
        {
            var path = EaPaths.Relative(offer.ManifestPath.TrimStart('/', '\\'));
            var entry = Zip.Entries.SingleOrDefault(item => item.FullName.Replace('\\', '/').Equals(path, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException("The EA installation manifest is missing.");
            if (entry.Length > EaManifest.MaximumBytes) throw new InvalidDataException("The EA installation manifest is too large.");
            using var source = entry.Open();
            using var buffer = new MemoryStream();
            CopyChecked(source, buffer, entry, CancellationToken.None);
            Manifest = EaManifest.Parse(Encoding.UTF8.GetString(buffer.ToArray()).TrimStart('\uFEFF'));
            if (!string.IsNullOrEmpty(offer.ContentId) && !Manifest.ContentIds.Contains(offer.ContentId, StringComparer.Ordinal))
                throw new InvalidDataException("The EA package belongs to a different game.");
            ManifestPath = path;
        }
        catch { Zip.Dispose(); stream.Dispose(); throw; }
    }

    public void EnableTransfer() => _stream.MaximumBytes = long.MaxValue;

    internal static void CopyChecked(Stream input, Stream output, ZipArchiveEntry entry, CancellationToken ct,
        Action<int>? progress = null, Action? waitForResume = null)
    {
        var buffer = new byte[128 * 1024];
        var crc = uint.MaxValue;
        long written = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            waitForResume?.Invoke();
            var read = input.Read(buffer);
            if (read == 0) break;
            written = checked(written + read);
            if (written > entry.Length) throw new InvalidDataException("An EA package file exceeds its declared size.");
            crc = Crc32(crc, buffer.AsSpan(0, read));
            output.Write(buffer, 0, read);
            progress?.Invoke(read);
        }
        if (written != entry.Length || ~crc != entry.Crc32)
            throw new InvalidDataException("An EA package file failed its CRC check.");
    }

    internal static bool VerifyFile(string file, long size, uint expectedCrc, CancellationToken ct, Action? waitForResume = null)
    {
        if (!File.Exists(file) || new FileInfo(file).Length != size) return false;
        using var input = File.OpenRead(file);
        var buffer = new byte[128 * 1024];
        var crc = uint.MaxValue;
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            waitForResume?.Invoke();
            crc = Crc32(crc, buffer.AsSpan(0, read));
        }
        return ~crc == expectedCrc;
    }

    private static readonly uint[] s_crcTable = MakeCrcTable();
    private static uint[] MakeCrcTable()
    {
        var table = new uint[256];
        for (uint index = 0; index < table.Length; index++)
        {
            var crc = index;
            for (var bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xEDB88320u);
            table[index] = crc;
        }
        return table;
    }
    internal static uint Crc32(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (var value in bytes) crc = s_crcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        return crc;
    }
    public void Dispose() { Zip.Dispose(); _stream.Dispose(); }
}
