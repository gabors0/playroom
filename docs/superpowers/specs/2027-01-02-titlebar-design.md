# Custom title bar

**Why:** the system title bar sits above playroom as a separate strip that ignores its themes and background artwork.

## Behavior

- A 32 px bar above the current layout shows the app icon, the window title and the window buttons. It uses the theme's colors, the background artwork continues behind it, and it dims while the window is inactive.
- The song title moves out of the status bar. The media quality badge stays there, and so do the "Buffering", "Preparing" and "Waiting for …" states.
- Drag to move, double-click to maximize or restore, drag the edges to resize. The bar stays usable while a confirmation is open.
- Hidden in fullscreen. Black while video fills the window.
- **Settings → Appearance → Title bar** switches between playroom and System at once.

## Window buttons

- Shapes come from the system and are tinted with the theme's text color. Close turns red on hover.
  - Windows: Segoe Fluent Icons, or Segoe MDL2 Assets on Windows 10.
  - KDE: the button images that KDE exports for GTK apps.
  - Other Linux desktops: the `window-*-symbolic` icons of the current icon theme, then Adwaita.
  - Otherwise: built-in shapes.
- All four shapes come from the same source. Multicolored or unsupported artwork is skipped, because tinting would turn it into a blob.
- On Linux, which buttons show, their order and their side follow the desktop's `button-layout`.

## Approaches

1. **Own bar inside the window (chosen).** Fits the themes and artwork, and can be tested headless.
2. Restyle Semi's built-in decorations. Less code, but the bar sits outside the window content, adds its own fullscreen bar and offers no place for desktop-specific button layouts.
3. Move Room / Chat / Settings into the bar. Saves a row, but leaves less to drag and needs a second narrow layout.

## Limits

- Avalonia marks client-drawn decorations on X11 as experimental, and the desktop stops drawing the window shadow. A thin border replaces it.
- On Linux, right-click opens the native menu on window managers that support `_GTK_SHOW_WINDOW_MENU` over X11 or XWayland.
- macOS keeps its system title bar. There is no macOS release to test against.
- Changing the desktop's icons or button layout applies on the next launch.
