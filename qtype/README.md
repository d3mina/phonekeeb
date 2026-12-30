# qtype (.NET 11 for Windows)

Lightweight framework-dependent single-file Windows typing assistant (`qtype.exe`, ~340 KB) bundling four UI display modes, a built-in **Settings & Live Playground** window, per-app exclusions, and persisted settings, backed by the shared `engine/` EN+CS tables (`475k` words, bigrams, trigrams, SymSpell typo repair, 2-word split repair, and both 6-layer `StripedLM` neural models).

Requires the `.NET 11` Windows Desktop Runtime (`x64`).

## Included Display Modes (Switch Live via Settings, Tray, or `Ctrl+Shift+M`)

1. **Caret Pill:** Horizontal 5-chip translucent capsule gliding under your text cursor (amber on typos, cyan on Czech diacritics).
2. **Bottom Dock:** Fixed `4x2` (8-chip) translucent glass bar above the taskbar (draggable by its top bar, pin-to-top and ghost-idle options).
3. **Quiet Whisper:** Invisible during clean typing; surfaces a compact color-coded card near the caret only for typos, missing Czech diacritics, or high-saving long completions.
4. **Popup List:** Compact vertical card at the caret (5 rows, flipping bottom-to-top with the footer moved out of the way when above the cursor) with bold suffix diff, cyan diacritic highlighting, and `Alt+Up`/`Alt+Down` selection.

## Controls & UX Features

- **Settings & Playground (`Ctrl+Shift+O` or left-click the tray icon):** Visual mode picker, built-in live typing test box, theme & transparency controls, and an editable **Paused Apps** list (pre-populated with common terminals and IDEs such as `WindowsTerminal`, `powershell`, `Code`, `devenv`, and `rider64` so `Tab` stays owned by your IDE/shell).
- `Tab`: Accept the highlighted suggestion (`Tab` and `Alt+2`..`Alt+8` badges are shown explicitly on chips).
- `Alt+1` to `Alt+8`: Accept suggestion 1 to 8 (`Ctrl` excluded so Czech `AltGr` stays intact).
- `Alt+M`: Toggle the quick emoji strip (`😁 🤣 🥹 ❤️ 😭 😋 🫠 😅` by default, editable in Settings) right in your active overlay; insert with `Tab`, `Alt+1..8`, or click, and keep holding `Alt` while tapping `1..8` repeatedly to insert multiple emojis before releasing `Alt`.
- `Alt+Up` / `Alt+Down`: Move selection in Popup List mode (automatically matches visual direction when flipped above the cursor).
- **Smart auto-space snap-back (ON by default):** Accepting a suggestion inserts a trailing space. Typing `, . ; ! ?` moves the punctuation before the space (`"first "` + `,` -> `"first, "`), keeps chaining `Tab` spaced cleanly (`"first, second "`), snaps repeated punctuation (`...`, `?!`), and swallows a reflexive `Space` so you never get double spaces.
- `Esc`: Dismiss the current popup.
- `Ctrl+Shift+M`: Cycle through the four display modes live.
- `Ctrl+Shift+Space`: Pause or resume globally.
- **Tray icon (left-click for Settings, right-click for quick menu):** Also includes a 1-click **"Pause in `<last active app>`"** toggle. Settings persist in `%LocalAppData%\qtype\settings.json`.

## Shared Data & Optional Personal Models

- **Stock engine data (`dist/data/`):** Populated by `build.sh` from `../engine/data/` (~16 MB total).
- **Personal models:** Drop `personal-model.json`, `lm-en.personal.bin`, or `lm-cs.personal.bin` into `dist/data/` (or `dist/` next to `qtype.exe`, or `%LocalAppData%\qtype\`).

## Building

```bash
bash qtype/build.sh
```
