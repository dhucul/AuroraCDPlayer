using System.Text;

namespace AuroraCDPlayer.Services;

/// <summary>
/// An album named by an online provider: <see cref="Source"/> is the short badge label,
/// <see cref="Detail"/> names the exact path that answered (e.g. exact disc id vs fuzzy TOC).
/// </summary>
public sealed record MetadataResult(AlbumMetadata Album, string Source, string Detail);

/// <summary>
/// Tries the metadata providers in order and returns the first that names the disc, so a disc
/// MusicBrainz has never seen can still be named from freedb. Providers self-gate when offline
/// and swallow their own failures into a null, so the chain needs no error handling of its own.
/// Every lookup is logged with the full returned tracklist (see <see cref="CdMetadataLog"/>) to
/// diagnose wrong-title results. When the trusted exact disc id matches it is used at once; when
/// it misses, the remaining providers are still queried so the log shows what each would return.
/// </summary>
public static class CdMetadataLookup
{
    // Ordered by preference. Label is the badge text; Diagnostic names the exact path.
    private static readonly (string Label, string Diagnostic, Func<CdToc, Task<AlbumMetadata?>> Lookup)[] Providers =
    {
        ("MUSICBRAINZ", "MusicBrainz exact disc id", MusicBrainzService.LookupAsync),
        ("MUSICBRAINZ", "MusicBrainz fuzzy TOC",     MusicBrainzService.LookupFuzzyAsync),
        ("GNUDB",       "gnudb / freedb (CDDB)",     GnuDbService.LookupAsync),
    };

    public static async Task<MetadataResult?> LookupAsync(CdToc toc)
    {
        var log = new StringBuilder();
        log.Append("=== ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).AppendLine(" disc lookup ===");
        log.Append("TOC: first=").Append(toc.FirstTrack)
           .Append(" last=").Append(toc.LastTrack)
           .Append(" tracks=").Append(toc.TrackOffsets.Count)
           .Append(" leadout=").Append(toc.LeadOutOffset)
           .Append(" offsets=").AppendLine(string.Join(',', toc.TrackOffsets));
        log.Append("MusicBrainz disc id: ").AppendLine(SafeId(() => MusicBrainzService.ComputeDiscId(toc)));
        log.Append("CDDB disc id:        ").AppendLine(SafeId(() => GnuDbService.ComputeDiscId(toc)));

        MetadataResult? result = null;
        for (var i = 0; i < Providers.Length; i++)
        {
            var (label, diagnostic, lookup) = Providers[i];
            var album = await lookup(toc).ConfigureAwait(false);

            if (album is null)
            {
                log.Append("- ").Append(diagnostic).AppendLine(": no match");
                continue;
            }

            log.Append("- ").Append(diagnostic)
               .Append(": MATCH album=\"").Append(album.Album ?? string.Empty)
               .Append("\" artist=\"").Append(album.Artist ?? string.Empty)
               .Append("\" tracks=").Append(album.Tracks.Count).AppendLine();
            AppendTracks(log, album);

            result ??= new MetadataResult(album, label, diagnostic);

            // The exact disc id is a hash of this precise TOC, so trust it and stop. A fallback
            // match keeps going, only to log what the other databases hold for the same disc.
            if (i == 0) break;
        }

        if (result is null) log.AppendLine("=> no provider named this disc");
        else log.Append("=> using ").Append(result.Source).Append(" (").Append(result.Detail).AppendLine(")");
        log.AppendLine();
        CdMetadataLog.Write(log.ToString());

        return result;
    }

    private static void AppendTracks(StringBuilder log, AlbumMetadata album)
    {
        foreach (var entry in album.Tracks.OrderBy(track => track.Key))
        {
            log.Append("    ").Append(entry.Key.ToString().PadLeft(2)).Append(": \"")
               .Append(entry.Value.Title).Append('"');
            if (entry.Value.Artist is not null) log.Append("  [").Append(entry.Value.Artist).Append(']');
            log.AppendLine();
        }
    }

    private static string SafeId(Func<string> compute)
    {
        try { return compute(); }
        catch { return "(unavailable)"; }
    }
}
