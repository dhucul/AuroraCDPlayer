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
- Plays only the tracks you select, in list order, without disturbing ordinary album playback
- Play/pause, previous/next, seeking, working local-file and CD-session volume, and CD tray eject controls
- Borderless resizable interface with custom window controls

## Playing a selection

Select one or more tracks in the list, using Ctrl and Shift for multiple, and press
**Play selected**. Aurora plays exactly those tracks in list order and then reports
*Selection complete*. While a selection is playing, Next and Previous move within it,
and the list keeps your highlighted rows; the playing track is marked in place.

Double-clicking any track leaves the selection and returns to playing the album
through from that point. Play and double-click are otherwise unchanged.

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
- Playing a selection that skips tracks gives each track an explicit MCI end point, which costs a short re-cue gap between tracks. Whenever the rest of the queue is simply the rest of the disc in order, Aurora issues one unbounded play instead and the drive runs on gaplessly, so ordinary album playback keeps that path unchanged. The test reads the disc's own track numbering rather than list order, so it also stops in front of a data track that was filtered out of the list rather than running into it.
- An MCI end point is approximate: drives overshoot it by a few frames and park just inside the following track, reporting that track rather than the tail of the requested one. Aurora therefore ends a bounded track when the reported track passes the requested one.
- A drive keeps reporting `playing` after a disc runs out, and after a bounded end point, with only the position standing still. Transport state alone cannot detect the end of a disc, so Aurora watches for the position holding still at the end of the track instead. Both behaviours were measured on a PLEXTOR PX-891SAF PLUS.
- Previous restarts the current track once more than three seconds have elapsed, and steps back only near a track's start.
- CD playback requires a physical optical drive and a music CD.

## Verified on this build

The release was functionally tested on a PLEXTOR PX-891SAF PLUS with an 18-track audio CD. The tests exercised real position advancement, pause/resume, seek, track selection, live CD-session volume readback, stop, physical eject/close, removal detection, automatic reinsertion and track-list reload. WAV, MP3 and FLAC files were each decoded and exercised through play, pause, resume, seek, volume and stop. The WPF window was also checked for control clipping, distinct transport/window controls, readable drive-picker items and automatic CD loading.

Selected-track playback was exercised on the same drive and disc. A 3, 7, 12 selection
played each track in order and stopped at that track's own boundary without running
into an unselected track. Seeking a paused disc was confirmed to move the resume point
without restarting, and to resume from the point it was moved to. End-of-disc detection
fires as the last track runs out, and stays silent through steady playback and while
paused. Optical-drive enumeration holds its handle count across 400 sweeps, roughly
thirteen minutes of the drive monitor's polling.

Two paths remain unexercised. The test disc carries no CD-Text, so disc and track text
parsing ran only its numbered-track fallback. No mixed-mode disc was available, so
stopping in front of a filtered-out data track follows from the track numbering rather
than from a measurement.
