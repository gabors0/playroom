using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using playroom.Models;
using playroom.Services;
using playroom.ViewModels;
using playroom.Views;

namespace playroom.Tests;

/// <summary>Self-update checks with a fake download server and no real network traffic.</summary>
internal static class UpdateChecks
{
    private const string Releases = "https://github.com/type-3-fun-studio/playroom/releases";
    private const string AssetName = "playroom-linux-x64.AppImage";
    private const UnixFileMode Executable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    internal static async Task RunAsync(DirectoryInfo directory)
    {
        CheckReleaseFiles();
        if (OperatingSystem.IsLinux())
        {
            CheckAppImageDetection(directory);
            await CheckAppImageInstallAsync(directory);
            await CheckRestartAsync(directory);
        }
        await CheckInnoInstallerAsync(directory);
        await CheckAutomaticUpdateAsync(directory);
        await CheckManualUpdateAsync(directory);
        await CheckFallbacksAsync(directory);
        Console.WriteLine("PASS: self-updates");
    }

    private static void CheckReleaseFiles()
    {
        var hash = new string('a', 64);
        string Asset(string name, string url, string size, string digest) =>
            $$"""{ "name": "{{name}}", "browser_download_url": "{{url}}", "size": {{size}}, "digest": {{digest}} }""";
        var json = $$"""
            [{ "tag_name": "v0.8.0", "draft": false, "prerelease": true, "html_url": "{{Releases}}/tag/v0.8.0", "assets": [
              {{Asset("good.AppImage", $"{Releases}/download/v0.8.0/good.AppImage", "5", $"\"sha256:{hash}\"")}},
              {{Asset("no-digest", $"{Releases}/download/v0.8.0/no-digest", "5", "null")}},
              {{Asset("short-digest", $"{Releases}/download/v0.8.0/short-digest", "5", "\"sha256:abc\"")}},
              {{Asset("empty", $"{Releases}/download/v0.8.0/empty", "0", $"\"sha256:{hash}\"")}},
              {{Asset("huge", $"{Releases}/download/v0.8.0/huge", "99999999999", $"\"sha256:{hash}\"")}},
              {{Asset("plain-http", $"{Releases.Replace("https", "http")}/download/v0.8.0/plain-http", "5", $"\"sha256:{hash}\"")}},
              {{Asset("other-repo", "https://github.com/someone/playroom/releases/download/v0.8.0/other-repo", "5", $"\"sha256:{hash}\"")}},
              {{Asset("climbs-out", $"{Releases}/download/../../../../someone/x/climbs-out", "5", $"\"sha256:{hash}\"")}}
            ] }]
            """;
        var update = UpdateChecker.FindNewerRelease(json, "v0.7.0");
        Check(update is { TagName: "v0.8.0", ReleaseUrl: $"{Releases}/tag/v0.8.0" }, "release page keeps the new repository owner");
        Check(update!.Assets is [{ Name: "good.AppImage", Size: 5 } file] && file.Sha256 == hash,
            "only verifiable files from this repository are kept");
        Check(UpdateChecker.FindNewerRelease("""[{ "tag_name": "v0.8.0" }]""", "v0.7.0") is { Assets.Count: 0 },
            "a release without files is still reported");
    }

    [SupportedOSPlatform("linux")]
    private static void CheckAppImageDetection(DirectoryInfo directory)
    {
        var image = Path.Combine(directory.FullName, "detected.AppImage");
        File.WriteAllText(image, "image");
        Check(AppImageInstaller.Detect(image, "/tmp/.mount_playroom", "/tmp/.mount_playroom/app/") is { } found &&
            found.ImagePath == image, "a running AppImage is detected");
        Check(AppImageInstaller.Detect(image, "/tmp/.mount_terminal", "/tmp/.mount_playroom/app/") is null &&
            AppImageInstaller.Detect(image, "/tmp/.mount_play", "/tmp/.mount_playroom/app/") is null,
            "an AppImage inherited from another app is ignored");
        Check(AppImageInstaller.Detect(null, null, "/opt/playroom/") is null &&
            AppImageInstaller.Detect("relative", "/tmp/a", "/tmp/a/app/") is null &&
            AppImageInstaller.Detect(image + ".gone", "/tmp/a", "/tmp/a/app/") is null,
            "other installs are not updated");

        var link = Path.Combine(directory.FullName, "linked.AppImage");
        File.CreateSymbolicLink(link, image);
        Check(AppImageInstaller.Detect(link, "/tmp/a", "/tmp/a/app/")?.ImagePath == image,
            "a symbolic link updates the file it points to");
    }

