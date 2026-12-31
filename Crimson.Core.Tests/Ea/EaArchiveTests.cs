using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Crimson.Providers.Ea;
using Crimson.Utils;

namespace Crimson.Core.Tests.Ea;

public sealed class EaArchiveTests
{
    [Fact]
    public void Every_filter_group_of_a_language_counts()
    {
        var manifest = EaManifest.Parse("""
            <DiPManifest>
              <installMetaData>
                <locales>en_US,fr_FR</locales>
                <localeFilters>
                  <includes locale="fr_FR"><include>audio/fr/*</include></includes>
                  <includes locale="fr_FR"><include>video/fr/*</include></includes>
                </localeFilters>
              </installMetaData>
            </DiPManifest>
            """);
        EaArchiveEntry[] entries = [new("audio/fr/a.bin", 0, 1, 1), new("video/fr/v.bin", 0, 1, 1), new("game.exe", 0, 1, 1)];
        Assert.Equal(["game.exe"], manifest.SelectFiles(entries, "en_US").Select(entry => entry.FullName));
        Assert.Equal(3, manifest.SelectFiles(entries, "fr_FR").Count);
    }

    [Fact]
    public async Task Locale_selection_keeps_shared_and_unassigned_files_but_not_other_languages_or_patches()
    {
        await using var context = new EaTestContext();
        using var zip = new ZipArchive(new MemoryStream(context.Package));
        var manifest = EaManifest.Parse(EaTestContext.Manifest);
        var files = manifest.SelectFiles(zip, "fr-FR").Select(entry => entry.FullName).ToArray();
        Assert.Contains("unassigned.bin", files);
        Assert.Contains("game.exe", files);
        Assert.Contains("audio/fr/voice.bin", files);
        Assert.DoesNotContain("audio/en/voice.bin", files);
        Assert.DoesNotContain("patch.eapatch", files);
    }

    [Fact]
    public void Pre_DiP_manifests_list_what_each_language_leaves_out()
    {
        var manifest = EaManifest.Parse("""
            <game gameVersion="1.6.0.1" manifestVersion="2.1">
              <contentIDs><contentID>70619</contentID><contentID>71067</contentID></contentIDs>
              <metadata>
                <localeInfo locale="en_US"><title>Game</title><exclude>/Data/Loc/fr.*</exclude></localeInfo>
                <localeInfo locale="fr_FR"><title>Jeu</title><exclude>/Data/Loc/en.*</exclude></localeInfo>
              </metadata>
              <executable><filePath>/__Installer/touchup.exe</filePath><parameters>install -locale {locale}</parameters></executable>
            </game>
            """);
        using var zip = new ZipArchive(new MemoryStream(EaTestContext.Zip(new Dictionary<string, byte[]>
        { ["game.exe"] = [1], ["Data/Loc/en.sb"] = [2], ["Data/Loc/fr.sb"] = [3] })));
        Assert.Equal(["game.exe", "Data/Loc/fr.sb"], manifest.SelectFiles(zip, "fr-FR").Select(entry => entry.FullName));
        Assert.Equal(("1.6.0.1", "/__Installer/touchup.exe", "install -locale {locale}"),
            (manifest.Version, manifest.Touchup.FilePath, manifest.Touchup.InstallArguments));
        Assert.Equal(["en_US", "fr_FR"], manifest.Locales);
        Assert.True(manifest.BelongsTo(EaTestContext.Offer with { ContentId = "71067" }));
    }

    [Theory]
    [InlineData("1019521", true)]
    [InlineData("1019521_oa", true)]
    [InlineData("1019521_beta", false)]
    [InlineData("", false)]
    public void Trial_offers_use_the_full_games_package(string contentId, bool belongs) =>
        Assert.Equal(belongs, EaManifest.Parse(EaTestContext.Manifest).BelongsTo(EaTestContext.Offer with { ContentId = contentId }));

