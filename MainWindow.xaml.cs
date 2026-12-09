using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AuroraCDPlayer.Models;
using AuroraCDPlayer.Services;
using Microsoft.Win32;

namespace AuroraCDPlayer;

public partial class MainWindow : Window
{
    /// <summary>Elapsed time past which Previous restarts the track instead of stepping back.</summary>
    private const double RestartThresholdSeconds = 3;

    /// <summary>Consecutive polls with a frozen position before a disc is called finished.</summary>
    private const int CdStalledTicksBeforeComplete = 5;

    /// <summary>How close to a track's end a stall must be to count as the disc running out.</summary>
    private const double CdEndOfTrackToleranceSeconds = 2;

    /// <summary>Normal playback/UI polling cadence.</summary>
    private const int PlaybackPollMs = 300;

    /// <summary>Short cadence used only near a software-managed CD track boundary.</summary>
    private const int CdBoundaryPollMs = 50;

    /// <summary>Remaining time at which Aurora begins watching closely for the track change.</summary>
    private const double CdBoundaryWindowSeconds = 2;

    // Now Playing disc bounce — reacts to the PC's live audio output. See Speaker_OnRendering.
    /// <summary>Maximum extra scale at a full-level beat (~9%).</summary>
    private const double SpeakerAmplitude = 0.09;
    /// <summary>How fast the disc grows toward a louder moment (fast, so beats punch).</summary>
    private const double SpeakerAttack = 0.6;
    /// <summary>How fast it shrinks back (fairly fast, so the gaps between beats show).</summary>
    private const double SpeakerDecay = 0.3;
    /// <summary>Quietest level treated as a loudness reference, so silence is not amplified.</summary>
    private const double SpeakerRefFloor = 0.04;
    /// <summary>Per-frame release of the adaptive loudness reference; it holds near the recent peak.</summary>
    private const double SpeakerRefDecay = 0.997;
    /// <summary>Output-idle time (ms) during playback before the loopback meter is re-acquired.</summary>
    private const long SpeakerMeterRestartMs = 500;
    /// <summary>Minimum gap (ms) between meter re-acquisitions, so it doesn't churn while silent.</summary>
    private const long SpeakerMeterRestartCooldownMs = 1000;

    /// <summary>Bluetooth exposes several endpoint changes while connecting; handle the settled state.</summary>
    private const int AudioEndpointDebounceMs = 650;
    /// <summary>Cadence while waiting for Windows to expose a usable default render endpoint.</summary>
    private const int AudioRecoveryRetryMs = 1000;
    /// <summary>Time a recreated stream must remain live before recovery is considered complete.</summary>
    private const int AudioRecoveryStabilityMs = 1000;
    /// <summary>Bound background polling; endpoint notifications can wake recovery again later.</summary>
    private const int AudioRecoveryMaxWaitAttempts = 15;
    /// <summary>Bound stream recreation on an endpoint that claims to be ready.</summary>
    private const int AudioRecoveryMaxRestartAttempts = 3;

    private readonly ObservableCollection<TrackInfo> _tracks = new();

    /// <summary>Indices into <see cref="_tracks"/> that playback will visit, in order.</summary>
    private readonly List<int> _playQueue = new();
    private readonly AudioPlayerService _audioPlayer;
    private CdDriveService _cdPlayer;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _cdMonitorTimer;
    private readonly HashSet<string> _knownMediaDrives = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AutoLoadRetryState> _autoLoadRetries = new(StringComparer.OrdinalIgnoreCase);
    private int _currentIndex = -1;
    private bool _isSeeking;
    private bool _isCdLoaded;
    private bool _isLibraryBusy;
    private AudioPlaybackEnded? _pendingLocalAdvance;
    private bool _isDetectingCd;
    private bool _isClosing;
    private bool _isCdVolumeMode;
    private int _queuePosition = -1;
    private bool _isSelectionQueue;
    private bool _isSyncingTicks;
    private TimeSpan? _lastCdPosition;
    private bool _cdMotionSeen;
    private int _cdStalledTicks;
    private bool _cdEnded;
    private int _cdRequestedTrack;
    private bool _cdTrackConfirmed;
    private bool _cdBounded;
    /// <summary>
    /// True while the owner thread is seeking and starting a CD. Synchronous status calls
    /// must be withheld during this window or they would queue behind the seek and block UI.
    /// </summary>
    private bool _isCdStarting;
    private CdPlaybackStatus _cdStatus = CdPlaybackStatus.Stopped;
    private long _cdTransportGeneration;
    private bool _cdStatusPollInFlight;
    private bool _cdNeedsReload;
    private bool _localPlaybackComplete;
    private bool _endpointNotificationsRegistered;
    private readonly LatestVolumeWriter _volumeWriter = new(ProcessAudioSessionService.SetCurrentProcessVolume);

    /// <summary>The disc's own last track number, data tracks included.</summary>
    private int _discLastTrack;
    private string? _loadedCdRoot;

    /// <summary>Fingerprint of the loaded disc's TOC, to catch a same-drive swap at play time.</summary>
    private string? _loadedDiscSignature;
    private readonly Dictionary<string, Task<string?>> _signatureReads = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Set while a play-time disc check is in flight, so a second press cannot stack one.</summary>
    private bool _verifyingDisc;

    // Now Playing disc bounce state (see Speaker_OnRendering).
    private readonly SystemAudioMeter _systemMeter;
    private readonly IAudioEndpointMonitor _audioEndpointMonitor;
    private readonly DispatcherTimer _audioEndpointTimer;
    private bool _speakerHooked;
    private bool _speakerActive;
    private double _speakerLevel;
    private double _speakerRef = SpeakerRefFloor;
    private long _meterRestartAfterTicks;
    private int _audioEndpointProbeGeneration;
    private bool _audioEndpointProbeInFlight;
    private bool _audioEndpointProbePending;
    private int _audioEndpointPendingDelayMs = int.MaxValue;
    private long _audioEndpointNotificationEpoch;
    private AudioEndpointSnapshot? _defaultAudioEndpoint;
    private LocalAudioRecoveryState? _localAudioRecovery;
    private long? _activeLocalPlaybackSessionId;
    private bool _cdWaitingForAudioOutput;

    private long _operationGeneration;
    private long _lookupGeneration;
    private CancellationTokenSource? _albumLookup;
    private string _driveSnapshotSignature = "<uninitialized>";

    private bool PlaybackInteractionBlocked =>
        _isCdStarting || _verifyingDisc || _isLibraryBusy || _isClosing;

    public MainWindow() : this(new CdDriveService(), new SystemAudioMeter(), new AudioEndpointMonitor()) { }