    [SupportedOSPlatform("linux")]
    private static async Task CheckAppImageInstallAsync(DirectoryInfo directory)
    {
        var folder = directory.CreateSubdirectory("appimage");
        var path = Path.Combine(folder.FullName, "My playroom.AppImage");
        var payload = RandomNumberGenerator.GetBytes(300_000);
        var asset = AssetFor(payload);
        File.WriteAllText(path, "old");
        File.SetUnixFileMode(path, Executable);

        // every bad download leaves the old file alone and nothing beside it
        async Task Rejects(string label, Func<HttpResponseMessage> respond)
        {
            var failed = false;
            try { await Installer(path, respond).InstallAsync(asset, null, CancellationToken.None); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException) { failed = true; }
            Check(failed && File.ReadAllText(path) == "old" && folder.GetFiles().Length == 1, label);
        }

        var altered = payload.ToArray();
        altered[1000] ^= 1;
        await Rejects("an altered download is rejected", () => Ok(altered));
        await Rejects("a truncated download is rejected", () => Ok(payload[..1000]));
        await Rejects("an oversized download is rejected", () => Ok([.. payload, 1]));
        await Rejects("a server error is rejected", () => new HttpResponseMessage(HttpStatusCode.NotFound));

        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            var stopped = false;
            try { await Installer(path, () => Ok(payload)).InstallAsync(asset, null, cancelled.Token); }
            catch (OperationCanceledException) { stopped = true; }
            Check(stopped && File.ReadAllText(path) == "old" && folder.GetFiles().Length == 1, "a cancelled download cleans up");
        }

        // a leftover from a crash is overwritten
        File.WriteAllBytes(UpdateDownload.PartialPath(path), new byte[400_000]);
        var percents = new List<double>();
        var installer = Installer(path, () => Ok(payload));
        using (var running = File.OpenRead(path))
        {
            await installer.InstallAsync(asset, new Inline(percents.Add), CancellationToken.None);
            using var reader = new StreamReader(running);
            Check(reader.ReadToEnd() == "old", "the running file stays readable after the swap");
        }
        Check(File.ReadAllBytes(path).AsSpan().SequenceEqual(payload) && folder.GetFiles().Length == 1,
            "a verified download replaces the AppImage under its own name");
        Check(File.GetUnixFileMode(path) == Executable, "the new AppImage keeps its permissions");
        Check(percents.Count > 0 && percents[^1] == 100 && percents.SequenceEqual(percents.Distinct().Order()),
            "download progress rises to 100%");

        var requests = 0;
        await Installer(path, () => { requests++; return Ok(payload); }).InstallAsync(asset, null, CancellationToken.None);
        Check(requests == 0, "an update already installed by another window is not downloaded again");

        // another window holds the partial file while it downloads
        File.WriteAllText(path, "old");
        using (var other = new FileStream(UpdateDownload.PartialPath(path), FileMode.Create, FileAccess.Write, FileShare.None))
        {
            other.Write(payload);
            other.Flush();
            var busy = false;
            try { await Installer(path, () => Ok(payload)).InstallAsync(asset, null, CancellationToken.None); }
            catch (IOException) { busy = true; }
            Check(busy && File.ReadAllText(path) == "old" && other.Length == payload.Length,
                "a second window leaves the first one's download alone");
        }
        File.Delete(UpdateDownload.PartialPath(path));

        var update = new UpdateInfo("v9.0.0", $"{Releases}/tag/v9.0.0", true, [asset with { Name = "playroom-win-x64.zip" }, asset]);
        Check(installer.FindAsset(update) == asset && installer.FindAsset(update with { Assets = [] }) is null,
            "the AppImage is picked from the release files");
        if (Environment.UserName != "root")
        {
            File.SetUnixFileMode(folder.FullName, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try { Check(installer.FindAsset(update) is null, "a read-only folder offers no in-app update"); }
            finally { File.SetUnixFileMode(folder.FullName, Executable); }
        }
        Check(folder.GetFiles().Length == 1, "checking write access leaves no files behind");
    }

