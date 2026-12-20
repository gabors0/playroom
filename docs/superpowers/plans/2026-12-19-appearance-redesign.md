# Appearance Redesign Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Replace the five overlapping Appearance rows with three single-source rows: Theme, Accent, Background.

**Architecture:** Doki becomes a `ThemePreference` value; accent is one choice stored in the existing `AccentMode` + `Preset` + `CustomAccent` fields (with `AccentMode.Default` meaning "the palette color named by `Preset`"); background becomes an explicit `BackgroundSource`. A one-time load migration (`AppearanceVersion` 0 → 1) maps old profiles.

**Tech Stack:** .NET 10, Avalonia, Semi.Avalonia, CommunityToolkit.Mvvm; headless checks in `Tests/`.

**Spec:** `docs/superpowers/specs/2026-12-19-appearance-redesign-design.md`

## Global Constraints

- `dotnet build` finishes with 0 warnings, 0 errors.
- MVVM: hand-written `SetProperty` properties, `RelayCommand`, compiled bindings with `x:DataType`.
- Semi tokens only (`{DynamicResource SemiColor...}` / existing `Playroom*` resources), no hard-coded colors.
- Appearance preferences stay local. Conventional Commits with a body.
- Tests: `dotnet run --project Tests/playroom.Integration.csproj` (needs port 48392 free); `Check(cond, label)` from `Tests/Program.cs`.

## Review Focus

- Profile with Doki + Black saved: stays Black, Doki id kept for later → Task 1 check.
- Switching Doki → Light → Doki restores the same Doki theme → Task 2 check.
- Leaving Doki while Background = Doki artwork → Background becomes None, no image shown → Task 2 check.
- Background = Image with a file that has since been deleted → loads as None → Task 1 check.
- Custom accent picked, then a palette circle, then System: exactly one circle shows selected each time → Task 2 check.

---

### Task 1: Settings model and migration

**Files:**
- Modify: `Models/AppSettings.cs`, `Services/JsonSettingsService.cs`
- Test: `Tests/SettingsChecks.cs`

**Interfaces:**
- Produces: `ThemePreference.Doki = 4`; `enum BackgroundSource { None = 0, DokiArtwork = 1, Image = 2 }`; `AppSettings.Background` (`BackgroundSource`, default `None`); `AppSettings.AppearanceVersion` (`int`, default `0`; `Load()` always returns `1`). `ShowDokiArtwork` stays in the record (read only for migration).

- [ ] **Step 1: Add failing checks to `SettingsChecks.Run`**

```csharp
File.WriteAllText(path, """{"Theme":2,"DokiThemeId":"abc","Preset":"Aurora","AccentMode":2,"ShowDokiArtwork":true}""");
Check(settings.Load() is { Theme: ThemePreference.Doki, DokiThemeId: "abc", AccentMode: AccentSource.Default,
        Preset: "Aurora", Background: BackgroundSource.DokiArtwork, AppearanceVersion: 1 },
    "legacy Doki, palette and artwork settings migrate to the new appearance model");
File.WriteAllText(path, """{"Theme":3,"DokiThemeId":"abc"}""");
Check(settings.Load() is { Theme: ThemePreference.Black, DokiThemeId: "abc" }, "legacy Black + Doki stays Black");
File.WriteAllText(path, """{"Theme":1,"DokiThemeId":"abc","AppearanceVersion":1}""");
Check(settings.Load().Theme == ThemePreference.Dark, "migration runs only once");
File.WriteAllText(path, """{"Background":2,"CustomBackgroundPath":"/missing/x.png","AppearanceVersion":1}""");
Check(settings.Load().Background == BackgroundSource.None, "image background with a missing file loads as None");
```

Also update the existing `settings.Save(new AppSettings("Listener", ThemePreference.Black, ...))` check to expect `AppearanceVersion: 1`.

- [ ] **Step 2: Run tests, expect build failure** (`ThemePreference.Doki` undefined).

- [ ] **Step 3: Implement** the enum/record additions and, in `Load()`, when `stored.AppearanceVersion < 1`: `Theme = Doki` if `DokiThemeId` non-empty and `Theme != Black`; `AccentMode = Default` if `Preset != "Default"`; `Background = Image` if `DokiThemeService.IsValidLocalImage(CustomBackgroundPath)`, else `DokiArtwork` if `ShowDokiArtwork`, else `None`. After migration: `Background = Image` without a valid image → `None`; undefined `Background` enum → `None`. Always return `AppearanceVersion = 1`.

- [ ] **Step 4: Run tests, expect the new checks to pass.**

- [ ] **Step 5: Commit** `feat(settings): migrate appearance preferences to theme/accent/background model`.

### Task 2: View model — one source per decision

