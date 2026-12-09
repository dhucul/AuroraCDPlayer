namespace AuroraCDPlayer.Services;

public sealed record MetadataResult(AlbumMetadata Album, string Source);

/// <summary>Fills missing fields in priority order, preserving the disc's own text.</summary>
public static class CdMetadataLookup
{
    public static Task<MetadataResult?> LookupAsync(CdToc toc) =>
        LookupAsync(toc, null, Enumerable.Range(toc.FirstTrack, toc.TrackOffsets.Count).ToArray());

    public static Task<MetadataResult?> LookupAsync(CdToc toc, AlbumMetadata? seed, IReadOnlyList<int> tracks) =>
        LookupAsync(toc, seed, tracks, CancellationToken.None);

    internal static Task<MetadataResult?> LookupAsync(CdToc toc, AlbumMetadata? seed,
        IReadOnlyList<int> tracks, CancellationToken cancellation) =>
        LookupAsync(toc, seed, tracks, [
            ("MUSICBRAINZ", t => MusicBrainzService.LookupAsync(t, cancellation)),
            ("MUSICBRAINZ", t => MusicBrainzService.LookupFuzzyAsync(t, cancellation)),
            ("GNUDB", t => GnuDbService.LookupAsync(t, cancellation))
        ], cancellation);

    internal static async Task<MetadataResult?> LookupAsync(CdToc toc, AlbumMetadata? seed,
        IReadOnlyList<int> expectedTracks,
        IEnumerable<(string Label, Func<CdToc, Task<AlbumMetadata?>> Lookup)> providers, CancellationToken cancellation = default)
    {
        var merged = seed ?? new AlbumMetadata(null, null, new Dictionary<int, AlbumTrack>());
        var sources = new List<string>();
        foreach (var (label, lookup) in providers)
        {
            cancellation.ThrowIfCancellationRequested();
            if (IsComplete(merged, expectedTracks)) break;
            var album = await lookup(toc).ConfigureAwait(false);
            if (album is null) continue;
            var next = Merge(merged, album, expectedTracks);
            if (next != merged && !sources.Contains(label)) sources.Add(label);
            merged = next;
        }
        return sources.Count == 0 ? null : new MetadataResult(merged, string.Join(" + ", sources));
    }

    internal static bool IsComplete(AlbumMetadata album, IReadOnlyList<int> tracks) =>
        !string.IsNullOrWhiteSpace(album.Album) && !string.IsNullOrWhiteSpace(album.Artist) &&
        tracks.All(number => album.Tracks.TryGetValue(number, out var track) &&
            !string.IsNullOrWhiteSpace(track.Title) &&
            (!string.IsNullOrWhiteSpace(track.Artist) || !string.IsNullOrWhiteSpace(album.Artist)));

    internal static AlbumMetadata Merge(AlbumMetadata preferred, AlbumMetadata fallback, IReadOnlyList<int> numbers)
    {
        static string? Fill(string? value, string? other) => string.IsNullOrWhiteSpace(value) ? other : value;
        var tracks = new Dictionary<int, AlbumTrack>(preferred.Tracks);
        var changed = false;
        foreach (var number in numbers)
        {
            preferred.Tracks.TryGetValue(number, out var first);
            fallback.Tracks.TryGetValue(number, out var second);
            if (second is null) continue;
            var next = new AlbumTrack(Fill(first?.Title, second.Title) ?? string.Empty,
                Fill(first?.Artist ?? preferred.Artist, second.Artist ?? fallback.Artist));
            if (next == first) continue;
            tracks[number] = next;
            changed = true;
        }
        var title = Fill(preferred.Album, fallback.Album);
        var artist = Fill(preferred.Artist, fallback.Artist);
        return changed || title != preferred.Album || artist != preferred.Artist
            ? new AlbumMetadata(title, artist, tracks) : preferred;
    }
}
