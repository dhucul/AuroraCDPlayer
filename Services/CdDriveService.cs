using System.IO;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Management;
using AuroraCDPlayer.Models;
using Microsoft.Win32.SafeHandles;

namespace AuroraCDPlayer.Services;

public sealed class CdDriveService : IDisposable
{
    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint IoctlCdromReadTocEx = 0x00024054;
    private const int CdTextPackSize = 18;
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(2);
    private readonly string _alias = $"aurora_cd_{Guid.NewGuid():N}";
    private readonly BlockingCollection<MciWorkItem> _mciQueue = new();
    private readonly Thread _mciThread;
    private readonly object _disposeGate = new();
    private string? _driveRoot;
    private bool _opened;
    private bool _isPaused;
    private int _pausedTrack;
    private TimeSpan _pausedPosition;
    private int _trackCount;
    private int? _stopBeforeTrack;
    private bool _disposed;

    public CdDriveService()
    {
        _mciThread = new Thread(MciThreadLoop)
        {
            IsBackground = true,
            Name = $"Aurora MCI {_alias}"
        };
        _mciThread.SetApartmentState(ApartmentState.STA);
        _mciThread.Start();
    }

    public bool IsPlaying => InvokeMci(IsPlayingCore);
    public bool IsPaused => InvokeMci(() => _isPaused);

    private bool IsPlayingCore() =>
        !_isPaused && _opened && Query("status", "mode").Equals("playing", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<CdDriveOption> GetCdDrives()
    {
        var options = new Dictionary<string, CdDriveOption>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var drive in DriveInfo.GetDrives().Where(drive => drive.DriveType == DriveType.CDRom))
            {
                var root = NormalizeDriveRoot(drive.Name);
                options[root] = new CdDriveOption(root, drive.Name.TrimEnd('\\'), IsReady(drive));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // WMI below may still provide the installed optical drives.
        }

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Drive, Name, MediaLoaded FROM Win32_CDROMDrive");
            using var results = searcher.Get();
            foreach (ManagementBaseObject device in results)
            {
                // Each element wraps a COM object; the drive monitor calls this every
                // few seconds, so leaving them to the finalizer accumulates handles.
                using (device)
                {
                    var driveValue = Convert.ToString(device["Drive"]);
                    if (string.IsNullOrWhiteSpace(driveValue)) continue;

                    var root = NormalizeDriveRoot(driveValue);
                    var model = Convert.ToString(device["Name"])?.Trim();
                    var displayName = string.IsNullOrWhiteSpace(model)
                        ? root.TrimEnd('\\')
                        : $"{root.TrimEnd('\\')} · {model}";
                    var mediaLoaded = device["MediaLoaded"] is bool loaded
                        ? loaded
                        : options.TryGetValue(root, out var fallback) && fallback.IsMediaReady;
                    options[root] = new CdDriveOption(root, displayName, mediaLoaded);
                }
            }
        }
        catch (ManagementException)
        {
            // Drive-letter fallback remains available if WMI is disabled.
        }
        catch (UnauthorizedAccessException)
        {
            // Drive-letter fallback remains available on restricted systems.
        }
        catch (COMException)
        {
            // Drive-letter fallback remains available if the WMI provider fails.
        }
        catch (InvalidOperationException)
        {
            // Drive-letter fallback remains available if WMI is unavailable.
        }

