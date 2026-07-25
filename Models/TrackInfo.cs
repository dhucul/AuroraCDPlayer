using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;

namespace AuroraCDPlayer.Models;

public enum TrackSource
{
    File,
    CompactDisc
}

public sealed class TrackInfo : INotifyPropertyChanged
{
    private bool _isPlaying;
    private bool _isChecked;
    private string _title = "Untitled";
    private string _artist = "Unknown artist";

    public int Number { get; init; }

    // Title and Artist are settable because an online lookup names the disc after the
    // rows are already on screen; the rest of a track is fixed once it is read.
    public string Title
    {
        get => _title;
        set
        {
            if (_title == value) return;
            _title = value;
            OnPropertyChanged();
        }
    }

    public string Artist
    {
        get => _artist;
        set
        {
            if (_artist == value) return;
            _artist = value;
            OnPropertyChanged();
            // Subtitle prints the artist for CD tracks, so it goes stale with it.
            OnPropertyChanged(nameof(Subtitle));
        }
    }

    public string? Album { get; set; }
    public TimeSpan Duration { get; init; }
    public TrackSource Source { get; init; }
    public string? FilePath { get; init; }

    public string NumberText => Number.ToString("00");
    public string DurationText => FormatDuration(Duration);
    public string Subtitle => Source == TrackSource.CompactDisc ? Artist : Path.GetExtension(FilePath)?.TrimStart('.').ToUpperInvariant() ?? Artist;

    internal static string FormatDuration(TimeSpan value)
    {
        value = value < TimeSpan.Zero ? TimeSpan.Zero : value;
        return value.TotalHours >= 1
            ? $"{(long)value.TotalHours}:{value.Minutes:00}:{value.Seconds:00}"
            : $"{value.Minutes}:{value.Seconds:00}";
    }

    public bool IsPlaying
    {
        get => _isPlaying;
        set
        {
            if (_isPlaying == value) return;
            _isPlaying = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Ticked by the user to choose what "Play selected" will play.</summary>
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value) return;
            _isChecked = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