    [Theory]
    [InlineData("en-GB", "en_GB")]
    [InlineData("zh-HK", "zh_TW")]
    [InlineData("de-DE", "en_US")]
    public void Locale_selection_normalizes_regions_before_falling_back(string requested, string expected)
    {
        var manifest = EaManifest.Parse(EaTestContext.Manifest.Replace("en_US,fr_FR", "en_US,en_GB,fr_FR,zh_CN,zh_TW"));
        Assert.Equal(expected, manifest.ResolveLocale(requested));
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("C:/outside.txt")]
    [InlineData("folder/name:stream")]
    [InlineData("CON")]
    [InlineData("name.")]
    [InlineData("folder//name")]
    public void Unsafe_archive_paths_are_rejected(string path)
    {
        using var zip = new ZipArchive(new MemoryStream(EaTestContext.Zip(new Dictionary<string, byte[]> { [path] = [1] })));
        Assert.Throws<InvalidDataException>(() => EaManifest.Parse(EaTestContext.Manifest).SelectFiles(zip, "en_US"));
    }

    [Theory]
    [InlineData("GAME.EXE", "game.exe")]
    [InlineData("folder", "folder/child")]
    public void Windows_aliases_and_file_directory_conflicts_are_rejected(string first, string second)
    {
        using var zip = new ZipArchive(new MemoryStream(EaTestContext.Zip(new Dictionary<string, byte[]> { [first] = [1], [second] = [2] })));
        Assert.Throws<InvalidDataException>(() => EaManifest.Parse(EaTestContext.Manifest).SelectFiles(zip, "en_US"));
    }

