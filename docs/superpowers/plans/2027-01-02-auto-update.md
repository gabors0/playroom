# Automatic updates implementation plan

**Goal:** the AppImage updates itself from GitHub Releases.

**Architecture:** `UpdateChecker` finds a release and its files. An `IUpdateInstaller` chooses, downloads and applies the file for its platform. `MainWindowViewModel.Updates.cs` holds the state shown by the badge, About and the restart prompt.

**Spec:** [auto-update design](../specs/2027-01-02-auto-update-design.md)

## Constraints

- Build with 0 warnings. Hand-written `SetProperty` properties, Semi tokens, compiled bindings.
- Installs without an `IUpdateInstaller` behave exactly as before.

## Review focus

- `APPIMAGE` inherited from another app: never touch that file.
- Truncated, oversized or altered download: keep the old file and remove the partial one.
- Two playroom windows updating at once: never install a partial file.
- Read-only folder: show the link, not a failing update button.
- Restart while hosting: ask first, and cancelling changes nothing.

## Tasks

- [x] **1. Release files.** `UpdateAsset(Name, Url, Size, Sha256)` and `UpdateInfo.Assets` in `Services/UpdateChecker.cs`. Skip files with a missing digest, foreign URL or invalid size. Move to the new repository owner.
- [x] **2. AppImage installer.** `Services/IUpdateInstaller.cs` and `Services/AppImageInstaller.cs`. Tests in `Tests/UpdateChecks.cs`, run with `--updates`.
- [x] **3. State and setting.** `AppSettings.UpdateAutomatically = true`, `ViewModels/MainWindowViewModel.Updates.cs`, wiring in `App.axaml.cs`.
- [x] **4. UI.** Badge, About, settings toggle and restart prompt in `Views/`.
- [x] **5. Docs.** README, guide, development docs and `project_plan.md`.
- [x] **6. Windows installer.** `Services/InnoInstaller.cs` and `Services/UpdateDownload.cs`, a `/relaunch=1` option in `Packaging/playroom.iss`, covered by `Tests/Test-Installer.ps1`.
- [x] **7. Verify.** Full integration run, then update a real AppImage built with an older version number from GitHub.
