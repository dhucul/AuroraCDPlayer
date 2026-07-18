namespace AuroraCDPlayer.Services;

/// <summary>An album named by an online provider, tagged with the badge label of the source.</summary>
public sealed record MetadataResult(AlbumMetadata Album, string Source);

/// <summary>
/// Tries the metadata providers in order and returns the first that names the disc, so a disc
/// MusicBrainz has never seen can still be named from freedb. Providers self-gate when offline
/// and swallow their own failures into a null, so the chain needs no error handling of its own.
/// </summary>
public static class CdMetadataLookup
{
    // Ordered by preference. Appending a provider here is the whole cost of adding one.
    private static readonly (string Label, Func<CdToc, Task<AlbumMetadata?>> Lookup)[] Providers =
    {
        ("MUSICBRAINZ", MusicBrainzService.LookupAsync),        // exact disc id
        ("MUSICBRAINZ", MusicBrainzService.LookupFuzzyAsync),   // tolerant TOC match
        ("GNUDB",       GnuDbService.LookupAsync),              // freedb / CDDB
    };

    public static async Task<MetadataResult?> LookupAsync(CdToc toc)
    {
        foreach (var (label, lookup) in Providers)
        {
            var album = await lookup(toc).ConfigureAwait(false);
            if (album is not null) return new MetadataResult(album, label);
        }

        return null;
    }
}