    [Fact]
    public void Links_and_bad_file_crcs_are_rejected()
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("link");
            entry.ExternalAttributes = unchecked((int)0xA0000000);
            using var file = entry.Open();
            file.Write([1, 2, 3]);
        }
        output.Position = 0;
        using var archive = new ZipArchive(output);
        Assert.Throws<InvalidDataException>(() => EaManifest.Parse(EaTestContext.Manifest).SelectFiles(archive, "en_US"));
        Assert.Throws<InvalidDataException>(() => EaArchive.CopyChecked(new MemoryStream([3, 2, 1]),
            Stream.Null, archive.Entries[0], CancellationToken.None));
    }

    [Fact]
    public async Task Expired_download_urls_are_renewed_but_full_body_and_wrong_range_responses_are_refused()
    {
        await using var context = new EaTestContext();
        var descriptor = new EaDownloadDescriptor(new Uri("https://download.dm.origin.com/old.zip"), context.Package.Length);
        var renewals = 0;
        context.CdnResponse = request => request.RequestUri!.AbsolutePath == "/old.zip"
            ? new HttpResponseMessage(HttpStatusCode.Forbidden)
            : EaTestContext.Range(request, context.Package);
        using (var stream = new EaRangeStream(context.Cdn, descriptor, _ =>
        {
            renewals++;
            return Task.FromResult(descriptor with { Uri = new Uri("https://download.dm.origin.com/new.zip") });
        }, CancellationToken.None))
        using (var archive = new EaArchive(stream, EaTestContext.Offer))
            Assert.Equal(EaTitles.MohpaContentId, Assert.Single(archive.Manifest.ContentIds));
        Assert.Equal(1, renewals);

        context.CdnResponse = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(context.Package) };
        using var invalid = new EaRangeStream(context.Cdn, descriptor, _ => Task.FromResult(descriptor), CancellationToken.None);
        Assert.Throws<InvalidDataException>(() => invalid.Read(new byte[1]));
    }

    [Fact]
    public async Task Dropped_and_stalled_range_requests_are_retried_then_reported_as_network_failures()
    {
        await using var context = new EaTestContext();
        var descriptor = new EaDownloadDescriptor(new Uri("https://download.dm.origin.com/test.zip"), context.Package.Length);
        var drops = ConnectionRetry.Retries;
        context.CdnResponse = request => Interlocked.Decrement(ref drops) >= 0
            ? throw new HttpRequestException("synthetic dropped connection")
            : EaTestContext.Range(request, context.Package);
        using (var stream = new EaRangeStream(context.Cdn, descriptor, _ => Task.FromResult(descriptor), CancellationToken.None)
               { RetryDelay = TimeSpan.Zero })
        using (var archive = new EaArchive(stream, EaTestContext.Offer))
            Assert.Equal(EaTitles.MohpaContentId, Assert.Single(archive.Manifest.ContentIds));
        Assert.Equal(ConnectionRetry.Retries + 1, context.RangeRequests);

        context.RangeRequests = 0;
        context.CdnResponse = request => Stalled(request, context.Package.Length);
        using var stalled = new EaRangeStream(context.Cdn, descriptor, _ => Task.FromResult(descriptor), CancellationToken.None)
        { RequestTimeout = TimeSpan.FromMilliseconds(100), RetryDelay = TimeSpan.Zero };
        Assert.Throws<HttpRequestException>(() => stalled.Read(new byte[1]));
        Assert.Equal(ConnectionRetry.Retries + 1, context.RangeRequests);
    }

    [Fact]
    public async Task Caller_cancellation_during_a_range_read_is_not_reported_as_a_download_failure()
    {
        await using var context = new EaTestContext();
        var descriptor = new EaDownloadDescriptor(new Uri("https://download.dm.origin.com/test.zip"), context.Package.Length);
        using var cancellation = new CancellationTokenSource();
        context.CdnResponse = request =>
        {
            cancellation.Cancel();
            return Stalled(request, context.Package.Length);
        };
        using var stream = new EaRangeStream(context.Cdn, descriptor, _ => Task.FromResult(descriptor), cancellation.Token)
        { RequestTimeout = Timeout.InfiniteTimeSpan, RetryDelay = TimeSpan.Zero };
        Assert.ThrowsAny<OperationCanceledException>(() => stream.Read(new byte[1]));
        Assert.Equal(1, context.RangeRequests);
    }

    [Fact]
    public async Task A_transfer_reads_ahead_in_parallel_and_delivers_the_bytes_in_order()
    {
        var bytes = RandomBytes(40);
        using var cdn = new Cdn(bytes) { Delay = TimeSpan.FromMilliseconds(20) };
        var reported = 0L;
        using var stream = cdn.Open(transferred: count => Interlocked.Add(ref reported, count));
        stream.BeginTransfer();
        Assert.Equal(bytes, await ReadToEnd(stream));
        Assert.InRange(cdn.MostAtOnce, 8, EaRangeStream.Concurrency);
        Assert.Equal((41, (long)bytes.Length), (cdn.Requests, reported));
    }

    [Fact]
    public void Listing_a_package_and_jumping_between_files_fetch_only_what_is_read()
    {
        using var cdn = new Cdn(RandomBytes(40));
        using var stream = cdn.Open();
        stream.ReadExactly(new byte[2 * 1024 * 1024]);
        Assert.Equal(2, cdn.Requests);
        stream.BeginTransfer();
        foreach (var block in new[] { 10, 20, 30 })
        {
            stream.Position = block * 1024 * 1024;
            stream.ReadExactly(new byte[10]);
        }
        Assert.Equal(5, cdn.Requests);
    }

    [Fact]
    public async Task A_large_file_after_a_jump_is_fetched_at_full_speed_from_its_first_block()
    {
        using var cdn = new Cdn(RandomBytes(100)) { StallFromBlock = 0 };
        var stream = cdn.Open();
        stream.BeginTransfer();
        stream.Position = 20 * 1024 * 1024;
        stream.Expect(50 * 1024 * 1024);
        var reading = Task.Run(() => stream.ReadByte());
        await WaitUntil(() => cdn.Active == EaRangeStream.Concurrency);
        stream.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
    }

    [Fact]
    public async Task A_slow_block_or_a_busy_reader_does_not_hold_up_the_other_connections()
    {
        var release = new TaskCompletionSource();
        var bytes = RandomBytes(100);
        // The first block after the read-ahead has reached its full size, so everything behind it is already allowed.
        using var cdn = new Cdn(bytes) { SlowBlock = 70, Release = release.Task };
        using var stream = cdn.Open();
        stream.BeginTransfer();
        var reading = ReadToEnd(stream);
        // The reader is stuck on block 70, and one connection with it; the other fifteen fetch the rest of the package.
        await WaitUntil(() => cdn.Requests == 101 && cdn.Active == 1);
        Assert.False(reading.IsCompleted);
        release.SetResult();
        Assert.Equal(bytes, await reading);

        using var idle = new Cdn(bytes);
        using var unread = idle.Open();
        unread.BeginTransfer();
        await Task.Run(() => unread.ReadExactly(new byte[10 * 1024 * 1024]));
        // Nobody reads on, yet the buffer fills up and stops at its limit.
        await WaitUntil(() => idle.Requests == 9 + EaRangeStream.TransferBlocks && idle.Active == 0);
    }

    [Fact]
    public async Task Pausing_stops_new_requests_until_it_resumes()
    {
        var bytes = RandomBytes(100);
        var pause = new PauseGate();
        using var cdn = new Cdn(bytes) { Delay = TimeSpan.FromMilliseconds(10) };
        using var stream = cdn.Open(pause: pause);
        stream.BeginTransfer();
        await Task.Run(() => stream.ReadExactly(new byte[7 * 1024 * 1024]));
        pause.Pause();
        await WaitUntil(() => cdn.Active == 0);
        await Task.Delay(100);
        var requests = cdn.Requests;
        var rest = ReadToEnd(stream);
        await Task.Delay(100);
        Assert.Equal(requests, cdn.Requests);
        pause.Resume();
        Assert.Equal(bytes[(7 * 1024 * 1024)..], await rest);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var wait = 0; wait < 500 && !condition(); wait++) await Task.Delay(10);
        Assert.True(condition());
    }

    [Fact]
    public async Task Requests_refused_together_renew_the_url_once()
    {
        var bytes = RandomBytes(30);
        using var cdn = new Cdn(bytes) { Delay = TimeSpan.FromMilliseconds(20), ExpireAfter = 20 };
        using var stream = cdn.Open();
        stream.BeginTransfer();
        Assert.Equal(bytes, await ReadToEnd(stream));
        Assert.Equal(1, cdn.Renewals);
    }

    [Fact]
    public async Task Closing_the_package_stops_the_requests_in_flight()
    {
        using var cdn = new Cdn(RandomBytes(40)) { StallFromBlock = 7 };
        var stream = cdn.Open();
        stream.BeginTransfer();
        stream.ReadExactly(new byte[7 * 1024 * 1024]);
        await WaitUntil(() => cdn.Active > 0);
        stream.Dispose();
        await WaitUntil(() => cdn.Active == 0);
    }

    [Fact]
    public void A_slow_download_that_keeps_moving_does_not_time_out()
    {
        // Ten parts take longer than the timeout, while a busy test run may delay each one by well over a second.
        using var cdn = new Cdn(RandomBytes(0)) { Trickle = TimeSpan.FromMilliseconds(300) };
        using var stream = cdn.Open(timeout: TimeSpan.FromSeconds(2));
        stream.ReadExactly(new byte[cdn.Bytes.Length]);
        Assert.Equal(1, cdn.Requests);
    }

    private static byte[] RandomBytes(int mebibytes)
    {
        var bytes = new byte[mebibytes * 1024 * 1024 + 123];
        new Random(7).NextBytes(bytes);
        return bytes;
    }

    private static Task<byte[]> ReadToEnd(Stream stream) => Task.Run(() =>
    {
        using var output = new MemoryStream();
        stream.CopyTo(output);
        return output.ToArray();
    });

    /// <summary>Serves ranges of one package asynchronously and watches how many are requested at once.</summary>
    private sealed class Cdn(byte[] bytes) : HttpMessageHandler
    {
        private readonly object _sync = new();
        internal byte[] Bytes => bytes;
        internal TimeSpan Delay { get; init; }
        /// <summary>This block and the ones after it are never answered. Parallel requests arrive in any order, so counting them would not do.</summary>
        internal int StallFromBlock { get; init; } = int.MaxValue;
        /// <summary>Requests after this many are refused until the URL is renewed.</summary>
        internal int ExpireAfter { get; init; } = int.MaxValue;
        /// <summary>Block that is answered only after <see cref="Release"/>.</summary>
        internal int SlowBlock { get; init; } = -1;
        internal Task Release { get; init; } = Task.CompletedTask;
        /// <summary>Delay before each of ten parts of a response body.</summary>
        internal TimeSpan? Trickle { get; init; }
        internal int Requests;
        internal int Active;
        internal int MostAtOnce;
        internal int Renewals;

        internal EaRangeStream Open(Action<int>? transferred = null, TimeSpan? timeout = null, PauseGate? pause = null)
        {
            var descriptor = new EaDownloadDescriptor(new Uri("https://download.dm.origin.com/old.zip"), bytes.Length);
            return new EaRangeStream(new HttpClient(this, disposeHandler: false), descriptor, _ =>
            {
                Interlocked.Increment(ref Renewals);
                return Task.FromResult(descriptor with { Uri = new Uri("https://download.dm.origin.com/new.zip") });
            }, CancellationToken.None, transferred, pause: pause) { RetryDelay = TimeSpan.Zero, RequestTimeout = timeout ?? TimeSpan.FromSeconds(30) };
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            int number;
            lock (_sync) { number = ++Requests; MostAtOnce = Math.Max(MostAtOnce, ++Active); }
            try
            {
                var from = request.Headers.Range!.Ranges.Single().From;
                await Task.Delay(from >= StallFromBlock * 1024L * 1024 ? Timeout.InfiniteTimeSpan : Delay, ct);
                if (from == SlowBlock * 1024L * 1024) await Release.WaitAsync(ct);
                if (number > ExpireAfter && request.RequestUri!.AbsolutePath == "/old.zip") return new HttpResponseMessage(HttpStatusCode.Forbidden);
                var response = EaTestContext.Range(request, bytes);
                if (Trickle is not { } pause) return response;
                var range = response.Content.Headers.ContentRange;
                response.Content = new StreamContent(new TricklingStream(await response.Content.ReadAsByteArrayAsync(ct), pause));
                response.Content.Headers.ContentRange = range;
                return response;
            }
            finally { lock (_sync) Active--; }
        }
    }

    private sealed class TricklingStream(byte[] bytes, TimeSpan pause) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(pause, cancellationToken);
            return Read(buffer.Span[..Math.Min(buffer.Length, (int)Length / 10 + 1)]);
        }
    }

    private static HttpResponseMessage Stalled(HttpRequestMessage request, long length)
    {
        var range = Assert.Single(request.Headers.Range!.Ranges);
        var content = new StreamContent(new StallingStream());
        content.Headers.ContentRange = new ContentRangeHeaderValue(range.From!.Value, range.To!.Value, length);
        return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
    }

    /// <summary>A response body whose bytes never arrive.</summary>
    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_package_cannot_supply_another_games_manifest()
    {
        await using var context = new EaTestContext();
        var descriptor = new EaDownloadDescriptor(new Uri("https://download.dm.origin.com/test.zip"), context.Package.Length);
        using var stream = new EaRangeStream(context.Cdn, descriptor, _ => Task.FromResult(descriptor), CancellationToken.None);
        Assert.Throws<InvalidDataException>(() => new EaArchive(stream, EaTestContext.Offer with { ContentId = "different" }));
    }
}
