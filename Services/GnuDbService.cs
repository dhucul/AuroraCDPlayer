using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text;

namespace AuroraCDPlayer.Services;

/// <summary>
/// A freedb-style backup for discs MusicBrainz cannot name, spoken to over the classic CDDB
/// protocol against gnudb.org. Like <see cref="MusicBrainzService"/>, every failure returns
/// null: naming a disc is a bonus that must never hold up or break playback.
/// </summary>
public static class GnuDbService
{
    private const string BaseUrl = "https://gnudb.gnudb.org/~cddb/cddb.cgi";

    // The CDDB "hello" the server insists on: user, host, application, version.
    private const string Hello = "aurora+localhost+AuroraCDPlayer+1.0.11";

    // proto=6 asks for UTF-8 responses; lower levels answer in Latin-1.
    private const string Protocol = "6";

    private const string UserAgent = "AuroraCDPlayer/1.0.11 ( https://github.com/dhucul/AuroraCDPlayer )";

    /// <summary>The 2-second pre-gap CDDB frame offsets are measured from, as for MusicBrainz.</summary>
    private const int LbaToFrameOffset = 150;

    private const int FramesPerSecond = 75;

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = RequestTimeout, MaxResponseContentBufferSize = 512 * 1024 };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return client;
    }

    /// <summary>
    /// The freedb/CDDB disc id: a checksum over each track's start in seconds, the disc's
    /// playing length in seconds, and the track count, packed into eight hex digits.
    /// </summary>
    public static string ComputeDiscId(CdToc toc)
    {
        ArgumentNullException.ThrowIfNull(toc);
        if (toc.TrackOffsets.Count == 0)
            throw new ArgumentException("A CD TOC must contain at least one track offset.", nameof(toc));

        var checksum = 0;
        foreach (var lba in toc.TrackOffsets)
        {
            // The digit sum is taken over whole seconds, not frames - the classic CDDB pitfall.
            checksum += DigitSum((lba + LbaToFrameOffset) / FramesPerSecond);
        }

        var leadoutSeconds = (toc.LeadOutOffset + LbaToFrameOffset) / FramesPerSecond;
        var firstSeconds = (toc.TrackOffsets[0] + LbaToFrameOffset) / FramesPerSecond;
        var totalSeconds = leadoutSeconds - firstSeconds;

        // Unsigned so a checksum >= 128 does not turn the top byte negative and mis-format,
        // and every field masked to its own width. The CDDB layout gives the length exactly
        // 16 bits and the track count 8; an out-of-range value has to be truncated rather
        // than allowed to bleed into the neighbouring field, which would forge a
        // plausible-looking id that no other tool agrees with and fail the lookup silently.
        var discId = ((uint)(checksum % 255) << 24) |
                     (((uint)totalSeconds & 0xFFFF) << 8) |
                     ((uint)toc.TrackOffsets.Count & 0xFF);
        return discId.ToString("x8");
    }

    private static int DigitSum(int value)
    {
        var sum = 0;
        for (; value > 0; value /= 10) sum += value % 10;
        return sum;
    }

    /// <summary>
    /// Returns null when offline, when no server holds the disc, or on any error - all
    /// ordinary outcomes, since this runs unawaited behind an already-playing disc.
    /// </summary>
    public static Task<AlbumMetadata?> LookupAsync(CdToc toc) => LookupAsync(toc, CancellationToken.None);

    internal static async Task<AlbumMetadata?> LookupAsync(CdToc toc, CancellationToken cancellation)
    {
        try
        {
            if (!NetworkInterface.GetIsNetworkAvailable()) return null;

            var match = await QueryAsync(toc, cancellation).ConfigureAwait(false);
            if (match is null) return null;

            return await ReadAsync(toc, match.Value.Category, match.Value.DiscId, cancellation).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException      // no route, DNS, TLS
                                      or TaskCanceledException     // the timeout elapsed
                                      or NetworkInformationException
                                      or FormatException           // a number that is not one
                                      or InvalidOperationException
                                      or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Runs "cddb query" and returns the chosen (category, discid), or null for no match.</summary>
    private static async Task<(string Category, string DiscId)?> QueryAsync(CdToc toc, CancellationToken cancellation)
    {
        var discId = ComputeDiscId(toc);

        // The same absolute frame offsets that feed the disc id; the lead-out is not one of them.
        var offsets = new StringBuilder();
        foreach (var lba in toc.TrackOffsets)
            offsets.Append('+').Append(lba + LbaToFrameOffset);
        var nsecs = (toc.LeadOutOffset + LbaToFrameOffset) / FramesPerSecond;

        var cmd = $"cddb+query+{discId}+{toc.TrackOffsets.Count}{offsets}+{nsecs}";
        var lines = await GetLinesAsync(cmd, cancellation).ConfigureAwait(false);
        if (lines.Count == 0) return null;

        return StatusCode(lines[0]) switch
        {
            200 => ParseCandidate(SkipCode(lines[0])),                       // exact match, on the status line
            210 => lines.Count == 2 ? ParseCandidate(lines[1]) : null,        // multiple exact matches
            211 => null,                                                     // inexact matches are ambiguous
            _ => null                                                        // 202 no match, or an error
        };
    }

    /// <summary>Runs "cddb read" for the chosen entry and turns its body into album metadata.</summary>
    private static async Task<AlbumMetadata?> ReadAsync(CdToc toc, string category, string discId, CancellationToken cancellation)
    {
        var lines = await GetLinesAsync($"cddb+read+{category}+{discId}", cancellation).ConfigureAwait(false);
        if (lines.Count == 0 || StatusCode(lines[0]) != 210) return null;

        // KEY=VALUE lines; a key repeated on the next line is a continuation joined with nothing.
        var fields = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            if (line.StartsWith('#')) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;

            var key = line[..eq];
            if (!fields.TryGetValue(key, out var builder))
                fields[key] = builder = new StringBuilder();
            builder.Append(line[(eq + 1)..]);
        }

        string? discArtist = null;
        string? album = null;
        if (GetField(fields, "DTITLE") is { } dtitle)
        {
            (discArtist, var albumTitle) = SplitCredit(dtitle);
            album = string.IsNullOrWhiteSpace(albumTitle) ? null : albumTitle;
        }

        var rawTitles = Enumerable.Range(0, toc.TrackOffsets.Count)
            .Select(index => GetField(fields, $"TTITLE{index}") ?? string.Empty).ToList();

        // "Artist / Title" per track is the compilation convention; a single-artist disc
        // leaves the artist off, and a plain title may itself contain " / " (a medley, say)
        // that must not be torn into a fake artist. So only split per-track when the disc
        // actually looks like one: a "Various" disc artist, or every track carrying its own " / ".
        var variousArtists = discArtist is not null &&
            (discArtist.Equals("Various", StringComparison.OrdinalIgnoreCase) ||
             discArtist.Equals("Various Artists", StringComparison.OrdinalIgnoreCase));
        var everyTrackHasCredit = rawTitles.Any(title => title.Length > 0) &&
            rawTitles.Where(title => title.Length > 0).All(title => title.Contains(" / ", StringComparison.Ordinal));
        var splitPerTrack = variousArtists || everyTrackHasCredit;

        var tracks = new Dictionary<int, AlbumTrack>();
        for (var index = 0; index < rawTitles.Count; index++)
        {
            string title;
            string? trackArtist;
            if (splitPerTrack)
                (trackArtist, title) = SplitCredit(rawTitles[index]);
            else
            {
                trackArtist = null;
                title = rawTitles[index].Trim();
            }

            if (string.IsNullOrWhiteSpace(title)) continue;
            // TTITLE0 is the first track - usually track 1, but keyed off FirstTrack rather than assumed.
            tracks[toc.FirstTrack + index] = new AlbumTrack(title, trackArtist);
        }

        if (album is null && discArtist is null && tracks.Count == 0) return null;
        return new AlbumMetadata(album, discArtist, tracks);
    }

    private static async Task<List<string>> GetLinesAsync(string cmd, CancellationToken cancellation)
    {
        // Tokens are all hex/decimal/known-safe, so join with the literal '+' the protocol
        // expects rather than through a form encoder that would escape it.
        var url = $"{BaseUrl}?cmd={cmd}&hello={Hello}&proto={Protocol}";
        using var response = await Http.GetAsync(url, cancellation).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return new List<string>();

        var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        var body = Encoding.UTF8.GetString(bytes);   // proto=6 => UTF-8

        var lines = new List<string>();
        foreach (var line in body.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (trimmed == ".") break;   // the lone-dot CDDB terminator
            lines.Add(trimmed);
        }
        return lines;
    }

    private static int StatusCode(string line)
    {
        var space = line.IndexOf(' ');
        var token = space < 0 ? line : line[..space];
        return int.TryParse(token, out var code) ? code : -1;
    }

    /// <summary>Drops the leading "NNN " status code from a line.</summary>
    private static string SkipCode(string line)
    {
        var space = line.IndexOf(' ');
        return space < 0 ? string.Empty : line[(space + 1)..];
    }

    /// <summary>A candidate line is "category discid title"; only category and discid are needed.</summary>
    private static (string Category, string DiscId)? ParseCandidate(string line)
    {
        var parts = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && parts[0].All(char.IsAsciiLetter) &&
            parts[1].Length == 8 && parts[1].All(Uri.IsHexDigit) ? (parts[0], parts[1]) : null;
    }

    /// <summary>Splits "Artist / Title" on the first separator; no separator means title only.</summary>
    private static (string? Artist, string Title) SplitCredit(string value)
    {
        var separator = value.IndexOf(" / ", StringComparison.Ordinal);
        if (separator < 0) return (null, value.Trim());

        var artist = value[..separator].Trim();
        var title = value[(separator + 3)..].Trim();
        return (string.IsNullOrEmpty(artist) ? null : artist, title);
    }

    private static string? GetField(Dictionary<string, StringBuilder> fields, string key) =>
        fields.TryGetValue(key, out var builder) ? builder.ToString() : null;
}
