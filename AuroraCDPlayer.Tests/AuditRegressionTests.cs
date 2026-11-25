using System.Collections.ObjectModel;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using AuroraCDPlayer.Models;
using AuroraCDPlayer.Services;
using NAudio.Wave;
using Xunit;

namespace AuroraCDPlayer.Tests;

public sealed class AsyncServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DigitalCdReportsReadFailureAfterQueuedAudioDrains(bool shortRead)
    {
        var output = new FakeOutput();
        var reader = new FailingSectorReader(shortRead);
        using var playback = new DigitalCdPlayback(new CdToc(1, 1, 75, [0]), 1, TimeSpan.Zero, null, output, reader);
        playback.Start();
        var buffer = new byte[16 * 2352];

        Assert.Equal(buffer.Length, playback.Read(buffer, 0, buffer.Length));
        Assert.Equal(0, playback.Read(buffer, 0, buffer.Length));
        Assert.Equal(0, playback.Read(buffer, 0, buffer.Length));
        Assert.Equal(2, reader.Reads);
        var draining = playback.GetStatus();
        Assert.True(draining.IsPlaying);
        Assert.False(draining.HasEnded);

        output.Stop();
        var failure = Assert.Throws<IOException>(() => playback.GetStatus());
        if (shortRead)
            Assert.Contains("incomplete read", Assert.IsType<IOException>(failure.InnerException).Message);
        else
            Assert.Same(reader.Error, failure.InnerException);
    }

    [Fact]
    public async Task TimedOutSeekCannotIssuePlayWhenTheDriveEventuallyReturns()
    {
        using var release = new ManualResetEventSlim();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commands = new List<string>();
        using var drive = new CdDriveService(TimeSpan.FromMilliseconds(200), command =>
        {
            var name = command.Split(' ')[0];
            commands.Add(name);
            if (name == "seek") release.Wait();
            if (name == "close") closed.TrySetResult();
            return (0, "stopped");
        });
        await drive.InvokeMciAsync(() =>
        {
            Access.Set(drive, "_opened", true);
            Access.Set(drive, "_driveRoot", "D:\\");
            return true;
        });
        try { await Assert.ThrowsAsync<TimeoutException>(() => drive.PlayTrackAsync(1)); }
        finally { release.Set(); }
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.DoesNotContain("play", commands);
    }

    [Fact]
    public async Task AStalledDriveTimesOutAndAbandonsQueuedCommands()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var drive = new CdDriveService(TimeSpan.FromMilliseconds(200));
        var first = drive.InvokeMciAsync(() => { entered.SetResult(); release.Wait(); return 1; });
        await entered.Task;
        var executed = false;
        var queued = drive.InvokeMciAsync(() => { executed = true; return 2; });
        try
        {
            await Assert.ThrowsAsync<TimeoutException>(() => first);
            await Assert.ThrowsAnyAsync<Exception>(() => queued);
            Assert.False(executed);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => drive.GetPlaybackStatusAsync());
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task FailedPlayAfterSeekLeavesTheDriveStoppedAndUnpaused()
    {
        var commands = new List<string>();
        using var drive = new CdDriveService(TimeSpan.FromSeconds(2), command =>
        {
            commands.Add(command.Split(' ')[0]);
            return command.StartsWith("play ") ? (1, "") : (0, "stopped");
        });
        await drive.InvokeMciAsync(() =>
        {
            Access.Set(drive, "_opened", true);
            Access.Set(drive, "_driveRoot", "D:\\");
            Access.Set(drive, "_trackCount", 3);
            Access.Set(drive, "_isPaused", true);
            return true;
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => drive.PlayTrackAsync(2));
        Assert.Equal(new[] { "seek", "play", "stop" }, commands);
        Assert.False(drive.IsPaused);
        Assert.Null(Access.Get<object?>(drive, "_stopBeforeTrack"));
    }

    [Fact]
    public async Task VolumeRequestsAreSerializedAndIntermediateRequestsAreCoalesced()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var values = new List<double>();
        using var writer = new LatestVolumeWriter(value =>
        {
            if (value == .2) { entered.SetResult(); release.Wait(); }
            values.Add(value);
            return 1;
        }, attempts: 1);
        writer.Request(.2);
        await entered.Task;
        writer.Request(.5);
        writer.Request(.9);
        release.Set();
        await writer.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(new[] { .2, .9 }, values);
    }

    [Fact]
    public void UnreliableEnumerationCannotConfirmRemoval()
    {
        Assert.False(new CdDriveSnapshot([], false).ConfirmsRemoval("D:\\"));
        Assert.True(new CdDriveSnapshot([], true).ConfirmsRemoval("D:\\"));
        Assert.False(new CdDriveSnapshot([new("d:\\", "Drive", true)], true).ConfirmsRemoval("D:\\"));
    }

    [Fact]
    public void ImmediateCaptureFailureCannotBeOverwrittenByStart()
    {
        var first = new FakeCapture { StopImmediately = true };
        var second = new FakeCapture();
        var captures = new Queue<IWaveIn>([first, second]);
        using var meter = new SystemAudioMeter(() => captures.Dequeue());
        meter.Start();
        Assert.False(meter.IsRunning);
        meter.Start();
        first.RaiseStopped();
        Assert.True(meter.IsRunning);
        second.RaiseStopped();
        Assert.False(meter.IsRunning);
    }
}

