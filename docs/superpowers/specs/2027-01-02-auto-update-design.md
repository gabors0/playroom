# Automatic updates

**Why:** friends need matching versions, because a host can refuse guests running a different one. Today the app only links to the releases page.

## Behavior

- The AppImage checks GitHub at startup, then downloads a newer release in the background. Progress shows in Settings → About.
- The download is checked against the size and SHA-256 that GitHub publishes, then replaces the AppImage in place, keeping its name, location and permissions. The running app is unaffected. A failed download leaves the old file untouched.
- The status bar badge then reads **Restart to update**. Ignoring it means the next launch is the new version. playroom never restarts by itself, and asks first when a restart would end a room or clear a queue.
- **Update automatically** in Settings is on by default. When off, the badge reads "Update to v0.8.0" and downloads on click.
- The portable Windows zip, source builds, read-only folders, failed downloads and releases without a matching file keep the link to the release page.

## Windows installer

- Applies when playroom runs from the folder registered by `Packaging/playroom.iss`. A portable copy keeps the link.
- Downloads `playroom-win-x64-setup.exe` to `%LOCALAPPDATA%\playroom\updates`. **Restart to update** closes playroom, runs it with only a progress window, then opens the new version.
- Windows can't replace a running app, so ignoring the badge offers the restart again on the next launch. Installing while closing could collide with reopening the app or shutting down.
- An install for all users keeps its scope and asks for an administrator.

## Approaches

1. **Own small installer over GitHub Releases (chosen).** Needs no release changes and works with the existing version check.
2. AppImageUpdate with zsync. Smaller downloads, but adds a bundled tool and extra release files.
3. Velopack. Covers both platforms, but replaces the AppImage build and the Inno Setup installer.

## Constraints

- `APPIMAGE` can be inherited from another AppImage, such as a terminal. Only trust it when playroom itself runs from inside `APPDIR`.
- Only accept files from this repository's releases, now under `type-3-fun-studio`.
- The project version must match the release tag, otherwise the same update is offered forever. CI rejects a mismatch.
- Trust rests on HTTPS and the GitHub account. Releases are not signed separately.

## Not included

- Delta downloads, rollback and periodic checks while the app is open.
- Flatpak, which is no longer planned.
