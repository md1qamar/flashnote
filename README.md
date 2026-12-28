<p align="center">
  <img src="docs/assets/banner.png" alt="FlashNote — 111.5 KB Zero-Lag Native Windows Note-Taking Tool" width="100%" />
</p>

<h1 align="center">FlashNote</h1>

<p align="center">
  <strong>A 111.5 KB native Win32 note-taking app for Windows that opens in a blink — and stays O(1) fast even at 10,000+ notes.</strong>
</p>

<p align="center">
  <a href="https://github.com/md1qamar/flashnote/actions/workflows/ci.yml"><img src="https://github.com/md1qamar/flashnote/actions/workflows/ci.yml/badge.svg" alt="Build and Test" /></a>
  <a href="./LICENSE"><img src="https://img.shields.io/badge/license-MIT-blue.svg" alt="License: MIT" /></a>
  <img src="https://img.shields.io/badge/binary-111.5_KB-10b981.svg" alt="Binary Size: 111.5 KB" />
  <img src="https://img.shields.io/badge/dependencies-zero-6366f1.svg" alt="Zero Dependencies" />
  <img src="https://img.shields.io/badge/platform-Windows_10_%2F_11_(x64)-0ea5e9.svg" alt="Platform: Windows 10/11 x64" />
</p>

---

## Why I Built FlashNote

> *"I quit using every note-taking app for the exact same reason: they took seconds just to open, and the more notes I saved, the slower they got."*

Modern note apps ship an entire browser (Electron / WebView2), scan thousands of Markdown files on every launch, or rewrite giant JSON/database blobs when you type a single sentence.

**FlashNote** throws all of that out:

- **Zero Electron. Zero WebView2. Zero WPF/XAML. Zero NuGet packages.**
- **Pure Win32 API** (`user32`, `gdi32`, `dwmapi`, `msftedit.dll`) compiled to a single **111.5 KB** executable (`mscorlib` + `System` only).
- **O(1) startup and O(1) saves** — startup reads only a compact binary index (`index.bin`) and **one** active note file, never touching the other 9,999 files on disk.
- **Zero-lag daily workflow** — **frameless resizable Sticky Notes** (`Ctrl+Shift+O`, no top titlebar), lightweight Markdown syntax coloring, `#tags` filtering, clickable `- [ ]` checklists, Always-on-Top mode, Daily Notes, and in-note Find & Replace.

---

## Screenshots

<table>
  <tr>
    <td align="center"><strong>Dark Mode</strong></td>
    <td align="center"><strong>Light Mode</strong></td>
    <td align="center"><strong>Frameless Sticky Note</strong></td>
  </tr>
  <tr>
    <td><img src="docs/assets/preview-dark.png" alt="FlashNote Dark Mode" width="100%" /></td>
    <td><img src="docs/assets/preview-light.png" alt="FlashNote Light Mode" width="100%" /></td>
    <td align="center"><img src="docs/assets/preview-sticky.png" alt="FlashNote Frameless Sticky Note" width="270" /></td>
  </tr>
</table>

---

## Observed Benchmarks (Reproducible Locally)

Run `.\build.ps1` on your machine to execute the 40-assertion test suite and 10,000-note benchmark (`tests/NoteStoreTests.cs`):

| Operation | Measured Result | How It Works |
| --- | --- | --- |
| **Executable Size** | **111.5 KB** (`dist/FlashNote.exe`) | Native Win32 P/Invoke + built-in `.NET 4.8` OS runtime |
| **10,000-Note Cold Index Load + Sort + Active Body** | **79–229 ms** (`BENCH_10K_INIT_MS`) | Zero-alloc binary parse of `index.bin` + tail `index.wal` |
| **10,000-Note Instant Search** | **12–24 ms** (`BENCH_10K_SEARCH_MS`) | In-memory title/preview/tag scan, zero disk I/O |
| **Single-Note Save (with 10,000 notes on disk)** | **1.27–2.35 ms** steady (`BENCH_10K_SAVE2_MS`) | Atomic `MoveFileExW` + CRC WAL append |
| **Sidebar Rendering (any note count)** | **O(1) viewport-only** | Double-buffered GDI draws only visible rows |
| **Re-open from Desktop / Taskbar / `Ctrl+Alt+N`** | **Instant wake** | Single-instance mutex signals existing window via `WM_APP_WAKE` |

---

## Why Other Note Apps Slow Down (And How FlashNote Doesn't)

| Architecture Aspect | Typical Electron / Vault Apps | FlashNote |
| --- | --- | --- |
| **UI Runtime** | Chromium + JS engine (100–300+ MB) | Native Windows Win32 (`111.5 KB` binary) |
| **Startup I/O at 10,000 Notes** | Scans `O(N)` files or parses full AST/JSON | Reads 1 compact `index.bin` + 1 active `.md` file |
| **Editing / Autosave** | Rewrites large JSON/DB or re-indexes vault | Atomic single-file write + 140-byte WAL append |
| **Sidebar List** | Creates/updates large DOM trees | Virtualized custom Win32 list (`VirtualNoteList`) |
| **Data Lock-In** | Proprietary DB or complex sync schema | Plain UTF-8 `.md` files (`notes/<id>.md`) |

---

## Architecture

