# AGENTS.md

playroom is an Avalonia desktop app (.NET 10) for listening to music together in sync, in private rooms. The same app runs as either the host or a client. For what it does, see [README.md](README.md). For architecture and roadmap questions, see [project_plan.md](project_plan.md). Read the plan only when a task needs it.

## Current state

- **Phase 1 (app shell) and Phase 2 (local audio playback) are done.**
  - Real local audio playback runs through `Services/IMediaPlayer.cs` (`Services/LibVlcMediaPlayer.cs` at runtime, `Services/NullMediaPlayer.cs` for the Avalonia designer), backed by `Models/MediaSource.cs` and `Services/AudioMetadataReader.cs`.
  - Rooms and members are still simulated locally by `Services/FakeRoomService.cs`.
- **Remaining fakes are stand-ins.** Later phases replace `FakeRoomService` with real networking (`IRoomTransport`). Don't build real networking features into it.
- **Stay inside the current phase's scope.** Leave out anything `project_plan.md` lists under "Things to avoid in the MVP".

## Commands

```sh
dotnet build        # must finish with 0 warnings and 0 errors
dotnet run
```

There are no tests yet.

## Conventions

- **MVVM with CommunityToolkit.Mvvm.**
  - View models derive from `ViewModelBase` (`ObservableObject`).
  - Properties are written by hand with `SetProperty(ref _field, value)`. Don't use `[ObservableProperty]` source generators.
  - Commands use `RelayCommand`.
- **Compiled bindings are on by default.** Give every view and `DataTemplate` an `x:DataType`.
- **Styling uses the Semi.Avalonia theme.** Use its tokens (`{DynamicResource SemiColor...}`) instead of hard-coded colors or custom brushes, so light and dark mode both work.
- **Room permissions live in `Models/RoomRole.cs`** as extension methods, e.g. `CanControlPlayback()`, `CanAddMedia()`, `CanEditQueue()`. Check roles through those methods, not inline comparisons.
- **Comments:**
  - Use `/// <summary>` on types.
  - Use short lowercase `//` comments on members and non-obvious logic.
- **File-scoped namespaces**, under `playroom.*`.
- **Commits follow Conventional Commits**, e.g. `feat(ui): ...`, `fix(ui): ...`, `chore: ...`. Add a body that explains what changed and why.
