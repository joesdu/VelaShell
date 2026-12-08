# VelaShell Design System

> Single source of truth for all visual decisions. Every color, font, spacing, and component state references the DynamicResource tokens defined here. No literal colors in XAML or C#.

---

## 1. Atmosphere & Identity

VelaShell is a keyboard-first, high-density SSH/SFTP terminal client for ops and dev engineers. The surface is dark-primary (Dracula), with a light variant (Alucard) available at runtime. The visual tone is **precise, information-dense, and restrained** -- no decorative elements, no gradient fills, no illustrative imagery. Every pixel serves a functional purpose.

- **Platform**: .NET 11 + Avalonia 12.1, cross-platform desktop (Windows/Linux/macOS)
- **Window**: Self-drawn frameless (`WindowDecorations="None"`), 28px custom title bar via `TitleBarView` (every window's title bar is 28px; see §4.2)
- **Main-window title**: Use `VelaShell - <version>` in both the custom caption and the system title. Read the actual build version, retain prerelease suffixes, and exclude the internal Debug plugin-compatibility placeholder.
- **Icon set**: Lucide (stroke weight 2, round caps, 24x24 viewBox scaled to 11-16px)
- **Fonts**: Cascadia Mono (terminal, data, paths, keys) + Inter (UI chrome, buttons, settings); both interface faces follow Settings → Appearance → UI Font
- **Theme switching**: Runtime dark/light/system, driven entirely by `DynamicResource` token swaps

---

## 2. Color Tokens

All colors are `SolidColorBrush` resources keyed by semantic name. XAML binds via `{DynamicResource VelaXxx}`. Never use hex literals.

### 2.0 Named themes

VelaShell ships **twelve named themes** — seven dark, five light. A theme is not a variant switch —
it is a full palette that replaces every `Vela*` token at runtime.

Themes carry the name of the palette they come from — only the two house themes are Vela-branded.

| Theme | Base | Paired terminal scheme |
|---|---|---|
| `VelaDark` (id `dark`, factory default; Dracula) | dark | `Dracula` |
| `One Dark` (`one-dark`) | dark | `One Dark` |
| `Tokyo Night` (`tokyo-night`) | dark | `Tokyo Night` |
| `Nord` (`nord`) | dark | `Nord` |
| `Everforest` (`everforest`) | dark | `Everforest Dark` |
| `Obsidian` (`obsidian`; neutral near-black, OLED) | dark | `Obsidian` |
| `Gruvbox` (`gruvbox`) | dark | `Gruvbox Bright` |
| `VelaLight` (`light`; Alucard) | light | `Alucard` |
| `One Light` (`one-light`) | light | `One Light` |
| `GitHub Light` (`github-light`) | light | `GitHub Light` |
| `Rosé Pine Dawn` (`rose-pine-dawn`) | light | `Rosé Pine Dawn` |
| `Sakura` (`sakura`; pink) | light | `Sakura` |

Plus the pseudo-theme `system`, which resolves to `VelaDark` / `VelaLight` by OS appearance.

**Following vs. pinning.** `AppearanceOptions.TerminalColorsFollowTheme` is the *explicit* record of
which one the user chose; the terminal color-scheme dropdown's first entry is "follow theme", the
rest pin a scheme. Never re-derive "following" by comparing colors against a scheme — that is what
made picking `Dracula` under a non-Dracula theme a no-op (the comparison could not tell "picked
Dracula" from "following"). `null` on that field means a pre-1.5 config that predates it; it is
resolved once, by the old rule, in `TerminalColorScheme.FollowsTheme`.

**Where the values live.** Each theme is a ~25-colour **seed palette**
(`UiThemePalette` in `src/VelaShell.Core/Models/UiTheme.cs`); the sixty-odd `Vela*` tokens below
are *derived* from that seed by `ThemeTokenApplier` (`src/VelaShell/Services/`). It fills a
**detached** dictionary and swaps it into `Application.Resources.ThemeDictionaries` for the active
variant in one move, so every `{DynamicResource}` follows the switch with no restart. Those axaml
files remain the compile-time defaults for `VelaDark` / `VelaLight` (designer, headless tests, the
instant before the applier runs) and are pinned equal to the applier's output by
`ThemeTokenApplierTests`.

**Never write tokens one at a time into a live dictionary.** Each write walks the tree and
re-resolves every `DynamicResource` on it, so the cost scales with the number of writes: 64 tokens
measured 40–57 ms per switch against a 400-binding tree, versus 1.65 ms for the single swap. The
count (not the timing) is pinned by `ThemeTokenShadowingUiTests`. The same rule is why
`VelaTerminalControl.FontFamily`/`FontSize` return early when the value is unchanged — they drop
the glyph cache and relayout the grid.

Adding a theme therefore means adding one seed palette — never sixty hand-copied literals.
`UiThemeCatalog` and `ThemeTokenApplier` are the **only** places colour literals belong in C#.

Derivation rules worth knowing (the rest are 1:1):

- `VelaAccentDim` / `VelaBgActive`(light) / `VelaShell*Dim` / `VelaHeat*` = a seed colour at a fixed alpha.
  Alpha is `#AARRGGBB`; writing it last silently yields a different colour (issue #246), so these
  are derived rather than typed.
- `VelaGaugeCpu` = `Info`, `VelaGaugeMemory` = `Accent`, `VelaGaugeTrack` = `BorderSecondary`.
- `VelaTraceLineDim` = `Info` blended 50% into `BgPage`.
- Heat grid ladder = `TextTertiary → Info → Accent → Yellow → Error` (idle → full).
- `VelaShadowWindow` has exactly two forms, keyed on the theme's base (see §4.5).

Every theme is held to WCAG AA for body text on every surface, and 3:1 for status glyphs, by
`UiThemeCatalogTests`. The paired terminal scheme's background **must equal** `VelaBgTerminal` —
the terminal canvas and the UI around it are one plane; a mismatch shows up as a visible seam.

### 2.1 Backgrounds (`VelaShellTokens.axaml`)

| Token | VelaDark | VelaLight | Usage |
|---|---|---|---|
| `VelaBgPage` | `#191A21` | `#F2EDDA` | Window base layer |
| `VelaBgSidebar` | `#252734` | `#F8F4E4` | Sidebar, status bar |
| `VelaBgTerminal` | `#282A36` | `#FFFBEB` | Terminal canvas, SFTP panel background |
| `VelaBgSurface` | `#343746` | `#FFFBEB` | Floats, popups, cards, column headers |
| `VelaBgActive` | `#44475A` | `#644AC922` | Selected/active row highlight |
| `VelaBgHover` | `#363948` | `#EDE7D0` | Hover state |
| `VelaBgInput` | `#282A36` | `#F7F2DF` | Input fields, footers |
| `VelaTabActiveBg` | `#282A36` | `#FFFBEB` | Active tab background |
| `VelaTabInactiveBg` | `#191A21` | `#EBE5CC` | Inactive tab background |

### 2.2 Text & Icon (`VelaTokens.axaml`)

| Token | VelaDark | VelaLight | Usage |
|---|---|---|---|
| `VelaTextPrimary` | `#F8F8F2` | `#1F1F1F` | Primary text |
| `VelaTextSecondary` | `#B0B8D6` | `#4A4636` | Secondary text, session names |
| `VelaTextTertiary` | `#6272A4` | `#6C664B` | Tertiary text, default icons, file metadata |
| `VelaTextMuted` | `#545B76` | `#9A9377` | Placeholders, weak hints, column headers |

### 2.3 Borders (`VelaTokens.axaml`)

| Token | VelaDark | VelaLight | Usage |
|---|---|---|---|
| `VelaBorderPrimary` | `#3B3E51` | `#E3DCBF` | Standard dividers, row bottom borders |
| `VelaBorderSecondary` | `#44475A` | `#D3CBA9` | Float/tooltip borders |

### 2.4 Accent (`VelaTokens.axaml`)

| Token | VelaDark | VelaLight | Usage |
|---|---|---|---|
| `VelaAccent` | `#BD93F9` | `#644AC9` | Primary brand color (Dracula purple) |
| `VelaAccentDim` | `#BD93F930` | `#644AC91A` | Accent at low opacity (badge/tag backgrounds) |
| `VelaAccentForeground` | `#0A0E14` | `#FFFBEB` | Text/icon on accent-filled surfaces |
| `VelaAccentText` | `#BD93F9` | `#644AC9` | Accent-colored text emphasis |

### 2.5 Semantic Status (`DarkTheme.axaml` / `LightTheme.axaml`)

| Token | VelaDark | VelaLight | Usage |
|---|---|---|---|
| `VelaStatusConnected` | `#50FA7B` | `#14710A` | Connected state dot |
| `VelaStatusConnecting` | `#F1FA8C` | `#846E15` | Connecting state dot |
| `VelaStatusDisconnected` | `#FF5555` | `#CB3A2A` | Disconnected state dot |
| `VelaWarning` | `#FFB86C` | `#846E15` | Warning, folder icons, disconnect action |
| `VelaError` | `#FF5555` | `#CB3A2A` | Error, delete action, danger text |
| `VelaInfo` | `#8BE9FD` | `#036A96` | Information, directory names in file list |

### 2.6 File Browser Specific (`VelaTokens.axaml`)

| Token | VelaDark | VelaLight | Usage |
|---|---|---|---|
| `VelaFileFolderIcon` | `#FFB86C` | `#9E841A` | Folder icon fill |
| `VelaFileDirName` | `#8BE9FD` | `#036A96` | Directory name text |

### 2.7 Terminal ANSI Palette (`DarkTheme.axaml`)

These are **UI-side** markers (charts, badges, gutter glyphs) that borrow the terminal hues — they
are derived from the same seed as everything else. The terminal canvas itself does not read them:
it gets the theme's paired `TerminalColorScheme`, pushed down as `VelaTerminalControl.ThemePalette`
with the user's per-colour overrides layered on top.

| Token | VelaDark | Usage |
|---|---|---|
| `VelaShellWhite` | `#F8F8F2` | Default foreground |
| `VelaShellGreen` | `#50FA7B` | ANSI green |
| `VelaShellCyan` | `#8BE9FD` | ANSI cyan |
| `VelaShellBlue` | `#BD93F9` | ANSI blue |
| `VelaShellYellow` | `#F1FA8C` | ANSI yellow |
| `VelaShellRed` | `#FF5555` | ANSI red |
| `VelaShellMagenta` | `#FF79C6` | ANSI magenta |

---

### 2.8 Text selection

Text selection uses an opaque background and a paired foreground. Do not reuse `VelaAccentDim`,
the platform selection blue, or a fixed black foreground for selected text.

| Token | VelaDark | VelaLight | Usage |
|---|---|---|---|
| `VelaTextSelectionBackground` | `#604B7F` | `#AEA0E3` | Opaque selected-text background |
| `VelaTextSelectionForeground` | `#F8F8F2` | `#1F1F1F` | Paired foreground for ordinary selected text |

`ThemeTokenApplier` derives the pair from the effective accent and primary text. Ordinary text
targets a WCAG contrast ratio of **7:1**; the default pairs achieve 7.010:1 and 7.015:1. Named themes,
custom-accent previews and resets replace the pair together with the rest of the theme dictionary.
There is no separate setting. Bind both properties through `DynamicResource`.

The shared `TextSelectionStyles.axaml` covers `TextBox` (including derived, read-only, dynamically
created and template-contained inputs) and `SelectableTextBlock`. File-name editors, search and
path inputs, dialogs and popups follow the same rule. The isolated plugin host compiles the same
stylesheet by source link and receives both tokens in the existing theme snapshot.

Coloured text in AvaloniaEdit, host/AI Markdown and the terminal retains its original syntax or
ANSI foreground when it reaches **4.5:1** against the actual selection background. Otherwise,
minimally tint or shade that foreground while retaining its hue where possible; change direction
when the nearer endpoint cannot reach the threshold. Clearing selection restores the original
colours and does not modify document or copied text. `TextSelectionContrast` in Core supplies the
shared RGB calculation. Rich-text selection adapters apply it after syntax colouring. Terminal
selection uses its existing palette-derived visible band and checks the final foreground/background
after search, semantic and OSC 8 colouring, with a bounded cache keyed by both colours.

---

## 3. Typography

Two font families, both loaded as Avalonia resources. Both are *interface* fonts: they
follow Settings → Appearance → UI Font, which overrides both at runtime. Terminal content
is not a token — `VelaTerminalControl` takes its font straight from Settings → Terminal.

| Token | Default stack | Usage |
|---|---|---|
| `VelaUiMonoFont` | Cascadia Mono, JetBrains Mono, Consolas, monospace | Column-aligned interface text: hostnames, IPs, ports, paths, keybindings, values, tab names, file browser cells |
| `VelaUiFont` | Inter, Segoe UI, Microsoft YaHei, sans-serif | Menus, buttons, settings labels, descriptive text, group headings |

### Size Scale (tokenized: `VelaFontSize<n>`)

Every size below is a resource token whose name is its pt value at the default UI font size
(13). Settings → Appearance → UI Font Size rescales the whole ladder by `base / 13`
(rounded, floor 6), so the hierarchy holds at any base. Never write `FontSize="11"` in a
view — a literal does not follow the setting.

| Size | Weight | Context |
|---|---|---|
| 9 | Medium | Status tags, transfer timestamps |
| 10 | Normal/Medium | Column headers (`letterSpacing:1`), status bar values, breadcrumb separators |
| 11 | Normal/Medium | File list cells, session names, toolbar labels, menu items, terminal info |
| 12 | Normal/Medium | Group names in session tree |
| 13 | Medium | Loading overlay text, icon buttons |
| 14 | Normal | Command palette input |

### Conventions

- Column headers: 10px, `VelaTextMuted`, `letterSpacing:1`, uppercase-capable
- Active session names: 11px, `VelaAccent`, `FontWeight:Medium`
- File directory names: 11px, `VelaFileDirName`
- File metadata (size, perms, time): 11px, `VelaTextTertiary`
- Parent directory (`..`) name: 11px, `VelaTextSecondary`

---

## 4. Spacing, Layout & Grid

### 4.1 Window Structure

```
TitleBar (28px, bg-sidebar)
├── Sidebar (260px, bg-sidebar)  ‖  RightArea
│   ├── Toolbar (36px)           │   ├── TabBar (36px, bg-page)
│   ├── SessionTree (fill)       │   ├── Terminal (fill, bg-terminal)
│   ├── QuickConnect (320px)     │   ├── FileBrowser (220px default, collapsible)
│   └── UserBar (40px)           │   └── BroadcastBar (optional)
StatusBar (24px, bg-sidebar)
```

### 4.2 Standard Row Heights

| Element | Height | Notes |
|---|---|---|
| Title bar | 28px | Every window: main window, standalone windows and dialogs (`Border.window-titlebar`, height set once in `Themes/WindowChrome.axaml`). Exceptions (no title bar, header stays 48px): the settings window, whose top-left strip is the navigation header (drag area, no window buttons); and the message dialog (notice / confirm / prompt), which has no close button — it closes from its button bar or Esc. Main window `bg-sidebar`, bottom 1px `VelaBorderPrimary`; window buttons are 27×27 squares (side = bar − 1px border). Dialogs use the same bar as the standalone windows (the recording player): a 15px Lucide icon in `VelaAccent` followed by a 13px SemiBold title at the left and a 27×27 close square flush with the top-right corner (not tagged `window-caption`, so macOS keeps it; a fixed-size dialog gets no maximize) — never the old 48px header's 16px filled icon, 14px title and rounded 24×24 ×. Every window whose buttons sit flush in the corner sets `ClipToBounds="True"` on its card, so the square hover fill follows the card's rounded corner instead of poking out of it (`WindowChromeCoverageTests` scans for it). Window-level actions sit in the title bar's action group, just left of the window buttons: icon-only `VelaTitleActionButtonTheme` buttons (24×22, 12px icon in `VelaTextMuted`, `VelaAccent` while a toggle is on), each with a tooltip and an automation name — the same group as the main window's global icons (the recording player's export / refresh / clean-up / auto-record, the resource monitor's pause, the remote editor's save, the diagnostics window's export report / re-run). An icon that stands in for a call to action which used to be a solid accent button lights up in `VelaAccent` while the action is due (the editor's save while there are unsaved changes). A status badge that names what the window is looking at (the resource monitor's host) may sit in front of them, no taller than the bar. Only a subtitle goes in a row below the title bar. On macOS windows with traffic lights take the system title bar height (28pt today) so the lights share its centre line |
| Tab bar | 36px | `bg-page`, contains 32px tab items. A horizontal strip sits above its pane, or below it when *Tab bar position* is Bottom (every pane at once; the 1px separator stays between strip and content, and the active line stays on the tab's top edge, which then faces the content). A pane whose tabs were moved to the left / right from the tab menu keeps that side. With *Show Tabs in Multiple Rows* on, every extra row adds 35px (rows are 35px tall, the 1px separator stays on the content side of the rows) |
| Tab item | 32px | Active: `VelaTabActiveBg` + 2px top accent; inactive: `VelaTabInactiveBg`. Width follows the title; when one row is too narrow the widest tabs shrink first (title ellipsis, icons and the end button untouched) down to 120px, then the strip scrolls. A pinned tab sorts first and shows a pin (click = unpin) where the close `x` would be |
| Toolbar | 36px | Sidebar toolbar, file browser header |
| Column header | 26px | `VelaBgSurface`, bottom 1px `VelaBorderPrimary` |
| Search / filter box | 28px | One height for every search or filter box outside dialog forms: the explorer filter and the quick-command search in the sidebar (`VelaFontSize10`), the task manager / trace route / audit log search and the field rows of the remote-search and directory-sync windows (`VelaFontSize11`). Settings pages and the tunnel panel use 30px inputs, dialog forms 32px. ⚠️ Fluent gives `TextBox`, `ComboBox`, `CheckBox`, `RadioButton` and friends `MinHeight="32"`, and `MinHeight` beats `Height`: a lone `Height` below 32 renders at 32 — always set `MinHeight` with it (the path editors' 22px uses `MinHeight="0"`). `InputMinHeightTests` scans for a missing one |
| File row | 28px | `padding:[0,14]`, bottom 1px `VelaBorderPrimary` |
| Session group row | 30px | `padding:[0,12]` |
| Session host row | 28px | `padding:[0,12,0,36]` (child indent) or `[0,12]` (root) |
| Terminal info bar | 28px | Below tab bar |
| Status bar | 24px | `bg-sidebar`, top 1px `VelaBorderPrimary` |
| Sidebar user bar | 40px | Top 1px `VelaBorderPrimary` |

### 4.3 Padding & Gaps

| Context | Value |
|---|---|
| Standard horizontal padding | 12px or 14px (varies by panel) |
| Button/icon group gap | 4px |
| Inline element spacing | 6-8px |
| List item internal padding | `[0,14]` (file rows), `[0,12]` (session rows) |
| Float padding | 4px (context menus), 8-12px (panels) |

### 4.4 Corner Radii

| Element | Radius |
|---|---|
| Small float (tooltip, context menu, tab dropdown) | 6px |
| Large dialog (settings, new connection) | 8px |
| Button / input field | 3px |
| Badge / tag | 2px |
| Status dot | Circle (7x7) |

### 4.5 Shadows

One token, `VelaShadowWindow`, carries every float and self-drawn window card — the shadow
language must not vary between overlays. It is two layers: a near one that firms up the edge and
a far one that spreads.

On Windows dialogs and tool windows use the shared template in `Themes/WindowChrome.axaml`.
Its `WindowShadow` underlay draws the token outside the clipped content card; never put the
shadow on a `ClipToBounds="True"` content border. Maximized and full-screen windows hide the
underlay. The main window (`window-main`) keeps the framework template: opaque, with native DWM
shadows and rounded corners in normal state, and no transparent inset. Its non-client rendering
policy is reapplied after native style updates; maximized and full-screen windows disable that
policy and use square corners. Normal state extends the DWM frame by one physical pixel on each
edge: enabling non-client rendering alone does not establish a shadow-casting frame after
`WM_NCCALCSIZE` removes the visible frame. Expanded states clear the extension. Cache successful
extensions, and invalidate them on frame/style/composition changes or showing the window again;
ordinary moves and resizes must not repeatedly recreate the frame. No transparent outer margin or
negative glass margins are added. Saved sizes, snap layouts and edge resizing retain their existing
geometry. macOS keeps native shadows and Wayland
uses its decorations layer.

| Theme | Token value |
|---|---|
| Dark | `0 1 3 0 #40000000, 0 4 12 0 #66000000` |
| Light | `0 1 3 0 #1A000000, 0 4 12 0 #33000000` |

Two rules the values are constrained by:

- **Reach (`offsetY + blur`) must stay ≤ 16**, matching the card margin. A self-drawn transparent
  window can only paint its shadow inside the window rectangle, so anything past the margin is cut
  off by the window edge — which reads as a smeared block, not a shadow. Change one, change both.
  The Linux Wayland decorations theme (`VelaWaylandWindowDecorations` in `Themes/WindowChrome.axaml`)
  uses the same 16 as its shadow width, so it is bound by the same rule.
- **Opacity is per theme.** The same 50%-black under a light card turns into a dirty grey
  rectangle, so the light values are roughly 40% of the dark ones.

---

## 5. Components & States

### 5.1 Action Buttons (`Themes/ButtonThemes.axaml`)

Every window and dialog draws its action buttons from **two shared control themes**. They are
registered application-wide in `App.axaml`, so any view can reference them with no local setup.
Do **not** use the Fluent default button appearance, and do **not** re-declare an equivalent
button style inside a view — that is exactly how the same action ends up looking different in
two places (the upload dialog's Cancel button was a bare Fluent button while the file browser's
Upload button was an accent pill).

| Role | Theme | Appearance |
|---|---|---|
| Primary action — upload, create, confirm | `VelaAccentPillButtonTheme` | `VelaAccentDim` fill (translucent), `VelaAccent` foreground for icon *and* label, a persistent 1px `VelaAccent` outline, `CornerRadius:3`, `Height:28`, `Padding:[10,0]` |
| Secondary action — cancel, close, browse | `VelaOutlineButtonTheme` | `Transparent` fill, 1px `VelaTextTertiary` outline (2px for keyboard focus, as on primary actions), `VelaTextSecondary` foreground, `CornerRadius:3`, `Height:28`, `Padding:[10,0]` |
| Destructive action | `VelaDangerButtonTheme` | `VelaOutlineButtonTheme` with `VelaError` foreground/border (kept on hover/press/focus). Never a solid red fill |

Sizes are part of the theme too — views do not set `Height`, `Padding` or `FontSize` on these buttons:

| Size | Themes | Geometry |
|---|---|---|
| Default — dialog footers, form actions | `VelaAccentPillButtonTheme` / `VelaOutlineButtonTheme` / `VelaDangerButtonTheme` | `Height:28`, `Padding:[10,0]`, `FontSize:11` Medium |
| Compact — toolbars, list rows | `VelaAccentPillCompactButtonTheme` / `VelaOutlineCompactButtonTheme` / `VelaDangerCompactButtonTheme` | `Height:24`, `Padding:[6,0]` |
| Field — next to a 32px input (Browse, New, Unlock) | `VelaOutlineFieldButtonTheme` | `Height:32` |

Dialogs and settings pages may use the global classes `dlg-primary` / `dlg-outline` / `dlg-danger`
instead (`Themes/ButtonStyles.axaml`); do not redeclare them in a view.

Style classes shared by several windows — caption buttons, form `field-label` / `field-hint` /
`field-error`, `seg-tab`, status dots and `st-*` texts, toolbar and icon buttons, file-pane crumbs /
column headers / rows, the connecting card — live in `Themes/CommonStyles.axaml`. Use the class;
don't copy the style into a view. If a view needs a different look, give it a different class name
rather than redefining the shared one locally (the global setters would still leak in).

Rules:

- Use these rounded-rectangle buttons for text actions, including icon-and-label buttons. Icon-only controls, tabs, list rows and inline links keep their own interaction styles.
- **Primary is a translucent tint, not a solid fill.** `VelaAccentDim` is semi-transparent so it
  blends with a user background image; a solid `VelaAccent` block reads as too loud and sits on
  the image like a sticker.
- **Both fills are transparent-friendly.** A row must not mix one button that blends into the
  background with another that sits on an opaque slab.
- **Foreground comes from the theme.** The pill theme sets `Foreground` to `VelaAccent`; content
  inherits it. Only bind `Foreground="{Binding $parent[Button].Foreground}"` on a `LucideIcon`,
  which does not inherit text foreground.
- **Same action, same icon.** If an action has an icon anywhere (e.g. `Icon.upload` on the file
  browser toolbar), the dialog that performs the same action carries that icon too.
- **Buttons in one action row share a height.** Pick the same size variant for every button in the row.
- Toolbar icon buttons are a separate role — see `.toolbar-btn` below — and may override
  `Height`/`Padding` to fit a 24px toolbar.
- Title bar icon buttons are a third role: `VelaTitleActionButtonTheme` (24×22, `CornerRadius:3`,
  hover `VelaBgHover`, disabled at half opacity), shared by every window's title bar action group
  (§4.2). It used to live inside `TitleBarView`, out of reach of other windows, which is why the
  tool windows grew a second header row of text buttons.

Guarded by `DialogButtonStyleTests`.

### 5.2 Reusable Primitives

#### LucideIcon (`pc:LucideIcon`)
- Custom Avalonia control rendering Lucide path data
- Properties: `Data="{StaticResource Icon.xxx}"`, `Width`, `Height`, `Foreground`
- Icon geometries defined in `Icons.axaml` as `StreamGeometry` with key pattern `Icon.<name>`
- `Glyph=` draws a multi-color logo instead (`pc:ColorGlyph`: filled layers, each with its own brand color, plus the
  source viewBox; non-square boxes are fitted by the long side and centered). The tab icon logos live in
  `Themes/TabLogoIcons.axaml` as `Icon.logo-<name>`. A layer without a color takes `Foreground`: that is how the
  black parts of a source SVG stay visible on dark themes. Brand colors are literals there on purpose (the logo *is* the
  brand, like the About page gradient); they never appear in views.

#### ColorPickerField (`ctl:ColorPickerField`, `src/VelaShell/Controls`)
- **Every place a user picks a color uses it** — Settings → Appearance (accent, terminal foreground / background /
  cursor / selection) and the connection dialog's tab color. Never a bare `TextBox` for `#RRGGBB`.
- The field looks like an input (`VelaBgInput`, 1px `VelaBorderPrimary`, `CornerRadius:4`, min height 32): a 14px chip,
  the hex value in `VelaUiMonoFont` 11, a chevron. With no color it shows an empty chip frame and `EmptyText` in
  `VelaTextMuted` / `VelaUiFont` ("Follow theme", "Automatic"). Border turns `VelaAccent` while the flyout is open or on
  `:focus-visible`.
- Flyout (bare content on the global `FlyoutPresenter` chrome, 236 wide): saturation / value pad (`pc:ColorSpectrumPad`,
  148 high) → hue strip (`pc:HueStrip`, 14 high) → old | new comparison chip + hex box → swatches (22px, current one
  outlined in `VelaTextPrimary` 2px) → optional clear button (`VelaOutlineButtonTheme`, only when the value may be empty).
- Swatches: what the caller passes (`Swatches` + `SwatchesTitle`; terminal colors pass the scheme's 16 ANSI colors),
  otherwise the theme palette `VelaAccentPalette0..7`.
- **Writes back on release, not while dragging** — pad / strip release, a keyboard step, a swatch click, Enter or blur
  in the hex box. The accent re-derives the whole token set and terminal colors repaint every terminal; a write per
  pixel of mouse movement is wasted work. Output is always uppercase `#RRGGBB`; an unparsable hex is never written.
- The white / black in the pad and the thumb rings are the HSV color space itself, not UI colors, so they are not tokens.

#### IconPickerField (`ctl:IconPickerField`, `src/VelaShell/Controls`)
- The connection dialog's tab icon (General → Organize, every protocol). Same field look as `ColorPickerField`:
  a 14px icon, the icon's localized name in 11px, a chevron. With no icon picked it shows the protocol's default glyph
  (`DefaultIconKey`) and `EmptyText` ("Follow protocol"), both in `VelaTextMuted`.
- Flyout (bare content on the global `FlyoutPresenter` chrome, 224 wide): a wrap of 28px cells (`CornerRadius:4`,
  1px `VelaBorderPrimary`, 15px stroked icon in `VelaTextSecondary`; hover `VelaBgHover` + `VelaTextPrimary`; the current
  one outlined in `VelaTextPrimary` 2px with its icon in `VelaAccent`; `:focus-visible` `VelaAccent` 2px) →
  a 1px `VelaBorderPrimary` divider → a second wrap of the same cells holding the multi-color logos (operating systems,
  databases, clouds), drawn in their own colors → a
  full-width `VelaOutlineButtonTheme` "Follow protocol" button, disabled while nothing is picked.
- A click writes back and closes the flyout. The list is `SessionTabIcons` in Core (ids are lucide names, every one must
  exist in `Icons.axaml`; logos are `logo-<name>` with `IsLogo`, every one must exist in `TabLogoIcons.axaml`); each
  cell's tooltip and automation name is the icon's localized name (brand names keep their official spelling per language: untranslated, except Alibaba Cloud /
  Tencent Cloud, which are 阿里云 / 腾讯云 in Chinese).

#### Type tile (`TypeTileTheme` in `ConnectionProfileView.axaml`)
- The connection dialog's "choose a type" step: when one plugin tab carries several connection types (database:
  MySQL / PostgreSQL / SQLite …), a new connection first picks a tile, then goes on to the form. Copied from
  `ProtoItemTheme` (the protocol rail item), so the two read as one family.
- Container: a `WrapPanel`, `ItemWidth:112`, 8px between tiles and between rows, outer margin `[24,20]`. Above it the
  heading (`Profile_PickTypeHeading`) in 13px Medium `VelaTextPrimary`, 12px above the first row.
- Tile: a `Button`, 112×88, `CornerRadius:4`, 1px `VelaBorderPrimary`, `Transparent` fill. Content is a vertically
  centered stack: a 24px icon in `VelaTextSecondary` (the variant's own icon, `WorkspaceVariant.Icon`; without one,
  the workspace's icon, `WorkspaceDescriptor.Icon`; without that either, `Icon.plug` — the protocol rail's
  fallback), 6px gap, the name in 11px `VelaTextPrimary`, centered, one line with an ellipsis.
- Hover: `VelaBgHover` fill; icon and name `VelaTextPrimary`.
- Selected (`.selected`): `VelaBgActive` fill, `VelaAccent` border, icon and name `VelaAccent`, name Medium.
- Keyboard focus (`:focus-visible`): `VelaAccent` border, 2px (same as `IconPickerField`).
- No disabled state — a tile is never greyed out. No brush transitions (§6.1: the resting fill is `Transparent`).
- A click selects; a double click selects and moves on (same as **Next**). On a focused tile, Enter selects and moves
  on as well (same as a double click — the tile would otherwise swallow the dialog's default **Next**); Space only selects.
- Footer: the type step shows **Cancel** (`VelaOutlineButtonTheme`) and **Next** (`VelaAccentPillButtonTheme`,
  `IsDefault`, `Icon.arrow-right`); the endpoint preview on the left is hidden — there is no endpoint yet. The form of a
  new connection puts **Back** (`VelaOutlineButtonTheme`, `Icon.arrow-left`) in front of Test / Save / Connect. All 28
  high. Arrows rather than chevrons: the sign-in dialog's Back / Next already carry arrows (same action, same icon, §5.1).
- Form header: one row above every section — the label (`Profile_TypeLabel`) in 11px `VelaTextTertiary`, the current
  type in 12px Medium `VelaTextPrimary`; editing a saved connection adds a 3px `VelaTextMuted` dot and a
  `RailLinkTheme` **Change** link back to the tiles. No colon between label and value: it differs per language
  ("类型：" / "Type:"), and a literal in XAML would be wrong in all but one.

#### Plugin card (`Border.plugin-card` in `PluginManagerWindow.axaml`)
- One installed plugin per card: `VelaBgInput` fill, 1px `VelaBorderPrimary`, `CornerRadius:6`, padding `[14,12]`, 8px
  between cards; the border steps up to `VelaBorderSecondary` on hover so the whole card reads as one object.
- Left: a 36×36 initial tile (`CornerRadius:6`, the display name's first letter in 14px SemiBold). Active =
  `VelaAccentDim` fill + `VelaAccent` letter; any other state = `VelaBgActive` + `VelaTextTertiary`.
- Middle: name 13px SemiBold `VelaTextPrimary` + version mono 11px `VelaTextTertiary` + StatusTags (localized host mode,
  `DEV`, sensitive access); then the status line (7px dot + 11px text, coloured only for warning / error, `·`-separated
  id and author in `VelaTextTertiary`); then the publisher fingerprint, elided in the middle, full value in the tooltip.
- Right: at most one primary action (`VelaAccentPillButtonTheme`, the update), the frequent outline actions (26 high),
  and a 26×26 `ellipsis` button whose `MenuFlyout` holds the rest — the destructive item last, after a separator, in
  `VelaError`. Never more than three visible buttons plus the menu: a row of six equal outline buttons hides the one
  action that matters.
#### StatusDot (`Ellipse`)
- 7x7 circle, fill driven by connection state
- Classes: `.dot` (default=disconnected), `.dot.connected` (`VelaStatusConnected`), `.dot.connecting` (`VelaStatusConnecting`)

#### StatusTag (`Border`)
- `CornerRadius:2`, `Padding:[6,1]`, text 9px Medium
- Classes: `.tag` (accent), `.tag.connecting` (warning), `.tag.offline` (error)

#### ToolbarButton (`Button`)
- Class: `.toolbar-btn` -- `Background:Transparent`, `Padding:6`, `Cursor:Hand`
- Hover: `VelaBgHover` on `ContentPresenter`
- Sizing: 24x24 for icon-only, auto for pill buttons

#### BreadcrumbSegment (`Button`)
- Class: `.crumb` -- transparent bg, no border, `FontFamily:VelaUiMonoFont`, `FontSize:11`, `FontWeight:Medium`
- Hover: `VelaBgHover` background, `VelaAccent` foreground

#### Flyout chrome (`FlyoutPresenter`, global style in `DockStyles.axaml`)

Two ways to dress a flyout -- pick by whether the content already draws its own frame:

- **Bare content** (a raw `StackPanel`, e.g. the status bar's background-task list): the presenter
  *is* the chrome. It takes `VelaBgSurface` / `VelaBorderSecondary` 1px / `CornerRadius:6` /
  `Padding:[12,10]` from the global style -- the same values as `MenuFlyoutPresenter`, so a flyout
  and a context menu read as one product. Nothing to write at the call site.
- **Content with its own `Border`** (session tree, quick-command target picker): set
  `FlyoutPresenterClasses="bare"` to strip the presenter to a positioning container, otherwise the
  content's border sits inside a second frame and the corners show a ring of the wrong colour.

Never leave a bare-content flyout on the Fluent default: `FlyoutPresenterBackground` is a hardcoded
near-black outside the token system, so it survives every theme switch as a black brick.
The `.bare` style must stay declared *after* the base style -- equal-priority styles resolve by
declaration order, last one wins.

#### ProgressRing (`pc:CircularProgressRing`)
- The **only** loading affordance. `TrackBrush:VelaBorderSecondary`, `ArcBrush:VelaAccent`
  (in a tab strip: `ArcBrush` = that session's accent, so the spinner reads as *that* connection)
- `IsIndeterminate:True` unless a real, measured fraction exists -- never animate a fabricated
  percentage. Determinate rings are for work with countable steps (install, verify, prewarm)
- Sizes: 12x12 `StrokeThickness:1.5` inline (status bar, tab strip);
  24x24 `StrokeThickness:2.5` inside a 48x48 `VelaAccentDim` circle on a card

### 5.2b Waiting States

Anything that can outlast one frame must say so **where the user just clicked**, and again in the
status bar. Three surfaces, one rule each:

| Surface | When | What |
| --- | --- | --- |
| Tab-content card (`Border.dc-card`) | A session tab exists but has no session yet | 48px ring circle + `Connecting to <name>` + type label + one way out |
| Tab strip | Same | `.dot.connecting` (amber) + a 12px ring in place of the type icon |
| Status bar ring (bottom-right) | Any background work, connections included | 12px ring + one-line summary; hover lists every activity |

Rules that are easy to get wrong:

- **The tab comes first, the session second.** A session tab is created the moment the user asks
  for it, in a connecting state, and is replaced in place once the session exists. Creating the tab
  only after a successful handshake means a slow link looks like a dead click.
- **Failure lands in the tab that owns it**, never in a modal dialog -- the same card in its error
  variant, matching the terminal's in-tab disconnect overlay (`TerminalTabView.axaml`, `Border.dc-card`).
  A modal blocks work that has nothing to do with the failure.
- **The ring is off while waiting on a human.** Credential and certificate prompts are not network
  time; a spinner there claims progress that is not happening.
- Card widths follow the disconnect overlay: `340` connecting, `560` failed (a failure reason is
  multi-line technical text and does not fit a narrow centred card).

### 5.3 File Browser (`FileBrowserView.axaml`)

The existing SFTP file browser is the primary reusable component for the dual-pane SFTP document.

**Structure:**
- Outer `Border`: `VelaBgTerminal` background, top 1px `VelaBorderPrimary`
- Header (36px): breadcrumb path + upload pill + toolbar icons
- Column header (26px, `VelaBgSurface`): resizable columns with splitter handles
- File list (`ListBox`): 28px rows, multi-select, context menu

**Row anatomy (28px):**
- Icon (13px): `VelaFileFolderIcon` for directories, `VelaTextTertiary` for files, `VelaTextTertiary` corner-left-up for `..`
- Name: `VelaUiMonoFont` 11px, `VelaFileDirName` for dirs, `VelaTextSecondary` for files, `VelaTextSecondary` for parent
- Metadata columns: `VelaUiMonoFont` 11px, `VelaTextTertiary`

**Selection:** `VelaBgHover` replaces default theme blue (style on `ListBoxItem:selected`)

**Remote row gestures on Windows:** dragging anywhere in a file or directory row exports a copy to Explorer;
only genuinely empty list space starts marquee selection. Preserve Ctrl/Shift multi-selection and exclude `..`,
scrollbars and column splitters. Internal pane transfers keep their original source snapshot. Local lists and
the upload picker retain their existing marquee policy; other platforms retain their existing remote gestures.

**Inline filename editor:** Name labels in file panes and upload-picker rows/tiles share `InlineFileNameEditor`. Slow repeated name clicks, F2 and Rename enter the same input. The 22px input fits a 28px row, uses `VelaBgInput`, `VelaTextPrimary`, `VelaAccent`, `VelaUiMonoFont` and `VelaFontSize11`, and stays within the name column or tile. Only Enter commits, once. Focus loss, an empty-list-space click, Esc, or any other exit from editing cancels the draft and preserves the original name. Invalid drafts remain editable. Text editing is excluded from file activation, marquee selection, type-ahead and drag initiation. Fast double-click activation keeps its original meaning.

**Parent row (`..`):** `VelaBgHover` background, no bottom border

**Hover:** `VelaBgHover` on `Border.file-row:pointerover` (scoped to avoid context menu bleed)

**Loading overlay:** `VelaBgSurface` at 0.8 opacity, centered spinner text + optional progress bar

**Error banner:** `VelaBgActive` background, `VelaAccent` text, shown above column header

### 5.4 Session Tree (`SessionTreeView.axaml`)

- Group row (30px): chevron + folder icon (color rotates: `VelaWarning`/`VelaInfo`/`VelaAccent`) + name (`VelaTextPrimary` 12px Medium) + count (`VelaTextTertiary` 10px)
- Session row (28px): status dot + name + optional status tag. A connection with a picked tab icon (`TerminalOverrides.TabIcon`) shows that 12px glyph between the dot and the name, in the name's color (`VelaTextSecondary`, `VelaAccent` when selected / multi-selected); rows without one keep no gap for it
- Selected: `VelaBgActive` background, name switches to `VelaAccent` Medium
- Multi-selected rows (Ctrl / Shift, #571): exactly the same treatment as the selected row (`.multimarked`) — they are all "selected"; the list control itself stays single-select
- Hover: `VelaBgHover`
- Filter box (`SessionTreeFilterBox`): pinned above the tree (it does not scroll with it), in the sidebar (margin `8,8,8,0`) and in the collapsed rail's flyout — same spec as the quick-command search box: 28px `TextBox` (§4.2 search / filter box), `VelaFontSize10`, an 11px `search` icon in `VelaTextMuted` on the left, and while filtering an 18px transparent clear button with a 10px `x` in `VelaTextTertiary` on the right. Nothing matched: one `VelaTextMuted` 11px line where the rows would be. Group rows with matches are forced open while filtering; group rows cannot be dragged while filtering
- Dragging a group row (#571): a 2px `VelaAccent` insertion line (`CornerRadius:1`) on the gap between groups, plus the shared drag ghost (`VelaBgActive` fill, `VelaAccent` 1px border, `VelaShadowWindow`). Sessions dragged into a group keep the old feedback (group row `droptarget` highlight, no insertion line — their position is by name)

### 5.5 Context Menus (global style in `DockStyles.axaml`)

- `VelaBgSurface` background, `VelaBorderSecondary` 1px border, `CornerRadius:6`, `Padding:4`
- Item: `VelaUiMonoFont` 11px, `VelaTextSecondary`, `Padding:[10,5]`, `CornerRadius:4`
- Selected/hover: `VelaBgHover` background, `VelaTextPrimary` foreground
- Disabled: `VelaTextMuted` foreground, 0.6 opacity
- Separator: `VelaBorderPrimary` 1px, `Margin:[6,4]`
- Danger items: `VelaError` foreground + icon
- Primary action items: `VelaTextPrimary` Medium + `VelaAccent` icon

### 5.6 Tooltips (global style in `DockStyles.axaml`)

- `VelaBgSurface` background, `VelaBorderSecondary` 1px border, `CornerRadius:6`, `Padding:[8,4]`
- `VelaTextSecondary` foreground, 11px

### 5.7 Tab Navigation Buttons (`.tab-nav` in `DockStyles.axaml`)

- 24x24, `CornerRadius:3`, transparent background
- Hover: `VelaBgHover`
- Disabled: 0.35 opacity
- Used by the overflow trio (scroll back / scroll forward / all tabs) and the `+` new-tab button
- The trio sits at the strip's far end -- the right end of a horizontal strip, centred in one row at the foot of a left / right strip -- and appears only when the tabs overflow along the strip's own axis. On a vertical strip the scroll chevrons turn up / down; the all-tabs chevron points to where its list opens (down; up for a bottom strip; right for a left strip; left for a right strip)
- `+` follows the last tab (below it on a vertical strip, its glyph lined up with the tab content) and pins to the end of the viewport once the tabs scroll. The strip reserves 24 + 2×2px for it at the end, so it never pushes the tabs into overflow. 14px `Icon.plus` in `VelaTextTertiary`; tooltip and automation name `Dock_NewTab`. Shown only when the host handles `DockWorkspaceControl.NewTabRequested`

### 5.8 Scrollbars (`Themes/ScrollBarThemes.axaml`, overrides Fluent's `{x:Type ScrollBar}`)

Windows Explorer semantics, both orientations, application-wide (ScrollViewer, lists, AvaloniaEdit, terminal scrollback):

- Lane: 16px, always reserved (`VelaScrollBarSize`) — expanding never shifts layout
- Idle: 2px thumb hugging the outer edge (`CornerRadius:1`), no track, no arrows — Fluent's resting look, kept as-is
- Expanded (pointer over the bar, or `AllowAutoHide=false`): chevron buttons fade in at both ends and the thumb becomes a centered 6px pill (`CornerRadius:3`). The lane stays transparent in every theme, including while dragging.
- Thumb fill: `VelaScrollBarThumbFill` → `…PointerOver` → `…Pressed`; arrows `VelaScrollBarArrowFill` with `…ButtonBackgroundPointerOver/Pressed` behind them
- Chevrons use this file's own `VelaScrollBarArrow{Up,Down,Left,Right}` geometries (8×6.4 units, ~1.4px stroke at the 7px render size). Fluent's chevron paths are hairlines drawn for large sizes and turn into a grey smudge below ~12px
- Transition: 0.1s on thumb padding/corner radius and on track/arrow opacity. Thickness is real layout (padding), never `RenderTransform` scaling — scaling would squash the round cap into an ellipse
- Timing: `ShowDelay:150ms`. Avalonia's default is 0.5s and `OnPointerEntered` only *schedules* the expansion — with the pointer already resting on the 2px line, that half second reads as "the scrollbar won't come out" (#378). Zero is the other failure: a pointer crossing the lane on its way somewhere else spends only tens of milliseconds on it and would trip the expansion. 150ms clears a deliberate hover without a wait and lets an incidental brush pass. Collapse keeps Avalonia's default 2s `HideDelay`, so leaving the bar doesn't make it snap shut either
- `AllowAutoHide=false` means **permanently expanded** (`ScrollBar.UpdateIsExpandedState`), not merely "visible". Don't reach for it to advertise that a pane scrolls — the idle 2px line already does that, and forcing it leaves one view wearing a fat track-and-chevrons bar that matches nothing else in the app
- The thumb control keeps the full 16px width, so the grab area does not shrink with the visible pill
- Isolated plugin processes (`VelaShell.PluginHost`) intentionally stay on stock Fluent — that host may not reference app assemblies

---

## 6. Motion & Interaction

### 6.1 Transitions

- **Theme switch**: Instant token swap, no animation (runtime `DynamicResource` re-evaluation)
- **Float appearance**: Fade-in (opacity 0 to 1, ~150ms)
- **Float dismissal**: Fade-out (~150ms) with debounce for hover-triggered panels
- **Tab scroll**: Instant (no smooth scroll), `ScrollIntoView` on activation
- **New connection dialog — protocol rail and section tabs**: Selection and hover states remain synchronous. Rail items (SSH / SFTP / FTP / plugin protocols, left column) and section tabs (General / Terminal / SSH options / Forwarding / Advanced) apply their `Background`, `BorderBrush`, and `Foreground` directly: their rest `Background` / `BorderBrush` is `Transparent`, which a brush transition cannot leave cleanly (see **Brush transitions** below; #577). The 2px accent underline still slides between section tabs (`RenderTransform` + `Width`, 180ms `CubicEaseOut`, no motion on first placement). No other layout properties animate and labels remain aligned at rest. Keyboard focus is `:focus-visible` only — an accent border on rail items and segments, `VelaAccentDim` behind a tab — so a mouse click never leaves a stuck highlight.
- **Brush transitions never start or end at `Transparent`**: `Transparent` is `#00FFFFFF` — fully transparent *white* — and Avalonia's `ColorAnimator` interpolates A, R, G and B independently (unpremultiplied, RGB in linear light). A fade from it to an opaque dark token such as `VelaBgHover` therefore passes through half-transparent white; on the dark card the midpoint reads around `#7E7E86` on the way to `#363948`, a bright flash on every pointer enter and exit that reproduces at any display scaling (#577). Either apply the value directly, or make the rest state the fully transparent version of the destination (same RGB, alpha 0) so only alpha moves. `Design/BrushTransitionFromTransparentTests` flags any style, control theme or element that pairs a `BrushTransition` with a `Transparent` value on the same property.
- **VelaDock tab selection**: Selection pseudo-classes and `ContentHost.Target` update synchronously. The `TabRoot` background and the label foreground fade over 120ms `CubicEaseOut`. Every end of these fades is an opaque token (`VelaTabInactiveBg` / `VelaBgHover` / `VelaTabActiveBg`, `VelaTextTertiary` / `VelaTextSecondary` / `VelaTextPrimary`), so the interpolation cannot overshoot the way a fade out of `Transparent` does. `TabRoot` also lists a `BorderBrush` transition, but its 2px top border stays `Transparent` (a placeholder; the active line is drawn by `DockGroupControl`) and never changes, so that transition never runs — give the border a colour and it must stop starting from `Transparent`. There is no permanent offset or opacity bias on inactive labels.
- **VelaDock content switching**: The cached view is reparented immediately, then the current `ReparentingHost` settles from opacity 0 / `translateY(2px)` to opacity 1 / `translateY(0px)` over 120ms `CubicEaseOut`. A generation guard makes rapid switching safe; stale queued settles cannot affect the latest target. There is no outgoing-content retention or delayed target assignment.
- **Reduced motion**: Avalonia 12.1 exposes no public reduced-motion preference in this repository, so these transitions are not currently suppressed from an OS preference. Motion remains limited to the scoped 120ms visual states above; no application-wide settings subsystem is introduced.

### 6.2 Hover Behavior

- All interactive elements: `VelaBgHover` background on pointer over
- Icon buttons: `VelaTextPrimary` foreground shift on hover (when semantically appropriate)
- Breadcrumb segments: `VelaAccent` foreground + `VelaBgHover` background on hover
- File rows: `VelaBgHover` background, scoped to `.file-row` class (avoids context menu bleed)
- Context menu items: `VelaBgHover` + `VelaTextPrimary`

### 6.3 Focus & Keyboard

- **Tab navigation**: Standard Avalonia focus traversal
- **Command palette**: `Ctrl+P` global (`Ctrl+K` is deliberately unbound — it is `^K` in the terminal, #551), `Up/Down` navigate, `Enter` executes, `Esc` closes
- **Session tree**: `Enter`/double-click connects, right-click opens context menu
- **File browser**: Double-click enters directory or opens file, `Ctrl`/`Shift` multi-select
- **Column resize**: Pointer drag on splitter borders between column headers

### 6.4 Context Menu Triggers

- Session tree: right-click on session row
- File browser: right-click on file row or empty list area
- Column headers: right-click toggles column visibility
- Tab bar: right-click on tab (sync input, close / close others / close all / close left / close right -- the four bulk closes skip pinned tabs, pin / unpin, split, maximize pane, tab position, show tabs in multiple rows)

---

## 7. Depth & Surfaces

### 7.1 Surface Hierarchy (back to front)

| Layer | Token | Role |
|---|---|---|
| 0 - Base | `VelaBgPage` | Window background, visible only at edges |
| 1 - Chrome | `VelaBgSidebar` | Sidebar, status bar (slightly elevated from page) |
| 2 - Content | `VelaBgTerminal` | Terminal canvas, SFTP panel body |
| 3 - Elevated | `VelaBgSurface` | Floats, popups, cards, column headers |
| 4 - Interactive | `VelaBgHover` | Hover state overlay |
| 5 - Selected | `VelaBgActive` | Selected/active state |

### 7.2 Border Rules

- **Horizontal dividers**: 1px `VelaBorderPrimary` at top or bottom of fixed-height bars (title bar bottom, status bar top, toolbar bottom, column header bottom, file row bottom)
- **Panel separators**: 1px `VelaBorderPrimary` between sidebar and right area, between terminal and file browser
- **Float outlines**: 1px `VelaBorderSecondary` (slightly lighter, for visual lift)

### 7.3 Floats

- **Small floats** (context menus, tooltips, tab dropdowns, transfer panel, tunnel panel, message centre): `VelaBgSurface` + `VelaBorderSecondary` + `CornerRadius:6` + `BoxShadow:VelaShadowWindow` (§4.5)
- **Large dialogs** (settings, new connection, command palette): `VelaBgSurface`/`VelaBgPage` + `CornerRadius:8` + `BoxShadow:VelaShadowWindow` (§4.5) + optional modal overlay
- **Dialog and standalone windows differ per platform.** The floating card above (transparent
  window, 16px margin, self-drawn shadow) is the Windows form only. On macOS the system draws the
  corners, border and shadow around an opaque window; on Linux Wayland Avalonia's decorations layer
  draws the shadow and border outside the content; on Linux X11 the window is an opaque square; a
  maximised standalone window is square everywhere. A window's card carries `Classes="window-card"`
  and leaves margin, corner radius, border thickness and shadow to `Themes/WindowChrome.axaml`;
  children hugging its corners carry `window-card-top` / `-bottom` / `-left` / `-right` /
  `-bottom-left` instead of a hard-coded inner radius; the window itself goes through
  `WindowChrome.Apply` (`Views/WindowChrome.cs`, which also lists the classes it sets).
- **Rounded corners do not clip on their own.** A card that scrolls or paints content to its own
  edge (a list, a full-height accent bar) needs an inner `Border` with `ClipToBounds:True` and the
  *inner* radius (outer − 1px stroke) wrapping that content; putting `ClipToBounds` on the card
  itself would clip away its own `BoxShadow`.
- **All floats**: Position-aware edge avoidance, theme-synced at runtime

### 7.4 Splash Screen (`src/VelaShell/Splash/`, Windows only)

Shown from `Program.Main` until the main window paints its first frame, so a cold start (8 s
measured, 3.5 s of it Avalonia initialisation) never looks like a dead click. It is **not** an
Avalonia window — it would only appear after that 3.5 s. A native layered window on its own thread
presents frames drawn with SkiaSharp; the settings page preview (`Controls/SplashPreview`) runs the
same drawing code on Avalonia's Skia canvas, so the preview is pixel-identical.

- **Card**: 600 × 340 DIP, `CornerRadius:8`, 1px border, self-drawn shadow (a layered window gets no
  DWM shadow): ambient blur σ12 offset y8 + contact blur σ2 offset y1, black at 43% / 24% on dark
  themes, 27% / 16% on light. Fades in 120 ms, fades out 160 ms. Shown without activation, centred on
  the monitor under the pointer, with a taskbar button.
- **Colours** come from the seed palette of the theme the user picked (`UiThemeCatalog`) plus their
  accent override — the same source as every `Vela*` token, never a literal. Because the splash runs
  before the database opens, theme, accent, language and style are mirrored to
  `~/.velashell/startup.appearance` on every settings save.
- **Fonts** are system fonts (`Segoe UI`, `Cascadia Mono` → `Consolas`), not the bundled Inter and
  Cascadia Mono: those are Avalonia resources, unreadable before Avalonia starts. Glyphs the primary
  face lacks (CJK, Braille spinner) fall back per character to a system face that has them.
- **Progress is real**: five stages (runtime → database → interface → sessions & settings → main
  window) end on `StartupTrace` marks; the running stage's completion is estimated as
  `1 − e^(−t/τ)` capped at 0.95, and the total is smoothed (τ 140 ms) so stage ends do not jump.

| Style (`SplashStyles`) | Ground / border | What moves |
|---|---|---|
| `classic` (default) | `BgPage` / `BorderPrimary` | 64px logo + 36px name + tagline; five 4px `Accent` dots sliding across the bottom (VS's wait animation: fast–slow–fast, staggered 130 ms, 2.6 s cycle) |
| `terminal` | `BgTerminal` / `BorderSecondary` | 30px title bar on `BgPage`; prompt types `velashell`, then one mono 13.5/24 line per stage — `[ ok ]` in `Success`, Braille spinner in `Accent`, real durations right-aligned in `TextTertiary`; 2px `Accent` progress line at the bottom |
| `constellation` | `BgPage` / `BorderPrimary` | 52 twinkling `TextTertiary` dust stars; seven Vela stars light up in `Accent` and are joined one segment per 1/7 of progress, closing the loop on the main window's first frame |
| `prompt` | `BgTerminal` / `BorderSecondary` | 46px mono `> ` in `Accent`, the cursor `_` types `VelaShell`; status line + five 8px squares (done `Accent`, running breathes, waiting `BorderSecondary`) |
| `mascot` | `BgPage` / `BorderPrimary` | The original `mascot/chibi-laptop.png` multiplied onto a light panel (dark themes: `TextPrimary` mixed 75% toward white; light themes: `BgTerminal`); speech bubble on `BgSurface` with the stage in her voice; five paw prints |
| `none` | — | No splash |

The `mascot` style is the one deliberate exception to §1's "no illustrative imagery": it is opt-in,
the splash is a brand moment rather than working UI, and the art is used as drawn (cropped, never
redrawn).

---

## SFTP Dual-Pane Document Contract

### Component: `SftpDocumentView`

A standalone dock document hosting a side-by-side local + remote file browser for cross-machine file transfer. This is the primary new UI surface for SFTP work.

#### Layout

```
┌───────────────────────────────────────────────────────────────┐
│ SftpDocument Header (36px, VelaBgSidebar)                     │
│  Left: session identity badge + server name                   │
│  Center: transfer status / progress                           │
│  Right: view options, refresh all, close                      │
├────────────────────────────┬──┬───────────────────────────────┤
│ LocalFilePaneView          │▒▒│ Remote FileBrowserView        │
│ (left, ~50%)               │▒▒│ (right, ~50%)                 │
│                            │▒▒│                               │
│ ┌────────────────────────┐ │▒▒│ ┌────────────────────────────┐│
│ │ Header 36px            │ │▒▒│ │ Header 36px                ││
│ │ root selector + full   │ │▒▒│ │ remote path breadcrumb     ││
│ │ current path + Go Up   │ │▒▒│                               ││
│ ├────────────────────────┤ │▒▒│ ├────────────────────────────┤│
│ │ Column header 26px     │ │▒▒│ │ Column header 26px         ││
│ ├────────────────────────┤ │▒▒│ ├────────────────────────────┤│
│ │ File list (fill)       │ │▒▒│ │ File list (fill)           ││
│ │ 28px rows              │ │▒▒│ │ 28px rows                  ││
│ └────────────────────────┘ │▒▒│ └────────────────────────────┘│
│                            │▒▒│                               │
├────────────────────────────┴──┴───────────────────────────────┤
│ Transfer footer (optional, 32px, VelaBgInput)                 │
└───────────────────────────────────────────────────────────────┘
```

#### Geometry

- **Container**: `VelaBgTerminal` background, fills available dock space
- **Split**: `LocalFilePaneView` + 4px `GridSplitter` + remote `FileBrowserView`; each pane has an explicit `MinWidth=280px`
- **Splitter**: `GridSplitter` column, 4px wide, `VelaBorderPrimary` background, `Cursor:SizeWestEast`
- **Default split**: 50/50, resizable via splitter drag
- **Minimum pane width**: 280px each

#### Header (36px, `VelaBgSidebar`)

- **Left pane header**: `hard-drive` icon (14px, `VelaTextTertiary`) + root selector + full current path (`VelaUiMonoFont` 11px Medium `VelaTextPrimary`) + Go Up and local refresh buttons
- **Right pane header**: Reuses existing `FileBrowserView` header exactly (session badge + `folder-open` accent + remote breadcrumb + upload pill + toolbar)
- **Shared header** (top bar): Session identity (if applicable) and distinct local/remote refresh actions with accessible names
- **Document toolbar** (32px, `VelaBgSftpPanel`, no bottom border — each pane already draws its own 1px top border): actions that span both panes. `Compare Directories` (`git-compare`) and `Synchronize…` (`folder-sync`) are icon + text `.doc-tool` buttons (24px high, `CornerRadius:3`, `VelaTextSecondary` text, `VelaAccent` icon, `VelaBgHover` on hover). The last comparison's verdict is right-aligned in 11px `VelaTextTertiary` and disappears when either pane changes directory
- **Synchronize window**: same self-drawn card spec as the route-tracing window. Option segments use `VelaAccentDim` fill + `VelaAccent` text for the active choice (the translucent-pill rule of §5.1, not a solid accent block); delete rows in the preview use `VelaError` for icon and label; the primary `Synchronize` button is `VelaAccentPillButtonTheme` with the `folder-sync` icon, every other footer action is `VelaOutlineButtonTheme`

#### Column Headers (26px, `VelaBgSurface`)

- Identical 26px column-header treatment: `VelaTextMuted` 10px `letterSpacing:1`
- Local columns are Name / Size / Modified; directories have blank Size and the parent row has blank Size and Modified metadata
- Remote columns retain Name / Size / Permissions / Owner / Group / Type / Modified
- Column resize and visibility parity are future enhancements, not required for this contract

#### File Rows (28px)

- Local rows use icon (13px) + constrained Name (11px) + Size + Modified
- Folder icon: `VelaFileFolderIcon`
- Directory name: `VelaFileDirName`
- File name: `VelaTextSecondary`
- Metadata: `VelaTextTertiary`
- Parent `..` row: `VelaBgHover` background, no bottom border, `corner-left-up` icon

#### Transfer Interaction

- **Drag from local to remote**: Upload (triggers file transfer component)
- **Drag from remote to local**: Download
- **Double-click remote file**: Download and open with default program
- **Double-click remote directory**: Navigate into
- **Upload / Download / Delete**: Remain explicit primary SFTP actions, with tokenized hover/focus states and no global focus-adornment removal
- **Right-click**: Context menu per existing `FileBrowserView` pattern (refresh, upload, download, rename, move, copy name/path, new folder/file, delete, properties)

### Component: `LocalFilePaneView`

A local filesystem view paired with the remote `FileBrowserView`, sharing the same 36px header, 26px column header, 28px rows, selection, loading, error, and theme-token language.

#### Requirements

- Same visual structure as `FileBrowserView` (36px header, 26px column header, 28px rows)
- Root selector with full current path and Go Up navigation
- Local columns: Name, Size, Modified; directory Size is blank and the synthetic parent row has blank metadata
- A clickable segmented local breadcrumb and full column resize/visibility parity are future enhancements, not required here
- Same selection model (multi-select with Ctrl/Shift)
- Context menu and toolbar retain upload, download, delete, and refresh actions
- Same hover/selected/parent-row states
- Same loading overlay and error banner patterns
- `VelaBgTerminal` background (matches remote pane)

### Component: Remote `FileBrowserView` (reuse)

The existing `FileBrowserView` is reused as-is for the right (remote) pane. No visual changes needed. It already provides:

- Breadcrumb navigation with clickable segments
- Resizable, toggleable columns
- Multi-select file list with 28px rows
- Context menu with full file operations
- Loading overlay with progress
- Error banner
- Upload pill button with scoped tokenized focus styling and visible accessible focus state
- Session identity badge

### States

| State | Visual Treatment |
|---|---|
| **Loading** | `VelaBgSurface` overlay at 0.8 opacity, centered `VelaTextSecondary` 13px text, optional `VelaAccent` progress bar (height 6, corner 3) on `VelaBorderPrimary` track |
| **Empty directory** | Centered `VelaTextMuted` placeholder text ("No files" or localized equivalent) |
| **Error** | `VelaBgActive` banner above column header, `VelaAccent` 11px text, auto-dismisses on next successful navigation |
| **Disabled (disconnected)** | Terminal canvas dims, centered disconnect overlay with `VelaStatusDisconnected` status + "Connection lost" + reconnect button |
| **Selected row** | `VelaBgHover` background (replaces default blue) |
| **Hover row** | `VelaBgHover` background (scoped to `.file-row` class) |
| **Parent row (`..`)** | `VelaBgHover` background, no bottom border |
| **Focus** | Standard Avalonia focus ring (keyboard navigation) |
| **Context menu open** | Menu floats at pointer position, parent row retains hover state |

### Compiled Binding Requirement

All XAML views in this project use `x:DataType` for compiled bindings (`AvaloniaUseCompiledBindingsByDefault`). The dual-pane views must follow this pattern:

```xml
x:DataType="vm:SftpDocumentViewModel"
```

Bindings use `$parent[TypeName].((vm:XxxViewModel)DataContext).Property` syntax for cross-element DataContext access. Never use `ReflectionBinding` in new views.

### Keyboard Accessibility

- **Tab traversal**: Standard Avalonia focus order (header -> left pane -> splitter -> right pane)
- **Arrow keys**: Navigate file list rows
- **Enter**: Open directory or file
- **Delete**: Delete selected files (with confirmation)
- **F2**: Rename selected file
- **Ctrl+A**: Select all files in focused pane
- **Ctrl+C/V**: Copy/paste file paths
- **Ctrl+Shift+F**: Toggle SFTP panel visibility (existing binding)
- **Escape**: Close context menu or cancel operation

### Theme Accessibility

- All visual properties bind to `DynamicResource` tokens, never literal colors
- Theme switch at runtime updates all surfaces instantly
- Both dark (Dracula) and light (Alucard) themes fully supported
- Status colors (`VelaStatusConnected/Connecting/Disconnected`) are theme-aware
- File-specific colors (`VelaFileFolderIcon`, `VelaFileDirName`) are theme-aware
- Error/warning/info semantic colors (`VelaError`, `VelaWarning`, `VelaInfo`) are theme-aware

### Token Reference (for implementation)

All tokens used in the SFTP dual-pane document. Source files: `VelaTokens.axaml`, `VelaShellTokens.axaml`, `DarkTheme.axaml`, `LightTheme.axaml`.

**Backgrounds**: `VelaBgPage`, `VelaBgSidebar`, `VelaBgTerminal`, `VelaBgSurface`, `VelaBgActive`, `VelaBgHover`, `VelaBgInput`, `VelaTabActiveBg`, `VelaTabInactiveBg`

**Text**: `VelaTextPrimary`, `VelaTextSecondary`, `VelaTextTertiary`, `VelaTextMuted`

**Borders**: `VelaBorderPrimary`, `VelaBorderSecondary`

**Accent**: `VelaAccent`, `VelaAccentDim`, `VelaAccentForeground`, `VelaAccentText`

**Status**: `VelaStatusConnected`, `VelaStatusConnecting`, `VelaStatusDisconnected`

**Semantic**: `VelaWarning`, `VelaError`, `VelaInfo`

**File-specific**: `VelaFileFolderIcon`, `VelaFileDirName`

**Fonts**: `VelaUiMonoFont`, `VelaUiFont`

---

*This document is the implementation contract. All XAML views reference these tokens via `{DynamicResource VelaXxx}`. No literal hex colors, no web CSS variables, no invented tokens.*