```mermaid
flowchart LR
    Launch["Desktop / Taskbar / Ctrl+Alt+N"] --> Mutex{"Already Running?"}
    Mutex -- Yes --> Wake["WM_APP_WAKE to FlashNoteMainWindow"]
    Mutex -- No --> Init["NoteStore.Initialize()"]
    Init --> Bin["Read index.bin + replay index.wal"]
    Bin --> Active["Load ONLY active notes/id.md"]
    Active --> UI["Win32 MainWindow + VirtualNoteList + RICHEDIT50W"]
    UI -->|Autosave 350ms| Atomic["MoveFileExW atomic .md write + WAL append"]
    UI -->|Ctrl+F| Tier1["Tier 1: In-memory Title/Preview < 15ms"]
    Tier1 -->|Pause 60ms| Tier2["Tier 2: Async cancellable full-body scan"]
```

### Key Design Choices
- **Binary Index (`index.bin`) + CRC Append-Only WAL (`index.wal`)**: Every edit appends one CRC-checked frame instead of rewriting megabytes of index data. Every 256 writes, `index.bin` compacts atomically and truncates `index.wal`. Even a mid-write crash safely ignores an incomplete trailing WAL frame.
- **32-Note LRU Body Cache**: Switching back and forth between recent notes requires zero disk reads.
- **Plain-Text `RICHEDIT50W`**: Configures `TM_PLAINTEXT` so pasting rich HTML from a browser never corrupts Dark/Light mode colors or fonts, while retaining multi-level Undo/Redo, `Ctrl+Backspace`, smooth scrolling, and clickable URLs (`EM_AUTOURLDETECT`).
- **Portable Mode Built In**: Create an empty `portable.flag` file (or `data/` folder) next to `FlashNote.exe` to store notes beside the executable instead of `%LOCALAPPDATA%\FlashNote`.

---

## Quick Start

### Option 1: Download Prebuilt Binary (No Install Needed)
1. Download **`FlashNote.exe`** (`111.5 KB`) from the [Latest Release](https://github.com/md1qamar/flashnote/releases/latest).
2. Double-click `FlashNote.exe` — cursor is immediately ready to type.
3. Optional: Right-click the taskbar icon while open and select **Pin to taskbar**.

### Option 2: Build from Source (Zero Dependencies, Offline)
Works on any Windows 10/11 machine using the built-in `csc.exe` compiler — no Visual Studio IDE or internet restore needed:

```powershell
git clone https://github.com/md1qamar/flashnote.git
cd flashnote
.\build.ps1
```

Create Desktop & Start Menu shortcuts:

```powershell
.\install-shortcut.ps1 -CreateStartMenu
```

---

## Keyboard Shortcuts

| Shortcut | Action |
| --- | --- |
| `Ctrl+N` | New note (focuses editor immediately) |
| `Ctrl+F` / `Ctrl+K` | Focus global note search (supports `#tag`) |
| `Ctrl+H` | In-note **Find & Replace** bar |
| `Ctrl+Shift+D` | Open or create today's **Daily Note** (`yyyy-MM-dd`) |
| `F5` | Insert current timestamp (`yyyy-MM-dd HH:mm`) |
| `Ctrl+Enter` / Click | Toggle `- [ ]` ↔ `- [x]` checklist item |
| `Ctrl+Shift+A` | Toggle **Always on Top** (floating sticky mode) |
| `Ctrl+Shift+O` | **Pop Out Frameless Sticky Note** (drag & resize anywhere, no top titlebar) |
| `Ctrl+W` | Close active Sticky Note (note remains saved in main list) |
| `Enter` (in search) | Open top match and focus editor |
| `Esc` | Close Find bar, clear search/tag filter, or hide to tray |
| `Ctrl+P` | Pin / Unpin current note |
| `Ctrl+S` | Force save & compact WAL immediately |
| `Ctrl+D` | Move to Trash (or Restore in Trash view) |
| `Ctrl+B` / `F11` | Toggle **Zen Mode** (distraction-free editor) |
| `Ctrl+Shift+T` | Toggle **Dark / Light** theme |
| `Ctrl+M` | Toggle Monospace (`Consolas`) / Sans (`Segoe UI`) |
| `Ctrl++` / `Ctrl+-` / `Ctrl+0` | Adjust or reset editor font size |
| `Ctrl+Alt+N` | Global wake hotkey (while running) |
| `Ctrl+Q` | Quit completely (bypasses Tray Mode) |

---

## Data Storage & Recovery

- **Default Data Path**: `%LOCALAPPDATA%\FlashNote\`
  - `notes/*.md` — Standard UTF-8 Markdown/text files (readable by any editor)
  - `index.bin` & `index.wal` — Fast metadata cache (fully rebuildable from `notes/*.md`)
  - `settings.ini` — Theme, window bounds, font size, Zen/Tray preferences
- **Safe Deletion**: Deleting a note moves it to the **Trash** tab first so nothing is lost accidentally.
- **External `.md` Import**: Drop `.md` files into `notes/` and click `Menu -> Rebuild Index` to adopt them automatically.

---

## Contributing

Contributions are welcome! Please read [CONTRIBUTING.md](CONTRIBUTING.md) before opening a PR.

## License

[MIT](LICENSE) © 2026 [md1qamar](https://github.com/md1qamar)
