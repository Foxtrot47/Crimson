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
using Crimson.Core;
using Crimson.Utils;

namespace Crimson.Providers.Ea;

/// <summary>
/// A package on EA's CDN as a seekable stream. During a transfer, workers fetch the blocks ahead of the reader and take the next one
/// as soon as they finish one, so neither unpacking nor a single slow block holds up the other connections. Finished blocks wait in
/// memory until the reader has passed them.
/// </summary>
internal sealed class EaRangeStream(
    HttpClient http, EaDownloadDescriptor descriptor, Func<CancellationToken, Task<EaDownloadDescriptor>> renew,
    CancellationToken ct, Action<int>? transferred = null, Action? waitForResume = null, PauseGate? pause = null) : Stream
{
    private const int BlockSize = 1024 * 1024;
    private const int Attempts = ConnectionRetry.Retries + 1;
    internal const int Concurrency = 16;
    /// <summary>Blocks kept in memory during a transfer: requested, or finished and not read yet.</summary>
    internal const int TransferBlocks = 64;
    private const int CachedMetadataBlocks = 16;
    /// <summary>What reading the package's directory and manifest may cost; a transfer has no limit.</summary>
    private const long MaximumMetadataBytes = 64L * 1024 * 1024;
    internal static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan DefaultRetryDelay = ConnectionRetry.FirstDelay;
    private readonly object _sync = new();
    private readonly Dictionary<long, Block> _blocks = [];
    private readonly Queue<Block> _pending = [];
    private int _workers;
    private readonly SemaphoreSlim _renewal = new(1, 1);
    private readonly long _length = descriptor.ArchiveSize;
    private volatile EaDownloadDescriptor _descriptor = descriptor;
    private long _position;
    private long _requested;
    private long _currentBlock = -1;
    private int _readAhead;
    private long _expected;
    private bool _transferring;
    /// <summary>How long a request may go without receiving anything, so a stalled CDN cannot hang the job.</summary>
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
            var block = GetBlock(_position / BlockSize);
            var within = (int)(_position % BlockSize);
            var take = Math.Min(count - read, block.Length - within);
            block.AsSpan(within, take).CopyTo(buffer[read..]);
            _position += take;
            read += take;
        }
        return read;
    }

    /// <summary>Switches from reading the package's directory to downloading its files.</summary>
    public void BeginTransfer() => _transferring = true;

    /// <summary>Announces how much will be read from wherever the reader goes next.</summary>
    public void Expect(long bytes) => _expected = bytes;

    private byte[] GetBlock(long index)
    {
        Block block;
        lock (_sync)
        {
            if (index != _currentBlock) MoveTo(index);
            block = _blocks[index];
        }
        try { return block.Source.Task.GetAwaiter().GetResult(); }
        catch
        {
            lock (_sync) _blocks.Remove(index);
            _currentBlock = -1;
            throw;
        }
    }

    private void MoveTo(long index)
    {
        // Fetching only the announced file after a jump, and more once reading goes on past it, keeps the repair of a few small
        // files from downloading what lies between them.
        var continues = index == _currentBlock + 1 || _blocks.ContainsKey(index);
        var wanted = continues ? _readAhead * 4 + 3 : _expected / BlockSize;
        _readAhead = _transferring ? (int)Math.Min(TransferBlocks - 1, wanted) : 0;
        Evict(index);
        for (var next = index; next <= index + _readAhead && next * BlockSize < Length; next++)
            if (!_blocks.ContainsKey(next)) Enqueue(next);
        _currentBlock = index;
    }

    private void Evict(long index)
    {
        if (!_transferring)
        {
            if (_blocks.Count >= CachedMetadataBlocks && !_blocks.ContainsKey(index)) _blocks.Remove(_blocks.Keys.First());
            return;
        }
        foreach (var (key, block) in _blocks)
        {
            if (key >= index && key < index + TransferBlocks) continue;
            // After a jump the connections are needed elsewhere.
            block.Cancellation.Cancel();
            _blocks.Remove(key);
        }
    }

    private void Enqueue(long index)
    {
        var start = index * BlockSize;
        var end = Math.Min(Length, start + BlockSize) - 1;
        if (!_transferring && end - start + 1 > MaximumMetadataBytes - _requested)
            throw new InvalidDataException("EA package metadata exceeds the read limit.");
        _requested += end - start + 1;
        var block = new Block(start, end);
        _blocks[index] = block;
        _pending.Enqueue(block);
        if (_workers >= Concurrency) return;
        _workers++;
        _ = Task.Run(WorkAsync, CancellationToken.None);
    }

    private async Task WorkAsync()
    {
        while (TakePending() is { } block)
        {
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, block.Cancellation.Token);
                if (pause is not null) await pause.WaitAsync(stop.Token).ConfigureAwait(false);
                block.Source.SetResult(await FetchAsync(block.Start, block.End, stop.Token).ConfigureAwait(false));
            }
            catch (OperationCanceledException) { block.Source.SetCanceled(CancellationToken.None); }
            catch (Exception error)
            {
                block.Source.SetException(error);
                // A block that is never read must not surface its failure as an unobserved exception.
                _ = block.Source.Task.Exception;
            }
        }
    }

    /// <summary>The next block in package order, or null when the calling worker is no longer needed.</summary>
    private Block? TakePending()
    {
        lock (_sync)
        {
            while (_pending.TryDequeue(out var block))
                if (!block.Cancellation.IsCancellationRequested) return block;
            _workers--;
            return null;
        }
    }

    private async Task<byte[]> FetchAsync(long start, long end, CancellationToken token)
    {
        var renewed = false;
        for (var attempt = 1; ; attempt++)
        {
            var current = _descriptor;
            if (!EaContentPolicy.IsDownloadUri(current.Uri)) throw new InvalidDataException("Untrusted EA download destination.");
            byte[]? bytes;
            try { bytes = await RequestAsync(current.Uri, start, end, token).ConfigureAwait(false); }
            catch (Exception error) when (!token.IsCancellationRequested && error is HttpRequestException or IOException or OperationCanceledException)
            {
                // A deadline or dropped connection is a network failure, never the caller's cancellation. The inner
                // exception is dropped because its message can carry the signed download URL.
                if (attempt >= Attempts) throw new HttpRequestException("The EA package could not be downloaded.");
                await Task.Delay(RetryDelay * Math.Pow(2, attempt - 1), token).ConfigureAwait(false);
                continue;
            }
            if (bytes is not null) return bytes;
            if (renewed) throw new HttpRequestException("The EA package URL could not be renewed.");
            renewed = true;
            attempt--;
            await RenewAsync(current, token).ConfigureAwait(false);
        }
    }

    /// <summary>Requests in flight are refused together when the signed URL expires; the first one renews it for all.</summary>
    private async Task RenewAsync(EaDownloadDescriptor refused, CancellationToken token)
    {
        await _renewal.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(_descriptor, refused)) return;
            var renewed = await renew(token).ConfigureAwait(false);
            if (renewed.ArchiveSize != Length) throw new InvalidDataException("The EA package changed during download.");
            _descriptor = renewed;
        }
        finally { _renewal.Release(); }
    }

    /// <summary>The requested range, or null when the signed URL was refused and must be renewed.</summary>
    private async Task<byte[]?> RequestAsync(Uri uri, long start, long end, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(RequestTimeout);
        var token = deadline.Token;
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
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
        for (var received = 0; received < bytes.Length;)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(received), token).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException();
            received += read;
            // Blocks of parallel requests land in bursts, so the transfer rate needs the bytes as they arrive.
            transferred?.Invoke(read);
            // Parallel requests share the line, so a slow one is fine as long as it keeps moving.
            deadline.CancelAfter(RequestTimeout);
        }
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

    /// <summary>Stops the requests still in flight.</summary>
    protected override void Dispose(bool disposing)
    {
        lock (_sync)
        {
            foreach (var block in _blocks.Values) block.Cancellation.Cancel();
            _blocks.Clear();
        }
        base.Dispose(disposing);
    }

    private sealed class Block(long start, long end)
    {
        public long Start { get; } = start;
        public long End { get; } = end;
        public TaskCompletionSource<byte[]> Source { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenSource Cancellation { get; } = new();
    }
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
            // Add-on manifests leave their content IDs out.
            if (!offer.IsAddon && !string.IsNullOrEmpty(offer.ContentId) && !Manifest.BelongsTo(offer))
                throw new InvalidDataException("The EA package belongs to a different game.");
            ManifestPath = path;
        }
        catch { Zip.Dispose(); stream.Dispose(); throw; }
    }

    public void EnableTransfer() => _stream.BeginTransfer();

    public Stream Open(ZipArchiveEntry entry)
    {
        _stream.Expect(entry.CompressedLength);
        return entry.Open();
    }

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
