using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Crimson.Models;
using Crimson.Providers.Ea;

namespace Crimson.Core.Tests.Ea;

public sealed class EaCloudSavesTests : IDisposable
{
    private const string Criteria = """
        <saveFileCriteria>
          <exclude order="0">%Documents%/Game/save/settings.pro</exclude>
          <include order="1">%Documents%/Game/save/</include>
        </saveFileCriteria>
        """;
    private static readonly EaSession Session = EaTestContext.Session();
    private static readonly EaOffer Offer = EaTestContext.Offer with { MasterTitleId = "master", MultiplayerId = "mp", CloudSaveCriteria = Criteria };
    private readonly string _root = Path.Combine(Path.GetTempPath(), "crimson-ea-saves-" + Guid.NewGuid().ToString("N"));
    private readonly Cloud _cloud = new();
    private DateTimeOffset _now = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

    private string Saves => Path.Combine(_root, "Documents", "Game", "save");
    private string Provider => Path.Combine(_root, "provider");
    private EaInstalledGame Installed => new()
    { OfferId = Offer.OfferId, InstallPath = Path.Combine(_root, "game"), ManifestPath = "__Installer/installerdata.xml", Locale = "en_US" };

    public EaCloudSavesTests() => Directory.CreateDirectory(Path.Combine(_root, "Documents"));
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private Dictionary<string, string> Folders() => new(StringComparer.OrdinalIgnoreCase)
    { ["%Documents%"] = Path.Combine(_root, "Documents"), ["%Profile%"] = _root };
    private EaCloudSaves Create() => new(Provider, new EaCloudSync(new EaApi(new HttpClient(_cloud)), new HttpClient(_cloud)),
        Serilog.Core.Logger.None, _ => Folders(), () => _now);
    private void WriteSave(string name, string content)
    {
        var path = Path.Combine(Saves, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
    private string ReadSave(string name) => File.ReadAllText(Path.Combine(Saves, name));

    [Fact]
    public async Task The_first_upload_publishes_every_selected_file_and_another_computer_restores_it()
    {
        WriteSave("profile.pro", "progress");
        WriteSave("slots/1.sav", "slot");
        WriteSave("settings.pro", "local settings");
        await Create().SyncAfterExitAsync(Session, Offer, Installed);

        Assert.Equal(["%Documents%/Game/save/profile.pro", "%Documents%/Game/save/slots/1.sav"], _cloud.Names);
        Assert.Equal("write/test-user/master_mp", _cloud.LastWriteLock);
        Assert.Equal(0, _cloud.HeldLocks);

        Directory.Delete(Saves, recursive: true);
        Directory.Delete(Provider, recursive: true);
        await Create().SyncBeforeLaunchAsync(Session, Offer, Installed, CancellationToken.None);
        Assert.Equal("progress", ReadSave("profile.pro"));
        Assert.Equal("slot", ReadSave("slots/1.sav"));
        Assert.False(File.Exists(Path.Combine(Saves, "settings.pro")));
        Assert.Equal(0, _cloud.HeldLocks);
    }

    [Fact]
    public async Task A_newer_cloud_state_replaces_changed_files_and_drops_removed_ones_after_a_backup()
    {
        WriteSave("a.sav", "a1");
        WriteSave("b.sav", "b1");
        var saves = Create();
        await saves.SyncAfterExitAsync(Session, Offer, Installed);
        WriteSave("notes.txt", "never synced");
        File.Delete(Path.Combine(Saves, "notes.txt"));
        _cloud.Publish(("%Documents%/Game/save/a.sav", "a2"));

        await saves.SyncBeforeLaunchAsync(Session, Offer, Installed, CancellationToken.None);

        Assert.Equal("a2", ReadSave("a.sav"));
        Assert.False(File.Exists(Path.Combine(Saves, "b.sav")));
        var backups = Directory.GetFiles(saves.BackupRoot(Session, Offer), "*", SearchOption.AllDirectories);
        Assert.Equal(["a1", "b1"], backups.Select(File.ReadAllText).Order());
        Assert.DoesNotContain(Directory.GetFiles(Saves), file => file.EndsWith(EaCloudSaveRules.TemporaryExtension));
    }

    [Fact]
    public async Task Local_progress_is_uploaded_after_exit_and_extends_the_snapshot_history()
    {
        WriteSave("a.sav", "a1");
        var saves = Create();
        await saves.SyncAfterExitAsync(Session, Offer, Installed);
        WriteSave("a.sav", "a2");

        await saves.SyncBeforeLaunchAsync(Session, Offer, Installed, CancellationToken.None);
        Assert.Equal("a2", ReadSave("a.sav"));
        Assert.Single(_cloud.Snapshots);

        await saves.SyncAfterExitAsync(Session, Offer, Installed);
        Assert.Equal("a2", _cloud.Content("%Documents%/Game/save/a.sav"));
        Assert.Equal(2, _cloud.Snapshots.Distinct().Count());
        var uploads = _cloud.Uploads;
        await saves.SyncAfterExitAsync(Session, Offer, Installed);
        Assert.Equal(uploads, _cloud.Uploads);
    }

    [Theory]
    [InlineData(CloudSaveResolution.KeepLocal, "local", "local")]
    [InlineData(CloudSaveResolution.KeepCloud, "cloud", "cloud")]
    [InlineData(CloudSaveResolution.Skip, "local", "cloud")]
    public async Task Changes_on_both_sides_ask_the_user_once_and_follow_the_answer(CloudSaveResolution answer, string local, string cloud)
    {
        WriteSave("a.sav", "local");
        _cloud.Publish(("%Documents%/Game/save/a.sav", "cloud"));
        var asked = new List<CloudSaveConflict>();
        var saves = Create();
        saves.ConflictResolver = conflict => { asked.Add(conflict); return Task.FromResult(answer); };

        await saves.SyncBeforeLaunchAsync(Session, Offer, Installed, CancellationToken.None);
        if (answer != CloudSaveResolution.Skip) await saves.SyncAfterExitAsync(Session, Offer, Installed);

        Assert.Equal(EaTestContext.App, Assert.Single(asked).AppName);
        Assert.Equal(local, ReadSave("a.sav"));
        Assert.Equal(cloud, _cloud.Content("%Documents%/Game/save/a.sav"));
        Assert.Equal(answer == CloudSaveResolution.KeepCloud, Directory.Exists(saves.BackupRoot(Session, Offer)));
    }

    [Theory]
    [InlineData("%Documents%/Game/save/../../escape.sav")]
    [InlineData("%Documents%/Other/a.sav")]
    [InlineData("%Documents%/Game/save/settings.pro")]
    [InlineData("%Unknown%/a.sav")]
    [InlineData("C:/Windows/a.sav")]
    public async Task A_cloud_name_outside_the_games_saves_changes_nothing(string name)
    {
        _cloud.Publish(("%Documents%/Game/save/a.sav", "cloud"), (name, "hostile"));
        await Create().SyncBeforeLaunchAsync(Session, Offer, Installed, CancellationToken.None);
        Assert.False(Directory.Exists(Saves));
        Assert.Equal(0, _cloud.HeldLocks);
    }

    [Fact]
    public async Task Saves_deleted_in_the_game_return_only_before_the_next_launch()
    {
        WriteSave("a.sav", "a1");
        var saves = Create();
        await saves.SyncAfterExitAsync(Session, Offer, Installed);
        File.Delete(Path.Combine(Saves, "a.sav"));
        await saves.SyncAfterExitAsync(Session, Offer, Installed);
        Assert.False(File.Exists(Path.Combine(Saves, "a.sav")));
        Assert.Equal("a1", _cloud.Content("%Documents%/Game/save/a.sav"));
        await saves.SyncBeforeLaunchAsync(Session, Offer, Installed, CancellationToken.None);
        Assert.Equal("a1", ReadSave("a.sav"));
    }

    [Fact]
    public async Task Cloud_names_that_differ_only_in_case_change_nothing()
    {
        _cloud.Publish(("%Documents%/Game/save/a.sav", "one"), ("%Documents%/Game/save/A.sav", "two"));
        await Create().SyncBeforeLaunchAsync(Session, Offer, Installed, CancellationToken.None);
        Assert.False(Directory.Exists(Saves));
    }

    [Fact]
    public async Task A_formerly_synced_file_outside_the_current_rules_does_not_fail_a_download()
    {
        WriteSave("a.sav", "a1");
        WriteSave("b.sav", "b1");
        var saves = Create();
        await saves.SyncAfterExitAsync(Session, Offer, Installed);
        var narrowed = Offer with { CloudSaveCriteria = "<saveFileCriteria><include>%Documents%/Game/save/a.sav</include></saveFileCriteria>" };
        _cloud.Publish(("%Documents%/Game/save/a.sav", "a2"));
        var asked = 0;
        saves.ConflictResolver = _ => { asked++; return Task.FromResult(CloudSaveResolution.KeepCloud); };
        await saves.SyncBeforeLaunchAsync(Session, narrowed, Installed, CancellationToken.None);
        Assert.Equal(("a2", "b1"), (ReadSave("a.sav"), ReadSave("b.sav")));

        // The state was saved, so later progress is an ordinary upload instead of another conflict.
        WriteSave("a.sav", "a3");
        await saves.SyncAfterExitAsync(Session, narrowed, Installed);
        Assert.Equal((1, "a3"), (asked, _cloud.Content("%Documents%/Game/save/a.sav")));
    }

    [Fact]
    public async Task A_damaged_download_leaves_the_local_saves_alone()
    {
        WriteSave("a.sav", "a1");
        var saves = Create();
        await saves.SyncAfterExitAsync(Session, Offer, Installed);
        _cloud.Publish(("%Documents%/Game/save/a.sav", "a2"), ("%Documents%/Game/save/b.sav", "b2"));
        _cloud.Corrupt("b2");
        await saves.SyncBeforeLaunchAsync(Session, Offer, Installed, CancellationToken.None);
        Assert.Equal("a1", ReadSave("a.sav"));
        Assert.Equal(["a.sav"], Directory.GetFiles(Saves).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_failed_upload_publishes_nothing_and_the_next_exit_retries()
    {
        WriteSave("a.sav", "a1");
        var saves = Create();
        await saves.SyncAfterExitAsync(Session, Offer, Installed);
        WriteSave("a.sav", "a2");
        _cloud.FailUploads = true;
        await saves.SyncAfterExitAsync(Session, Offer, Installed);
        Assert.Equal("a1", _cloud.Content("%Documents%/Game/save/a.sav"));
        Assert.Equal(0, _cloud.HeldLocks);
        _cloud.FailUploads = false;
        await saves.SyncAfterExitAsync(Session, Offer, Installed);
        Assert.Equal("a2", _cloud.Content("%Documents%/Game/save/a.sav"));
    }

    [Fact]
    public async Task Status_is_reported_under_the_qualified_id_and_ends_idle()
    {
        WriteSave("a.sav", "a1");
        var saves = Create();
        var reported = new List<CloudSaveSyncStatus>();
        saves.SyncStatusChanged += (app, status) => { Assert.Equal(EaTestContext.App, app); reported.Add(status); };
        await saves.SyncAfterExitAsync(Session, Offer, Installed);
        Assert.Equal([CloudSaveSyncStatus.Checking, CloudSaveSyncStatus.Uploading, CloudSaveSyncStatus.Idle], reported);
    }

    [Theory]
    [InlineData("<include>%Documents%/Game/*.xml</include>", "deep/a.xml", true)]
    [InlineData("<include>%Documents%/Game/*.xml</include>", "a.sav", false)]
    [InlineData("<include>%Documents%/Game/PROFSAVE</include>", "PROFSAVE_backup", false)]
    [InlineData("<exclude>*.log</exclude><include>%Documents%/Game/</include>", "a.log", false)]
    [InlineData("<exclude>*.log</exclude><include>*.log</include><include>%Documents%/Game/</include>", "a.log", true)]
    [InlineData("<include>*.xml</include><include>%Documents%/Game/a.sav</include>", "b.xml", false)]
    [InlineData("<include>%Missing%/x/a</include><include>%Documents%/Game/</include>", "a.sav", true)]
    public void Rules_select_files_the_way_the_EA_app_does(string rules, string file, bool selected)
    {
        var parsed = EaCloudSaveRules.Parse($"<saveFileCriteria>{rules}</saveFileCriteria>", Folders())!;
        var path = Path.GetFullPath(Path.Combine(_root, "Documents", "Game", file));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        Assert.Equal(selected, parsed.FindFiles().Contains(path));
        if (selected) Assert.Equal(path, parsed.ToLocal(parsed.ToPortable(path)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not xml")]
    [InlineData("<saveFileCriteria><include>*.xml</include></saveFileCriteria>")]
    [InlineData("<saveFileCriteria><include>%Documents%/*.sav</include></saveFileCriteria>")]
    [InlineData("<saveFileCriteria><include>%Documents%/../x/a</include></saveFileCriteria>")]
    [InlineData("<saveFileCriteria><include>C:/Saves/a</include></saveFileCriteria>")]
    [InlineData("<saveFileCriteria><maybe>%Documents%/Game/</maybe></saveFileCriteria>")]
    public void Unclear_criteria_mean_no_cloud_saves(string criteria) =>
        Assert.False(Create().Supports(Offer with { CloudSaveCriteria = criteria }, null));

    [Fact]
    public void Saves_kept_in_the_game_folder_count_once_the_game_is_installed()
    {
        var saves = new EaCloudSaves(Provider, new EaCloudSync(new EaApi(new HttpClient(_cloud)), new HttpClient(_cloud)), Serilog.Core.Logger.None);
        var offer = Offer with { CloudSaveCriteria = "<saveFileCriteria><include>%InstallDir%/saves/*.sav</include></saveFileCriteria>" };
        Assert.False(saves.Supports(offer, null));
        Assert.True(saves.Supports(offer, _root));
    }

    [Theory]
    [InlineData("<include>%Documents%/Game/</include>")]
    [InlineData("<include>%Documents%/Game/</include><include>%Profile%/Game/</include>")]
    public async Task A_missing_save_folder_turns_cloud_saves_off_instead_of_stopping_the_launch(string rules)
    {
        // What Windows reports while Documents is on a drive that is not there.
        var folders = Folders();
        folders["%Documents%"] = "";
        var saves = new EaCloudSaves(Provider, new EaCloudSync(new EaApi(new HttpClient(_cloud)), new HttpClient(_cloud)),
            Serilog.Core.Logger.None, _ => folders, () => _now);
        var offer = Offer with { CloudSaveCriteria = $"<saveFileCriteria>{rules}</saveFileCriteria>" };
        Assert.False(saves.Supports(offer, null));
        await saves.SyncBeforeLaunchAsync(Session, offer, Installed, CancellationToken.None);
        Assert.Empty(_cloud.Names);
    }

    [Fact]
    public void Snapshot_ids_follow_the_reference_implementation()
    {
        // md5("a") and md5("b"), sorted and hashed again; repeated content counts once.
        var expected = Convert.ToBase64String(MD5.HashData([.. MD5.HashData("a"u8), .. MD5.HashData("b"u8)]));
        string Md5(string text) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(text)));
        Assert.Equal(expected, EaCloudManifest.CreateSnapshotId([Md5("b"), Md5("a"), Md5("b")]));
    }

    [Theory]
    [InlineData("2021-02-25T17:01:32ZZ")]
    [InlineData("2021-02-25T17:01:32Z")]
    public void Save_times_survive_reading_and_republishing_a_manifest(string time)
    {
        var manifest = EaCloudManifest.Parse($"""
            <manifest xmlns="http://origin.com/cloudsaves/manifest"><file href="content/8-53b0d0b4b93023bd86048aa04923a8b6" md5="U7DQtLkwI72GBIqgSSOotg==" size="8">
            <localName lastModified="{time}" created="{time}">%Documents%/save</localName></file></manifest>
            """);
        var republished = EaCloudManifest.Parse(Encoding.UTF8.GetString(manifest.ToXml()));
        var name = Assert.Single(Assert.Single(republished.Files).Names);
        var expected = new DateTimeOffset(2021, 2, 25, 17, 1, 32, TimeSpan.Zero);
        Assert.Equal((expected, expected), (name.Created, name.Modified));
    }

    /// <summary>EA's lock service and its S3 bucket, which must never see the account token.</summary>
    private sealed class Cloud : HttpMessageHandler
    {
        private readonly Dictionary<string, (byte[] Bytes, string? Encoding)> _objects = new(StringComparer.Ordinal);
        private int _locks;
        internal int HeldLocks;
        internal int Uploads;
        internal bool FailUploads;
        internal string? LastWriteLock;

        private EaCloudManifest Manifest => _objects.TryGetValue("manifest.xml", out var stored)
            ? EaCloudManifest.Parse(Text(stored)) : EaCloudManifest.Empty;
        internal IEnumerable<string> Names => Manifest.Files.SelectMany(file => file.Names).Select(name => name.Name).Order(StringComparer.Ordinal);
        internal IReadOnlyList<string> Snapshots => Manifest.Snapshots;
        internal string Content(string name) =>
            Text(_objects[Manifest.Files.Single(file => file.Names.Any(item => item.Name == name)).Href]);
        private static string Text((byte[] Bytes, string? Encoding) stored)
        {
            if (stored.Encoding != "gzip") return Encoding.UTF8.GetString(stored.Bytes);
            using var reader = new StreamReader(new GZipStream(new MemoryStream(stored.Bytes), CompressionMode.Decompress));
            return reader.ReadToEnd();
        }
        /// <summary>Publishes a state the way the EA app does, with a compressed manifest.</summary>
        internal void Publish(params (string Name, string Content)[] files)
        {
            var stored = files.Select(file =>
            {
                var bytes = Encoding.UTF8.GetBytes(file.Content);
                var item = new EaCloudFile(Convert.ToHexStringLower(MD5.HashData(bytes)), bytes.Length,
                    [new EaCloudName(file.Name, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)]);
                _objects[item.Href] = (bytes, null);
                return item;
            }).ToArray();
            var next = new EaCloudManifest(stored, []);
            using var manifest = new MemoryStream();
            using (var gzip = new GZipStream(manifest, CompressionLevel.Optimal))
                gzip.Write((next with { Snapshots = [.. Snapshots, next.SnapshotId] }).ToXml());
            _objects["manifest.xml"] = (manifest.ToArray(), "gzip");
        }
        internal void Corrupt(string content)
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            _objects[$"content/{bytes.Length}-{Convert.ToHexStringLower(MD5.HashData(bytes))}"] = ([0, .. bytes[1..]], null);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            return request.RequestUri!.Host == "cloudsync.juno.ea.com" ? Account(request, body) : Storage(request, body);
        }

        private HttpResponseMessage Account(HttpRequestMessage request, byte[] body)
        {
            Assert.Equal("synthetic-access", Assert.Single(request.Headers.GetValues("X-Origin-AuthToken")));
            var path = request.RequestUri!.AbsolutePath["/lock/".Length..];
            if (request.Method == HttpMethod.Post)
            {
                HeldLocks++;
                if (path.StartsWith("write/")) LastWriteLock = path;
                return Locked(new XElement("sync", new XElement("host", "bucket"), new XElement("root", "root"),
                    new XElement("manifest", "https://bucket.s3.amazonaws.com/manifest.xml?signed")));
            }
            Assert.Equal("lock-" + _locks, Assert.Single(request.Headers.GetValues("x-origin-sync-lock")));
            if (request.Method == HttpMethod.Delete) { HeldLocks--; return new HttpResponseMessage(HttpStatusCode.OK); }
            var wanted = XElement.Parse(Encoding.UTF8.GetString(body)).Element("request")!;
            // Every authorization renews the lock.
            return Locked(new XElement("authorizations", new XElement("request", new XAttribute("id", "0"),
                new XElement("url", "https://bucket.s3.amazonaws.com/" + ((string)wanted.Element("resource")!).TrimStart('/') + "?signed"),
                new XElement("headers", new XElement("header", new XAttribute("key", "Authorization"), new XAttribute("value", "AWS id:signature")),
                    wanted.Element("md5") is { } md5 ? new XElement("header", new XAttribute("key", "Content-MD5"), new XAttribute("value", md5.Value)) : null))));
        }

        private HttpResponseMessage Locked(XElement document)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(document.ToString(), Encoding.UTF8, "text/xml") };
            response.Headers.Add("x-origin-sync-lock", "lock-" + ++_locks);
            return response;
        }

        private HttpResponseMessage Storage(HttpRequestMessage request, byte[] body)
        {
            Assert.False(request.Headers.Contains("X-Origin-AuthToken"));
            var key = request.RequestUri!.AbsolutePath.TrimStart('/');
            if (request.Method == HttpMethod.Put)
            {
                if (FailUploads) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                if (key != "manifest.xml") Assert.Equal(MD5.HashData(body), request.Content!.Headers.ContentMD5);
                Uploads++;
                _objects[key] = (body, request.Content!.Headers.ContentEncoding.SingleOrDefault());
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            if (!_objects.TryGetValue(key, out var stored))
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("<Error><Code>NoSuchKey</Code></Error>") };
            var content = new ByteArrayContent(stored.Bytes);
            if (stored.Encoding is not null) content.Headers.ContentEncoding.Add(stored.Encoding);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }
}