public sealed class MetadataCompletionTests
{
    [Fact]
    public void FuzzyLookupRejectsTwoDiscsWithTheSameTrackCount()
    {
        const string json = """
        {"releases":[{"title":"Double Album","media":[
          {"tracks":[{"position":1,"title":"Disc One"}]},
          {"tracks":[{"position":1,"title":"Disc Two"}]}]}]}
        """;
        Assert.Null(MusicBrainzService.Parse(json, "", 1));
    }

    [Fact]
    public void FuzzyLookupRejectsASingleDiscWithTheWrongCount()
    {
        const string json = """
        {"releases":[{"title":"Album","media":[{"tracks":[{"position":1,"title":"One"}]}]}]}
        """;
        Assert.Null(MusicBrainzService.Parse(json, "", 2));
    }

    [Fact]
    public void ExactLookupDoesNotOverrideAnExplicitlyDifferentDiscId()
    {
        const string json = """
        {"releases":[{"title":"Album","media":[{"discs":[{"id":"wrong"}],"tracks":[{"position":1,"title":"Wrong"}]}]}]}
        """;
        Assert.Empty(MusicBrainzService.Parse(json, "expected", 1)!.Tracks);
    }

    [Fact]
    public async Task PartialProvidersFillGapsWithoutOverwritingCdText()
    {
        var toc = new CdToc(1, 2, 9000, [0, 4500]);
        var seed = new AlbumMetadata(null, "Disc Artist", new Dictionary<int, AlbumTrack> { [1] = new("Disc Title", null) });
        var calls = new List<string>();
        var result = await CdMetadataLookup.LookupAsync(toc, seed, [1, 2],
        [
            ("FIRST", _ => { calls.Add("first"); return Task.FromResult<AlbumMetadata?>(new("Album", "Other Artist", new Dictionary<int, AlbumTrack>())); }),
            ("SECOND", _ => { calls.Add("second"); return Task.FromResult<AlbumMetadata?>(new("Other Album", "Other Artist", new Dictionary<int, AlbumTrack> { [1] = new("Wrong", null), [2] = new("Missing Title", null) })); }),
            ("UNNEEDED", _ => throw new InvalidOperationException("Complete metadata should stop the chain"))
        ]);
        Assert.Equal(new[] { "first", "second" }, calls);
        Assert.Equal("Album", result!.Album.Album);
        Assert.Equal("Disc Artist", result.Album.Artist);
        Assert.Equal("Disc Title", result.Album.Tracks[1].Title);
        Assert.Equal("Missing Title", result.Album.Tracks[2].Title);
        Assert.Equal("Disc Artist", result.Album.Tracks[2].Artist);
    }
}

[CollectionDefinition("WPF")]
public sealed class WpfCollection : ICollectionFixture<WpfHost> { }

