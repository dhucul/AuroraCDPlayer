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

    public int Number { get; init; }
    public string Title { get; init; } = "Untitled";
    public string Artist { get; init; } = "Unknown artist";
    public string? Album { get; init; }
    public TimeSpan Duration { get; init; }
    public TrackSource Source { get; init; }
    public string? FilePath { get; init; }

    public string NumberText => Number.ToString("00");
    public string DurationText => Duration.TotalHours >= 1
        ? Duration.ToString(@"h\:mm\:ss")
        : Duration.ToString(@"m\:ss");
    public string Subtitle => Source == TrackSource.CompactDisc ? Artist : Path.GetExtension(FilePath)?.TrimStart('.').ToUpperInvariant() ?? Artist;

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