    [SupportedOSPlatform("linux")]
    private static async Task CheckRestartAsync(DirectoryInfo directory)
    {
        var path = Path.Combine(directory.FullName, "restart me.AppImage");
        var started = path + ".started";
        File.WriteAllText(path, "#!/bin/sh\necho started > \"$0.started\"\n");
        File.SetUnixFileMode(path, Executable);
        var installer = new AppImageInstaller(path);

        installer.LaunchIfRequested();
        await Task.Delay(300);
        Check(!File.Exists(started), "closing normally does not start playroom again");
        Check(installer.RequestRestart(), "an existing AppImage can restart");
        installer.LaunchIfRequested();
        await Until(() => File.Exists(started), "a requested restart starts the AppImage");

        File.Delete(path);
        Check(!installer.RequestRestart(), "a moved AppImage cannot restart");
        installer.LaunchIfRequested();
    }

    private static async Task CheckInnoInstallerAsync(DirectoryInfo directory)
    {
        var app = directory.CreateSubdirectory("installed app").FullName;
        var other = directory.CreateSubdirectory("other").FullName;
        var running = app + Path.DirectorySeparatorChar;
        var setup = Path.Combine(directory.FullName, "updates", "playroom-win-x64-setup.exe");
        Check(InnoInstaller.Detect(running, null, running, setup) is { AllUsers: false } &&
            InnoInstaller.Detect(other, app, running, setup) is { AllUsers: true }, "an installed copy keeps its scope");
        Check(InnoInstaller.Detect(other, null, running, setup) is null && InnoInstaller.Detect(null, "", running, setup) is null,
            "a portable copy beside an installed one is not updated");

        var payload = RandomNumberGenerator.GetBytes(50_000);
        var asset = AssetFor(payload) with { Name = "playroom-win-x64-setup.exe" };
        var installer = new InnoInstaller(setup, allUsers: false, new HttpClient(new FakeServer(() => Ok(payload))));
        Check(installer.FindAsset(new("v9.0.0", $"{Releases}/tag/v9.0.0", true, [AssetFor([1]), asset])) == asset,
            "the setup file is picked from the release files");
        Check(!installer.RequestRestart(), "nothing to run before the download");
        await installer.InstallAsync(asset, null, CancellationToken.None);
        Check(File.ReadAllBytes(setup).AsSpan().SequenceEqual(payload) && installer.RequestRestart(),
            "the verified setup file is ready to run");
        Check(installer.Command.ArgumentList.SequenceEqual(["/SILENT", "/NOCANCEL", "/NORESTART", "/CURRENTUSER", "/relaunch=1"]) &&
            new InnoInstaller(setup, allUsers: true).Command.ArgumentList.Contains("/ALLUSERS"), "setup updates the same copy and reopens it");
    }