        return options.Values.OrderBy(option => option.Root).ToArray();
    }

    private static string NormalizeDriveRoot(string drive) => $"{drive.Trim().TrimEnd('\\')}\\";

    private static bool IsReady(DriveInfo drive)
    {
        try { return drive.IsReady; }
        catch { return false; }
    }

    public CdDiscInfo LoadDisc(string driveRoot)
        => InvokeMci(() => LoadDiscCore(driveRoot));

    private CdDiscInfo LoadDiscCore(string driveRoot)
    {
        CloseCore();
        _driveRoot = driveRoot;

        try
        {
            var driveId = driveRoot.TrimEnd('\\');
            Send($"open {driveId} type cdaudio alias {_alias} shareable");
            _opened = true;
            Send($"set {_alias} time format tmsf");

            var count = ParseInteger(Query("status", "number of tracks"));
            if (count <= 0) throw new InvalidOperationException("No tracks were found on this disc.");
            _trackCount = count;

            var cdText = ReadCdText(driveRoot);
            var tracks = new List<TrackInfo>(count);
            for (var trackNumber = 1; trackNumber <= count; trackNumber++)
            {
                var trackType = Query("status", $"type track {trackNumber}");
                if (trackType.Equals("other", StringComparison.OrdinalIgnoreCase)) continue;

                var duration = ParseTrackDuration(Query("status", $"length track {trackNumber}"));
                cdText.Titles.TryGetValue(trackNumber, out var title);
                cdText.Artists.TryGetValue(trackNumber, out var artist);

                tracks.Add(new TrackInfo
                {
                    Number = trackNumber,
                    Title = string.IsNullOrWhiteSpace(title) ? $"Track {trackNumber:00}" : title,
                    Artist = string.IsNullOrWhiteSpace(artist) ? cdText.DiscArtist ?? "Audio CD" : artist,
                    Album = cdText.DiscTitle,
                    Duration = duration,
                    Source = TrackSource.CompactDisc
                });
            }

            if (tracks.Count == 0)
                throw new InvalidOperationException("The disc contains no playable audio tracks.");

            return new CdDiscInfo(
                cdText.DiscTitle ?? "Unknown disc",
                cdText.DiscArtist ?? "Audio CD",
                tracks,
                cdText.HasText);
        }
        catch
        {
            CloseCore();
            _driveRoot = null;
            throw;
        }
    }

    /// <param name="stopBeforeTrack">
    /// The track to stop in front of, so a selection can play one track without running
    /// on into the rest of the disc. Null - or a track past the last one - plays through
    /// to the end of the disc, which is the drive's own gapless path.
    /// </param>
    public void PlayTrack(int trackNumber, TimeSpan? offset = null, int? stopBeforeTrack = null)
    {
        InvokeMci(() =>
        {
            EnsureOpen();
            _isPaused = false;
            _stopBeforeTrack = stopBeforeTrack <= _trackCount ? stopBeforeTrack : null;
            PlayFromCore(trackNumber, offset ?? TimeSpan.Zero);
        });
    }

    private void PlayFromCore(int trackNumber, TimeSpan offset)
    {
        var start = ToTmsf(trackNumber, offset);
        // A drive overshoots the end point by a few frames, so a bounded play parks just
        // inside the following track rather than at the tail of this one.
        Send(_stopBeforeTrack is null
            ? $"play {_alias} from {start}"
            : $"play {_alias} from {start} to {_stopBeforeTrack}:00:00:00");
    }

    public void Pause() => InvokeMci(() =>
    {
        if (!_opened || _isPaused || !Query("status", "mode").Equals("playing", StringComparison.OrdinalIgnoreCase)) return;

        var position = GetPositionCore();
        if (position.Track <= 0) return;
        Send($"stop {_alias}");
        _pausedTrack = position.Track;
        _pausedPosition = position.Position;
        _isPaused = true;
    });

    public void Resume() => InvokeMci(() =>
    {
        if (!_opened || !_isPaused) return;
        _isPaused = false;
        // Reuses the active end point, so resuming inside a selection does not let the
        // disc run on past the track that was chosen.
        PlayFromCore(_pausedTrack, _pausedPosition);
    });

    public void Stop() => InvokeMci(() =>
    {
        _isPaused = false;
        if (_opened) mciSendString($"stop {_alias}", null, 0, IntPtr.Zero);
    });

    public void Eject() => InvokeMci(() =>
    {
        if (_opened) Send($"set {_alias} door open");
    });

    public void CloseTray() => InvokeMci(() =>
    {
        if (_opened) Send($"set {_alias} door closed");
    });

    /// <summary>Moves the resume point of a paused disc without restarting playback.</summary>
    public void SeekWhilePaused(int trackNumber, TimeSpan position) => InvokeMci(() =>
    {
        if (!_opened || !_isPaused) return;
        _pausedTrack = trackNumber;
        _pausedPosition = position < TimeSpan.Zero ? TimeSpan.Zero : position;
    });

    public (int Track, TimeSpan Position) GetPosition() => InvokeMci(GetPositionCore);

    /// <summary>
    /// Reads position and transport state in a single hop. Callers polling on the UI
    /// thread would otherwise block on this service's thread once per property.
    /// </summary>
    public CdPlaybackStatus GetPlaybackStatus() => InvokeMci(() =>
    {
        var position = GetPositionCore();
        return new CdPlaybackStatus(position.Track, position.Position, IsPlayingCore(), _isPaused);
    });

    private (int Track, TimeSpan Position) GetPositionCore()
    {
        if (!_opened) return (0, TimeSpan.Zero);
        if (_isPaused) return (_pausedTrack, _pausedPosition);
        var value = Query("status", "position");
        var parts = value.Split(':');
        if (parts.Length < 3) return (0, TimeSpan.Zero);

        var track = ParseInteger(parts[0]);
        var position = TimeSpan.FromMinutes(ParseInteger(parts[1])) +
                       TimeSpan.FromSeconds(ParseInteger(parts[2])) +
                       (parts.Length > 3 ? TimeSpan.FromSeconds(ParseInteger(parts[3]) / 75d) : TimeSpan.Zero);
        return (track, position);
    }

    public void Close()
    {
        if (_disposed) return;
        InvokeMci(CloseCore);
    }

    private void CloseCore()
    {
        if (!_opened) return;
        mciSendString($"close {_alias}", null, 0, IntPtr.Zero);
        _opened = false;
        _isPaused = false;
        _trackCount = 0;
        _stopBeforeTrack = null;
        _driveRoot = null;
    }

    private static string ToTmsf(int track, TimeSpan position)
    {
        var totalFrames = Math.Max(0L, (long)Math.Floor(position.TotalSeconds * 75d));
        var minutes = totalFrames / (75 * 60);
        var seconds = totalFrames / 75 % 60;
        var frames = totalFrames % 75;
        return $"{track}:{minutes}:{seconds}:{frames}";
    }

    private string Query(string command, string argument)
    {
        if (!_opened) return string.Empty;
        var buffer = new StringBuilder(256);
        var result = mciSendString($"{command} {_alias} {argument}", buffer, buffer.Capacity, IntPtr.Zero);
        return result == 0 ? buffer.ToString().Trim() : string.Empty;
    }

    private static void Send(string command)
    {
        var result = mciSendString(command, null, 0, IntPtr.Zero);
        if (result == 0) return;

        var error = new StringBuilder(256);
        mciGetErrorString(result, error, error.Capacity);
        throw new InvalidOperationException(error.Length > 0 ? error.ToString() : $"CD command failed ({result}).");
    }

    private void EnsureOpen()
    {
        if (!_opened || string.IsNullOrWhiteSpace(_driveRoot))
            throw new InvalidOperationException("Load an audio CD before starting playback.");
    }

    private static int ParseInteger(string value) => int.TryParse(value, out var result) ? result : 0;

    private static TimeSpan ParseTrackDuration(string value)
    {
        var parts = value.Split(':');
        if (parts.Length < 2) return TimeSpan.Zero;
        var start = parts.Length >= 4 ? 1 : 0;
        var minutes = ParseInteger(parts[start]);
        var seconds = ParseInteger(parts.Length > start + 1 ? parts[start + 1] : "0");
        var frames = ParseInteger(parts.Length > start + 2 ? parts[start + 2] : "0");
        return TimeSpan.FromMinutes(minutes) + TimeSpan.FromSeconds(seconds) + TimeSpan.FromSeconds(frames / 75d);
    }

    private static CdTextData ReadCdText(string driveRoot)
    {
        var result = new CdTextData();
        var devicePath = $@"\\.\{driveRoot.TrimEnd('\\')}";
        using var handle = CreateFile(devicePath, GenericRead, FileShareRead | FileShareWrite,
            IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid) return result;

        var input = new byte[] { 0x05, 0, 0, 0 }; // CDROM_READ_TOC_EX_FORMAT_CDTEXT
        var output = new byte[64 * 1024];
        if (!DeviceIoControl(handle, IoctlCdromReadTocEx, input, input.Length,
                output, output.Length, out var returned, IntPtr.Zero) || returned < 4)
            return result;

        var declaredLength = (output[0] << 8) | output[1];
        var available = Math.Min(returned, declaredLength + 2);
        if (available <= 4) return result;

        var packs = new List<CdTextPack>();
        for (var offset = 4; offset + CdTextPackSize <= available; offset += CdTextPackSize)
        {
            var type = output[offset];
            if (type is not (0x80 or 0x81)) continue;

            var trackAndExtension = output[offset + 1];
            if ((trackAndExtension & 0x80) != 0) continue;

            var track = trackAndExtension & 0x7F;
            var sequence = output[offset + 2];
            var flags = output[offset + 3];
            var characterPosition = flags & 0x0F;
            var blockNumber = (flags >> 4) & 0x07;
            var unicode = (flags & 0x80) != 0;
            packs.Add(new CdTextPack(type, track, sequence, characterPosition, blockNumber,
                unicode, output.AsSpan(offset + 4, 12).ToArray()));
        }

        var selectedBlock = packs.Any(pack => pack.BlockNumber == 0)
            ? 0
            : packs.Select(pack => pack.BlockNumber).DefaultIfEmpty(0).Min();

        foreach (var type in new byte[] { 0x80, 0x81 })
        {
            var builders = ParseTextPacks(packs
                .Where(pack => pack.BlockNumber == selectedBlock && pack.Type == type)
                .OrderBy(pack => pack.SequenceNumber));

            foreach (var entry in builders)
            {
                var text = entry.Value.Trim('\0', ' ', '\t', '\r', '\n');
                if (string.IsNullOrWhiteSpace(text)) continue;

                if (type == 0x80)
                {
                    if (entry.Key == 0) result.DiscTitle = text;
                    else result.Titles[entry.Key] = text;
                }
                else
                {
                    if (entry.Key == 0) result.DiscArtist = text;
                    else result.Artists[entry.Key] = text;
                }
            }
        }

        result.HasText = result.DiscTitle is not null || result.DiscArtist is not null ||
                         result.Titles.Count > 0 || result.Artists.Count > 0;
        return result;
    }

    private static Dictionary<int, string> ParseTextPacks(IEnumerable<CdTextPack> packs)
    {
        var builders = new Dictionary<int, StringBuilder>();
        foreach (var pack in packs)
        {
            var track = pack.TrackNumber;
            var characters = pack.Unicode
                ? DecodeUnicodePayload(pack.Payload)
                : pack.Payload.Select(value => (char)value).ToArray();

            foreach (var character in characters)
            {
                if (character == '\0')
                {
                    track++;
                    continue;
                }

                var builder = GetBuilder(builders, track);
                if (character == '\t')
                {
                    builder.Clear();
                    if (builders.TryGetValue(track - 1, out var previous)) builder.Append(previous);
                    continue;
                }

                builder.Append(character);
            }
        }

        return builders.ToDictionary(entry => entry.Key, entry => entry.Value.ToString());
    }

    private static char[] DecodeUnicodePayload(byte[] payload)
    {
        // The Windows structure exposes the payload as WCHAR[6], which is UTF-16LE.
        return Encoding.Unicode.GetChars(payload);
    }

    private static StringBuilder GetBuilder(Dictionary<int, StringBuilder> builders, int track)
    {
        if (!builders.TryGetValue(track, out var builder))
        {
            builder = new StringBuilder();
            builders[track] = builder;
        }
        return builder;
    }

    private void MciThreadLoop()
    {
        try
        {
            foreach (var item in _mciQueue.GetConsumingEnumerable())
            {
                try
                {
                    item.Completion.SetResult(item.Action());
                }
                catch (Exception ex)
                {
                    item.Completion.SetException(ex);
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // Dispose gave up waiting on a wedged drive command and tore the queue
            // down underneath this thread. Nothing is left to drain.
        }
        catch (InvalidOperationException)
        {
            // Same race, reported by the collection instead of the handle.
        }
    }

    private T InvokeMci<T>(Func<T> action)
    {
        if (Thread.CurrentThread == _mciThread) return action();

        MciWorkItem item;
        lock (_disposeGate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(CdDriveService));
            item = new MciWorkItem(
                () => action(),
                new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously));
            _mciQueue.Add(item);
        }

        return (T)item.Completion.Task.GetAwaiter().GetResult()!;
    }

    private void InvokeMci(Action action) => InvokeMci<object?>(() =>
    {
        action();
        return null;
    });

    public void Dispose()
    {
        MciWorkItem? closeItem = null;
        lock (_disposeGate)
        {
            if (_disposed) return;

            if (Thread.CurrentThread == _mciThread)
            {
                CloseCore();
                _disposed = true;
                _mciQueue.CompleteAdding();
                return;
            }

            closeItem = new MciWorkItem(
                () =>
                {
                    CloseCore();
                    return null;
                },
                new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously));
            _mciQueue.Add(closeItem);
            _disposed = true;
            _mciQueue.CompleteAdding();
        }

        // Both waits are bounded: Dispose runs on the UI thread while a drive that is
        // spinning up (or wedged) can leave a command outstanding for a long time.
        try
        {
            closeItem.Completion.Task.Wait(ShutdownTimeout);
        }
        catch (AggregateException)
        {
            // The close command itself failed; the device is going away regardless.
        }

        // Only reclaim the queue once the consumer is provably gone — disposing it out
        // from under a live GetConsumingEnumerable is what makes that thread throw.
        if (_mciThread.Join(ShutdownTimeout)) _mciQueue.Dispose();
    }

    private sealed class CdTextData
    {
        public string? DiscTitle { get; set; }
        public string? DiscArtist { get; set; }
        public bool HasText { get; set; }
        public Dictionary<int, string> Titles { get; } = new();
        public Dictionary<int, string> Artists { get; } = new();
    }

    private sealed record CdTextPack(
        byte Type,
        int TrackNumber,
        byte SequenceNumber,
        int CharacterPosition,
        int BlockNumber,
        bool Unicode,
        byte[] Payload);

    private sealed record MciWorkItem(
        Func<object?> Action,
        TaskCompletionSource<object?> Completion);

    [DllImport("winmm.dll", CharSet = CharSet.Auto)]
    private static extern int mciSendString(string command, StringBuilder? returnValue, int returnLength, IntPtr callback);

    [DllImport("winmm.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool mciGetErrorString(int errorCode, StringBuilder errorText, int errorTextSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint controlCode,
        byte[] input, int inputSize, byte[] output, int outputSize, out int bytesReturned, IntPtr overlapped);
}

public sealed record CdDiscInfo(
    string Title,
    string Artist,
    IReadOnlyList<TrackInfo> Tracks,
    bool HasCdText);

public sealed record CdPlaybackStatus(
    int Track,
    TimeSpan Position,
    bool IsPlaying,
    bool IsPaused);

public sealed record CdDriveOption(string Root, string DisplayName, bool IsMediaReady)
{
    public override string ToString() => DisplayName;
}
