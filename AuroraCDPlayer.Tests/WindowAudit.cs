using AuroraCDPlayer.Models;
using AuroraCDPlayer.Services;
using System.Windows.Controls.Primitives;
using Xunit;

namespace AuroraCDPlayer.Tests;

[Collection("WPF")]
public sealed class WindowAudit(WpfHost host)
{
    [Fact]
    public Task LocalPauseClearsPlayingGlyph() => host.Run(() =>
    {
        using var fixture = new WindowFixture();
        fixture.AddTrack(TrackSource.File, 1);
        fixture.SelectFirst();
        Access.Call(fixture.Window, "PlayTrackCore", 0, null, false);
        Access.Call(fixture.Window, "PlayPause_Click", null, null);
        Assert.Equal(NAudio.Wave.PlaybackState.Paused, fixture.Outputs.Single().PlaybackState);
        Assert.False(fixture.Tracks[0].IsPlaying);
        return Task.CompletedTask;
    });

    [Fact]
    public Task RepeatStopsBeforeADataTrack() => host.Run(async () =>
    {
        using var fixture = new WindowFixture();
        fixture.AddTrack(TrackSource.CompactDisc, 1);
        fixture.AddTrack(TrackSource.CompactDisc, 3);
        fixture.SelectFirst();
        var window = fixture.Window;
        var drive = Access.Get<CdDriveService>(window, "_cdPlayer");
        Access.Set(drive,"_opened",true);
        Access.Set(drive,"_driveRoot","fixture");
        Access.Set(drive,"_trackCount",3);
        Access.Set(window,"_discLastTrack",3);
        ((ToggleButton)window.FindName("RepeatButton")).IsChecked = true;
        Access.Call(window,"PlayTrackCore",0,null,false);
        await drive.InvokeMciAsync(() => true);
        Assert.Contains(fixture.Commands, cmd => cmd.StartsWith("play ") && cmd.EndsWith(" to 2:00:00:00"));
    });

    [Fact]
    public Task ManualReloadFailuresSaturateAtRetryBudget() => host.Run(() =>
    {
        using var fixture = new WindowFixture();
        for (var i = 0; i < 40; i++) Access.Call(fixture.Window,"RecordAutoLoadFailure","fixture");
        Assert.False((bool)Access.Call(fixture.Window,"IsAutoLoadRetryDue","fixture")!);
        return Task.CompletedTask;
    });

    [Fact]
    public Task BusyLibraryDoesNotDispatchStatusPoll() => host.Run(() =>
    {
        using var fixture = new WindowFixture();
        fixture.AddTrack(TrackSource.CompactDisc,1);
        fixture.SelectFirst();
        Access.Set(fixture.Window,"_isLibraryBusy",true);
        var drive = Access.Get<CdDriveService>(fixture.Window,"_cdPlayer");
        using var release = new ManualResetEventSlim();
        var barrier = drive.InvokeMciAsync(() => { release.Wait(TimeSpan.FromSeconds(1)); return true; });
        try
        {
            Access.Call(fixture.Window,"Timer_Tick",null,EventArgs.Empty);
            Assert.False(Access.Get<bool>(fixture.Window,"_cdStatusPollInFlight"));
        }
        finally { release.Set(); }
        return barrier;
    });
}