**Files:**
- Modify: `ViewModels/MainWindowViewModel.Studio.cs` → rename to `ViewModels/MainWindowViewModel.Appearance.cs`; `ViewModels/MainWindowViewModel.Doki.cs`, `ViewModels/MainWindowViewModel.cs`, `Views/MainWindow.Studio.cs`, `Views/ThemeResourceApplier.cs`, `Services/ThemeAccentResolver.cs`
- Test: `Tests/ExperienceChecks.cs` (`CheckThemesAsync`), `Tests/ThemeAccentChecks.cs` if it references removed members

**Interfaces:**
- Consumes: Task 1 settings.
- Removes: `AccentSwatch`, `AccentSwatches`, `QuickAccentSwatches`, `ThemeAccentResolver.QuickSwatches`, `SelectAccentSwatchCommand`, `UseDefaultThemeCommand`, `CanCustomizeAccent`, `IsCustomAccentMode`, `AccentHint`, `HasAccentHint`, `ClearDokiThemeCommand`, `ShowDokiArtwork`.
- Produces (used by Task 3 XAML):
  - `bool IsDokiTheme` (`ThemePreference == Doki`); `SelectedDokiTheme` setter no longer touches the theme; selecting a Doki theme while not on Doki sets `ThemePreference = Doki`. Switching to Doki with no remembered theme selects the first catalog entry.
  - `bool ShowsAccentPicker` (`!IsDokiTheme`); `string DokiAccentNote` = `$"Accent comes from {SelectedDokiTheme.Name}."`.
  - `SelectPresetCommand(StudioPreset)` → `AccentMode = Default`, `Preset = p` (no longer clears Doki).
  - `ICommand SelectSystemAccentCommand` → `AccentMode = System`; `bool IsSystemAccentSelected`.
  - `bool IsCustomAccentSelected` (`AccentMode == Custom`); `bool IsCustomAccentEditorOpen` + `ICommand ToggleCustomAccentEditorCommand`; `SaveCustomAccentCommand` unchanged behavior, closes the editor on success.
  - `StudioPreset.IsSelected` true only when `AccentMode == Default && preset == Preset` (independent of Doki).
  - `BackgroundSource Background` (saved; when it becomes `DokiArtwork` and artwork isn't cached, start `DownloadDokiArtworkCommand`); `bool IsBackgroundNone/IsBackgroundDokiArtwork/IsBackgroundImage` for the segmented control; `ICommand SetBackgroundCommand(BackgroundSource)`. `SetCustomBackground(path)` with a valid path also sets `Background = Image`; `ClearCustomBackgroundCommand` sets `None`. Leaving Doki while `Background == DokiArtwork` sets `None`.
  - `RefreshBackgroundImageAsync` picks the image strictly from `Background`.
  - `ApplyTheme`: `Doki` → variant from `SelectedDokiTheme.Dark` (System if none); others as today.
  - `MainWindow.Studio.ApplyPalette`: pass `DokiPalette` only when `IsDokiTheme`; accent override = system color for System, custom hex for Custom, `null` for Default with `Preset.Name == "Default"`. Rename `ThemePaletteInput.IsDefaultPreset` → `UseAccentOverride` (true unless a non-Default palette color is chosen); behavior otherwise unchanged.

- [ ] **Step 1: Rewrite the appearance part of `CheckThemesAsync`** (the block from `using (var vm = ...)` through `UseDefaultThemeCommand`) to these checks; keep the Doki catalog/filter/sort checks as they are:

```csharp
Check(vm.Preset.Name == "Default" && vm.Preset.IsSelected && vm.Presets.Count(p => p.IsSelected) == 1 &&
      !vm.IsDokiTheme && vm.ShowsAccentPicker && vm.Background == BackgroundSource.None, "first launch defaults");
vm.ThemePreference = ThemePreference.Black;
vm.CustomAccentDraft = "bad"; vm.SaveCustomAccentCommand.Execute(null);
Check(vm.HasStatusError && vm.AccentMode == AccentSource.Default, "invalid custom hex rejected");
vm.CustomAccentDraft = "#E11D48"; vm.SaveCustomAccentCommand.Execute(null);
Check(vm.IsCustomAccentSelected && vm.Presets.All(p => !p.IsSelected) && !vm.IsSystemAccentSelected, "custom accent selected alone");
var aurora = vm.Presets.Single(p => p.Name == "Aurora");
vm.SelectPresetCommand.Execute(aurora);
Check(aurora.IsSelected && vm.Presets.Count(p => p.IsSelected) == 1 && !vm.IsCustomAccentSelected, "palette accent works on Black");
vm.SelectSystemAccentCommand.Execute(null);
Check(vm.IsSystemAccentSelected && vm.Presets.All(p => !p.IsSelected), "system accent selected alone");
vm.SelectPresetCommand.Execute(aurora);
// ...existing Doki filter checks, then:
vm.SelectedDokiTheme = doki;
Check(vm.IsDokiTheme && vm.ThemePreference == ThemePreference.Doki && !vm.ShowsAccentPicker &&
      vm.DokiAccentNote.Contains(doki.Name), "picking a Doki theme switches Theme to Doki");
vm.SetBackgroundCommand.Execute(BackgroundSource.DokiArtwork);   // artwork not cached in test dir → download starts or fails; either way:
Check(vm.Background == BackgroundSource.DokiArtwork, "Doki artwork background selected");
vm.ThemePreference = ThemePreference.Light;
Check(vm.Background == BackgroundSource.None && vm.ShowsAccentPicker && aurora.IsSelected, "leaving Doki drops artwork and restores accent");
vm.ThemePreference = ThemePreference.Doki;
Check(vm.SelectedDokiTheme == doki, "returning to Doki restores the last Doki theme");
vm.SetCustomBackground(sampleBg);
Check(vm.Background == BackgroundSource.Image && vm.CustomBackgroundName == "custom-bg.png", "choosing an image selects Image");
```

Restart check: `restored.Preset.Name == "Aurora" && restored.AccentMode == AccentSource.Default && restored.ThemePreference == ThemePreference.Doki && restored.SelectedDokiTheme?.Id == selectedDokiId && restored.Background == BackgroundSource.Image`. Then `ClearCustomBackgroundCommand` → `Background == None && !HasWindowBackgroundImage`. Drop the `UseDefaultThemeCommand` check. Update other references at lines ~271–357 and ~900–909 (`SelectAccentSwatchCommand("#E11D48")` → set `CustomAccentDraft` + `SaveCustomAccentCommand`; scenarios with a Doki theme use `ThemePreference.Doki`).

If the Doki artwork download would hit the network in tests, instead assert on a theme whose artwork is pre-seeded, or check `Background` before any download completes — do not add network access to the suite.

- [ ] **Step 2: Run tests, expect build failure** on the new members.

- [ ] **Step 3: Implement the Interfaces above.** Raise `PropertyChanged` for every derived bool when its inputs change (`ThemePreference`, `AccentMode`, `Preset`, `SelectedDokiTheme`, `Background`). In `MainWindow.axaml.cs` add `Background` to the property list that triggers `ApplyPalette`.

- [ ] **Step 4: Run tests, expect all theme checks to pass.** The XAML still binds removed members, so fix bindings minimally in this step only if the build requires it (Task 3 replaces the section).

- [ ] **Step 5: Commit** `refactor(ui): unify theme, accent and background state in the view model`.

### Task 3: Appearance section UI

**Files:**
- Modify: `Views/MainWindow.axaml` (Appearance block, currently the `<!-- appearance -->` section through the background `Grid`), `Views/MainWindow.Studio.cs` (image picker hook)

**Interfaces:**
- Consumes: Task 2 members.

- [ ] **Step 1: Replace the section** with three label/content rows using the same `Grid ColumnDefinitions="100,*"` + muted `Label` pattern:
  - **Theme:** five `RadioButton`s in a horizontal group (`GroupName="AppearanceTheme"`, Semi button-style radio theme if available, otherwise `ToggleButton`s), bound via `IsChecked` to a converter-free VM bool per option (add `IsThemeSystem/Light/Dark/Black/Doki` getters + a `SetThemeCommand(ThemePreference)` in Task 2's file if radio two-way binding needs it). Under it, visible when `IsDokiTheme`: the existing Doki filter `TextBox` and Doki `ComboBox` (no Clear button).
  - **Accent:** visible when `ShowsAccentPicker`: one `WrapPanel` — a System circle (`SelectSystemAccentCommand`, `Classes.selected="{Binding IsSystemAccentSelected}"`, tooltip "System accent"), the `Presets` `ItemsControl` (unchanged template), and a `+` circle (`ToggleCustomAccentEditorCommand`, filled with `PlayroomAccent` and ringed when `IsCustomAccentSelected`). Under it, visible when `IsCustomAccentEditorOpen`: hex `TextBox` + Apply. When `!ShowsAccentPicker`: a muted `TextBlock` bound to `DokiAccentNote`.
  - **Background:** segmented `None | Doki artwork | Image` (Doki artwork button visible only when `IsDokiTheme`). Image button: if no `HasCustomBackground`, opens the picker (`OnChooseBackgroundImageClick`); else sets `Background = Image`; show the file name + a "Change…" button when `IsBackgroundImage`. Under Doki artwork: Download/Cancel/Remove artwork + `ArtworkStatus` + the existing "Artwork is not bundled…" note. Opacity slider row unchanged, visible when `HasWindowBackgroundImage`.

- [ ] **Step 2: Build.** Run `dotnet build`. Expected: 0 warnings, 0 errors.

- [ ] **Step 3: Run the full check suite.** Expected: all checks pass.

- [ ] **Step 4: Visual check.** Run the app (`dotnet run`), open Settings, step through each Theme option, accent circles, custom editor and each background option; confirm only one visible selection per row and the window updates live.

- [ ] **Step 5: Commit** `feat(ui): redesign Appearance settings into Theme, Accent and Background rows`. Update `AGENTS.md`'s Phase 9 appearance line to match (System/Light/Dark/Black/Doki themes; single accent row with System, palette and custom; None/Doki artwork/Image background).
