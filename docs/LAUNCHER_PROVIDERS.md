# Adding a store provider to Crimson

Crimson is the launcher. All connected store accounts contribute to one library,
search, installed-games navigation and downloads view. There is no global active
store or launcher switch. A game or store result carries its provider identity;
that identity determines which implementation handles it.

Epic and Ubisoft Connect are production providers. [EA app](EA_INTEGRATION.md) is an
experimental native provider with title-limited standalone launch support. All three
use the same shared game pages and provider registry.

## Boundaries

`Crimson.Core/Providers` contains the portable contracts and shared services:

| Contract/service | Responsibility |
| --- | --- |
| `ILauncherProvider` | Stable ID, display name, authentication, library, optional installer/store |
| `ILauncherAuthentication` | Independent account state, validation/refresh, logout, and the signed-in identity (`GetUser`) the Accounts row shows; no tokens exposed to the shell |
| `ILauncherLibrary` | Normalized games, DLC relationships, status changes and provider-owned launch lifecycle |
| `ILauncherInstaller` | Supported actions, size estimates in bytes, queue/history, progress, cancellation and optional pause/shortcuts |
| `IInstallLanguageSource` (optional, on the installer) | Install languages a game offers, the default selection, and sizes for a chosen set; `InstallItem.Languages` carries the choice on Install and on Repair (language change) |
| `IInstallImportSource` (optional, on the installer) | Existing installations found on disk and validation of a folder the user picks before an `ActionType.Import` job is queued |
| `IInstallAddonSource` (optional, on the installer) | Owned add-ons that install and uninstall as their own jobs, and their sizes; shows them in the install dialog and in Properties |
| `ICloudSaveConflictSource` | A cloud-save engine that asks the user to resolve conflicts; the WinUI presenter binds every registered source. `CloudSaveConflict.AppName` is the qualified game ID |
| `ILauncherStore` | Public search results and provider-owned product/search URLs |
| `IProviderContentPolicy` | Trusted artwork destinations for the shared Windows shortcut service |
| `LauncherLibrary` | Merge connected accounts, isolate refresh failures and discard results from disconnected sessions |
| `LauncherStores` | Search all available stores concurrently, report the first stores' results while later ones are still searching and retain each result's origin |
| `LauncherInstaller` | Combined queue/history presentation and commands routed to the owning installer |
| `LauncherAuthentication` | Per-account connection state and sign-in requests; no application-wide login gate |

The existing Epic protocol engines are named `EpicAuthManager`,
`EpicLibraryManager`, `EpicInstallManager` and `EpicDownloadManager`, and are
located under `Providers/Epic`. The manifest and HTTP repository contract is
`IEpicGamesRepository`. These are Epic implementation details, not interfaces that
EA or Ubisoft must implement. Their namespaces are retained to keep this move
focused. `EpicLauncherProvider` maps Epic metadata into `LauncherGame`, so shared
view models never need Epic assets, namespaces, catalog IDs, image type strings,
exchange codes or manifests.

## Implementing a provider

1. Choose a stable lowercase slug, such as `ea` or `ubisoft`. Register a singleton
   `ILauncherProvider` in the WinUI composition root. Implement the services above
   with your own protocol types and dependencies. Do not add placeholder providers
   to the production registry before their account/library implementation works.
2. Return `LauncherGame` records containing `new GameId(providerId, nativeId)`, a
   title, optional cover/landscape images, DLC status, launch availability and a
   normalized `LauncherInstallation`. Native identifiers are opaque strings;
   identical IDs and titles from different stores remain distinct library entries.
3. Accept and emit **qualified** `AppName` strings in public library/installer
   calls and `InstallItem`s. Decode using `GameId.Parse`; reject foreign provider
   IDs before calling native code. The shared installer copies requests before
   handing them off; the Epic adapter translates them to/from its legacy IDs.
4. Keep account tokens, licenses, HTTP clients and all protocol objects inside
   the provider. Publish authentication state changes. Discard requests from an
   old account after logout/reconnect; the shared library also guards in-flight
   refresh results with a per-provider session generation. A failed store must
   not prevent the others from loading.
5. Return `Installer = null` or `Store = null` when unsupported. Advertise only
   implemented installer actions with `Supports(ActionType)`. Set
   `SupportsPause`, `SupportsShortcuts` and per-game `CanLaunch` truthfully. Shared
   controls disable unsupported actions rather than assuming Epic's features.
   Installer engines own execution/resume state; the shared view merges their
   queues, forwards each job's progress, and routes cancellation/pause by identity.
   Do not assume a process is a complete launch contract: the provider's
   `LaunchApp` owns helper lifetimes, IPC, license acquisition and cleanup.

Register a Windows frontend alongside the provider:

```csharp
services.AddSingleton<ILauncherProvider, EaLauncherProvider>();
services.AddSingleton<ILauncherFrontend, EaFrontend>();
services.AddSingleton<IProviderContentPolicy, EaContentPolicy>(); // if using remote shortcut artwork
```

Accounts are presented from the registry, not from per-provider code: every registered provider
becomes one `LauncherAccount` row carrying the store name, the signed-in person's name,
`StatusText`, and the Connect/Disconnect commands that act on that provider. Adding a third store
adds a third row with no shell changes.

`ILauncherFrontend.LibraryActions` is how a provider adds chrome to the shared library page (Epic
contributes "Import from Epic"). The shell renders whatever is registered and shows nothing when a
provider contributes no actions, so no shared page names a store.