public sealed class WpfHost : IDisposable
{
    private readonly Thread _thread;
    private readonly Dispatcher _dispatcher;
    public WpfHost()
    {
        var ready = new TaskCompletionSource<Dispatcher>();
        _thread = new Thread(() =>
        {
            try
            {
                var app = new App();
                app.InitializeComponent();
                ready.SetResult(Dispatcher.CurrentDispatcher);
                Dispatcher.Run();
            }
            catch (Exception ex) { ready.TrySetException(ex); }
        }) { IsBackground = true };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _dispatcher = ready.Task.GetAwaiter().GetResult();
    }
    public Task Run(Func<Task> test) => _dispatcher.InvokeAsync(test).Task.Unwrap();
    public void Dispose() { _dispatcher.BeginInvokeShutdown(DispatcherPriority.Send); _thread.Join(TimeSpan.FromSeconds(2)); }
}

[Collection("WPF")]
public sealed class WindowTransitionTests(WpfHost host)
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public Task PausedBoundaryNeverStartsAnotherTrack(bool repeat, bool bounded) => host.Run(async () =>
    {
        using var fixture = new WindowFixture();
        var window = fixture.Window;
        fixture.AddTrack(TrackSource.CompactDisc, 1);
        fixture.AddTrack(TrackSource.CompactDisc, 3);
        fixture.SelectFirst();
        ((ToggleButton)window.FindName("RepeatButton")).IsChecked = repeat;
        Access.Set(window, "_cdRequestedTrack", 1);
        Access.Set(window, "_cdTrackConfirmed", true);
        Access.Set(window, "_cdBounded", bounded);
        await Access.CallTask(window, "ApplyCdPlaybackStatusAsync", new CdPlaybackStatus(2, TimeSpan.Zero, false, true), fixture.Tracks[0]);
        Assert.Equal(0, Access.Get<int>(window, "_currentIndex"));
        Assert.Equal(0, Access.Get<int>(window, "_queuePosition"));
        Assert.False(Access.Get<bool>(window, "_isCdStarting"));
        Assert.False(Access.Get<bool>(window, "_cdNeedsReload"));
        Assert.Empty(fixture.Commands);
    });

    [Fact]
    public Task DigitalCdCompletionDoesNotRequirePositionToStall() => host.Run(async () =>
    {
        using var fixture = new WindowFixture();
        fixture.AddTrack(TrackSource.CompactDisc, 1);
        fixture.SelectFirst();
        var window = fixture.Window;
        Access.Set(window, "_cdRequestedTrack", 1);
        var completed = new CdPlaybackStatus(1, fixture.Tracks[0].Duration, false, false)
        {
            UsesDigitalPlayback = true,
            HasEnded = true
        };

        await Access.CallTask(window, "ApplyCdPlaybackStatusAsync", completed, fixture.Tracks[0]);

        Assert.True(Access.Get<bool>(window, "_cdEnded"));
        Assert.False(fixture.Tracks[0].IsPlaying);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OnlyMciTreatsAFrozenPositionNearTheEndAsCompletion(bool digital) => host.Run(async () =>
    {
        using var fixture = new WindowFixture();
        fixture.AddTrack(TrackSource.CompactDisc, 1);
        fixture.SelectFirst();
        var window = fixture.Window;
        Access.Set(window, "_cdRequestedTrack", 1);
        Access.Set(window, "_lastCdPosition", TimeSpan.FromSeconds(58));
        var stalled = new CdPlaybackStatus(1, TimeSpan.FromSeconds(59), true, false) { UsesDigitalPlayback = digital };

        for (var poll = 0; poll < 6; poll++)
            await Access.CallTask(window, "ApplyCdPlaybackStatusAsync", stalled, fixture.Tracks[0]);

        Assert.Equal(!digital, Access.Get<bool>(window, "_cdEnded"));
    });

    [Fact]
    public Task LocalCompletionSurvivesTheNextTimerTick() => host.Run(async () =>
    {
        using var fixture = new WindowFixture();
        fixture.AddTrack(TrackSource.File, 1);
        fixture.SelectFirst();
        Access.Call(fixture.Window, "PlayTrackCore", 0, null, false);
        fixture.Outputs[0].Stop();
        await Dispatcher.Yield(DispatcherPriority.Background);
        Access.Call(fixture.Window, "Timer_Tick", null, EventArgs.Empty);
        Assert.Equal(60, ((Slider)fixture.Window.FindName("ProgressSlider")).Value);
        Assert.Equal("1:00", ((TextBlock)fixture.Window.FindName("ElapsedText")).Text);
    });

    [Fact]
    public Task ADelayedStatusReplyCannotOverwriteANewerTransportState() => host.Run(async () =>
    {
        using var fixture = new WindowFixture();
        fixture.AddTrack(TrackSource.CompactDisc, 1);
        fixture.SelectFirst();
        var drive = Access.Get<CdDriveService>(fixture.Window, "_cdPlayer");
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = drive.InvokeMciAsync(() => { entered.SetResult(); release.Wait(); return 0; });
        await entered.Task;
        try
        {
            Access.Call(fixture.Window, "Timer_Tick", null, EventArgs.Empty);
            Assert.True(Access.Get<bool>(fixture.Window, "_cdStatusPollInFlight"));
            // This dispatcher action runs while the owner thread is still blocked.
            var paused = new CdPlaybackStatus(1, TimeSpan.FromSeconds(10), false, true);
            Access.Set(fixture.Window, "_cdTransportGeneration", 1L);
            Access.Set(fixture.Window, "_cdStatus", paused);
            release.Set();
            await blocked;
            await drive.InvokeMciAsync(() => 0);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(paused, Access.Get<CdPlaybackStatus>(fixture.Window, "_cdStatus"));
        }
        finally { release.Set(); }
    });

    [Fact]
    public Task FailedCdStartParksTheWindowUntilReload() => host.Run(() =>
    {
        using var fixture = new WindowFixture();
        fixture.AddTrack(TrackSource.CompactDisc, 1);
        fixture.SelectFirst();
        Access.Set(fixture.Window, "_cdStatus", new CdPlaybackStatus(2, TimeSpan.Zero, true, false));
        Access.Call(fixture.Window, "FailCdPlayback", new InvalidOperationException("play failed"));
        Assert.True(Access.Get<bool>(fixture.Window, "_cdEnded"));
        Assert.True(Access.Get<bool>(fixture.Window, "_cdNeedsReload"));
        Assert.False(fixture.Tracks[0].IsPlaying);
        Assert.Equal(CdPlaybackStatus.Stopped, Access.Get<CdPlaybackStatus>(fixture.Window, "_cdStatus"));
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task RecoveryRequiresTheRestartedEndpointToRemainAvailable(bool available) => host.Run(() =>
    {
        using var fixture = new WindowFixture();
        fixture.AddTrack(TrackSource.File, 1);
        fixture.SelectFirst();
        var window = fixture.Window;
        Access.Set(window, "_defaultAudioEndpoint", new AudioEndpointSnapshot(true, "A", "A"));
        Access.Call(window, "BeginLocalAudioRecovery", 0, TimeSpan.FromSeconds(5), true, null);
        var recovery = Access.Get<object>(window, "_localAudioRecovery");
        Access.Call(window, "TryRestartLocalPlayback", recovery, new AudioEndpointSnapshot(true, "A", "A"));
        recovery.GetType().GetProperty("RestartStartedTicks")!.SetValue(recovery, Environment.TickCount64 - 2000);
        Access.Call(window, "HandleAudioEndpointSnapshot", available ? new AudioEndpointSnapshot(true, "B", "B") : AudioEndpointSnapshot.Unavailable, null);
        Assert.Same(recovery, Access.Get<object>(window, "_localAudioRecovery"));
        Assert.Equal(available ? 2 : 1, fixture.Outputs.Count);
        Assert.Equal(PlaybackState.Stopped, fixture.Outputs[0].PlaybackState);
        return Task.CompletedTask;
    });

    [Fact]
    public Task FailedNotificationRegistrationKeepsASlowRetryScheduled() => host.Run(async () =>
    {
        using var fixture = new WindowFixture();
        await Access.CallTask(fixture.Window, "ProbeAudioEndpointAsync");
        var timer = Access.Get<DispatcherTimer>(fixture.Window, "_audioEndpointTimer");
        Assert.True(timer.IsEnabled);
        Assert.Equal(TimeSpan.FromSeconds(5), timer.Interval);
    });

    [Fact]
    public Task StoppingClearsThePreviousNowPlayingPresentation() => host.Run(async () =>
    {
        using var fixture = new WindowFixture();
        fixture.AddTrack(TrackSource.File, 1);
        fixture.SelectFirst();
        await Access.CallTask(fixture.Window, "StopPlaybackAsync");
        Assert.Equal("Nothing playing", ((TextBlock)fixture.Window.FindName("NowTitle")).Text);
        Assert.Equal("0:00", ((TextBlock)fixture.Window.FindName("DurationText")).Text);
        Assert.Equal(-1, Access.Get<int>(fixture.Window, "_currentIndex"));
    });
}

internal sealed class WindowFixture : IDisposable
{
    public List<string> Commands { get; } = [];
    public List<FakeOutput> Outputs { get; } = [];
    public MainWindow Window { get; }
    public ObservableCollection<TrackInfo> Tracks => Access.Get<ObservableCollection<TrackInfo>>(Window, "_tracks");
    public WindowFixture()
    {
        var drive = new CdDriveService(TimeSpan.FromSeconds(2), command => { Commands.Add(command); return (0, "stopped"); });
        var player = new AudioPlayerService(() => { var output = new FakeOutput(); Outputs.Add(output); return output; },
            _ => new RawSourceWaveStream(new MemoryStream(new byte[44100 * 4 * 60]), new WaveFormat(44100, 16, 2)));
        Window = new MainWindow(drive, new SystemAudioMeter(() => new FakeCapture()), new FakeEndpointMonitor(), player);
        // Volume service is independent of the window transitions under test.
        Access.Get<LatestVolumeWriter>(Window, "_volumeWriter").Dispose();
    }
    public void AddTrack(TrackSource source, int number) => Tracks.Add(new TrackInfo
    { Number = number, Title = $"Track {number}", Artist = "Artist", Duration = TimeSpan.FromSeconds(60), Source = source, FilePath = source == TrackSource.File ? "test.wav" : null });
    public void SelectFirst() { Access.Call(Window, "UseFullQueue", 0); Access.Call(Window, "SetCurrentTrack", 0); }
    public void Dispose() => Access.Call(Window, "Window_Closing", null, new System.ComponentModel.CancelEventArgs());
}

internal static class Access
{
    public static T Get<T>(object target, string field) => (T)target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;
    public static void Set(object target, string field, object? value) => target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    public static object? Call(object target, string method, params object?[] args) => target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
    public static Task CallTask(object target, string method, params object?[] args) => (Task)Call(target, method, args)!;
}

internal sealed class FakeCapture : IWaveIn
{
    public bool StopImmediately { get; init; }
    public WaveFormat WaveFormat { get; set; } = new(44100, 16, 2);
    public event EventHandler<WaveInEventArgs>? DataAvailable { add { } remove { } }
    public event EventHandler<StoppedEventArgs>? RecordingStopped;
    public void StartRecording() { if (StopImmediately) RaiseStopped(); }
    public void StopRecording() { }
    public void RaiseStopped() => RecordingStopped?.Invoke(this, new StoppedEventArgs());
    public void Dispose() { }
}

internal sealed class FakeOutput : IWavePlayer, IWavePosition
{
    public PlaybackState PlaybackState { get; private set; }
    public float Volume { get; set; }
    public WaveFormat OutputWaveFormat { get; private set; } = new();
    public event EventHandler<StoppedEventArgs>? PlaybackStopped;
    public void Init(IWaveProvider waveProvider) => OutputWaveFormat = waveProvider.WaveFormat;
    public long GetPosition() => 0;
    public void Play() => PlaybackState = PlaybackState.Playing;
    public void Pause() => PlaybackState = PlaybackState.Paused;
    public void Stop() { PlaybackState = PlaybackState.Stopped; PlaybackStopped?.Invoke(this, new StoppedEventArgs()); }
    public void Dispose() => PlaybackState = PlaybackState.Stopped;
}

internal sealed class FailingSectorReader(bool shortRead) : DigitalCdPlayback.ISectorReader
{
    public int Reads { get; private set; }
    public System.ComponentModel.Win32Exception Error { get; } = new("Optical read failed");

    public int Read(int firstSector, int sectorCount, byte[] buffer)
    {
        Reads++;
        if (Reads == 1) return sectorCount * 2352;
        if (shortRead) return 0;
        throw Error;
    }

    public void Dispose() { }
}

internal sealed class FakeEndpointMonitor : IAudioEndpointMonitor
{
    public event EventHandler? EndpointChanged { add { } remove { } }
    public bool TryRegister() => false;
    public AudioEndpointSnapshot GetSnapshot() => AudioEndpointSnapshot.Unavailable;
    public void Dispose() { }
}
