# Appearance settings redesign

## Why

The Appearance section has five rows that overlap: three ways to set an accent
(Palette circles, Accent mode + quick circles + hex, Doki theme), two theme
pickers (Theme combo and Doki combo, where Doki silently overrides the combo),
and two background sources where the custom image silently wins. Rows hide or
disable each other with no visible reason. Goal: one control per decision, and
the screen always shows what is actually applied.

## Goals / non-goals

- Goal: three rows — Theme, Accent, Background — each the single source of truth.
- Goal: existing saved settings carry over to the same look.
- Non-goal: new colors, new Doki features, layout changes outside Appearance.
- Anti-goal: any combination where a visible selection is not what is applied.

## Approaches

1. **Three rows, Doki as a theme mode (picked).** Theme segmented control
   `System | Light | Dark | Black | Doki`; Doki reveals its filter + list inline.
   Accent is one circle row. Background is one explicit choice.
2. Keep Doki as a separate row but disable Theme while it is active. Still two
   theme pickers; rejected.
3. Collapse everything into a single preset gallery. Loses the independent
   light/dark + accent combinations; rejected.

## Design (approved)

**Theme** — segmented `System | Light | Dark | Black | Doki`. Selecting Doki shows
the Doki filter + list under it. Doki replaces Black (no AMOLED Doki). The last
Doki theme is remembered when switching away and back.

**Accent** — one row: `System` circle first, then the 16 palette colors (Cobalt was dropped as a near-duplicate of Default blue; the 8
old quick swatches are dropped, each is near-duplicate of a palette color), then
`+` for a custom hex (opens hex box + Apply). Works on every non-Doki theme.
On Doki the circles hide and a line reads "Accent comes from <theme>".
Palette colors keep their dark-mode bright variant; custom/system use the raw color.

**Background** — segmented `None | Doki artwork | Image`. Doki artwork only appears
on the Doki theme, with Download/Cancel when not cached. Image opens the file
picker (and shows the file name + "Change…"). Opacity slider when an image shows.
Leaving the Doki theme while on Doki artwork falls back to None.

**Settings migration** (one-time, via `AppearanceVersion` 0 → 1):
- `DokiThemeId` set and `Theme != Black` → `Theme = Doki`.
- `Preset != "Default"` → accent is that palette color (`AccentMode = Default`).
- Valid custom image → `Background = Image`; else `ShowDokiArtwork` → `DokiArtwork`; else `None`.

## Left to the builder

Control styling for segmented pickers (reuse Semi RadioButton/ToggleButton themes),
exact copy, and test updates.
