# Installing and releasing Crimson

## Install a GitHub release

A release contains these files:

- `Crimson-X.Y.Z-win-x64.zip`: portable application with a self-contained .NET runtime
- `Crimson-X.Y.Z-win-x64.msix`: raw unsigned MSIX package
- `SHA256SUMS.txt`: SHA-256 checksums for the downloadable files

CI publishes unsigned assets only. Signing stays on a workstation that holds the code-signing key, so a release can be produced without any signing secret. Building `Crimson.WinUI` does require the private EA application credentials described under [EA application credentials](#ea-application-credentials).

### Portable ZIP

Download and extract `Crimson-X.Y.Z-win-x64.zip`, then run `Crimson.exe`. The portable build does not require certificate installation.

The portable build requires the [Microsoft Edge WebView2 Evergreen Runtime](https://developer.microsoft.com/microsoft-edge/webview2/#download-section) for Epic sign-in and Store access. It is already present on most current Windows installations but is not bundled in the portable ZIP.

### Unsigned MSIX

`Crimson-X.Y.Z-win-x64.msix` is a raw unsigned package, not a Partner Center submission container. Standard Windows installation requires a trusted signature. Use the portable ZIP unless you intend to sign the MSIX yourself, or build a locally signed MSIX with the steps below.

The unsigned build validates the raw MSIX extracted from its Store upload container, but keeps the `.msixupload` in staging. Partner Center upload containers are not attached to public CI releases.

The Store package and a sideloaded MSIX share the same package identity, so they cannot be installed side by side. They also share Windows-managed package data. The portable build instead uses `%LOCALAPPDATA%\Crimson` directly.

### Verify downloads

Compare a downloaded file against its entry in `SHA256SUMS.txt`:

```powershell
Get-FileHash .\Crimson-X.Y.Z-win-x64.zip -Algorithm SHA256
Get-FileHash .\Crimson-X.Y.Z-win-x64.msix -Algorithm SHA256
```

## In-app updates

Portable builds update themselves from **Settings → Updates**; Store and MSIX builds hide the section and update through Windows.

Crimson queries the latest GitHub release for `Foxtrot47/Crimson` and only offers it when:

- it is not a draft or pre-release, with a plain `X.Y.Z` tag
- it includes `Crimson-X.Y.Z-win-x64.zip` and `SHA256SUMS.txt` under those exact names
- both assets are served over HTTPS from GitHub

Do not rename these assets—releases without them are ignored.

### How it works

- **Download & verify:** Automatic checks download the ZIP in the background to `%LOCALAPPDATA%\Crimson\updates`, verify its SHA-256 against `SHA256SUMS.txt`, and unpack it with path-traversal and size checks.
- **Install & rollback:** Staged updates apply on exit, immediately via **Restart to update** (once no game or download is active), or before the window opens on the next plain launch if Crimson was killed or restarted by Windows. The staged `Crimson.exe --apply-update` backs up replaced files first so failures restore the previous build, and tracks installed files in `.crimson-files` to prune stale ones without touching user files.
- **Permissions & trust:** The install folder must be writable by the current user; otherwise Settings links to the release page. Updates are verified by `SHA256SUMS.txt` rather than a code signature, so security depends on protecting the repository and `release` environment.

### Test locally without publishing

`scripts/fake-update-server.py` serves a local fake release API (Debug builds only):

```powershell
python scripts/fake-update-server.py
$env:CRIMSON_UPDATE_API = "http://127.0.0.1:8099"
```

- Installs go to `%TEMP%\crimson-update-sandbox` (or `CRIMSON_UPDATE_INSTALL_DIR`), never the running build folder.
- Pass `--bad-checksum` to test verification failure or `--speed` to throttle downloads.
- The served build still reports its own version, so the restarted app keeps seeing the fake update until you stop the server.

## License and corresponding source

Binary distributions include the repository's `LICENSE.txt`. Release validation checks that the portable output and both MSIX variants contain an identical copy.

Publish the source matching each distributed binary, including build scripts and required dependency information. For release `X.Y.Z`, link to `https://github.com/Foxtrot47/Crimson/tree/X.Y.Z` next to the binary downloads and in the Microsoft Store listing. Verify that the tag is public and identifies the source actually used to build that package. Do not publish packages built from uncommitted changes under an unrelated source tag.

The EA application credentials embedded in `Crimson.dll` are a build-time configuration input, not source code, and are not published in the repository. Every other input to the binary is in the tagged source.

## EA application credentials

The EA provider embeds application-only OAuth credentials and `pc_sign` keys (schema `1`, see [EA_INTEGRATION.md](EA_INTEGRATION.md#build-provisioning)). They are never committed. Builds of `Crimson.WinUI` fail early when they are missing.

- **CI and release workflows** read the `EA_CLIENT_CREDENTIALS_JSON` repository secret. Its value is the complete contents of a provisioned `.local\ea-client.json`, for example `Get-Content .local\ea-client.json -Raw | gh secret set EA_CLIENT_CREDENTIALS_JSON`. The CI build writes it to the runner's temporary directory and passes that path through `EaClientCredentialsPath`. Runs from forks receive no secrets, so they run every test but skip building `Crimson.WinUI`; the release workflow fails without the secret.
- **`build-release.ps1`** uses `EA_CLIENT_CREDENTIALS_JSON` when set, otherwise `EaClientCredentialsPath`, otherwise `.local\ea-client.json`. It validates the schema without printing the value, writes the secret to a temporary file only for the build, deletes it during cleanup, and verifies that the portable output and both MSIX variants contain `EADesktop.exe` as a copy of `Crimson.exe` and no loose credential file.

## Store display name

The reserved Partner Center name is **Crimson Launcher**. Both `Package/Properties/DisplayName` and the application's `uap:VisualElements/@DisplayName` must use that exact name. Windows may show it in Start and installed-app listings. The title bar, tray, and in-app UI keep the **Crimson** branding.

This does not change the package identity `Foxtrot47.CrimsonLauncher`, publisher, signing certificate, or Store ID `9P6MZFN90NN8`. Release validation checks the source and generated package display names against this confirmed reservation; it does not query Partner Center.

## Versioning

The first stable release is `1.0.0`, with MSIX version `1.0.0.0`. `Directory.Build.props` defines the product, assembly, file, and default package versions. Keep `Package.appxmanifest` synchronized with the product version and leave the fourth MSIX component at zero.

For future releases, bump the version in source before creating the matching `X.Y.Z` tag. The release build rejects a version that does not match `Directory.Build.props`.

## Build locally with an existing signing key

Close Crimson first. The build clears generated `Crimson.WinUI/bin` and `Crimson.WinUI/obj` between package variants; it does not install or launch the application. Existing release directories are not overwritten.

Use the existing code-signing certificate in the current user's Personal certificate store. This does not generate a new certificate or export its private key:

```powershell
./scripts/build-release.ps1 -Version 1.0.0 -MsixVersion 1.0.0.0 `
  -CertificateThumbprint '<existing certificate thumbprint>' `
  -OutputDirectory './dist/1.0.0' -SkipCertificateTrust
```

`-SkipCertificateTrust` leaves certificate trust stores unchanged. Signature verification must succeed using the workstation's existing trust configuration. Without that switch, the pipeline temporarily trusts the public certificate and removes only trust added by that build afterward. The exported `.cer` contains the same public certificate, never the private key.

## Publish a release

Bump the version in `Directory.Build.props` and `Package.appxmanifest` on `main`, then dispatch the release workflow from `main`. It rejects a version whose `X.Y.Z` tag or GitHub Release already exists, maps the version to MSIX version `X.Y.Z.0`, runs both test suites, builds the assets, verifies package identity, creates the tag, and publishes the release.

Release notes come only from the matching `## [X.Y.Z]` entry in `CHANGELOG.md`, like RaceDock. Missing or empty entries stop the release. GitHub-generated contributor mentions and commit-history dumps are not used.

No signing secret is required. The workflow calls `./scripts/build-release.ps1 -Unsigned`, which skips the certificate import, signature verification, and `.cer` export. The `EA_CLIENT_CREDENTIALS_JSON` secret is still required to build.

Protect the `release` environment with required reviewers. Protect release tags and do not allow tags to be moved or reused.

### Preserve the existing signing key

Routine releases must reuse the existing signing certificate and private key. Do not generate a replacement certificate or rotate the key while preparing a release: doing so changes the trust chain for existing installations.

Local signing uses the current user's existing Personal-store certificate by thumbprint. `build-release.ps1` accepts either that thumbprint or the `MSIX_PFX_BASE64` and `MSIX_PFX_PASSWORD` secrets for a workstation that has no imported key.

A signing build imports the PFX only for that run, timestamps and verifies the public MSIX, exports the matching public CER, and removes only certificates imported by that build in an unconditional cleanup block. Partner Center receives an unsigned `.msixupload` for Microsoft to sign.

The certificate subject must be exactly `CN=B3628FD3-BCE4-4EF1-ADE8-7B0F73A4FC3F` and it must contain the Code Signing EKU. Reuse the same certificate for every signed MSIX so existing installations retain a stable trust chain, and keep an encrypted recovery copy outside GitHub. Never print secret values or commit signing material to the repository.