`ILauncherFrontend.CreateSignInView` returns an `ILauncherSignInView` with its
`FrameworkElement`, initialize and close methods. Settings opens that view in a
per-account dialog. Password/MFA, embedded browser, external browser, device
authorization or a helper process can all be implemented here. Sign-in is not
forced into an Epic exchange-code method. Close must release browser/helper
resources and ignore completions after the view is disposed.

An optional `StorePageType` implements `ILauncherStoreView` to host that store's
browsing, checkout, popups and deep-link handling. It is hosted by the shared
Stores page; browsing it never filters the library. `EpicLoginPage`, `EpicStorePage`
and `EpicFrontend` demonstrate the integration.

## Persistence and compatibility

Use `ProviderDataPaths.ForProvider(crimsonDataRoot, providerId)` for each
provider's credentials, library cache, install state, manifests and support files.
EA and Ubisoft get separate `providers/ea` and `providers/ubisoft` directories.
Encrypt secrets with the platform credential protector and retain each provider's
trust policy. Do not reuse Epic's storage schema or authentication client.

Epic deliberately retains its existing root and JSON schemas, including its
installation resume state, so existing users do not need a destructive migration.
Shared settings remain at Crimson's root. `WebViewEnvironmentFactory.CreateAsync`
requires a provider ID and uses the same isolation rule for browser profiles,
preserving Epic's original profile path.

New install dialogs suggest `<install root>/<provider>/<game title>` for stores other
than Epic; Epic keeps its historical title-only suggestion so existing users are
not migrated. Titles are sanitized as a single directory component. Existing
installed-game paths are unchanged.

For filenames derived from opaque native IDs, use `ProviderDataPaths.GameFileKey`.
Never turn a native ID directly into an unchecked path. The shared Windows
shortcut manager accepts `LauncherGame` and a registered artwork policy. Without
an artwork policy it uses the Crimson icon. Existing Epic shortcut/icon filenames
are preserved; other providers get names and icon keys scoped to their provider.

Game shortcuts are Internet shortcuts (`.url`) to `crimson://launch?app=ea%3A123`; an
unpackaged build registers the protocol for its current location at startup. They never
target Crimson.exe: Windows resolves a running executable to a Start menu shortcut that
targets it and would show that game's icon for Crimson in the taskbar and Task Manager.
At startup, `.lnk` shortcuts from older builds (`--launch-game=ubisoft%3A123`) are
rewritten as `.url` shortcuts. Unqualified Epic arguments resolve to Epic; unknown
qualified provider IDs fail instead of falling back to Epic.

## EA and Ubisoft integration notes

The design was checked against the public proof-of-concepts:

- [EA-Desktop-RE](https://github.com/Foxtrot47/EA-Desktop-RE), inspected at
  `48af44054fcecc4afd1ccccc70beded1c9784041`: EA sign-in, entitlement/offer IDs,
  package/DiP installation, EA-issued licenses and managed LSX/helper supervision
  belong in the EA provider. Crimson ports these paths to C# rather than invoking
  Python. Application credentials are provisioned at build time and embedded in
  Crimson; signing in never requires an EA Desktop installation or executable.
- [Ubisoft-Connect-RE](https://github.com/Foxtrot47/Ubisoft-Connect-RE), inspected at
  `baebae37e9a7e981ddf7c99ed5fd5a6975ba9699`: password/2FA/remember-me sessions,
  product IDs, Demux ownership/download/cloud-save services, manifests/slices,
  named pipes and runtime supervision belong in the Ubisoft provider.

Neither prototype's protocol formats, runtime supervision or sign-in requirements
are approximated by fake Epic models. Both registered implementations contribute
games to the existing combined library automatically.

## Validation

Run `dotnet test Crimson.Core.Tests/Crimson.Core.Tests.csproj -c Release`.
`LauncherProviderTests` exercises three independent providers with duplicate native
IDs, combined presentation, account isolation, session races, capability checks,
installation routing and shortcut identity. `LauncherStoreTests` covers combined
search, store failure isolation and cancellation. Existing Epic parsing,
authentication, installation and security tests continue to exercise its adapter
dependencies. Windows CI additionally builds WinUI and runs the shortcut/platform
adapter tests.

The first additional provider is [Ubisoft Connect](UBISOFT_INTEGRATION.md): account authentication
through a native email/password/2FA form, the library from the Demux ownership service,
install/update/verify/repair/import/move/uninstall with language selection, native SDK session pipes,
live Denuvo authentication and cloud saves. Its embedded store page has its own web sign-in; Ubisoft
publishes no public store search API, so only product links and free browsing are implemented, not
cross-store search results.
Frontends can implement `ILauncherConfigurationFrontend` when a provider genuinely needs
user-supplied settings; Ubisoft does not.

The EA provider registers `EaAuthentication`, `EaCatalog`, `EaLibrary`, `EaInstallManager`,
`EaCloudSaves`, `EaBattlelog`, `EaContentPolicy` and `EaFrontend`; `EaLauncherProvider`
exposes its `EaStore`. `EaTitles` holds everything specific to one playable game. Its Windows
adapter provides machine identity, signed Touchup execution, WebView2 and the independent
`EADesktop.exe` session host. `Crimson.Core.Tests/Ea` uses synthetic accounts/packages and
loopback SDK connections; it does not require EA credentials, proprietary executables or
installed games.