    private static async Task CheckAutomaticUpdateAsync(DirectoryInfo directory)
    {
        var exits = 0;
        var fake = new FakeInstaller();
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "update-auto.json"));
        using var vm = Model(settings, fake, () => exits++);
        var window = new MainWindow { DataContext = vm, Width = 960, Height = 560 };
        window.Show();
        try
        {
            var badge = window.FindControl<Border>("UpdateStatusBadge")!;
            Check(vm.CanSelfUpdate && vm.UpdateAutomatically, "automatic updates start on");

            await vm.CheckForUpdatesAsync();
            Layout(window);
            Check(fake.Installs == 1 && vm.IsUpdateDownloading && !badge.IsEffectivelyVisible,
                "an update downloads in the background without a badge");
            fake.Progress!.Report(42);
            await Until(() => vm.UpdateAboutLabel == "Downloading v9.0.0 (42%)", "About shows download progress");

            fake.Finish();
            await Until(() => vm.IsUpdateReady, "a finished download is ready");
            Layout(window);
            Check(badge.IsEffectivelyVisible && vm.UpdateLabel == "Restart to update" && !vm.UpdateOpensLink && exits == 0,
                "a finished update offers a restart and never restarts alone");

            var area = Area(badge, window);
            Check(Math.Abs(area.Right - (window.ClientSize.Width - 10)) < 1, "the update badge sits in the right corner");
            var inside = area.Deflate(badge.BorderThickness);
            var parts = badge.GetVisualDescendants().OfType<Button>().Select(b => Area(b, window)).ToArray();
            Check(parts.Length == 2 && parts.All(b => Math.Abs(b.Top - inside.Top) < 1 && Math.Abs(b.Bottom - inside.Bottom) < 1) &&
                Math.Abs(parts[0].Left - inside.Left) < 1 && Math.Abs(parts[0].Right - parts[1].Left) < 1 &&
                Math.Abs(parts[1].Right - inside.Right) < 1, "its two buttons fill the badge without dead space");

            await vm.CheckForUpdatesAsync();
            Check(fake.Installs == 1 && vm.IsUpdateReady, "checking again does not repeat the download");

            // hosting: ask first
            vm.CreateRoomCommand.Execute(null);
            vm.UpdateActionCommand.Execute(null);
            Layout(window);
            Check(vm.IsRestartPending && vm.HasPendingConfirmation && vm.RestartMessage.Contains("disconnect everyone") &&
                window.FindControl<Button>("CancelRestartButton")!.IsEffectivelyVisible && exits == 0, "restarting a hosted room asks first");
            vm.CancelRestartCommand.Execute(null);
            Check(!vm.HasPendingConfirmation && vm.CurrentRoom != null && !fake.RestartRequested && exits == 0,
                "cancelling a restart keeps the room");
            vm.ConfirmRestartCommand.Execute(null);
            Check(exits == 0 && !fake.RestartRequested, "a closed prompt cannot restart");
            vm.UpdateActionCommand.Execute(null);
            vm.ConfirmRestartCommand.Execute(null);
            Check(fake.RestartRequested && exits == 1, "confirming restarts playroom");

            fake.RestartRequested = false;
            vm.LeaveRoomCommand.Execute(null);
            vm.UpdateActionCommand.Execute(null);
            Check(!vm.IsRestartPending && fake.RestartRequested && exits == 2, "restarting outside a room needs no prompt");

            fake.CanRestart = false;
            vm.UpdateActionCommand.Execute(null);
            Check(exits == 2 && vm.StatusError.Contains("open it again"), "a moved file keeps playroom open");
        }
        finally { window.Close(); }
    }

    private static async Task CheckManualUpdateAsync(DirectoryInfo directory)
    {
        var fake = new FakeInstaller();
        var settings = new JsonSettingsService(Path.Combine(directory.FullName, "update-manual.json"));
        using var vm = Model(settings, fake);
        vm.UpdateAutomatically = false;
        Check(!settings.Load().UpdateAutomatically, "turning off automatic updates is saved");

        await vm.CheckForUpdatesAsync();
        Check(fake.Installs == 0 && vm.ShowStatusBarUpdate && vm.UpdateLabel == "Update to v9.0.0" && !vm.UpdateOpensLink,
            "manual updates wait for a click");
        vm.UpdateActionCommand.Execute(null);
        Check(fake.Installs == 1 && vm.ShowStatusBarUpdate && vm.UpdateLabel == "Downloading update…", "a click downloads the update");
        vm.UpdateActionCommand.Execute(null);
        Check(fake.Installs == 1, "a second click does not start another download");
        fake.Finish();
        await Until(() => vm.IsUpdateReady && vm.ShowStatusBarUpdate, "a manual update ends with a restart offer");

        // the setting also applies to an update already found
        var later = new FakeInstaller();
        using var toggled = Model(new JsonSettingsService(Path.Combine(directory.FullName, "update-manual.json")), later);
        await toggled.CheckForUpdatesAsync();
        toggled.UpdateAutomatically = true;
        Check(later.Installs == 1 && toggled.IsUpdateDownloading, "turning on automatic updates downloads the waiting one");
        toggled.UpdateAutomatically = false;
        await Until(() => !toggled.IsUpdateDownloading, "turning it off stops the background download");
        Check(toggled.UpdateLabel == "Update to v9.0.0" && !toggled.UpdateOpensLink, "a stopped download can be started by hand");
    }

    private static async Task CheckFallbacksAsync(DirectoryInfo directory)
    {
        var fake = new FakeInstaller();
        using (var vm = Model(new JsonSettingsService(Path.Combine(directory.FullName, "update-failed.json")), fake))
        {
            await vm.CheckForUpdatesAsync();
            fake.Fail(new IOException("disk full"));
            await Until(() => !vm.IsUpdateDownloading, "a failed download ends");
            Check(vm.UpdateOpensLink && vm.ShowStatusBarUpdate && vm.UpdateLabel == "New prerelease available" &&
                vm.UpdateCheckStatus == "Could not download the update.", "a failed download falls back to the release page");
        }

        var unsupported = new FakeInstaller { Supported = false };
        using (var vm = Model(new JsonSettingsService(Path.Combine(directory.FullName, "update-unsupported.json")), unsupported))
        {
            await vm.CheckForUpdatesAsync();
            Check(unsupported.Installs == 0 && vm.UpdateOpensLink && vm.ShowStatusBarUpdate,
                "a release without a usable file shows the link");
        }

        // closing mid-download cancels it
        var closing = new FakeInstaller();
        var closed = Model(new JsonSettingsService(Path.Combine(directory.FullName, "update-closing.json")), closing);
        await closed.CheckForUpdatesAsync();
        closed.Dispose();
        Check(closing.Token.IsCancellationRequested, "closing playroom stops the download");

        using var plain = Model(new JsonSettingsService(Path.Combine(directory.FullName, "update-none.json")), null);
        await plain.CheckForUpdatesAsync();
        Check(!plain.CanSelfUpdate && plain.UpdateOpensLink && plain.UpdateLabel == "New prerelease available",
            "other installs keep the release link");
    }

    private static MainWindowViewModel Model(JsonSettingsService settings, IUpdateInstaller? installer, Action? exit = null) =>
        new(exit ?? (() => { }), new NullMediaPlayer(), settings, updateInstaller: installer)
        {
            UpdateFetcher = (_, _) => Task.FromResult<UpdateInfo?>(
                new("v9.0.0", $"{Releases}/tag/v9.0.0", IsPrerelease: true, [AssetFor([1])]))
        };

    private static UpdateAsset AssetFor(byte[] payload) => new(AssetName,
        $"{Releases}/download/v9.0.0/{AssetName}", payload.Length, Convert.ToHexStringLower(SHA256.HashData(payload)));

    [SupportedOSPlatform("linux")]
    private static AppImageInstaller Installer(string path, Func<HttpResponseMessage> respond) =>
        new(path, new HttpClient(new FakeServer(respond)));

    private static HttpResponseMessage Ok(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    private static Rect Area(Visual visual, Window window) => new(visual.TranslatePoint(default, window)!.Value, visual.Bounds.Size);

    private static void Layout(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static async Task Until(Func<bool> condition, string label)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(50);
        Check(condition(), label);
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException($"FAIL: {label}");
        Console.WriteLine($"{Environment.ProcessId}: {label}");
    }

    private sealed class Inline(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    private sealed class FakeServer(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            return Task.FromResult(respond());
        }
    }

    /// <summary>An installer whose download finishes when the test says so.</summary>
    private sealed class FakeInstaller : IUpdateInstaller
    {
        private TaskCompletionSource _download = new();
        public bool Supported { get; init; } = true;
        public bool CanRestart { get; set; } = true;
        public bool RestartRequested { get; set; }
        public int Installs { get; private set; }
        public IProgress<double>? Progress { get; private set; }
        public CancellationToken Token { get; private set; }

        public void Finish() => _download.SetResult();
        public void Fail(Exception error) => _download.SetException(error);

        public UpdateAsset? FindAsset(UpdateInfo update) => Supported ? update.Assets[0] : null;

        public Task InstallAsync(UpdateAsset asset, IProgress<double>? progress, CancellationToken cancellation)
        {
            Installs++;
            Progress = progress;
            Token = cancellation;
            _download = new();
            return _download.Task.WaitAsync(cancellation);
        }

        public bool RequestRestart() => CanRestart && (RestartRequested = true);
        public void LaunchIfRequested() { }
    }
}
