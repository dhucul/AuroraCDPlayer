# Aurora CD Player

Aurora is a modern Windows desktop audio player built with WPF and .NET 8.

## Features

- Plays physical audio CDs through the Windows CD audio device
- Reads disc title, artist, track titles, and track artists from CD-Text when the drive and disc expose it
- Lets you choose between multiple installed optical drives
- Detects audio CDs at startup and automatically loads newly inserted discs
- Detects disc removal and returns the player to its ready state
- Retries short drive spin-up/readiness failures without repeatedly reloading failed media
- Probes a detected disc in the background and preserves current playback unless the disc is confirmed as playable audio
- Keeps every MCI command for a CD device on one dedicated owner thread, allowing reliable background detection and foreground playback controls
- Filters data tracks from mixed-mode CDs
- Plays WAV, MP3, and FLAC files
- Shows a selectable, double-clickable song list with duration and source
- Play/pause, previous/next, seeking, working local-file and CD-session volume, and CD tray eject controls
- Borderless resizable interface with custom window controls

## Run from source

Install the .NET 8 SDK or newer, then run:

```powershell
dotnet restore
dotnet run -c Release
```

## Build

```powershell
dotnet build -c Release
dotnet publish -c Release -r win-x64 --self-contained false
```

The published application is written to `bin/Release/net8.0-windows/win-x64/publish/`.

## Notes

- FLAC playback uses Windows Media Foundation through NAudio. Current Windows 10 and Windows 11 installations include the required FLAC decoder.
- CD-Text is read directly with `IOCTL_CDROM_READ_TOC_EX`. Some discs contain no CD-Text, and some USB optical drives do not pass CD-Text data through to Windows; Aurora falls back to numbered tracks in either case.
- For physical CDs, Aurora applies the slider to the Windows audio session created for its MCI playback. The slider remains enabled and retries briefly while Windows creates that session.
- CD pause is implemented as an exact track/frame stop-and-resume operation because some optical drives do not expose a reliable paused MCI state.
- CD playback requires a physical optical drive and a music CD.

## Verified on this build

The release was functionally tested on a PLEXTOR PX-891SAF PLUS with an 18-track audio CD. The tests exercised real position advancement, pause/resume, seek, track selection, live CD-session volume readback, stop, physical eject/close, removal detection, automatic reinsertion and track-list reload. WAV, MP3 and FLAC files were each decoded and exercised through play, pause, resume, seek, volume and stop. The WPF window was also checked for control clipping, distinct transport/window controls, readable drive-picker items and automatic CD loading.
