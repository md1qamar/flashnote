# Contributing to FlashNote

Thank you for helping keep FlashNote ridiculously fast!

## Design Principles

1. **Zero external runtime dependencies**: FlashNote compiles with the built-in Windows C# compiler (`csc.exe`) and calls native Win32 APIs directly. Do not introduce Electron, WebView2, WPF, or heavy NuGet packages.
2. **O(1) startup and O(1) saves**: Never scan the entire `notes/` directory or rewrite the full `index.bin` on every edit. Startup must stay flat whether there are 5 notes or 50,000 notes.
3. **Zero UI-thread blocking**: Keep typing, scrolling, and search instantaneous.

## Building & Testing Locally

```powershell
.\build.ps1
```

This single script:
- Generates `build/flashnote.ico`
- Compiles `dist/FlashNote.exe`
- Compiles and runs `tests/NoteStoreTests.cs` (34 assertions including WAL compaction, torn-write recovery, search, and a 10,000-note benchmark)

## Submitting a Pull Request

1. Fork the repository and create a topic branch (`git checkout -b fix/my-change`).
2. Run `.\build.ps1` and ensure all tests and benchmarks pass.
3. Keep PRs focused, clean, and accompanied by benchmark numbers if touching `NoteStore.cs` or `VirtualNoteList.cs`.
