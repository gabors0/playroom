using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using playroom.Models;
using playroom.Services;
using playroom.ViewModels;
using playroom.Views;

namespace playroom.Tests;

/// <summary>Two real app windows on Avalonia's headless platform, with independent LibVLC engines.</summary>
internal static class Program
{
    private static MainWindowViewModel _vm = null!;
    private static MainWindow _window = null!;
    private static LibVlcMediaPlayer _engine = null!;
    private static PlayerViewModel Player => _vm.Player;
    private static long _playbackOrigin;

    [STAThread]
    public static int Main(string[] args)
    {
        var previews = args is ["--preview", ..] or ["--links", ..];
        var builder = AppBuilder.Configure<App>().UseHeadless(
            new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = !previews });
        if (previews) builder.UseSkia().WithInterFont();
        builder.SetupWithoutStarting();
        using var done = new CancellationTokenSource();
        var result = 1;
        Dispatcher.UIThread.Post(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("playroom-tests-");
            try
            {
                _engine = new LibVlcMediaPlayer();
                Check(_engine.IsAvailable, _engine.UnavailableReason ?? "LibVLC");
                _engine.PositionChanged += position =>
                    Interlocked.Exchange(ref _playbackOrigin, Environment.TickCount64 - (long)position.TotalMilliseconds);
                using var vm = new MainWindowViewModel(() => { }, _engine,
                    new JsonSettingsService(Path.Combine(directory.FullName, "settings.json")));
                _vm = vm;
                // most checks start from a restricted listener and promote them step by step
                if (args is not ["--preview", ..]) vm.NewMemberRole = RoomRole.Guest;
                _window = new MainWindow { DataContext = vm };
                _window.Show();
                if (args.Length == 0 || args is ["--lan"] or ["--smoke"])
                {
                    if (args is ["--smoke"])
                    {
                        using var peer = new WebRtcRoomTransport(new WebRtcSetup(), useStun: false);
                        Check(!peer.Closed.IsCancellationRequested, "native WebRTC library starts without signaling");
                    }
                    MediaImportChecks.Run();
                    ActivityChecks.Run();
                    await ActivityLabelChecks.RunAsync(directory);
                    await JellyfinChecks.RunAsync(directory);
                    ThemeAccentChecks.Run();
                    SettingsChecks.Run(directory);
                    await NameColorChecks.RunAsync(directory);
                    await BugFixChecks.RunAsync(directory);
                    await ExperienceChecks.CheckThemesAsync(directory);
                    await UpdateChecks.RunAsync(directory);
                    await TitleBarChecks.RunAsync(directory);
                    LanChecks.CheckAddresses();
                    await SyncChecks.CheckTimingAsync();
                    await StreamingChecks.RunAsync();
                    await BufferingChecks.RunAsync(directory);
                    var path = CreateSilence(directory);
                    var shorter = CreateSilence(directory, name: "Short.wav", seconds: 12);
                    await OsMediaChecks.RunAsync(directory, path, shorter);
                    await StreamingChecks.PlayBeforeCompletionAsync(path);
                    await StreamingChecks.CheckUploaderExitAsync(path);
                    await LanChecks.CheckRoomAsync(vm, directory, path, lan: args is ["--lan"]);
                    await HostAsync(path, shorter);
                }
                else if (args is ["--bug-fixes"])
                {
                    await BugFixChecks.RunAsync(directory);
                }
                else if (args is ["--updates"])
                {
                    await UpdateChecks.RunAsync(directory);
                }
                else if (args is ["--title-bar"])
                {
                    await TitleBarChecks.RunAsync(directory);
                }
                else if (args is ["--name-colors"])
                {
                    await NameColorChecks.RunAsync(directory);
                }
                else if (args is ["--os-media"])
                {
                    var path = CreateSilence(directory);
                    var shorter = CreateSilence(directory, name: "Short.wav", seconds: 12);
                    await OsMediaChecks.RunAsync(directory, path, shorter);
                }
                else if (args is ["--jellyfin"])
                {
                    await JellyfinChecks.RunAsync(directory);
                }
                else if (args is ["--buffering"])
                {
                    await StreamingChecks.RunAsync();
                    await BufferingChecks.RunAsync(directory);
                }
                else if (args is ["--missing-webrtc"])
                {
                    vm.SignalingUrlDraft = "http://127.0.0.1:1";
                    vm.SaveSignalingUrlCommand.Execute(null);
                    vm.CreateRoomCommand.Execute(null);
                    await ((IAsyncRelayCommand)vm.StartSignalingCommand).ExecuteAsync(null);
                    Check(vm.CurrentRoom?.IsHost == true && !vm.IsSignaling && !vm.HasInternetCode &&
                          vm.StatusError.Contains("WebRTC unavailable"), "missing WebRTC leaves the local room running");
                    vm.LeaveRoomCommand.Execute(null);
                    vm.InternetJoinDraft = "J7K2-MP9";
                    await ((IAsyncRelayCommand)vm.StartSignalingCommand).ExecuteAsync(null);
                    Check(!vm.IsConnecting && !vm.IsSignaling && vm.StatusError.Contains("WebRTC unavailable"),
                        "missing WebRTC clears the pending join");
                }
                else if (args is ["--preview", var folder, ..])
                {
                    if (args is [_, _, "--webrtc", var previewWorker])
                    {
                        await ExperienceChecks.PreviewRoomSetupAsync(vm, _window, folder, previewWorker);
                    }
                    else
                    {
                        await ExperienceChecks.PreviewAsync(vm, _window, CreateSilence(directory), folder,
                            args.Length == 3 ? args[2] : null);
                    }
                }
                else if (args is ["--links", var url, ..])
                {
                    if (args is [_, _, "--setup"])
                    {
                        foreach (var tool in new[] { "yt-dlp", "deno", "ffmpeg" })
                            await LinkImport.InstallToolAsync(directory.FullName, tool, CancellationToken.None);
                        Environment.SetEnvironmentVariable("PATH", directory.FullName + Path.PathSeparator +
                            Environment.GetEnvironmentVariable("PATH"));
                    }
                    await ExperienceChecks.LinkAsync(vm, _window, _engine, directory, url,
                        args is [_, _, "--webrtc", var worker] ? worker : null);
                }
                else if (args is ["--signaling", var service])
                {
                    var path = CreateSilence(directory);
                    var shorter = CreateSilence(directory, name: "Short.wav", seconds: 12);
                    await SignalingChecks.RunAsync(vm, directory, service, path);
                    await LanChecks.CheckRoomAsync(vm, directory, path, lan: false, service: service);
                    await HostAsync(path, shorter, service);
                }
                else if (args is ["--webrtc-listener", var origin, var invite])
                {
                    await ClientAsync(invite, CreateSilence(directory, name: "Upload.wav", upload: true), origin);
                }
                else if (args is ["--lan-listener", var address])
                {
                    await LanChecks.ListenAsync(vm, _engine, address);
                }
                else
                {
                    await ClientAsync(args[0], CreateSilence(directory, name: "Upload.wav", upload: true));
                }

                _window.Close();
                result = 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
            }
            finally
            {
                directory.Delete(recursive: true);
                done.Cancel();
            }
        });
        Dispatcher.UIThread.MainLoop(done.Token);
        return result;
    }

    internal static Process StartClient(params string[] args)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (Path.GetFileNameWithoutExtension(start.FileName) == "dotnet")
        {
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        }

        foreach (var argument in args)
        {
            start.ArgumentList.Add(argument);
        }

        var client = Process.Start(start)!;
        client.OutputDataReceived += (_, e) => { if (e.Data is not null) Console.WriteLine(e.Data); };
        client.ErrorDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine(e.Data); };
        client.BeginOutputReadLine();
        client.BeginErrorReadLine();
        return client;
    }

    private static async Task HostAsync(string path, string shorter, string? service = null)
    {
        _vm.UserName = "Owner";
        _vm.NewRoomNameDraft = "Test room";
        _vm.NewRoomPasswordDraft = "sample";
        _vm.CreateRoomCommand.Execute(null);
        Check(_vm.CurrentRoom is { IsHost: true, Members.Count: 1 }, "host started");
        await _vm.AddLocalFilesAsync([path, path]);
        Check(_vm.Queue.Count == 2 && _vm.Queue[0].Id != _vm.Queue[1].Id, "independent duplicate tracks");
        _vm.RemoveTrackCommand.Execute(_vm.Queue[1]);
        await _vm.AddLocalFilesAsync([shorter]);
        Check(_vm.Queue.Count == 2, "queued shorter second track");
        Player.PlayPauseCommand.Execute(null);
        await Until(() => _engine.Position.TotalSeconds > 0.4, "host playing");
        Check(_vm.CanSyncTrack(_vm.Queue[0]) && !_vm.CanSyncTrack(_vm.Queue[1]),
            "sync now enabled for current local track, disabled for non-current local track");

        if (service != null)
        {
            await ((IAsyncRelayCommand)_vm.StartSignalingCommand).ExecuteAsync(null);
            Check(_vm.HasInternetCode, "host issued a WebRTC invite for a second process");
        }

        var code = service == null ? _vm.CurrentRoom!.JoinCode : _vm.InternetCode;
        using var client = service == null ? StartClient(code) : StartClient("--webrtc-listener", service, code);
        await Until(() => Received("ready") || client.HasExited, "waiting for client");
        Check(Received("ready"), "client joined mid-track and sent chat");
        var clientOrigin = long.Parse(_vm.ChatMessages.First(m => m.Body.StartsWith("origin ")).Body[7..]);
        var difference = Math.Abs(clientOrigin - Interlocked.Read(ref _playbackOrigin));
        Check(difference < 250, $"mid-track engine position estimates differ by {difference} ms");
        Check(_vm.CurrentRoom!.Members.Count == 2 && _vm.CurrentRoom.Members[1].Name == "Client",
            "rename and membership");
        Check(Player.CurrentTrack == _vm.Queue[0], "guest cannot skip");
        Chat("welcome");
        await Until(() => RolePicker() is not null, "owner role picker");
        RolePicker()!.SetCurrentValue(SelectingItemsControl.SelectedItemProperty, RoomRole.Member);
        await Until(() => _vm.Queue.Count == 3, "member added a track");
        Check(_vm.Queue[2].AddedBy == "Client", "host assigned member");
        Check(_vm.Queue[2].IsRemote, "uploaded file uses the host proxy");
        await StreamingChecks.CheckRelayAsync(_vm.Queue[2].FileId, code, service);
        await Until(() => _vm.CurrentRoom.Members.Count == 2, "relay listener disconnected");
        RolePicker()!.SetCurrentValue(SelectingItemsControl.SelectedItemProperty, RoomRole.Admin);
        await Until(() => !Player.IsPlaying && Math.Abs(Player.Position - 6) < 0.05, "admin paused and sought");
        Check(!_engine.IsPlaying && Player.Volume == 50, "paused engine and independent volume");
        Chat("paused");
        await Until(() => _engine.Position.TotalSeconds > 6.1 && _engine.IsPlaying, "both resumed");
        Chat("resumed");
        await Until(() => Received("advance") && _vm.Queue.Count == 2, "admin controls and removal");
        RolePicker()!.SetCurrentValue(SelectingItemsControl.SelectedItemProperty, RoomRole.Guest);
        Player.Position = 19;
        await Until(() => Player.CurrentTrack == _vm.Queue[1] && _engine.IsPlaying && Player.Position < 5,
            "host auto-advance to shorter track");
        await Until(() => Received("clear"), "client followed auto-advance");
        Check(_vm.StatusError.Length == 0 && _engine.IsPlaying, "host stayed playing on shorter track");
        _vm.ClearQueueCommand.Execute(null);
        Check(_vm.IsClearQueuePending && _vm.Queue.Count == 2, "clear requires confirmation in a room");
        _vm.ConfirmClearQueueCommand.Execute(null);
        await Until(() => Received("cleared"), "clear confirmed");
        await _vm.AddLocalFilesAsync([path]);
        Player.NextCommand.Execute(null);
        Player.Position = 4;
        Chat("rejoin");
        await Until(() => _vm.ChatMessages.Any(m => m.IsSystem && m.Body == "Client left the room."),
            "leave removed member");
        await Until(() => Received("rejoined"), "rejoin restored paused state");
        _vm.LeaveRoomCommand.Execute(null);
        await client.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Check(client.ExitCode == 0, "client disconnected cleanly");
        _vm.CreateRoomCommand.Execute(null);
        Check(_vm.CurrentRoom?.IsHost == true, "port reusable");
        _vm.IsLocalMode = true;
        Check(_vm.IsLocalModePending && !_vm.IsLocalMode && _vm.CurrentRoom?.IsHost == true,
            "enabling local mode while hosting requires confirmation");
        _vm.ConfirmLocalModeCommand.Execute(null);
        await _vm.AddLocalFilesAsync([path]);
        Player.PlayPauseCommand.Execute(null);
        await Until(() => _engine.IsPlaying && _vm.CurrentRoom?.IsLocal == true, "solo mode still plays");
        Check(!_vm.CanSyncTrack(_vm.Queue[0]), "sync now disabled in solo mode");
        _vm.IsLocalMode = false;
        Check(_vm.IsLocalModePending && _vm.IsLocalMode,
            "switching back to online mode requires confirmation");
        _vm.ConfirmLocalModeCommand.Execute(null);
        Check(!_vm.IsLocalModePending && !_vm.IsLocalMode, "confirmed switch back to online mode");
        Console.WriteLine(service == null ? "PASS: two-process room and solo playback" :
            "PASS: two-process WebRTC playback, upload and relay");
    }

    private static ComboBox? RolePicker() => _window.GetVisualDescendants().OfType<ComboBox>()
        .FirstOrDefault(c => c.IsEffectivelyVisible && c.DataContext is RoomMemberViewModel { CanChangeRole: true });

    private static async Task ClientAsync(string code, string path, string? service = null)
    {
        _vm.UserName = "Guest";
        if (service == null)
        {
            _vm.SignalingUrlDraft = "";
            _vm.SaveSignalingUrlCommand.Execute(null);
            await CheckLocalJoinAsync(code);
        }
        else
        {
            _vm.SignalingUrlDraft = service;
            _vm.SaveSignalingUrlCommand.Execute(null);
            await JoinInternetAsync(code);
        }

        Check(_vm.CurrentRoom is { IsHost: false, Name: "Test room", Members.Count: 2 } &&
              _vm.Queue.Count == 2 && !_vm.CanControlPlayback && !_vm.CanAddMedia, "code join and snapshot");
        await CheckPlaybackAsync(path);
        _vm.LeaveRoomCommand.Execute(null);
        if (service == null)
        {
            _vm.LanAddressDraft = "localhost";
            _vm.JoinPasswordDraft = "sample";
            await ((IAsyncRelayCommand)_vm.JoinLocalCommand).ExecuteAsync(null);
        }
        else
        {
            await JoinInternetAsync(code);
        }

        Check(_vm.CurrentRoom?.LocalMember?.Role == RoomRole.Guest && _vm.Queue.Count == 1 &&
              !Player.IsPlaying && Player.Position == 4 && !_engine.IsPlaying, "paused rejoin");
        Chat("rejoined");
        await Until(() => !_vm.IsUserInRoom && _vm.StatusError.Contains("host"), "host exit");
    }

    private static async Task JoinInternetAsync(string code)
    {
        _vm.InternetJoinDraft = code;
        _vm.JoinPasswordDraft = "sample";
        await ((IAsyncRelayCommand)_vm.StartSignalingCommand).ExecuteAsync(null);
        Check(_vm.CurrentRoom?.ConnectionKind == RoomConnectionKind.JoinedOverWebRtc,
            "second process connected directly over WebRTC");
    }

    private static async Task CheckLocalJoinAsync(string code)
    {
        _vm.CreateRoomCommand.Execute(null);
        Check(_vm.CurrentRoom is null && _vm.StatusError.Contains("port"), "second host rejected");
        _vm.LanAddressDraft = "999.999.999.999";
        await ((IAsyncRelayCommand)_vm.JoinLocalCommand).ExecuteAsync(null);
        Check(_vm.CurrentRoom is null && _vm.StatusError.Contains("IPv4"), "invalid address rejected");
        _vm.JoinCodeDraft = code == "AAAA-AAA" ? "BBBB-BBB" : "AAAA-AAA";
        await ((IAsyncRelayCommand)_vm.JoinWithCodeCommand).ExecuteAsync(null);
        Check(_vm.CurrentRoom is null && _vm.StatusError.Contains("code"), "incorrect code rejected");
        _vm.JoinCodeDraft = code.ToLowerInvariant().Replace("-", "");
        _vm.JoinPasswordDraft = "wrong";
        await ((IAsyncRelayCommand)_vm.JoinWithCodeCommand).ExecuteAsync(null);
        Check(_vm.CurrentRoom is null && _vm.StatusError.Contains("password"), "incorrect password rejected");
        _vm.JoinPasswordDraft = "sample";
        await ((IAsyncRelayCommand)_vm.JoinWithCodeCommand).ExecuteAsync(null);
    }

    private static async Task CheckPlaybackAsync(string path)
    {
        Check(_vm.Queue.All(t => t.IsRemote && new Uri(t.Source.Location).IsLoopback), "local HTTP playback sources");
        await Until(() => _engine.IsPlaying && Interlocked.Read(ref _playbackOrigin) != 0, "client playing");
        Player.NextCommand.Execute(null);
        await Until(() => _vm.StatusError.Contains("role"), "host rejected guest command");
        _vm.ClearStatusError();
        _vm.UserName = "Client";
        Chat($"origin {Interlocked.Read(ref _playbackOrigin)}");
        Chat("ready");
        await Until(() => Received("welcome") && _vm.CanAddMedia, "chat and member permission");
        await Until(() => _vm.Queue[0].CachedPercent == 100 && !_vm.Queue[0].ShowCacheProgress &&
            _vm.Queue[1].CachedPercent == 100 && !_vm.Queue[1].ShowCacheProgress,
            "current and next tracks cached with progress bars hidden");
        Check(!_vm.CanEditQueue && !_vm.CanControlPlayback, "member restrictions");
        await _vm.AddLocalFilesAsync([path]);
        await Until(() => _vm.CanControlPlayback && _vm.Queue.Count == 3, "admin granted");
        Player.Volume = 14;
        Player.PlayPauseCommand.Execute(null);
        await Until(() => !Player.IsPlaying, "pause");
        Player.BeginSeek();
        Player.Position = 6;
        Player.EndSeek();
        await Until(() => Received("paused"), "host acknowledged paused seek");
        Player.PlayPauseCommand.Execute(null);
        await Until(() => Received("resumed") && _engine.Position.TotalSeconds > 6.1, "resumed position");
        Player.NextCommand.Execute(null);
        await Until(() => Player.CurrentTrack == _vm.Queue[1], "next");
        Player.PreviousCommand.Execute(null);
        await Until(() => Player.CurrentTrack == _vm.Queue[0], "previous");
        _vm.RemoveTrackCommand.Execute(_vm.Queue[2]);
        await Until(() => _vm.Queue.Count == 2 && Player.IsPlaying, "remove preserved playback");
        Chat("advance");
        await Until(() => !_vm.CanControlPlayback && Player.CurrentTrack == _vm.Queue[1] &&
            _engine.IsPlaying && Player.Position < 5, "guest followed auto-advance to shorter track");
        await Task.Delay(150);
        Check(_vm.StatusError.Length == 0, "no spurious seek error on shorter track");
        Chat("clear");
        await Until(() => _vm.Queue.Count == 0 && !Player.HasCurrentTrack && !_engine.IsPlaying, "clear stops playback");
        Chat("cleared");
        await Until(() => Received("rejoin"), "new queue ready");
    }

    private static bool Received(string text) => _vm.ChatMessages.Any(m => !m.IsSystem && m.Body == text);

    private static void Chat(string text)
    {
        _vm.ChatDraft = text;
        _vm.SendChatMessageCommand.Execute(null);
    }

    internal static void Check(bool success, string step)
    {
        if (!success)
        {
            throw new InvalidOperationException($"{step} failed. {_vm?.StatusError}");
        }

        Console.WriteLine($"{Environment.ProcessId}: {step}");
    }

    internal static async Task Until(Func<bool> condition, string step)
    {
        var timer = Stopwatch.StartNew();
        while (!condition() && timer.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(25);
        }

        Check(condition(), step);
    }

    internal static string CreateSilence(DirectoryInfo directory, string name = "Silent test.wav",
        int seconds = 20, bool upload = false)
    {
        var path = Path.Combine(directory.FullName, name);
        const int rate = 44100;
        var bytes = rate * 2 * seconds;
        using var wav = new BinaryWriter(File.Create(path));
        wav.Write("RIFF"u8);
        wav.Write(bytes + 36);
        wav.Write("WAVEfmt "u8);
        wav.Write(16);
        wav.Write((short)1);
        wav.Write((short)1);
        wav.Write(rate);
        wav.Write(2 * rate);
        wav.Write((short)2);
        wav.Write((short)16);
        wav.Write("data"u8);
        wav.Write(bytes);
        var samples = new byte[bytes];
        if (upload)
        {
            "relay test"u8.CopyTo(samples.AsSpan(bytes - 10));
        }

        wav.Write(samples);
        return path;
    }
}