    internal MainWindow(CdDriveService cdPlayer, SystemAudioMeter systemMeter, IAudioEndpointMonitor endpointMonitor, AudioPlayerService? audioPlayer = null)
    {
        _cdPlayer = cdPlayer;
        _audioPlayer = audioPlayer ?? new AudioPlayerService();
        _systemMeter = systemMeter;
        _audioEndpointMonitor = endpointMonitor;
        InitializeComponent();
        TrackList.ItemsSource = _tracks;
        // Rebuilding the list replaces the rows the ticks live on, so the header box and
        // the Play selected button have to be put back in step with whatever is there now.
        _tracks.CollectionChanged += (_, _) => { if (!_isLibraryBusy) RefreshCheckedState(); };

        _audioPlayer.PlaybackEnded += ended => PostToUi(() => HandleLocalPlaybackEnded(ended));
        _audioPlayer.PlaybackFailed += failure => PostToUi(() => HandleLocalPlaybackFailed(failure));
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(PlaybackPollMs) };
        _timer.Tick += Timer_Tick;
        _cdMonitorTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _cdMonitorTimer.Tick += CdMonitorTimer_Tick;
        _audioEndpointTimer = new DispatcherTimer();
        _audioEndpointTimer.Tick += AudioEndpointTimer_Tick;
        _audioEndpointMonitor.EndpointChanged += AudioEndpointMonitor_EndpointChanged;
    }

    /// <summary>
    /// Hands work back to the UI thread from a NAudio callback, without waiting. A blocking
    /// Invoke would park the audio thread while the UI thread sits inside
    /// AudioPlayerService.Stop() waiting on that same audio thread - both then hang. It is
    /// also a no-op once the Dispatcher is going away: an Invoke after shutdown throws on a
    /// non-UI thread, where there is nothing left to catch it and the process dies.
    /// </summary>
    private void PostToUi(Action action)
    {
        if (_isClosing || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        try
        {
            Dispatcher.BeginInvoke(action);
        }
        catch (TaskCanceledException)
        {
            // The Dispatcher shut down between the check above and the post.
        }
        catch (InvalidOperationException)
        {
            // The Dispatcher no longer accepts work during the final shutdown transition.
        }
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _audioPlayer.SetVolume(VolumeSlider.Value);
        SetLocalVolumeMode(true);
        _timer.Start();
        _cdMonitorTimer.Start();
        // Meter the PC's audio output so the disc can react to real sound, CD included.
        _systemMeter.Start();
        QueueAudioEndpointProbe(0);
        ApplyLibraryControlsEnabled(true);
        UpdateEmptyState();
        await DetectCdsAsync(loadExistingDisc: true);
    }

    private async void AddMusic_Click(object sender, RoutedEventArgs e)
    {
        if (!TryBeginLibraryOperation(out var operation)) return;

        var dialog = new OpenFileDialog
        {
            Title = "Add music to Aurora",
            Filter = "Supported audio|*.wav;*.wave;*.mp3;*.flac|WAV files|*.wav;*.wave|MP3 files|*.mp3|FLAC files|*.flac",
            Multiselect = true,
            CheckFileExists = true
        };

        try
        {
            if (dialog.ShowDialog(this) != true) return;

            SetStatus("Reading audio files…", "Please wait");

            var loaded = new List<TrackInfo>();
            var failed = 0;
            foreach (var path in dialog.FileNames)
            {
                try
                {
                    var duration = await Task.Run(() => _audioPlayer.GetDuration(path));
                    if (_isClosing) return;
                    loaded.Add(new TrackInfo
                    {
                        Number = loaded.Count + 1,
                        Title = Path.GetFileNameWithoutExtension(path),
                        Artist = "Local file",
                        Duration = duration,
                        Source = TrackSource.File,
                        FilePath = path
                    });
                }
                catch
                {
                    failed++;
                }
            }

            if (loaded.Count == 0)
            {
                SetStatus("No playable files", $"{failed} file(s) could not be opened");
                return;
            }

            await StopPlaybackAsync();
            if (_isClosing) return;
            await _cdPlayer.CloseAsync();
            if (_isClosing) return;
            _isCdLoaded = false;
            _loadedCdRoot = null;
            _loadedDiscSignature = null;
            _currentIndex = -1;
            _tracks.Clear();
            SetLocalVolumeMode(true);
            foreach (var track in loaded) _tracks.Add(track);
            LibraryTitle.Text = "Your music";
            LibrarySubtitle.Text = $"{_tracks.Count} LOCAL TRACK{(_tracks.Count == 1 ? string.Empty : "S")} · WAV · MP3 · FLAC";
            SourceBadge.Text = "LOCAL FILES";
            UpdateEmptyState();

            if (_tracks.Count > 0) TrackList.SelectedIndex = 0;

            // After the selection, which writes its own footer over anything set before it.
            SetStatus(_tracks.Count > 0 ? "Music added" : "No playable files", failed > 0 ? $"{failed} file(s) could not be opened" : $"{_tracks.Count} track(s) ready");
        }
        catch (Exception ex)
        {
            // async void: anything escaping here is an unhandled exception, not a failed
            // click. Matches LoadCd_Click and Eject_Click, which already guard themselves.
            if (!_isClosing)
            {
                SetStatus("Could not add music", ex.Message);
                ShowMessage("Unable to add music", ex.Message);
            }
        }
        finally
        {
            EndLibraryOperation(operation);
        }
    }

    private async void LoadCd_Click(object sender, RoutedEventArgs e)
    {
        if (!TryBeginLibraryOperation(out var operation)) return;

        try
        {
            var drives = await Task.Run(CdDriveService.GetCdDrives);
            if (_isClosing) return;
            RefreshCdDrives(drives);

            if (CdDrivePicker.Items.Count == 0)
            {
                ShowMessage("No CD drive found", "Connect an optical drive, insert an audio CD, and try again.");
                return;
            }

            var selectedDrive = CdDrivePicker.SelectedItem as CdDriveOption;
            if (selectedDrive is null)
            {
                ShowMessage("Select a CD drive", "Choose an optical drive from the list and try again.");
                return;
            }

            if (selectedDrive.IsMediaReady) _knownMediaDrives.Add(selectedDrive.Root);
            var loaded = await LoadCdFromDriveAsync(selectedDrive, showErrors: true);
            if (loaded) _autoLoadRetries.Remove(selectedDrive.Root);
            else if (selectedDrive.IsMediaReady) RecordAutoLoadFailure(selectedDrive.Root);
        }
        catch (Exception ex)
        {
            if (!_isClosing) ShowMessage("Unable to refresh CD drives", ex.Message);
        }
        finally
        {
            EndLibraryOperation(operation);
        }
    }

    private async Task<bool> LoadCdFromDriveAsync(CdDriveOption selectedDrive, bool showErrors)
    {
        var candidate = new CdDriveService();
        try
        {
            SetStatus("Reading compact disc…", selectedDrive.DisplayName);
            var disc = await candidate.LoadDiscAsync(selectedDrive.Root);
            if (_isClosing)
            {
                DisposeCdPlayerOffUiThread(candidate);
                return false;
            }

            await StopPlaybackAsync();
            if (_isClosing) { DisposeCdPlayerOffUiThread(candidate); return false; }
            var previousPlayer = _cdPlayer;
            _cdPlayer = candidate;
            DisposeCdPlayerOffUiThread(previousPlayer);

            // Retire replies for the previous library before publishing the new rows.
            _lookupGeneration++;

            _tracks.Clear();
            foreach (var track in disc.Tracks) _tracks.Add(track);
            _discLastTrack = disc.LastTrackNumber;
            _isCdLoaded = true;
            _cdNeedsReload = false;
            _loadedCdRoot = selectedDrive.Root;
            _loadedDiscSignature = disc.Toc is null ? null : CdDriveService.DiscSignature(disc.Toc);
            _knownMediaDrives.Add(selectedDrive.Root);
            _currentIndex = -1;
            SetLocalVolumeMode(false);

            LibraryTitle.Text = disc.Title;
            LibrarySubtitle.Text = $"{disc.Artist.ToUpperInvariant()} · {_tracks.Count} TRACKS";
            SourceBadge.Text = disc.HasCdText ? "CD-TEXT" : "AUDIO CD";
            UpdateEmptyState();
            if (_tracks.Count > 0) TrackList.SelectedIndex = 0;

            // After the selection: selecting a row writes its own footer, so a status set
            // before this point never survives to be read.
            SetStatus("Disc loaded", disc.CdText switch
            {
                CdTextAvailability.Present => "CD-Text metadata found",
                CdTextAvailability.NoUsableNames => "CD-Text contains no readable titles or performers",
                CdTextAvailability.NotOnDisc => "This disc does not contain CD-Text",
                _ => "The drive did not return CD-Text for this disc"
            });

            // Only worth asking the internet when the disc could not name itself.
            if (disc.LookupToc is { } lookupToc) QueueAlbumLookup(lookupToc, disc.Metadata);
            return true;
        }
        catch (Exception ex)
        {
            DisposeCdPlayerOffUiThread(candidate);
            SetStatus("Could not read disc", ex.Message);
            if (showErrors && !_isClosing) ShowMessage("Unable to load the audio CD", ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Retires a CD service without blocking the window. CdDriveService.Dispose waits out a
    /// close command and then joins its MCI thread - up to two shutdown timeouts - so a drive
    /// that is spinning up or wedged would otherwise freeze the UI for seconds on every disc
    /// load, every auto-load retry, and every failed read. The service is already detached
    /// from playback by the time this is called, so nothing waits on its teardown.
    /// </summary>
    private static void DisposeCdPlayerOffUiThread(CdDriveService player)
    {
        _ = Task.Run(player.Dispose);
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (PlaybackInteractionBlocked) return;

        if (_currentIndex < 0)
        {
            var index = TrackList.SelectedIndex >= 0 ? TrackList.SelectedIndex : 0;
            if (_tracks.Count > index)
            {
                UseFullQueue(index);
                PlayQueuePosition(index);
            }
            return;
        }

        var current = _tracks[_currentIndex];
        if (current.Source == TrackSource.File)
        {
            var recovery = RecoveryForCurrentTrack();
            if (recovery is not null && !_audioPlayer.IsPlaying && !_audioPlayer.IsPaused)
            {
                recovery.ResumeRequested = true;
                recovery.RestartInProgress = false;
                recovery.WaitAttempts = 0;
                recovery.RestartAttempts = 0;
                SetStatus("Connecting audio output", "Waiting for the default speakers…");
                QueueAudioEndpointProbe(0);
                UpdatePlayButton();
                return;
            }

            if (_audioPlayer.IsPlaying)
            {
                _audioPlayer.Pause();
                current.IsPlaying = _audioPlayer.IsPlaying;
                // A user pause proves the recreated stream is healthy; it no longer needs
                // the recovery watchdog, and the live reader retains the resume position.
                if (_audioPlayer.IsPaused && recovery is not null)
                {
                    _localAudioRecovery = null;
                    SetStatus(current.Title, "Playback paused");
                }
            }
            else if (_audioPlayer.IsPaused)
            {
                _audioPlayer.Resume();
                current.IsPlaying = _audioPlayer.IsPlaying;
            }
            else PlayTrack(_currentIndex);
        }
        else
        {
            // A disc that has run out still reports "playing", so pausing it would be
            // meaningless; replay it instead. This has to be tested first.
            if (_cdEnded)
            {
                PlayTrack(_currentIndex);
            }
            else if (_cdStatus.IsPlaying)
            {
                _ = PauseCdAsync();
            }
            else if (_cdStatus.IsPaused)
            {
                // Re-enter through verified play rather than trusting the in-memory paused
                // flag: a physical tray swap does not clear that flag in the MCI service.
                if (_cdStatus.Track != current.Number)
                {
                    if (!AdvanceQueue()) HandlePlaybackComplete();
                }
                else PlayTrack(_currentIndex, _cdStatus.Position);
            }
            else
            {
                PlayTrack(_currentIndex);
            }
        }

        // An asynchronous CD start/resume already put the button into its pending state.
        // Querying MCI here would queue behind that seek and make this handler synchronous again.
        if (!PlaybackInteractionBlocked) UpdatePlayButton();
    }

    private void Previous_Click(object sender, RoutedEventArgs e)
    {
        if (_tracks.Count == 0) return;
        if (_currentIndex < 0)
        {
            UseFullQueue(0);
            PlayQueuePosition(0);
            return;
        }

        // The timer keeps the slider at the elapsed time, so it answers "how far into
        // this track are we" without another round-trip to the drive.
        var restartCurrent = _queuePosition <= 0 || ProgressSlider.Value > RestartThresholdSeconds;
        PlayQueuePosition(restartCurrent ? _queuePosition : _queuePosition - 1);
    }

    private void Next_Click(object sender, RoutedEventArgs e) => PlayNext();

    private void PlayNext()
    {
        if (_tracks.Count == 0) return;
        if (_currentIndex < 0)
        {
            UseFullQueue(0);
            PlayQueuePosition(0);
            return;
        }
        AdvanceQueue();
    }

    private void Repeat_Click(object sender, RoutedEventArgs e)
    {
        // Probe promptly whenever repeat changes, especially if the click lands just
        // before a track boundary. This changes only the UI timer; it never sends a
        // command to the drive, so toggling repeat cannot interrupt the audio. The next
        // tick returns to the normal cadence unless a software-managed boundary is near.
        var currentIsCd = _currentIndex >= 0 && _currentIndex < _tracks.Count &&
                          _tracks[_currentIndex].Source == TrackSource.CompactDisc;
        SetPlaybackPollInterval(currentIsCd);
    }

    private void PlaySelected_Click(object sender, RoutedEventArgs e)
    {
        if (PlaybackInteractionBlocked) return;

        var selected = CheckedTrackIndices();
        if (selected.Count == 0) return;

        _playQueue.Clear();
        _playQueue.AddRange(selected);
        _isSelectionQueue = true;
        _queuePosition = 0;
        PlayTrack(_playQueue[0], announceSelection: true);
    }

    /// <summary>Ticked tracks, already in list order.</summary>
    private List<int> CheckedTrackIndices()
    {
        var indices = new List<int>();
        for (var index = 0; index < _tracks.Count; index++)
            if (_tracks[index].IsChecked) indices.Add(index);
        return indices;
    }

    private void SetSelectionPlaybackStatus() =>
        SetStatus($"Playing {_playQueue.Count} selected track{(_playQueue.Count == 1 ? string.Empty : "s")}",
                  "Next and Previous stay within the selection");

    private void TrackCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSyncingTicks) return;
        RefreshCheckedState();
    }

    private void SelectAllTracks_Click(object sender, RoutedEventArgs e)
    {
        // Read the rows rather than this box, so a mixed state offers "tick everything"
        // instead of depending on which way a three-state toggle happens to turn.
        SetAllTicks(_tracks.Any(track => !track.IsChecked));
    }

    private void SetAllTicks(bool ticked)
    {
        // Every row written here echoes back as a bubbled Checked, so without this the
        // sweep would re-derive once per track and flicker through "mixed" on the way.
        // try/finally because a latched flag would deaden every later tick, silently.
        _isSyncingTicks = true;
        try
        {
            foreach (var track in _tracks) track.IsChecked = ticked;
        }
        finally
        {
            _isSyncingTicks = false;
        }
        RefreshCheckedState();
    }

    /// <summary>
    /// Re-derives what the ticks drive: the Play selected button, and the header box's
    /// all / none / mixed state.
    /// </summary>
    private void RefreshCheckedState()
    {
        var checkedCount = _tracks.Count(track => track.IsChecked);
        var interactive = !PlaybackInteractionBlocked;
        PlaySelectedButton.IsEnabled = interactive && checkedCount > 0;
        SelectAllCheck.IsEnabled = interactive && _tracks.Count > 0;
        // The zero test has to come first: an empty list also satisfies
        // checkedCount == _tracks.Count, and would show a ticked box over no tracks.
        SelectAllCheck.IsChecked = checkedCount == 0 ? false
            : checkedCount == _tracks.Count ? true
            : null;
    }

    /// <summary>Rebuilds the queue as the whole list, leaving selection playback.</summary>
    private void UseFullQueue(int startIndex)
    {
        _playQueue.Clear();
        for (var index = 0; index < _tracks.Count; index++) _playQueue.Add(index);
        _isSelectionQueue = false;
        _queuePosition = startIndex;
    }

    private void PlayQueuePosition(int queuePosition, TimeSpan? position = null)
    {
        if (PlaybackInteractionBlocked) return;
        if (queuePosition < 0 || queuePosition >= _playQueue.Count) return;
        _queuePosition = queuePosition;
        PlayTrack(_playQueue[queuePosition], position);
    }

    /// <summary>
    /// A requested queue move is provisional until the CD accepts its seek and play.
    /// If that start fails, put navigation back on the track the UI still represents.
    /// </summary>
    private void RestoreQueueToCurrentTrack()
    {
        if (_currentIndex < 0 || _currentIndex >= _tracks.Count)
        {
            _queuePosition = -1;
            return;
        }

        var currentPosition = _playQueue.IndexOf(_currentIndex);
        if (currentPosition >= 0)
            _queuePosition = currentPosition;
        else
            UseFullQueue(_currentIndex);
    }

    /// <summary>
    /// Plays whatever comes after the track that just ended; false once there is nothing,
    /// which is what ends playback. With repeat on there always is - the same track plays
    /// again.
    /// </summary>
    private bool AdvanceQueue()
    {
        if (_queuePosition < 0 || _queuePosition >= _playQueue.Count) return false;

        // Read the button rather than mirror it into a field: one source of truth, and
        // nothing to fall out of step with it.
        if (RepeatButton.IsChecked == true)
        {
            PlayQueuePosition(_queuePosition);
            return true;
        }

        if (_queuePosition + 1 >= _playQueue.Count) return false;
        PlayQueuePosition(_queuePosition + 1);
        return true;
    }

    /// <summary>
    /// True when everything still queued is simply the rest of the disc in order. That
    /// is the drive's own gapless path - one unbounded play and it runs to the end by
    /// itself - so only a selection that actually skips tracks needs bounding.
    /// </summary>
    private bool QueueRunsToEndOfDisc()
    {
        if (_queuePosition < 0 || _playQueue.Count == 0) return true;
        if (_playQueue[^1] != _tracks.Count - 1) return false;

        // The last track in the list is not the last track on the disc when a data track
        // was filtered off the end - the usual CD-Extra layout. Playing unbounded there
        // runs the drive into the data track, where the end can never be detected.
        if (_tracks.Count > 0 && _tracks[^1].Number != _discLastTrack) return false;

        for (var position = _queuePosition; position + 1 < _playQueue.Count; position++)
        {
            var current = _playQueue[position];
            var next = _playQueue[position + 1];
            // Both must run on: the list order, and the disc's own track numbering,
            // which skips any data tracks that were filtered out of the list.
            if (next != current + 1) return false;
            if (_tracks[next].Number != _tracks[current].Number + 1) return false;
        }

        return true;
    }

    private void PlayTrack(int index, TimeSpan? position = null, bool announceSelection = false)
    {
        if (index < 0 || index >= _tracks.Count) return;
        if (PlaybackInteractionBlocked) return;

        // Verify the live transport asynchronously before deciding whether a TOC check is
        // needed. A cached "playing" value may predate a physical tray swap.
        if (_tracks[index].Source == TrackSource.CompactDisc && _loadedCdRoot is not null)
        {
            _cdTransportGeneration++;
            _verifyingDisc = true;
            ApplyLibraryControlsEnabled(enabled: true);
            _ = VerifyDiscThenPlayAsync(index, position, announceSelection);
            return;
        }

        PlayTrackCore(index, position, announceSelection);
    }

    /// <summary>
    /// Reads the disc actually in the drive before a fresh CD play. If it is the one already
    /// loaded, plays as asked; if a different disc was swapped in without the drive-monitor
    /// catching it, reloads that disc and plays it from the start rather than the stale row.
    /// </summary>
    private async Task VerifyDiscThenPlayAsync(int index, TimeSpan? position, bool announceSelection)
    {
        try
        {
            var root = _loadedCdRoot;
            var expected = _loadedDiscSignature;
            if (root is null || (expected is null && !_cdNeedsReload))
            {
                if (index >= 0 && index < _tracks.Count)
                    PlayTrackCore(index, position, announceSelection);
                return;
            }

            if (!_cdNeedsReload)
            {
                var playing = await _cdPlayer.IsPlayingAsync();
                if (_isClosing) return;
                _cdStatus = _cdStatus with { IsPlaying = playing };
                if (!_cdEnded && playing)
                {
                    PlayTrackCore(index, position, announceSelection);
                    return;
                }
            }

            var current = await ReadSignatureAsync(root);
            if (_isClosing) return;

            // Same disc, an unreadable TOC, or the disc was ejected/replaced while we asked:
            // fall back to the play that was requested, if that row is still there.
            if (!_cdNeedsReload && (current is null || !_isCdLoaded ||
                !string.Equals(root, _loadedCdRoot, StringComparison.OrdinalIgnoreCase) ||
                current.Equals(expected, StringComparison.Ordinal)))
            {
                if (_isCdLoaded && index >= 0 && index < _tracks.Count &&
                    _tracks[index].Source == TrackSource.CompactDisc)
                    PlayTrackCore(index, position, announceSelection);
                return;
            }

            // A failed service must reopen even the same disc. Preserve the requested queue
            // for that recovery; a genuinely different disc starts at its first audio track.
            var sameDisc = current is not null && current.Equals(expected, StringComparison.Ordinal);
            var requestedNumber = _tracks[index].Number;
            var queuedNumbers = _playQueue.Select(i => _tracks[i].Number).ToArray();
            var selectionQueue = _isSelectionQueue;
            if (!TryBeginLibraryOperation(out var operation, allowDiscVerification: true)) return;
            try
            {
                var drives = await Task.Run(CdDriveService.GetCdDrives);
                if (_isClosing) return;

                var option = drives.FirstOrDefault(drive =>
                    string.Equals(drive.Root, root, StringComparison.OrdinalIgnoreCase));
                if (option is not null)
                {
                    CdDrivePicker.SelectedItem = option;
                    SetStatus("Disc changed", option.DisplayName);
                    var loaded = await LoadCdFromDriveAsync(option, showErrors: false);
                    if (loaded && _tracks.Count > 0)
                    {
                        if (sameDisc)
                        {
                            _playQueue.Clear();
                            _playQueue.AddRange(queuedNumbers.Select(FindTrackIndex).Where(i => i >= 0));
                            _isSelectionQueue = selectionQueue;
                            var retryIndex = FindTrackIndex(requestedNumber);
                            _queuePosition = _playQueue.IndexOf(retryIndex);
                            PlayTrackCore(retryIndex >= 0 ? retryIndex : 0, position, announceSelection);
                        }
                        else
                        {
                            UseFullQueue(0);
                            PlayTrackCore(0);
                        }
                    }
                }
            }
            finally
            {
                EndLibraryOperation(operation);
            }
        }
        catch (Exception ex)
        {
            if (!_isClosing) FailCdPlayback(ex);
        }
        finally
        {
            _verifyingDisc = false;
            if (!_isClosing) ApplyLibraryControlsEnabled(enabled: true);
        }
    }

    private async Task<string?> ReadSignatureAsync(string root)
    {
        // UI-owned. A timeout expires the caller, while the device may still be reading.
        if (!_signatureReads.TryGetValue(root, out var read) || read.IsCompleted)
        {
            read = Task.Run(() => CdDriveService.ReadDiscSignature(root));
            _signatureReads[root] = read;
            _ = read.ContinueWith(failed => { _ = failed.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        }
        try { return await read.WaitAsync(TimeSpan.FromSeconds(15)); }
        finally
        {
            if (read.IsCompleted && _signatureReads.GetValueOrDefault(root) == read)
                _signatureReads.Remove(root);
        }
    }

    private void PlayTrackCore(int index, TimeSpan? position = null, bool announceSelection = false)
    {
        if (index < 0 || index >= _tracks.Count) return;
        CancelLocalAudioRecovery();
        var track = _tracks[index];

        // Keep the cursor on whatever is actually being played. A track outside the
        // queue means the user stepped out of a selection.
        if (_queuePosition < 0 || _queuePosition >= _playQueue.Count || _playQueue[_queuePosition] != index)
        {
            var found = _playQueue.IndexOf(index);
            if (found >= 0) _queuePosition = found;
            else UseFullQueue(index);
        }

        try
        {
            if (track.Source == TrackSource.File)
            {
                if (string.IsNullOrWhiteSpace(track.FilePath)) return;
                SetLocalVolumeMode(true);
                if (_defaultAudioEndpoint is { IsAvailable: false })
                {
                    SetCurrentTrack(index);
                    SetLocalPlaybackPosition(position ?? TimeSpan.Zero);
                    BeginLocalAudioRecovery(index, position ?? TimeSpan.Zero, resumeRequested: true);
                    QueueAudioEndpointProbe(0);
                    return;
                }

                StartLocalPlayback(track.FilePath, position);
                QueueProcessSessionVolume(1, expectCdMode: false);
            }
            else
            {
                StopLocalPlayback();
                SetLocalVolumeMode(false);
                // Bound only a selection that must stop before the next disc track.
                // Repeat deliberately stays unbounded: some drives stutter throughout an
                // MCI play that carries a hardware end point. The poll loop observes the
                // track transition (or the final-track stall) and starts this track again.
                // A data track always requires a hardware boundary, including during repeat.
                var nextIsData = track.Number < _discLastTrack &&
                    (index + 1 == _tracks.Count || _tracks[index + 1].Number != track.Number + 1);
                var stopBefore = !nextIsData && (RepeatButton.IsChecked == true || QueueRunsToEndOfDisc())
                    ? (int?)null
                    : track.Number + 1;
                StartCdTrackAsync(index, track, position, stopBefore, announceSelection);
                return;
            }

            SetCurrentTrack(index);
            if (announceSelection) SetSelectionPlaybackStatus();
            // Keep the UI in step with an explicitly requested file position immediately.
            var startAt = position ?? TimeSpan.Zero;
            if (!_isSeeking)
            {
                ProgressSlider.Value = Math.Min(startAt.TotalSeconds, ProgressSlider.Maximum);
                ElapsedText.Text = FormatTime(startAt);
            }
            UpdatePlayButton();
        }
        catch (Exception ex)
        {
            if (track.Source == TrackSource.File &&
                !string.IsNullOrWhiteSpace(track.FilePath) &&
                ex is AudioOutputException)
            {
                // A default endpoint can disappear between the last notification/probe and
                // WaveOut.Init. Keep this nonmodal and let the same bounded recovery path
                // distinguish a temporarily missing output from a track that cannot reopen.
                SetCurrentTrack(index);
                SetLocalPlaybackPosition(position ?? TimeSpan.Zero);
                BeginLocalAudioRecovery(index, position ?? TimeSpan.Zero, resumeRequested: true, ex);
                QueueAudioEndpointProbe(AudioEndpointDebounceMs);
            }
            else
            {
                RestoreQueueToCurrentTrack();
                if (_currentIndex >= 0 && _currentIndex < _tracks.Count)
                    _tracks[_currentIndex].IsPlaying = false;
                SetStatus("Playback error", ex.Message);
                ShowMessage("This track could not be played", ex.Message);
                UpdatePlayButton();
            }
        }
    }

    private async void StartCdTrackAsync(
        int index,
        TrackInfo track,
        TimeSpan? position,
        int? stopBefore,
        bool announceSelection)
    {
        SetCdStarting(true);
        UpdatePlayButton(cdPlaying: false);

        try
        {
            await _cdPlayer.PlayTrackAsync(track.Number, position, stopBefore);
            if (_isClosing) return;

            // Only once the drive has taken both commands: recording this first would
            // leave the tick loop waiting for a track that was never played.
            ResetCdPlaybackWatch(position);
            _cdStatus = new CdPlaybackStatus(track.Number, position ?? TimeSpan.Zero, true, false);
            _cdRequestedTrack = track.Number;
            _cdBounded = stopBefore is not null;
            QueueProcessSessionVolume(VolumeSlider.Value, expectCdMode: true);
            SetCurrentTrack(index);
            if (announceSelection) SetSelectionPlaybackStatus();

            var startAt = position ?? TimeSpan.Zero;
            if (!_isSeeking)
            {
                ProgressSlider.Value = Math.Min(startAt.TotalSeconds, ProgressSlider.Maximum);
                ElapsedText.Text = FormatTime(startAt);
            }
        }
        catch (Exception ex)
        {
            // A pending owner-thread command can complete while the window is closing.
            // Still observe its exception, but never try to present UI during teardown.
            if (!_isClosing)
            {
                FailCdPlayback(ex);
            }
        }
        finally
        {
            SetCdStarting(false);
            if (!_isClosing) UpdatePlayButton();
        }
    }

    private async Task PauseCdAsync()
    {
        SetCdStarting(true);
        try
        {
            _cdStatus = await _cdPlayer.PauseAsync();
            if (_currentIndex >= 0 && _currentIndex < _tracks.Count)
                _tracks[_currentIndex].IsPlaying = false;
        }
        catch (Exception ex) { if (!_isClosing) FailCdPlayback(ex); }
        finally
        {
            SetCdStarting(false);
            if (!_isClosing) UpdatePlayButton();
        }
    }

    private async Task StopCdAsync()
    {
        SetCdStarting(true);
        _cdStatus = CdPlaybackStatus.Stopped;
        try { await _cdPlayer.StopAsync(); }
        catch
        {
            if (!_isClosing)
            {
                var failed = _cdPlayer;
                _cdPlayer = new CdDriveService();
                _cdNeedsReload = _isCdLoaded;
                DisposeCdPlayerOffUiThread(failed);
            }
        }
        finally { SetCdStarting(false); }
    }

    private void FailCdPlayback(Exception error)
    {
        _cdTransportGeneration++;
        _cdStatus = CdPlaybackStatus.Stopped;
        _cdNeedsReload = true;
        var failedPlayer = _cdPlayer;
        _cdPlayer = new CdDriveService();
        DisposeCdPlayerOffUiThread(failedPlayer);
        ResetCdPlaybackWatch();
        _cdEnded = true;
        RestoreQueueToCurrentTrack();
        if (_currentIndex >= 0 && _currentIndex < _tracks.Count)
            _tracks[_currentIndex].IsPlaying = false;
        SetStatus("Playback error", error.Message);
        UpdatePlayButton(false);
    }

    private void SetCdStarting(bool starting)
    {
        _isCdStarting = starting;
        if (starting) _cdTransportGeneration++;
        if (_isClosing) return;
        ApplyLibraryControlsEnabled(enabled: true);
    }

    private void SetCurrentTrack(int index)
    {
        foreach (var item in _tracks) item.IsPlaying = false;
        _currentIndex = index;
        var track = _tracks[index];
        track.IsPlaying = true;
        TrackList.SelectedIndex = index;
        TrackList.ScrollIntoView(track);

        NowTitle.Text = track.Title;
        NowArtist.Text = track.Artist;
        FooterTitle.Text = track.Title;
        StatusText.Text = track.Source == TrackSource.CompactDisc ? "Playing from compact disc" : Path.GetFileName(track.FilePath);
        SourceBadge.Text = track.Source == TrackSource.CompactDisc
            ? "COMPACT DISC"
            : (Path.GetExtension(track.FilePath) ?? string.Empty).TrimStart('.').ToUpperInvariant();
        DurationText.Text = FormatTime(track.Duration);
        ProgressSlider.Maximum = Math.Max(1, track.Duration.TotalSeconds);
    }

    private async void Timer_Tick(object? sender, EventArgs e)
    {
        // Loopback only delivers while the output is actively rendering, and a capture started
        // during silence (or after the output was toggled off) never latches onto audio that
        // starts later — it has to be re-acquired once sound is flowing. So: start it if it is
        // not running, and while playback is active, restart it if it has been quiet for a while
        // (rate-limited so it doesn't churn). A restart that lands once sound resumes catches it.
        var nowTicks = Environment.TickCount64;
        if (!_systemMeter.IsRunning && nowTicks >= _meterRestartAfterTicks)
        {
            _meterRestartAfterTicks = nowTicks + SpeakerMeterRestartCooldownMs;
            _systemMeter.Start();
        }
        // _currentIndex is part of the gate because _speakerActive mirrors the play button,
        // not the transport: any path that leaves it latched on with nothing playing would
        // otherwise tear down and re-acquire the loopback capture once a second, forever.
        else if (_systemMeter.IsRunning && _speakerActive && _currentIndex >= 0 &&
                 _systemMeter.IdleMs > SpeakerMeterRestartMs && nowTicks >= _meterRestartAfterTicks)
        {
            _systemMeter.Restart();
            _meterRestartAfterTicks = nowTicks + SpeakerMeterRestartCooldownMs;
        }

        if (_currentIndex < 0 || _currentIndex >= _tracks.Count) return;
        if (_isCdStarting || _verifyingDisc || _isLibraryBusy) return;
        var current = _tracks[_currentIndex];

        if (current.Source == TrackSource.File)
        {
            SetPlaybackPollInterval(fast: false);
            var recovery = RecoveryForCurrentTrack();
            if (recovery is not null && !_audioPlayer.IsPlaying && !_audioPlayer.IsPaused)
            {
                SetLocalPlaybackPosition(recovery.Position);
                UpdatePlayButton();
                return;
            }

            if (_localPlaybackComplete) return;
            var filePosition = _audioPlayer.Position;
            if (!_isSeeking) ProgressSlider.Value = Math.Min(filePosition.TotalSeconds, ProgressSlider.Maximum);
            ElapsedText.Text = FormatTime(filePosition);
            UpdatePlayButton();
            return;
        }

        // The disc is parked at its end; there is nothing to poll until the user acts.
        if (_cdEnded) return;

        if (_cdStatusPollInFlight) return;
        var generation = _cdTransportGeneration;
        var player = _cdPlayer;
        _cdStatusPollInFlight = true;
        CdPlaybackStatus status;
        try
        {
            status = await player.GetPlaybackStatusAsync();
        }
        catch (Exception ex)
        {
            if (!PlaybackInteractionBlocked && generation == _cdTransportGeneration && ReferenceEquals(player, _cdPlayer))
                FailCdPlayback(ex);
            return;
        }
        finally { _cdStatusPollInFlight = false; }
        if (PlaybackInteractionBlocked || generation != _cdTransportGeneration || !ReferenceEquals(player, _cdPlayer)) return;
        await ApplyCdPlaybackStatusAsync(status, current);
    }

    private async Task ApplyCdPlaybackStatusAsync(CdPlaybackStatus status, TrackInfo current)
    {
        _cdStatus = status;
        if (status.IsPaused)
        {
            var pausedAt = status.Track == current.Number ? status.Position : current.Duration;
            if (!_isSeeking) ProgressSlider.Value = Math.Min(pausedAt.TotalSeconds, ProgressSlider.Maximum);
            ElapsedText.Text = FormatTime(pausedAt);
            UpdatePlayButton(false);
            return;
        }

        // Until the drive actually reaches the track it was asked for, the track it
        // reports is still the previous one and must not be acted on.
        if (!_cdTrackConfirmed)
        {
            var crossedBoundaryAfterSeek =
                _lastCdPosition is { } startedAt &&
                status.Track > _cdRequestedTrack &&
                current.Duration - startedAt <=
                    TimeSpan.FromSeconds(CdBoundaryWindowSeconds);

            if (status.Track != _cdRequestedTrack && !crossedBoundaryAfterSeek)
            {
                UpdatePlayButton(status.IsPlaying);
                return;
            }
            _cdTrackConfirmed = true;
        }

        // An unbounded play runs on through the disc on its own. Under repeat, seeing
        // the next track is the end signal; restart the requested track before adopting
        // the drive's new position. With repeat off, adopt the transition only when it
        // is exactly the next queued track. This matters after repeat is turned off in
        // a sparse selection: the drive may have entered an unselected physical track.
        if (!_cdBounded && status.Track > 0 && status.Track != current.Number)
        {
            if (RepeatButton.IsChecked == true)
            {
                PlayQueuePosition(_queuePosition);
                return;
            }

            var newIndex = FindTrackIndex(status.Track);
            var nextQueuePosition = _queuePosition + 1;
            var isExpectedNext = newIndex >= 0 && nextQueuePosition < _playQueue.Count &&
                                 _playQueue[nextQueuePosition] == newIndex;
            if (isExpectedNext)
            {
                _cdRequestedTrack = status.Track;
                _queuePosition = nextQueuePosition;
                SetCurrentTrack(newIndex);
                current = _tracks[_currentIndex];
            }
            else
            {
                // The drive ran somewhere outside the queue because repeat had made the
                // play unbounded. Rejoin the selection, or stop the physical transport if
                // the repeated item was the selection's final track.
                if (nextQueuePosition < _playQueue.Count)
                    PlayQueuePosition(nextQueuePosition);
                else
                {
                    await StopCdAsync();
                    if (!_isClosing) HandlePlaybackComplete();
                }
                return;
            }
        }

        // Digital playback reports when its audio queue drains. MCI can park just
        // inside the next track or keep reporting "playing" at the end of the disc.
        var segmentEnded = status.UsesDigitalPlayback
            ? status.HasEnded
            : (_cdBounded && status.Track > _cdRequestedTrack) || IsCdPlaybackFinished(status, current);

        if (segmentEnded)
        {
            if (AdvanceQueue()) return;
            HandlePlaybackComplete();
            return;
        }

        // Repeat needs the next physical track as its loop signal. A sparse selection
        // also needs that signal after repeat is switched off, because its already-issued
        // play is still unbounded and must be steered back into the queue at the boundary.
        var needsManagedBoundary = RepeatButton.IsChecked == true ||
                                   (!_cdBounded && !QueueRunsToEndOfDisc());
        var nearManagedBoundary = needsManagedBoundary && status.IsPlaying && !status.IsPaused &&
                                  current.Duration - status.Position <=
                                  TimeSpan.FromSeconds(CdBoundaryWindowSeconds);
        SetPlaybackPollInterval(nearManagedBoundary);

        if (!_isSeeking) ProgressSlider.Value = Math.Min(status.Position.TotalSeconds, ProgressSlider.Maximum);
        ElapsedText.Text = FormatTime(status.Position);
        UpdatePlayButton(status.IsPlaying);
    }

    private void SetPlaybackPollInterval(bool fast)
    {
        var interval = TimeSpan.FromMilliseconds(fast ? CdBoundaryPollMs : PlaybackPollMs);
        if (_timer.Interval != interval) _timer.Interval = interval;
    }

    /// <summary>
    /// Decides whether the disc has run out. The transport state cannot answer this:
    /// a PX-891SAF PLUS keeps reporting "playing" indefinitely once a disc finishes
    /// and only stops advancing the position, so a stalled position at the end of the
    /// track is the signal. A stall mid-track is a drive hiccup and is ignored.
    /// </summary>
    private bool IsCdPlaybackFinished(CdPlaybackStatus status, TrackInfo current)
    {
        if (_lastCdPosition != status.Position)
        {
            // Moving away from an established reading is what proves the disc is live;
            // the first reading after a play is only a baseline.
            if (_lastCdPosition is not null) _cdMotionSeen = true;
            _lastCdPosition = status.Position;
            _cdStalledTicks = 0;
            return false;
        }

        if (!_cdMotionSeen || status.IsPaused) return false;

        var atTrackEnd = status.Position >= current.Duration - TimeSpan.FromSeconds(CdEndOfTrackToleranceSeconds);
        return atTrackEnd && ++_cdStalledTicks >= CdStalledTicksBeforeComplete;
    }

    /// <summary>
    /// Forgets what the disc was doing, so the polls that follow a play, resume or
    /// seek are not mistaken for the end of the disc.
    /// </summary>
    private void ResetCdPlaybackWatch(TimeSpan? startingPosition = null)
    {
        _lastCdPosition = startingPosition;
        _cdMotionSeen = startingPosition is not null;
        _cdStalledTicks = 0;
        _cdEnded = false;
        _cdTrackConfirmed = false;
    }

    private int FindTrackIndex(int trackNumber)
    {
        for (var index = 0; index < _tracks.Count; index++)
            if (_tracks[index].Number == trackNumber) return index;
        return -1;
    }

    private void ProgressSlider_PreviewMouseDown(object sender, MouseButtonEventArgs e) => _isSeeking = true;

    private void ProgressSlider_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        CommitProgressSeek();
    }

    private void ProgressSlider_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (IsProgressSeekKey(e.Key)) _isSeeking = true;
    }

    private void ProgressSlider_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (IsProgressSeekKey(e.Key)) CommitProgressSeek();
    }

    private void ProgressSlider_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_isSeeking) CommitProgressSeek();
    }

    private static bool IsProgressSeekKey(Key key) =>
        key is Key.Left or Key.Right or Key.Up or Key.Down or
            Key.PageUp or Key.PageDown or Key.Home or Key.End;

    private async void CommitProgressSeek()
    {
        _isSeeking = false;
        if (_currentIndex < 0 || PlaybackInteractionBlocked) return;
        var position = TimeSpan.FromSeconds(ProgressSlider.Value);
        var current = _tracks[_currentIndex];
        if (current.Source == TrackSource.File)
        {
            var recovery = RecoveryForCurrentTrack();
            if (recovery is not null && !_audioPlayer.IsPlaying && !_audioPlayer.IsPaused)
                recovery.Position = position;
            else
            {
                try { _audioPlayer.Seek(position); }
                catch (Exception ex)
                {
                    StopLocalPlayback();
                    current.IsPlaying = false;
                    SetStatus("Seek failed", ex.Message);
                    UpdatePlayButton();
                }
            }
        }
        else if (_cdStatus.IsPaused)
        {
            SetCdStarting(true);
            try
            {
                await _cdPlayer.SeekWhilePausedAsync(current.Number, position);
                _cdStatus = new CdPlaybackStatus(current.Number, position, false, true);
            }
            catch (Exception ex) { if (!_isClosing) FailCdPlayback(ex); }
            finally { SetCdStarting(false); }
        }
        else
            PlayTrack(_currentIndex, position);
    }

    private void ProgressSlider_LostMouseCapture(object sender, MouseEventArgs e) => _isSeeking = false;

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isCdVolumeMode)
            QueueProcessSessionVolume(e.NewValue, expectCdMode: true);
        else
            _audioPlayer.SetVolume(e.NewValue);
    }

    private async void Eject_Click(object sender, RoutedEventArgs e)
    {
        if (!_isCdLoaded)
        {
            SetStatus("No disc loaded", "Use Load CD first");
            return;
        }

        if (!TryBeginLibraryOperation(out var operation)) return;

        try
        {
            await StopPlaybackAsync();
            if (_isClosing) return;
            await _cdPlayer.EjectAsync();
            if (_isClosing) return;
            await _cdPlayer.CloseAsync();
            _isCdLoaded = false;
            _loadedCdRoot = null;
            _loadedDiscSignature = null;
            _tracks.Clear();
            LibraryTitle.Text = "Your music";
            LibrarySubtitle.Text = "WAV · MP3 · FLAC · AUDIO CD";
            NowTitle.Text = "Nothing playing";
            NowArtist.Text = "Open files or load an audio CD";
            SourceBadge.Text = "READY";
            SetLocalVolumeMode(true);
            UpdateEmptyState();
            EjectButton.IsEnabled = false;
            SetStatus("Disc ejected", "The tray is open");
        }
        catch (Exception ex)
        {
            if (!_isClosing) ShowMessage("Could not eject the disc", ex.Message);
        }
        finally
        {
            EndLibraryOperation(operation);
        }
    }

    private void TrackList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (PlaybackInteractionBlocked) return;
        // Ticking a box twice in quick succession is still two clicks on the row, and
        // must not be mistaken for "play the album from here".
        if (e.OriginalSource is DependencyObject source && IsWithinCheckBox(source)) return;
        if (TrackList.SelectedIndex < 0) return;
        // Double-click means "play from here through the album", which leaves selection
        // playback behind.
        UseFullQueue(TrackList.SelectedIndex);
        PlayQueuePosition(_queuePosition);
    }

    private void TrackList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_currentIndex >= 0 || TrackList.SelectedItem is not TrackInfo track) return;
        FooterTitle.Text = track.Title;
        StatusText.Text = "Double-click to play";
    }

    private void CdDrivePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        CdDrivePicker.ToolTip = (CdDrivePicker.SelectedItem as CdDriveOption)?.DisplayName
            ?? "No optical drive detected";
    }

    private void StartLocalPlayback(string filePath, TimeSpan? position = null)
    {
        // Invalidate any callback already queued for the previous session before Play stops it.
        _localPlaybackComplete = false;
        _activeLocalPlaybackSessionId = null;
        _activeLocalPlaybackSessionId = _audioPlayer.Play(filePath, position);
    }

    private void StopLocalPlayback()
    {
        _localPlaybackComplete = false;
        _activeLocalPlaybackSessionId = null;
        _audioPlayer.Stop();
    }

    private async Task StopPlaybackAsync()
    {
        _albumLookup?.Cancel();
        CancelLocalAudioRecovery();
        _cdWaitingForAudioOutput = false;
        _pendingLocalAdvance = null;
        SetPlaybackPollInterval(fast: false);
        StopLocalPlayback();
        await StopCdAsync();
        if (_isClosing) return;
        ResetCdPlaybackWatch();
        if (_currentIndex >= 0 && _currentIndex < _tracks.Count) _tracks[_currentIndex].IsPlaying = false;
        _playQueue.Clear();
        _queuePosition = -1;
        _isSelectionQueue = false;
        _currentIndex = -1;
        NowTitle.Text = "Nothing playing";
        NowArtist.Text = "Open files or load an audio CD";
        DurationText.Text = "0:00";
        ProgressSlider.Maximum = 1;
        ProgressSlider.Value = 0;
        ElapsedText.Text = "0:00";
        UpdatePlayButton();
    }

    private bool IsCurrentLocalPlayback(long sessionId, string filePath) =>
        _activeLocalPlaybackSessionId == sessionId &&
        _currentIndex >= 0 && _currentIndex < _tracks.Count &&
        _tracks[_currentIndex].Source == TrackSource.File &&
        string.Equals(_tracks[_currentIndex].FilePath, filePath, StringComparison.OrdinalIgnoreCase);

    private void HandleLocalPlaybackEnded(AudioPlaybackEnded ended)
    {
        if (!IsCurrentLocalPlayback(ended.SessionId, ended.FilePath)) return;
        CancelLocalAudioRecovery();

        if (PlaybackInteractionBlocked)
        {
            if (!_isClosing)
            {
                _pendingLocalAdvance = ended;
                // The file has stopped even though its advance is deferred, so the button -
                // and with it the bounce - has to stop claiming otherwise.
                UpdatePlayButton();
            }
            return;
        }

        _activeLocalPlaybackSessionId = null;

        if (AdvanceQueue()) return;
        HandlePlaybackComplete();
    }

    private void HandleLocalPlaybackFailed(AudioPlaybackFailure failure)
    {
        if (_isClosing) return;
        if (!IsCurrentLocalPlayback(failure.SessionId, failure.FilePath)) return;
        _activeLocalPlaybackSessionId = null;

        if (failure.Kind == AudioPlaybackFailureKind.Media)
        {
            CancelLocalAudioRecovery();
            _tracks[_currentIndex].IsPlaying = false;
            SetStatus("Playback error", failure.Error.Message);
            ShowMessage("This track could not be played", failure.Error.Message);
            UpdatePlayButton();
            return;
        }

        var position = failure.Position > TimeSpan.Zero
            ? failure.Position
            : TimeSpan.FromSeconds(ProgressSlider.Value);
        BeginLocalAudioRecovery(_currentIndex, position, resumeRequested: true, failure.Error);
        QueueAudioEndpointProbe(AudioEndpointDebounceMs);
    }

    private void BeginLocalAudioRecovery(
        int trackIndex,
        TimeSpan position,
        bool resumeRequested,
        Exception? error = null)
    {
        if (trackIndex < 0 || trackIndex >= _tracks.Count) return;
        var track = _tracks[trackIndex];
        if (track.Source != TrackSource.File || string.IsNullOrWhiteSpace(track.FilePath)) return;

        position = position < TimeSpan.Zero
            ? TimeSpan.Zero
            : position > track.Duration ? track.Duration : position;

        if (_localAudioRecovery is not { } recovery ||
            recovery.TrackIndex != trackIndex ||
            !string.Equals(recovery.FilePath, track.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            recovery = new LocalAudioRecoveryState(
                trackIndex,
                track.FilePath,
                position,
                resumeRequested,
                _audioEndpointNotificationEpoch);
            _localAudioRecovery = recovery;
        }
        else
        {
            recovery.Position = position;
            recovery.ResumeRequested |= resumeRequested;
        }

        recovery.RestartInProgress = false;
        if (error is not null) recovery.LastError = error;

        StopLocalPlayback();
        track.IsPlaying = false;
        SetLocalPlaybackPosition(position);
        SetStatus(
            _defaultAudioEndpoint is { IsAvailable: false }
                ? "Audio output disconnected"
                : "Reconnecting audio output",
            "Waiting for the default speakers…");
        UpdatePlayButton();
    }

    private LocalAudioRecoveryState? RecoveryForCurrentTrack() =>
        _localAudioRecovery is { } recovery && recovery.TrackIndex == _currentIndex
            ? recovery
            : null;

    private void CancelLocalAudioRecovery() => _localAudioRecovery = null;

    private void SetLocalPlaybackPosition(TimeSpan position)
    {
        if (_currentIndex < 0 || _currentIndex >= _tracks.Count) return;
        var duration = _tracks[_currentIndex].Duration;
        position = position < TimeSpan.Zero
            ? TimeSpan.Zero
            : position > duration ? duration : position;
        if (!_isSeeking)
            ProgressSlider.Value = Math.Min(position.TotalSeconds, ProgressSlider.Maximum);
        ElapsedText.Text = FormatTime(position);
    }

    private void AudioEndpointMonitor_EndpointChanged(object? sender, EventArgs e) =>
        PostToUi(() =>
        {
            // A later notification wakes recovery after bounded polling ended. The debounce
            // collapses Bluetooth's added/state/property/default event burst. The epoch grants
            // one fresh bounded retry batch even when that device retains the same endpoint ID.
            _audioEndpointNotificationEpoch++;
            QueueAudioEndpointProbe(AudioEndpointDebounceMs);
        });

    private void QueueAudioEndpointProbe(int delayMs)
    {
        if (_isClosing) return;
        _audioEndpointProbeGeneration++;
        if (_audioEndpointProbeInFlight)
        {
            _audioEndpointProbePending = true;
            _audioEndpointPendingDelayMs = Math.Min(_audioEndpointPendingDelayMs, Math.Max(1, delayMs));
            return;
        }

        ScheduleAudioEndpointProbe(delayMs);
    }

    private void ScheduleAudioEndpointProbe(int delayMs)
    {
        _audioEndpointTimer.Stop();
        _audioEndpointTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, delayMs));
        _audioEndpointTimer.Start();
    }

    private async void AudioEndpointTimer_Tick(object? sender, EventArgs e) => await ProbeAudioEndpointAsync();

    private async Task ProbeAudioEndpointAsync()
    {
        _audioEndpointTimer.Stop();
        if (_audioEndpointProbeInFlight)
        {
            _audioEndpointProbePending = true;
            _audioEndpointPendingDelayMs = Math.Min(_audioEndpointPendingDelayMs, AudioEndpointDebounceMs);
            return;
        }

        _audioEndpointProbeInFlight = true;
        var generation = _audioEndpointProbeGeneration;
        AudioEndpointSnapshot snapshot;
        Exception? probeError = null;

        try
        {
            snapshot = await Task.Run(() =>
            {
                _endpointNotificationsRegistered = _audioEndpointMonitor.TryRegister();
                return _audioEndpointMonitor.GetSnapshot();
            });
        }
        catch (Exception ex)
        {
            // async void timer callbacks must never leak a failure to WPF. Treat an unusual
            // probe failure exactly like a temporarily unavailable Windows Audio service.
            snapshot = AudioEndpointSnapshot.Unavailable;
            probeError = ex;
        }

        try
        {
            if (!_isClosing && generation == _audioEndpointProbeGeneration)
                HandleAudioEndpointSnapshot(snapshot, probeError);
        }
        catch (Exception ex)
        {
            // No exception may escape an async-void DispatcherTimer callback.
            if (!_isClosing) SetStatus("Audio output check failed", ex.Message);
        }
        finally
        {
            _audioEndpointProbeInFlight = false;
            if (_isClosing)
            {
                _audioEndpointProbePending = false;
                _audioEndpointPendingDelayMs = int.MaxValue;
            }
            else if (_audioEndpointProbePending)
            {
                var pendingDelay = _audioEndpointPendingDelayMs;
                _audioEndpointProbePending = false;
                _audioEndpointPendingDelayMs = int.MaxValue;
                ScheduleAudioEndpointProbe(pendingDelay == int.MaxValue
                    ? AudioEndpointDebounceMs
                    : pendingDelay);
            }
            else if (!_endpointNotificationsRegistered)
                ScheduleAudioEndpointProbe(5000);
        }
    }

    private void HandleAudioEndpointSnapshot(AudioEndpointSnapshot snapshot, Exception? probeError = null)
    {
        var previous = _defaultAudioEndpoint;
        _defaultAudioEndpoint = snapshot;

        var endpointChanged = previous is not null &&
            (previous.IsAvailable != snapshot.IsAvailable ||
             !string.Equals(previous.Id, snapshot.Id, StringComparison.Ordinal));

        if (RecoveryForCurrentTrack() is { } recovery)
        {
            if (probeError is not null) recovery.LastError = probeError;
            if (recovery.LastNotificationEpoch != _audioEndpointNotificationEpoch)
            {
                recovery.LastNotificationEpoch = _audioEndpointNotificationEpoch;
                recovery.WaitAttempts = 0;
                recovery.RestartAttempts = 0;
            }
            if (endpointChanged && snapshot.IsAvailable && previous is { IsAvailable: false })
            {
                recovery.WaitAttempts = 0;
                recovery.RestartAttempts = 0;
            }

            if (recovery.RestartInProgress &&
                (!snapshot.IsAvailable || !string.Equals(recovery.LastEndpointId, snapshot.Id, StringComparison.Ordinal)))
            {
                var position = _audioPlayer.Position;
                if (position > TimeSpan.Zero) recovery.Position = position;
                StopLocalPlayback();
                recovery.RestartInProgress = false;
                _tracks[_currentIndex].IsPlaying = false;
            }

            if (recovery.RestartInProgress)
            {
                if (_audioPlayer.IsPlaying &&
                    Environment.TickCount64 - recovery.RestartStartedTicks >= AudioRecoveryStabilityMs)
                {
                    CompleteLocalAudioRecovery(snapshot);
                    return;
                }

                if (_audioPlayer.IsPlaying)
                {
                    var remaining = AudioRecoveryStabilityMs -
                                    (Environment.TickCount64 - recovery.RestartStartedTicks);
                    QueueAudioEndpointProbe((int)Math.Max(1, remaining));
                    return;
                }

                // PlaybackStopped normally updates this first. This fallback covers an output
                // implementation that simply returns to Stopped without raising an error.
                recovery.RestartInProgress = false;
            }

            if (!snapshot.IsAvailable)
            {
                WaitForLocalAudioEndpoint(recovery);
                return;
            }

            if (!recovery.ResumeRequested)
            {
                SetStatus("Audio output connected", $"{EndpointName(snapshot)} · Press Play to resume");
                UpdatePlayButton();
                return;
            }

            TryRestartLocalPlayback(recovery, snapshot);
            return;
        }

        if (!endpointChanged || _currentIndex < 0 || _currentIndex >= _tracks.Count) return;
        var current = _tracks[_currentIndex];

        if (current.Source == TrackSource.File && (_audioPlayer.IsPlaying || _audioPlayer.IsPaused))
        {
            var resumeRequested = _audioPlayer.IsPlaying;
            var position = _audioPlayer.Position;
            BeginLocalAudioRecovery(_currentIndex, position, resumeRequested);

            if (snapshot.IsAvailable && resumeRequested)
                TryRestartLocalPlayback(_localAudioRecovery!, snapshot);
            else if (!snapshot.IsAvailable)
                WaitForLocalAudioEndpoint(_localAudioRecovery!);
            else
                SetStatus("Audio output connected", $"{EndpointName(snapshot)} · Press Play to resume");
            return;
        }

        // MCI/Wave CD playback is routed by Windows and normally follows the new default
        // endpoint itself. Keep the physical transport running; just explain temporary silence.
        if (current.Source == TrackSource.CompactDisc && _speakerActive && !snapshot.IsAvailable)
        {
            _cdWaitingForAudioOutput = true;
            SetStatus("Audio output disconnected", "CD playback will continue when speakers reconnect");
        }
        else if (_cdWaitingForAudioOutput && snapshot.IsAvailable)
        {
            _cdWaitingForAudioOutput = false;
            SetStatus("Audio output connected", EndpointName(snapshot));
        }
    }

    private void WaitForLocalAudioEndpoint(LocalAudioRecoveryState recovery)
    {
        recovery.RestartInProgress = false;
        SetStatus(
            "Audio output disconnected",
            recovery.ResumeRequested
                ? "Waiting for speakers; playback will resume automatically"
                : "Reconnect speakers, then press Play to resume");
        UpdatePlayButton();

        if (!recovery.ResumeRequested) return;
        if (++recovery.WaitAttempts < AudioRecoveryMaxWaitAttempts)
        {
            QueueAudioEndpointProbe(AudioRecoveryRetryMs);
            return;
        }

        // Stop active polling after a short bounded window. IMMNotificationClient remains
        // registered, so connecting Bluetooth later wakes this same recovery automatically.
        SetStatus("No audio output", "Reconnect speakers; Aurora will resume when Windows detects them");
    }

    private void TryRestartLocalPlayback(LocalAudioRecoveryState recovery, AudioEndpointSnapshot endpoint)
    {
        if (recovery.TrackIndex != _currentIndex ||
            _currentIndex < 0 || _currentIndex >= _tracks.Count ||
            !string.Equals(_tracks[_currentIndex].FilePath, recovery.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            CancelLocalAudioRecovery();
            return;
        }

        if (!string.Equals(recovery.LastEndpointId, endpoint.Id, StringComparison.Ordinal))
        {
            recovery.LastEndpointId = endpoint.Id;
            recovery.RestartAttempts = 0;
        }

        if (recovery.RestartAttempts >= AudioRecoveryMaxRestartAttempts)
        {
            _tracks[_currentIndex].IsPlaying = false;
            SetStatus(
                "Could not resume playback",
                recovery.LastError?.Message ?? "Reconnect the speakers or press Play to try again");
            UpdatePlayButton();
            return;
        }

        recovery.RestartAttempts++;
        recovery.RestartInProgress = true;
        recovery.RestartStartedTicks = Environment.TickCount64;

        try
        {
            StartLocalPlayback(recovery.FilePath, recovery.Position);
            QueueProcessSessionVolume(1, expectCdMode: false);
            _tracks[_currentIndex].IsPlaying = true;
            SetLocalPlaybackPosition(recovery.Position);
            SetStatus("Audio output connected", $"{EndpointName(endpoint)} · Resuming…");
            UpdatePlayButton();
            QueueAudioEndpointProbe(AudioRecoveryStabilityMs);
        }
        catch (Exception ex)
        {
            recovery.LastError = ex;
            recovery.RestartInProgress = false;
            SetStatus("Connecting audio output", $"{EndpointName(endpoint)} is not ready yet…");
            if (recovery.RestartAttempts < AudioRecoveryMaxRestartAttempts)
                QueueAudioEndpointProbe(AudioRecoveryRetryMs);
            else
            {
                _tracks[_currentIndex].IsPlaying = false;
                SetStatus("Could not resume playback", ex.Message);
                UpdatePlayButton();
            }
        }
    }

    private void CompleteLocalAudioRecovery(AudioEndpointSnapshot endpoint)
    {
        var recovery = RecoveryForCurrentTrack();
        if (recovery is null) return;
        _localAudioRecovery = null;
        _tracks[_currentIndex].IsPlaying = true;
        SetStatus("Audio output connected", $"{EndpointName(endpoint)} · Resumed at {FormatTime(recovery.Position)}");
        UpdatePlayButton();
    }

    private static string EndpointName(AudioEndpointSnapshot endpoint) =>
        string.IsNullOrWhiteSpace(endpoint.Name) ? "Default audio output" : endpoint.Name;

    /// <summary>Called once the queue is exhausted, for either source.</summary>
    private void HandlePlaybackComplete()
    {
        CancelLocalAudioRecovery();
        SetPlaybackPollInterval(fast: false);
        var wasCd = _currentIndex >= 0 && _currentIndex < _tracks.Count &&
                    _tracks[_currentIndex].Source == TrackSource.CompactDisc;

        ResetCdPlaybackWatch();
        // Completion outlives the disposed local session and its zero position.
        _localPlaybackComplete = !wasCd;
        if (wasCd) _cdEnded = true;

        if (_currentIndex >= 0 && _currentIndex < _tracks.Count) _tracks[_currentIndex].IsPlaying = false;
        if (!_isSeeking) ProgressSlider.Value = ProgressSlider.Maximum;
        ElapsedText.Text = DurationText.Text;
        SetStatus(_isSelectionQueue ? "Selection complete" : wasCd ? "Disc complete" : "Playlist complete",
                  "Press play to replay the final track");
        UpdatePlayButton();
    }

    /// <param name="cdPlaying">
    /// The disc's transport state when the caller already read it, sparing a blocking
    /// round-trip to the drive thread.
    /// </param>
    private void UpdatePlayButton(bool? cdPlaying = null)
    {
        // A finished disc still reports itself as playing, so _cdEnded overrides it.
        var playing = _currentIndex >= 0 && _currentIndex < _tracks.Count &&
                      (_tracks[_currentIndex].Source == TrackSource.File
                          ? _audioPlayer.IsPlaying
                          : !_cdEnded && (cdPlaying ?? _cdStatus.IsPlaying));
        PlayPauseButton.Content = playing ? "Ⅱ" : "▶";
        PlayPauseButton.ToolTip = playing ? "Pause" : "Play";
        UpdateSpeakerBounce(playing);
    }

    /// <summary>
    /// Keeps the Now Playing disc's bounce in step with real playback. Records the current
    /// source and whether sound is actually being produced, and starts the per-frame render
    /// loop while something is playing. The loop itself eases the disc back to rest and
    /// unsubscribes once playback stops, so turning it "off" needs nothing here.
    /// </summary>
    private void UpdateSpeakerBounce(bool playing)
    {
        _speakerActive = playing;
        if (playing && !_speakerHooked)
        {
            _speakerHooked = true;
            CompositionTarget.Rendering += Speaker_OnRendering;
        }
    }

    /// <summary>
    /// Drives the disc's scale once per rendered frame from the live output level (measured by
    /// the loopback meter, so it works for CDs and files alike), with a fast attack and slower
    /// release so it pumps on beats like a woofer. With nothing playing — or the output silent —
    /// the disc eases to rest and the loop unsubscribes itself so it costs nothing at idle.
    /// </summary>
    private void Speaker_OnRendering(object? sender, EventArgs e)
    {
        // The disc follows the live output level only. When playback is paused/stopped, or the
        // output is silent, or metering is unavailable, the target is 0 and the disc rests —
        // there is no fake pulse to invert against the sound.
        double target = 0;
        if (_speakerActive && _systemMeter.IsRunning)
        {
            // Peak-adaptive normalization, like a loudness meter: the reference jumps up to any
            // new loud moment and then releases slowly, so it sits near the music's recent peak.
            // Dividing by it makes the loudest beats a full bounce and quieter parts less, so the
            // disc tracks the tune's dynamics regardless of the absolute volume.
            var raw = _systemMeter.Level;
            _speakerRef = raw > _speakerRef ? raw : Math.Max(SpeakerRefFloor, _speakerRef * SpeakerRefDecay);
            target = Math.Clamp(raw / _speakerRef, 0, 1);
        }

        var rate = target > _speakerLevel ? SpeakerAttack : SpeakerDecay;
        _speakerLevel += (target - _speakerLevel) * rate;

        var scale = 1 + _speakerLevel * SpeakerAmplitude;
        SpeakerScale.ScaleX = scale;
        SpeakerScale.ScaleY = scale;

        if (!_speakerActive && _speakerLevel < 0.001)
        {
            SpeakerScale.ScaleX = 1;
            SpeakerScale.ScaleY = 1;
            _speakerLevel = 0;
            _speakerRef = SpeakerRefFloor;
            CompositionTarget.Rendering -= Speaker_OnRendering;
            _speakerHooked = false;
        }
    }

    private static bool IsWithinCheckBox(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is CheckBox) return true;
            // Non-visuals (a Run inside a TextBlock, say) have no visual parent to walk.
            source = source is Visual visual ? VisualTreeHelper.GetParent(visual) : null;
        }
        return false;
    }

    private void UpdateEmptyState() => EmptyState.Visibility = _tracks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void SetStatus(string title, string detail)
    {
        FooterTitle.Text = title;
        StatusText.Text = detail;
    }

    private async void CdMonitorTimer_Tick(object? sender, EventArgs e) =>
        await DetectCdsAsync(loadExistingDisc: false);

    private async Task DetectCdsAsync(bool loadExistingDisc)
    {
        if (_isDetectingCd || PlaybackInteractionBlocked) return;
        _isDetectingCd = true;
        var observedGeneration = _operationGeneration;

        try
        {
            var snapshot = await Task.Run(CdDriveService.GetCdDriveSnapshot);
            var drives = snapshot.Drives;
            if (PlaybackInteractionBlocked ||
                observedGeneration != _operationGeneration) return;

            if (!snapshot.IsReliable) return;
            RefreshCdDrives(drives);
            var mediaDrives = drives
                .Where(drive => drive.IsMediaReady)
                .Select(drive => drive.Root)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (_isCdLoaded && _loadedCdRoot is not null && snapshot.ConfirmsRemoval(_loadedCdRoot))
            {
                if (!TryBeginLibraryOperation(out var removalOperation)) return;
                try { await HandleDetectedDiscRemovalAsync(); }
                finally { EndLibraryOperation(removalOperation); }
                if (_isClosing) return;
            }

            foreach (var removedRoot in _autoLoadRetries.Keys.Where(root => !mediaDrives.Contains(root)).ToArray())
                _autoLoadRetries.Remove(removedRoot);

            var inserted = drives.FirstOrDefault(drive =>
                drive.IsMediaReady &&
                (_loadedCdRoot is null || !drive.Root.Equals(_loadedCdRoot, StringComparison.OrdinalIgnoreCase)) &&
                (loadExistingDisc || !_knownMediaDrives.Contains(drive.Root) || IsAutoLoadRetryDue(drive.Root)));

            _knownMediaDrives.Clear();
            foreach (var root in mediaDrives) _knownMediaDrives.Add(root);

            if (inserted is null) return;
            if (!TryBeginLibraryOperation(out var operation))
            {
                // _knownMediaDrives was rebuilt from the current media set just above, so
                // this drive now reads as already-seen and would never be offered again -
                // a disc inserted while something else is busy would simply never load.
                // Un-see it rather than recording a failure: nothing was attempted, so
                // this must not spend one of the three bounded auto-load retries either.
                _knownMediaDrives.Remove(inserted.Root);
                return;
            }

            try
            {
                CdDrivePicker.SelectedItem = inserted;
                SetStatus("Disc detected", inserted.DisplayName);
                var loaded = await LoadCdFromDriveAsync(inserted, showErrors: false);
                if (loaded) _autoLoadRetries.Remove(inserted.Root);
                else RecordAutoLoadFailure(inserted.Root);
            }
            finally
            {
                EndLibraryOperation(operation);
            }
        }
        catch
        {
            // Monitoring is best-effort; the manual Load CD action remains available.
        }
        finally
        {
            _isDetectingCd = false;
        }
    }

    private async Task HandleDetectedDiscRemovalAsync()
    {
        await StopPlaybackAsync();
        if (_isClosing) return;
        await _cdPlayer.CloseAsync();
        if (_isClosing) return;
        _isCdLoaded = false;
        _loadedCdRoot = null;
        _loadedDiscSignature = null;

        if (_tracks.Any(track => track.Source == TrackSource.CompactDisc))
        {
            _tracks.Clear();
            LibraryTitle.Text = "Your music";
            LibrarySubtitle.Text = "WAV · MP3 · FLAC · AUDIO CD";
            NowTitle.Text = "Nothing playing";
            NowArtist.Text = "Insert a CD or add local music";
            SourceBadge.Text = "READY";
            SetLocalVolumeMode(true);
            UpdateEmptyState();
        }

        SetStatus("Disc removed", "Waiting for an audio CD");
        EjectButton.IsEnabled = false;
    }

    private void RefreshCdDrives(IReadOnlyList<CdDriveOption> drives)
    {
        var signature = string.Join("\u001E", drives.Select(drive =>
            $"{drive.Root}\u001F{drive.DisplayName}\u001F{drive.IsMediaReady}"));
        if (signature == _driveSnapshotSignature) return;

        _driveSnapshotSignature = signature;
        var previousRoot = (CdDrivePicker.SelectedItem as CdDriveOption)?.Root;
        CdDrivePicker.ItemsSource = drives;
        // A refresh can land mid-load; it must not re-enable what a library
        // operation deliberately disabled.
        CdDrivePicker.IsEnabled = !PlaybackInteractionBlocked && drives.Count > 0;

        if (previousRoot is not null && drives.Any(drive => drive.Root.Equals(previousRoot, StringComparison.OrdinalIgnoreCase)))
        {
            CdDrivePicker.SelectedItem = drives.First(drive => drive.Root.Equals(previousRoot, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            CdDrivePicker.SelectedItem = drives.FirstOrDefault(drive => drive.IsMediaReady) ?? drives.FirstOrDefault();
        }

        CdDrivePicker.ToolTip = (CdDrivePicker.SelectedItem as CdDriveOption)?.DisplayName ?? "No optical drive detected";
    }

    private bool TryBeginLibraryOperation(out long operation, bool allowDiscVerification = false)
    {
        if (_isLibraryBusy || _isCdStarting || _isClosing ||
            (_verifyingDisc && !allowDiscVerification))
        {
            operation = 0;
            return false;
        }

        _isLibraryBusy = true;
        operation = ++_operationGeneration;
        ApplyLibraryControlsEnabled(false);
        return true;
    }

    private void EndLibraryOperation(long operation)
    {
        if (operation != _operationGeneration) return;
        _isLibraryBusy = false;
        if (!_isClosing) ApplyLibraryControlsEnabled(true);

        if (_pendingLocalAdvance is { } ended && !PlaybackInteractionBlocked)
        {
            _pendingLocalAdvance = null;
            HandleLocalPlaybackEnded(ended);
        }
    }

    private void ApplyLibraryControlsEnabled(bool enabled)
    {
        var interactive = enabled && !PlaybackInteractionBlocked;
        AddMusicButton.IsEnabled = interactive;
        LoadCdButton.IsEnabled = interactive;
        CdDrivePicker.IsEnabled = interactive && CdDrivePicker.Items.Count > 0;
        EjectButton.IsEnabled = interactive && _isCdLoaded;
        PlayPauseButton.IsEnabled = interactive;
        PreviousButton.IsEnabled = interactive;
        NextButton.IsEnabled = interactive;
        RepeatButton.IsEnabled = interactive;
        ProgressSlider.IsEnabled = interactive;
        // Disabling a WPF ListView lets the Windows theme replace its transparent
        // surface with the native disabled background. During the CD seek that paints
        // the library half of the window solid white, especially when Return started
        // playback from a focused row. Keep its visual tree enabled and lock pointer
        // input instead; every playback entry point also checks the interaction gate.
        TrackList.IsEnabled = true;
        TrackList.IsHitTestVisible = interactive;
        RefreshCheckedState();
    }

    private bool IsAutoLoadRetryDue(string root) =>
        _autoLoadRetries.TryGetValue(root, out var retry) &&
        retry.Attempts < 3 && DateTimeOffset.UtcNow >= retry.NextAttempt;

    private void RecordAutoLoadFailure(string root)
    {
        var attempts = _autoLoadRetries.TryGetValue(root, out var previous)
            ? Math.Min(3, previous.Attempts + 1)
            : 1;
        var delaySeconds = Math.Pow(2, attempts);
        _autoLoadRetries[root] = new AutoLoadRetryState(attempts, DateTimeOffset.UtcNow.AddSeconds(delaySeconds));
    }

    private void SetLocalVolumeMode(bool localFiles)
    {
        _isCdVolumeMode = !localFiles;
        VolumeSlider.IsEnabled = true;
        VolumeSlider.Opacity = 1;
        VolumeIcon.Opacity = 1;
        var message = localFiles ? "Local-file volume" : "CD volume";
        VolumeSlider.ToolTip = message;
        VolumeIcon.ToolTip = message;

        if (localFiles)
        {
            _audioPlayer.SetVolume(VolumeSlider.Value);
            QueueProcessSessionVolume(1, expectCdMode: false);
        }
        else
        {
            QueueProcessSessionVolume(VolumeSlider.Value, expectCdMode: true);
        }
    }

    /// <summary>
    /// Names the disc from the online providers in the background. Deliberately not awaited:
    /// the disc is already loaded and playable, and a machine with no route must cost nothing
    /// but the requests' own timeouts.
    /// </summary>
    private void QueueAlbumLookup(CdToc toc, AlbumMetadata? seed)
    {
        _albumLookup?.Cancel();
        var owner = _albumLookup = new CancellationTokenSource();
        var generation = ++_lookupGeneration;
        _ = LookupAlbumAsync(toc, seed, _tracks.Select(track => track.Number).ToArray(), generation, owner);
    }

    private async Task LookupAlbumAsync(CdToc toc, AlbumMetadata? seed, int[] numbers, long generation, CancellationTokenSource owner)
    {
        // Started with a discard, so nothing above ever observes a fault. Anything escaping
        // would be an unobserved task exception: invisible, with the disc silently unnamed.
        try
        {
            await ApplyAlbumLookupAsync(toc, seed, numbers, generation, owner.Token);
        }
        catch (Exception ex)
        {
            if (!owner.IsCancellationRequested && !_isClosing && _isCdLoaded && generation == _lookupGeneration)
                SetStatus("Online lookup failed", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_albumLookup, owner)) _albumLookup = null;
            owner.Dispose();
        }
    }

    private async Task ApplyAlbumLookupAsync(CdToc toc, AlbumMetadata? seed, int[] numbers, long generation, CancellationToken cancellation)
    {
        var result = await CdMetadataLookup.LookupAsync(toc, seed, numbers, cancellation);

        // The disc may have been swapped, ejected or removed while the request was out.
        if (result is null || cancellation.IsCancellationRequested || _isClosing || generation != _lookupGeneration) return;
        if (!_isCdLoaded) return;

        var album = result.Album;

        var named = 0;
        foreach (var track in _tracks)
        {
            if (track.Source != TrackSource.CompactDisc) continue;
            if (!album.Tracks.TryGetValue(track.Number, out var found)) continue;
            if (!string.IsNullOrWhiteSpace(found.Title)) track.Title = found.Title;
            // The row's album moves with its title, or it keeps the CD-Text value (or none)
            // while the library header shows the name that was found online.
            if (album.Album is not null) track.Album = album.Album;
            if (found.Artist is not null) track.Artist = found.Artist;
            else if (album.Artist is not null) track.Artist = album.Artist;
            if (!string.IsNullOrWhiteSpace(found.Title)) named++;
        }

        if (album.Album is not null) LibraryTitle.Text = album.Album;
        if (album.Album is not null || album.Artist is not null)
            LibrarySubtitle.Text = $"{(album.Artist ?? "Audio CD").ToUpperInvariant()} · {_tracks.Count} TRACKS";
        SourceBadge.Text = result.Source;

        // The now-playing panel was written from the numbered titles this just replaced.
        if (_currentIndex >= 0 && _currentIndex < _tracks.Count)
        {
            var current = _tracks[_currentIndex];
            NowTitle.Text = current.Title;
            NowArtist.Text = current.Artist;
            FooterTitle.Text = current.Title;
        }

        SetStatus("Titles found online", $"{named} of {_tracks.Count} track(s) named from {result.Source}");
    }

    private void QueueProcessSessionVolume(double volume, bool expectCdMode)
    {
        if (!_isClosing && _isCdVolumeMode == expectCdMode) _volumeWriter.Request(volume, watchForSessions: expectCdMode);
    }

    private static string FormatTime(TimeSpan time) => TrackInfo.FormatDuration(time);

    private void ShowMessage(string title, string message) =>
        MessageBox.Show(this, message, title, MessageBoxButton.OK, MessageBoxImage.Information);

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) ToggleMaximize();
        else if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void ToggleMaximize() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (MaximizeGlyph is null) return;
        MaximizeGlyph.Data = Geometry.Parse(WindowState == WindowState.Maximized
            ? "M 5.5,3.5 L 12.5,3.5 L 12.5,10.5 M 3.5,5.5 L 10.5,5.5 L 10.5,12.5 L 3.5,12.5 Z"
            : "M 3.5,3.5 L 12.5,3.5 L 12.5,12.5 L 3.5,12.5 Z");
        MaximizeButton.ToolTip = WindowState == WindowState.Maximized ? "Restore" : "Maximize";
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        _isClosing = true;
        _cdTransportGeneration++;
        _operationGeneration++;
        _albumLookup?.Cancel();
        _volumeWriter.Dispose();
        _lookupGeneration++;
        _timer.Stop();
        _cdMonitorTimer.Stop();
        _audioEndpointTimer.Stop();
        _audioEndpointMonitor.EndpointChanged -= AudioEndpointMonitor_EndpointChanged;
        _audioEndpointMonitor.Dispose();
        _activeLocalPlaybackSessionId = null;
        if (_speakerHooked)
        {
            CompositionTarget.Rendering -= Speaker_OnRendering;
            _speakerHooked = false;
        }
        _systemMeter.Dispose();
        _audioPlayer.Dispose();
        // Same reason as every other teardown: waiting here holds the window on screen
        // while the drive finishes. The MCI pump is a background thread and winmm releases
        // the alias with the process, so nothing is left behind by not waiting.
        DisposeCdPlayerOffUiThread(_cdPlayer);
    }

    private sealed class LocalAudioRecoveryState(
        int trackIndex,
        string filePath,
        TimeSpan position,
        bool resumeRequested,
        long lastNotificationEpoch)
    {
        public int TrackIndex { get; } = trackIndex;
        public string FilePath { get; } = filePath;
        public TimeSpan Position { get; set; } = position;
        public bool ResumeRequested { get; set; } = resumeRequested;
        public int WaitAttempts { get; set; }
        public int RestartAttempts { get; set; }
        public bool RestartInProgress { get; set; }
        public long RestartStartedTicks { get; set; }
        public string? LastEndpointId { get; set; }
        public long LastNotificationEpoch { get; set; } = lastNotificationEpoch;
        public Exception? LastError { get; set; }
    }

    private sealed record AutoLoadRetryState(int Attempts, DateTimeOffset NextAttempt);
}
