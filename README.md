# MusicBee Lyrics Syncer

A dockable **Lyrics Syncer** plugin for [MusicBee](https://getmusicbee.com/) built on the official MusicBee Plugin API (`.NET Framework 4.8`, WinForms).

## Features

- **Timeline scrubbing & nudging**: `-5s`, `-1s` (`Alt+Left`), `-250ms` (`Ctrl+Alt+Left`), `Play/Pause`, `+250ms` (`Ctrl+Alt+Right`), `+1s` (`Alt+Right`), `+5s`, and **Jump -0.5s** lead-in.
- **Loop selection**: Select one or more lines and toggle **Loop selection** to loop playback across the selected block.
- **Live progress indicators**: Timed lines display a sweeping progress bar on the active line and visual status indicators for passed vs. upcoming lines.
- **Tap-to-sync**: Enable **Tap Mode (Space)** (or press `Ctrl+Enter`) to stamp the current timestamp with a configurable reaction-time offset (default `-150 ms`) and advance to the next line.
- **Distribute intermediate lyrics**:
  - **Distribute (Length)** — interpolates intermediate timestamps between two anchored lines proportionally by text length.
  - **Distribute (Even)** — spaces intermediate lines evenly.
  - **Fill All Gaps** — automatically interpolates all untimed gaps between timed anchors across the song.
- **Batch shifting & editing**: Shift selected lines or all lines by `±50ms` / `±250ms`, inline-edit timestamps and text, paste lyrics from clipboard, and **Undo/Redo** (`Ctrl+Z` / `Ctrl+Y`).
- **Unsaved-edit protection**: Preserves unsaved lyric edits in memory if the track ends or advances before you save.
- **Save & Export**: Save directly to the track's embedded `Lyrics` tag (`Ctrl+S`) or export a sidecar `.lrc` file.

## Build & Test

Requires the .NET SDK with `.NET Framework 4.8` targeting pack on Windows:

```powershell
dotnet build mb_LyricsSyncer.csproj -c Release
dotnet run --project tests\LrcSyncTests.csproj -c Release
```

The compiled plugin DLL is output to `bin\Release\net48\mb_LyricsSyncer.dll`.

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
