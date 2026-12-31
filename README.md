# MusicBee Lyrics Syncer

A dockable **Lyrics Syncer** plugin for [MusicBee](https://getmusicbee.com/) built on the official MusicBee Plugin API (`.NET Framework 4.8`, WinForms).

## Features

- **Display / Edit mode toggle**: Automatically switches to clean **Display** mode when a track has timed lyrics and **Edit** mode when untimed; toggle anytime from the top bar.
- **Timeline scrubbing & nudging**: Compact icon controls for `-5s`, `-1s` (`Alt+Left`), `-250ms` (`Ctrl+Alt+Left`), `Play/Pause`, `+250ms` (`Ctrl+Alt+Right`), `+1s` (`Alt+Right`), `+5s`, **Jump -0.5s** lead-in, and double-click any line to jump/start playback.
- **Loop selection**: Select one or more lines and toggle **Loop selection** to loop playback across the selected block.
- **Live progress & duration indicators**: Sweeping progress bar on the active line, intro countdown bar along the top edge of the first timed line, context-aware scrolling (15–20% above/below), and right-aligned line duration in milliseconds in Edit mode.
- **Tap-to-sync (default ON)**: Press `Space` (or `Ctrl+Enter`) to stamp the current timestamp with a configurable reaction-time offset (default `-150 ms`) and auto-advance.
- **Inline multi-row shifting**: Compact `«` (`-250ms`), `‹` (`-50ms`), `›` (`+50ms`), `»` (`+250ms`) buttons on every line that act on all selected lines when multiple rows are selected.
- **Distribute & Auto-Sync (`⚡ Auto ▾` / `✕ Auto`)**:
  - **⇿ Len / Even / Gaps** — interpolate intermediate timestamps proportionally by length, evenly, or across all untimed gaps.
  - **AI Sync — Whisper Base / Tiny** — 100% C# 64-bit `Whisper.net` CPU worker with on-demand quantized model download (~60 MB `Base Q5_1`, multilingual) and fuzzy word-to-line alignment (~1.3 s 0-anchor median accuracy).
  - **Fast Waveform Sync** — instant local Windows Media Foundation vocal-band auto-sync.
  - Auto-timed lines appear in italic amber and recalculate around manually confirmed anchors on repeated runs; **✕ Auto** clears them and **Save** prompts whether to keep or discard unconfirmed auto-timings.
- **Optional Beat Detection (`Beats`, off by default)**: Renders subtle vertical beat bars behind timed lyrics with live analysis progress.
- **Lyrics retrieval & smart paste**: **Fetch ▾** menu (MusicBee downloaded lyrics, LRCLIB synced/plain search, Google search in browser) and **Paste** with automatic Google HTML lyrics-to-plain-text conversion.
- **Unsaved-edit protection**: Preserves unsaved edits in memory if a song ends or advances before you click **Save** (`Ctrl+S`) or **`.lrc`**.

## Build, Test & Deploy

Requires the .NET SDK with `.NET Framework 4.8` targeting pack on Windows:

```powershell
dotnet build mb_LyricsSyncer.csproj -c Release
dotnet run --project tests\LrcSyncTests.csproj -c Release
```

Or run `.\deploy.ps1` (with MusicBee closed) to build, run all unit tests, and copy `bin\Release\net48\mb_LyricsSyncer.dll` directly into your MusicBee `Plugins` folder.

## Installation

1. Copy `mb_LyricsSyncer.dll` into your MusicBee `Plugins` directory:
   - **Standard / Portable install**: `<MusicBee>\Plugins\` (or `%APPDATA%\MusicBee\Plugins\`)
   - **Microsoft Store install**: `%LOCALAPPDATA%\Packages\50072StevenMayall.MusicBee_kcr266et74avj\LocalCache\Roaming\MusicBee\Plugins\`
2. Restart MusicBee and enable **Lyrics Syncer** under **Edit → Preferences → Plugins**.
3. Open **View → Arrange Panels** and dock **Lyrics Syncer** wherever you prefer.

## Acknowledgments

- [MusicBee](https://getmusicbee.com/) by Steven Mayall — `MusicBeeInterface.cs` is provided as part of the official MusicBee Plugin SDK.

## Technical Notes

- See [SYNC_ANALYSIS.md](SYNC_ANALYSIS.md) for a detailed explanation of the audio decoding, beat detection, and waveform auto-syncing logic.

## License

This project's plugin code is licensed under the [MIT License](LICENSE). `MusicBeeInterface.cs` remains the work of Steven Mayall / the MusicBee Plugin SDK.
