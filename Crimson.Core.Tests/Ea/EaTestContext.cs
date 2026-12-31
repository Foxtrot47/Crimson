using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Crimson.Core;
using Crimson.Models;
using Crimson.Providers;
using Crimson.Providers.Ea;
using Crimson.Tests;
using Crimson.Utils;

namespace Crimson.Core.Tests.Ea;

internal sealed class EaTestContext : IAsyncDisposable
{
    internal const string App = "ea:test-offer";
    internal const string Manifest = """
        <DiPManifest>
          <buildMetaData><gameVersion version="1.0" /></buildMetaData>
          <contentIDs><contentID>1019521</contentID></contentIDs>
          <installMetaData>
            <locales>en_US,fr_FR</locales>
            <localeFilters>
              <includes locale="en_US"><include>audio/en/*</include></includes>
              <includes locale="fr_FR"><include>audio/fr/*</include></includes>
            </localeFilters>
          </installMetaData>
          <runtime><launcher uid="2-2"><name locale="en_US">Game</name><filePath>game.exe</filePath></launcher></runtime>
        </DiPManifest>
        """;
    internal static EaSession Session(string user = "test-user") => new(
        new EaTokenSet { AccessToken = "synthetic-access", RefreshToken = "synthetic-refresh", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) },
        new EaIdentity(user, "Synthetic Player", "12345", "US", "US", false, false, "0", false));
    internal static readonly EaOffer Offer = new()
    {
        OfferId = "test-offer",
        Title = "Test Game",
        ContentId = EaTitles.MohpaContentId,
        DisplayType = "FullGame",
        Platform = "PCWIN",
        PackageType = "DownloadInPlace",
        Downloadable = true,
        Version = "1.0",
        Locales = ["en_US", "fr_FR"]
    };

    internal const string AddonApp = "ea:test-addon";
    internal static readonly EaOffer Addon = new()
    {
        OfferId = "test-addon",
        Title = "Test Expansion",
        ContentId = "1031205",
        DisplayType = "Expansion",
        Platform = "PCWIN",
        PackageType = "DownloadInPlace",
        Downloadable = true,
        InstallationDirectory = "\\",
        ManifestPath = "\\__Installer\\DLC\\Xpack5\\__Installer\\installerdata.xml"
    };
    // Real add-on manifests carry no content ID.
    internal static byte[] AddonPackage { get; } = Zip(new Dictionary<string, byte[]>
    {
        ["__Installer/DLC/Xpack5/__Installer/installerdata.xml"] = Encoding.UTF8.GetBytes("""
            <game gameVersion="1.0.0.0" manifestVersion="3.0">
              <metadata><localeInfo locale="en_US"><title>Test Expansion</title></localeInfo></metadata>
              <executable><filePath>/__Installer/DLC/Xpack5/__Installer/Touchup.exe</filePath></executable>
            </game>
            """),
        ["Update/Xpack5/maps.sb"] = Encoding.UTF8.GetBytes("synthetic maps")
    });
    /// <summary>Add-ons the account owns besides the game; every one downloads <see cref="AddonPackage"/>.</summary>
    internal List<EaOffer> Addons { get; } = [];

    internal string Root { get; } = Path.Combine(Path.GetTempPath(), "crimson-ea-" + Guid.NewGuid().ToString("N"));
    internal string ProviderRoot => Path.Combine(Root, "provider");
    internal string GameRoot => Path.Combine(Root, "games", "Test Game");
    internal TestCredentialProtector Protector { get; } = new();
    internal EaClientSecrets Client { get; } = new()
    {
        ClientSecret = "synthetic-client",
        ProductionPcSignKeys = [Enumerable.Range(0, 32).Select(value => (byte)value).ToArray()]
    };
    internal EaSessionStore Sessions { get; }
    internal EaApi Api { get; }
    internal EaAuthentication Auth { get; }
    internal EaCatalog Catalog { get; }
    internal EaInstalledStore Installed { get; }
    internal EaInstallManager Installer { get; }
    internal Platform InstallPlatform { get; } = new();
    internal HttpClient Http { get; }
    internal HttpClient Cdn { get; }
    internal byte[] Package { get; set; } = Zip(new Dictionary<string, byte[]>
    {
        ["__Installer/installerdata.xml"] = Encoding.UTF8.GetBytes(Manifest),
        ["game.exe"] = Encoding.UTF8.GetBytes("synthetic game data"),
        ["audio/en/voice.bin"] = [1, 2, 3],
        ["audio/fr/voice.bin"] = [4, 5, 6],
        ["unassigned.bin"] = [7, 8],
        ["patch.eapatch"] = [9]
    });
    internal Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? ApiResponse { get; set; }
    internal Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? MetadataResponse { get; set; }
    internal Func<HttpRequestMessage, HttpResponseMessage>? CdnResponse { get; set; }
    internal Func<string, bool> IsRunning { get; set; } = _ => false;
    internal Func<string, LauncherGame?> FindGame { get; set; } = _ => null;
    internal Exception? ShortcutRemovalError { get; set; }
    internal Func<string, InstallPermissionCheckResult>? PermissionCheck { get; set; }
    internal string CatalogVersion { get; set; } = "1.0";
    internal int TokenRequests;
    internal int RangeRequests;
    internal int MetadataRequests;
    internal int MediaRequests;

    internal EaTestContext()
    {
        Directory.CreateDirectory(Root);
        Sessions = new EaSessionStore(ProviderRoot, Protector);
        Http = new HttpClient(new Handler(Respond));
        Cdn = new HttpClient(new Handler((request, _) =>
        {
            Interlocked.Increment(ref RangeRequests);
            return Task.FromResult(CdnResponse?.Invoke(request) ??
                Range(request, request.RequestUri!.AbsolutePath == "/addon.zip" ? AddonPackage : Package));
        }));
        Api = new EaApi(Http) { RetryDelay = TimeSpan.Zero };
        Auth = new EaAuthentication(Api, Sessions, Client, new Machine());
        Catalog = new EaCatalog(Auth, Api, ProviderRoot, Protector);
        Installed = new EaInstalledStore(ProviderRoot);
        Installer = CreateInstaller();
    }

    internal EaInstallManager CreateInstaller() => new(Auth, Catalog, Api, Cdn, Installed, InstallPlatform,
        new Shortcuts(this), app => FindGame(app), app => IsRunning(app), Serilog.Core.Logger.None, new Permissions(this))
    {
        CdnRetryDelay = TimeSpan.Zero
    };

    internal async Task Connect(EaSession? session = null)
    {
        await Sessions.SaveAsync(session ?? Session(), CancellationToken.None);
        Assert.Equal(AuthenticationStatus.LoggedIn, await Auth.CheckAuthStatus());
    }

    private async Task<HttpResponseMessage> Respond(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri!.AbsoluteUri == EaOAuth.TokenEndpoint) Interlocked.Increment(ref TokenRequests);
        if (ApiResponse is not null) return await ApiResponse(request, ct);
        if (request.RequestUri.AbsoluteUri == EaOAuth.TokenEndpoint)
            return Json(new { access_token = "renewed-access", expires_in = 3600 });
        using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        var query = document.RootElement.GetProperty("query").GetString()!;
        if (query.Contains("getCurrentUser"))
            return Json(new { data = new { requestCountry = "US", me = new { userId = "test-user", country = "US", personas = new[] { new { psd = "12345", displayName = "Synthetic Player", namespaceName = "cem_ea_id" } } } } });
        if (query.Contains("getLegacyEntitlements"))
            return Json(new { data = new { me = new { legacyEntitlements = new { items = Addons.Prepend(Offer).Select(offer => new { productId = offer.OfferId, status = "ACTIVE", entitlementType = "ORIGIN_DOWNLOAD" }) } } } });
        if (query.Contains("getLegacyCatalogDefs"))
            return Json(new
            {
                data = new
                {
                    legacyOffers = Addons.Prepend(Offer).Select(offer => new { offerId = offer.OfferId, displayName = offer.Title, contentId = offer.ContentId, primaryMasterTitleId = "76889", displayType = offer.DisplayType, softwarePlatform = "PCWIN", downloadPackageType = offer.PackageType, installationDirectory = offer.InstallationDirectory, dipManifestRelativePath = offer.ManifestPath.Replace('/', '\\'), isDownloadable = offer.Downloadable, softwareLocales = offer.Locales, downloads = new[] { new { gameVersion = offer.IsAddon ? "1.0.0.0" : CatalogVersion } } }),
                    gameProducts = new { items = new[] { new { originOfferId = Offer.OfferId, gameSlug = "test-game" } } }
                }
            });
        if (query.Contains("CrimsonGameMetadata"))
        {
            Interlocked.Increment(ref MetadataRequests);
            Assert.Null(request.Headers.Authorization);
            return MetadataResponse is not null ? await MetadataResponse(request, ct) :
                Json(new { data = new { gameProducts = new { items = Array.Empty<object>() } } });
        }
        if (query.Contains("CrimsonGameMedia"))
        {
            Interlocked.Increment(ref MediaRequests);
            Assert.Null(request.Headers.Authorization);
            return MetadataResponse is not null ? await MetadataResponse(request, ct) :
                Json(new { data = new { gameHubCollection = new { items = Array.Empty<object>() } } });
        }
        if (query.Contains("JitUrlRequest")) BeforeDownload();
        if (query.Contains("JitUrlRequest") && DownloadRefused)
            return Json(new { data = new { jitUrl = (object?)null }, errors = new[] { new { message = "past its fulfillment date", extensions = new { code = "FORBIDDEN" } } } });
        if (query.Contains("JitUrlRequest"))
        {
            var isAddon = document.RootElement.GetProperty("variables").GetProperty("offerId").GetString() != Offer.OfferId;
            return Json(new { data = new { jitUrl = new { url = $"https://download.dm.origin.com/{(isAddon ? "addon" : "synthetic")}.zip", archiveSize = (isAddon ? AddonPackage : Package).Length } } });
        }
        throw new InvalidOperationException("Unexpected synthetic EA API request.");
    }

    /// <summary>Answers download requests the way EA does for an owned offer it no longer delivers.</summary>
    internal bool DownloadRefused { get; set; }
    internal Action BeforeDownload { get; set; } = () => { };

    internal async Task<OperationSnapshot> Run(InstallItem item)
    {
        var finished = new TaskCompletionSource<OperationSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observe(OperationSnapshot snapshot)
        {
            if (snapshot.OperationId == item.OperationId && !snapshot.IsActive) finished.TrySetResult(snapshot);
        }
        Installer.OperationUpdated += Observe;
        try
        {
            Assert.True(Installer.TryAddToQueue(item));
            return await finished.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally { Installer.OperationUpdated -= Observe; }
    }

    internal static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    internal static HttpResponseMessage Range(HttpRequestMessage request, byte[] bytes)
    {
        var range = Assert.Single(request.Headers.Range!.Ranges);
        var start = checked((int)range.From!.Value);
        var end = checked((int)range.To!.Value);
        var content = new ByteArrayContent(bytes[start..(end + 1)]);
        content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, bytes.Length);
        return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
    }
    internal static byte[] Zip(IReadOnlyDictionary<string, byte[]> files)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var pair in files)
            {
                using var file = zip.CreateEntry(pair.Key, CompressionLevel.NoCompression).Open();
                file.Write(pair.Value);
            }
        return output.ToArray();
    }
    public async ValueTask DisposeAsync()
    {
        await Installer.DisposeAsync();
        // A refresh still running would write its cache into the folder being deleted.
        await Catalog.BackgroundRefresh.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        Http.Dispose();
        Cdn.Dispose();
        // Windows can hold a folder for a moment after the program using it has exited.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Delete(Root, recursive: true);
                return;
            }
            catch (Exception error) when (attempt < 50 && error is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(100);
            }
        }
    }

    internal sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => respond(request, ct);
    }
    internal sealed class Machine : IEaMachineProbe
    {
        public Task<EaMachineInputs> CollectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new EaMachineInputs("board", "serial", "bios", "serial", 1, "", "GenuineIntel", 1, 1, "CPU", "disk", []));
    }
    internal sealed class Platform : IEaInstallPlatform
    {
        internal int Setups;
        internal Func<Task>? OnSetup;
        internal IReadOnlyList<string> InstallFolders { get; set; } = [];
        public Task<IReadOnlyList<string>> FindInstallFoldersAsync(CancellationToken ct) => Task.FromResult(InstallFolders);
        public Task RunTouchupAsync(EaManifest manifest, EaInstalledGame installed, ActionType action, CancellationToken ct)
        {
            Setups++;
            return OnSetup?.Invoke() ?? Task.CompletedTask;
        }
        internal Func<string, Task> OnUnlock { get; set; } = _ => Task.CompletedTask;
        public Task UnlockFolderAsync(string folder, CancellationToken ct) => OnUnlock(folder);
        internal Func<string, bool>? OnCleanup { get; set; }
        public Task<bool> RunCleanupAsync(EaInstalledGame installed, CancellationToken ct) =>
            Task.FromResult(OnCleanup?.Invoke(installed.InstallPath) ?? true);
    }
    private sealed class Shortcuts(EaTestContext context) : IGameShortcutManager
    {
        public Task CreateAsync(LauncherGame game, GameShortcutLocation location, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Remove(LauncherGame game)
        {
            if (context.ShortcutRemovalError is { } error) throw error;
        }
    }
    private sealed class Permissions(EaTestContext context) : IInstallPermissionChecker
    {
        public InstallPermissionCheckResult Check(string folderPath) =>
            context.PermissionCheck?.Invoke(folderPath) ?? new FileSystemInstallPermissionChecker().Check(folderPath);
    }
}
