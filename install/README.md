# Kanizu Revit Installer

This folder supports two installation flows for a selected Revit year. The default target is Revit 2024. Revit 2027 is also supported.

Build the payload for the same year you install: `dotnet build -c Release -p:RevitYear=<year>` (see `Directory.Build.props`). Revit 2024 loads a .NET Framework 4.8 build and Revit 2027 loads a .NET 10 build, so one payload never serves both years.

1. `build-installer.ps1` (recommended): builds a real installer `.exe` with Inno Setup.
2. `install.ps1`: direct admin copy install for local/dev use.

## Build a setup EXE

Prerequisites:
- A built Kanizu Revit payload in `bin/Deploy/<year>/` or another output folder
- Native `draco_dec.dll` built with `pwsh ./native/build-draco.ps1` (required for PLATEAU 3D Tiles online import; pass `-RequireDraco` to fail if missing, as CI and release workflows do)
- Inno Setup 6 (`ISCC.exe`)

Command:

```powershell
pwsh ./install/build-installer.ps1 -RevitYear 2024
pwsh ./install/build-installer.ps1 -RevitYear 2027
```

Optional parameters:

```powershell
pwsh ./install/build-installer.ps1 -RevitYear <year> -SourceDirectory "C:\path\to\build\output" -Version <version> -IsccPath "C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
```

Output:
- `install/output/KanizuRevit-Setup-<year>-<version>.exe`

`<version>` is `major.minor.build`. Without `-Version`, the script reads it from `RevitGeoSuite.Shell.dll`, which carries the build's `KanizuVersion` (set in `Directory.Build.props`, default `0.1.0`; pass `-p:KanizuVersion=<version>` to `dotnet build`). The [Release workflow](../docs/releasing.md) takes an explicit version, channel and commit on `main`. Both installers use the same version.

## Stage release files

To regenerate `install/dist` from an existing build output:

```powershell
pwsh ./install/build-release.ps1 -RevitYear 2024
```

## Installer behavior

Revit 2027 moved the machine-wide add-ins folder from ProgramData to Program Files, and no longer reads ProgramData. The installers follow the selected year (`RevitAddinPaths.ps1`, mirrored in `RevitGeoSuite.iss`):

| Revit year | Add-ins folder (`<root>`) |
|---|---|
| 2026 and earlier (2024) | `C:\ProgramData\Autodesk\Revit\Addins\<year>\` |
| 2027 and later | `C:\Program Files\Autodesk\Revit\Addins\<year>\` |

- Installs the add-in payload to `<root>\KanizuRevit\` and the manifest to `<root>\KanizuRevit.addin`.
- Cleanly removes any legacy `RevitGeoSuite.addin` and `RevitGeoSuite\` folder during install/upgrade so both add-ins never load side-by-side.
- Removes any `KanizuRevit` or `RevitGeoSuite` copy for the same year from the other machine-wide folder, such as a Revit 2027 copy left in ProgramData.
- `uninstall.ps1` removes the add-in from both folders.
- Registers a normal uninstall entry in Windows Apps/Programs.
- Replaces any earlier install for the same Revit year, whatever its version. Setup does not compare versions. The updater requires a higher version, including for a rollback.
- Requires admin rights.

## Notes

- Revit must be restarted after install or uninstall.
- If the selected Revit year is not detected, the installer prompts for confirmation before continuing.

## Updates

Kanizu Revit checks GitHub for a newer release and installs it only after the user agrees.

1. At Revit startup, the add-in asks `https://api.github.com/repos/kanizu-org/kanizu-revit/releases/latest` in the background, with a 15-second timeout. If the request fails, the add-in does nothing. The **Check for updates** button runs the same check and always reports the result.
2. When a newer release has an installer for the running Revit year, a dialog offers **Install when Revit closes**, **Later**, and **Skip this version**. The skipped version is saved in `%LOCALAPPDATA%\KanizuRevit\update-settings.json`.
3. **Install when Revit closes** downloads `KanizuRevit-Setup-<year>-<version>.exe` and its `.minisig` file to `%LOCALAPPDATA%\KanizuRevit\updates\`. The add-in checks the minisign signature against the public key built in from `install/kanizu-revit.pub`. The trusted comment must be `<installer name> v<version>`, so an older signed installer cannot pass as a newer one. If the signature does not check, the add-in deletes both files and tells the user.
4. When Revit shuts down, the add-in checks the signature again. Then it starts a hidden PowerShell process that waits for Revit to exit, compares the installer's SHA-256 with the bytes that were checked, and runs the installer with `/SILENT`. Windows shows the usual administrator prompt.
5. If Revit closed before the installer ran, the next startup offers the downloaded installer again.

Only release builds check for updates. A release build is a build with `-p:KanizuVersion=<version>`, as the release workflow does. Local builds have no release version and never check.

The signature check is a small built-in minisign verifier in `src/RevitGeoSuite.Core/Updates/`: Ed25519 (RFC 8032) on `System.Numerics.BigInteger`, and BLAKE2b-512 for minisign's default prehashed signatures. It adds no DLL. BouncyCastle (about 6 MB) could load in a different version from another add-in in Revit's shared process, and NSec needs native libsodium and does not support .NET Framework 4.8. Legacy (not prehashed) signatures are refused.

## Release signing key

The `publish-release` job signs each installer with minisign and uploads `<installer>.minisig` beside it. If the `KANIZU_REVIT_MINISIGN_KEY` secret is missing, or the signature does not check against `install/kanizu-revit.pub`, the job fails and nothing is published.

`install/kanizu-revit.pub` is a placeholder until the real key is made. A build that contains the placeholder refuses every update. **Check for updates** then says so and links to the releases page. Builds released before the real key landed must be updated by hand once.

To make the key, do these steps once, on a trusted machine:

1. Install minisign 0.11 or later from https://github.com/jedisct1/minisign/releases.
2. Make the keypair. minisign asks for a password, which encrypts the secret key:

   ```
   minisign -G -p kanizu-revit.pub -s kanizu-revit.key
   ```

3. Copy `kanizu-revit.pub` over `install/kanizu-revit.pub` and merge it through a PR. Release builds made after that PR trust the key.
4. Store the secret key and its password as Actions secrets. Do not paste either into a chat, an issue, or a commit:

   ```
   gh secret set KANIZU_REVIT_MINISIGN_KEY --repo kanizu-org/kanizu-revit < kanizu-revit.key
   gh secret set KANIZU_REVIT_MINISIGN_PASSWORD --repo kanizu-org/kanizu-revit
   ```

   The second command prompts for the password. If you made the key with `minisign -G -W` (no password), skip the second command.
5. Back up `kanizu-revit.key` and its password in separate places, for example the key on an offline drive and the password in a password manager. If you lose either one, installed add-ins cannot be updated until a new build is installed by hand.
6. Delete any other copy of `kanizu-revit.key`. Never commit it.

The keypairs in `tests/RevitGeoSuite.Core.Tests/Updates/TestData/` are for the unit tests only. No build trusts them.
