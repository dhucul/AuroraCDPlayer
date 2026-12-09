using System.Net.Http;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AuroraCDPlayer.Services;

/// <summary>
/// Looks up disc and track titles on MusicBrainz for discs that carry no CD-Text.
/// Every failure returns null: the disc already plays, and naming it is a bonus that
/// must never hold up or break playback.
/// </summary>
public static class MusicBrainzService
{
    // MusicBrainz answers 403 without a User-Agent that identifies the application.
    private const string UserAgent = "AuroraCDPlayer/1.0.11 ( https://github.com/dhucul/AuroraCDPlayer )";

    /// <summary>Bounded so a black-holed connection cannot leave the lookup hanging.</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);

    private static readonly HttpClient Http = CreateClient();
    private static readonly SemaphoreSlim RequestGate = new(1, 1);
    private static DateTimeOffset _nextRequestUtc;

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = RequestTimeout, MaxResponseContentBufferSize = 4 * 1024 * 1024 };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return client;
    }

    private static async Task<HttpResponseMessage> GetRateLimitedAsync(string url, CancellationToken cancellation)
    {
        await RequestGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var delay = _nextRequestUtc - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, cancellation).ConfigureAwait(false);

            return await Http.GetAsync(url, cancellation).ConfigureAwait(false);
        }
        finally
        {
            _nextRequestUtc = DateTimeOffset.UtcNow.AddSeconds(1);
            RequestGate.Release();
        }
    }

    /// <summary>
    /// The MusicBrainz disc id: SHA-1 over the first and last track numbers and 100 frame
    /// offsets as uppercase hex, then base64 with +/= swapped for ._- so it survives a URL.
    /// Offset 0 is the lead-out; 1-99 are the tracks, zero-filled beyond the last.
    /// </summary>
    public static string ComputeDiscId(CdToc toc)
    {
        const int offsetCount = 99;
        const int lbaToFrameOffset = 150;   // the 2-second pre-gap the offsets are measured from

        var input = new StringBuilder(804);
        input.Append($"{toc.FirstTrack:X2}");
        input.Append($"{toc.LastTrack:X2}");
        input.Append($"{toc.LeadOutOffset + lbaToFrameOffset:X8}");
        for (var track = 1; track <= offsetCount; track++)
        {
            // Indexed by track number, not by position in the list: offsets outside
            // [FirstTrack, LastTrack] stay zero. Red Book starts audio CDs at track 1, so
            // the two only differ on a disc that should not exist - but keying off the
            // list would hash the wrong slots if one ever did.
            var offset = track - toc.FirstTrack;
            input.Append(offset >= 0 && offset < toc.TrackOffsets.Count
                ? $"{toc.TrackOffsets[offset] + lbaToFrameOffset:X8}"
                : "00000000");
        }

        var hash = SHA1.HashData(Encoding.ASCII.GetBytes(input.ToString()));
        return Convert.ToBase64String(hash).Replace('+', '.').Replace('/', '_').Replace('=', '-');
    }

    /// <summary>
    /// Returns null when offline, when the disc is unknown, or on any error - all of which
    /// are ordinary outcomes here, not faults worth reporting as such.
    /// </summary>
    public static Task<AlbumMetadata?> LookupAsync(CdToc toc) => LookupAsync(toc, CancellationToken.None);

    internal static async Task<AlbumMetadata?> LookupAsync(CdToc toc, CancellationToken cancellation)
    {
        try
        {
            // Inside the try, not before it: the disc id is computed from caller-supplied
            // geometry, and this runs unawaited behind an already-playing disc. Anything
            // thrown out of here is never observed by anyone, so the null-on-anything
            // contract this class documents has to cover the whole method body.
            var discId = ComputeDiscId(toc);
            var url = $"https://musicbrainz.org/ws/2/discid/{discId}?fmt=json&inc=artist-credits+recordings";

            // A cheap gate so an obviously disconnected machine never waits on DNS. It
            // only proves an adapter is up, so the timeout is what bounds the real wait.
            if (!NetworkInterface.GetIsNetworkAvailable()) return null;

            using var response = await GetRateLimitedAsync(url, cancellation).ConfigureAwait(false);
            // 404 is the normal answer for a disc nobody has submitted.
            if (!response.IsSuccessStatusCode) return null;

            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            return Parse(body, discId, toc.TrackOffsets.Count);
        }
        catch (Exception ex) when (ex is HttpRequestException      // no route, DNS, TLS
                                      or TaskCanceledException     // the timeout elapsed
                                      or NetworkInformationException
                                      or JsonException             // a portal's login page
                                      or InvalidOperationException // JSON of an unexpected shape
                                      or FormatException           // a number that is not one
                                      or KeyNotFoundException
                                      or ArgumentException         // a TOC that is not one
                                      or NullReferenceException)
        {
            // Caller-visible failure is always just "no titles". The list is wide because
            // this runs unawaited: anything not caught here is never observed by anyone,
            // and JsonElement reports a wrong *shape* as InvalidOperationException rather
            // than as JsonException.
            return null;
        }
    }

    /// <summary>
    /// A tolerant fallback for when the exact disc id is not on file: MusicBrainz matches the
    /// raw table of contents instead, which finds the same disc pressed slightly differently.
    /// The medium is then chosen by track count, since these releases do not carry our disc id.
    /// Same null-on-anything contract as <see cref="LookupAsync"/>.
    /// </summary>
    public static Task<AlbumMetadata?> LookupFuzzyAsync(CdToc toc) => LookupFuzzyAsync(toc, CancellationToken.None);

    internal static async Task<AlbumMetadata?> LookupFuzzyAsync(CdToc toc, CancellationToken cancellation)
    {
        const int lbaToFrameOffset = 150;   // the same 2-second pre-gap ComputeDiscId measures from

        try
        {
            // Built inside the try for the same reason as LookupAsync: this runs unawaited,
            // so a throw here would be an unobserved exception rather than a "no titles".
            // toc = firstTrack lastTrack leadout track1 track2 ... (all in sectors), joined with
            // the '+' MusicBrainz reads as a separator - the disc-id offsets without the hash.
            var sectors = new StringBuilder();
            sectors.Append(toc.FirstTrack).Append('+').Append(toc.LastTrack);
            sectors.Append('+').Append(toc.LeadOutOffset + lbaToFrameOffset);
            foreach (var offset in toc.TrackOffsets)
                sectors.Append('+').Append(offset + lbaToFrameOffset);

            var url = $"https://musicbrainz.org/ws/2/discid/-?toc={sectors}&fmt=json&inc=artist-credits+recordings";

            if (!NetworkInterface.GetIsNetworkAvailable()) return null;

            using var response = await GetRateLimitedAsync(url, cancellation).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            // No disc id to match a medium on, so Parse selects it by track count.
            return Parse(body, string.Empty, toc.TrackOffsets.Count);
        }
        catch (Exception ex) when (ex is HttpRequestException
                                      or TaskCanceledException
                                      or NetworkInformationException
                                      or JsonException
                                      or InvalidOperationException
                                      or FormatException
                                      or KeyNotFoundException
                                      or ArgumentException
                                      or NullReferenceException)
        {
            return null;
        }
    }

    internal static AlbumMetadata? Parse(string body, string discId, int expectedTrackCount)
    {
        using var json = JsonDocument.Parse(body);
        if (!json.RootElement.TryGetProperty("releases", out var releases) ||
            releases.GetArrayLength() == 0)
            return null;

        // A fuzzy TOC lookup carries no disc id to match on. If the releases it returned
        // disagree on what the album even is, it has not identified the disc - it has just
        // listed everything with the same track count (25 unrelated albums, in one observed
        // case). Naming the disc from a pile like that is a coin toss, so an ambiguous fuzzy
        // result is treated as "not found". A genuine same-disc-different-pressing hit returns
        // pressings of one album, all sharing a title, and still passes.
        if (discId.Length == 0)
        {
            var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var candidate in releases.EnumerateArray())
            {
                var title = GetString(candidate, "title");
                if (string.IsNullOrWhiteSpace(title)) return null;
                identities.Add($"{title}\u001F{GetArtistCredit(candidate) ?? string.Empty}");
            }
            if (identities.Count != 1) return null;
        }

        var release = releases[0];
        var album = GetString(release, "title");
        var artist = GetArtistCredit(release);

        var tracks = new Dictionary<int, AlbumTrack>();
        if (release.TryGetProperty("media", out var media))
        {
            foreach (var medium in media.EnumerateArray())
            {
                // A release can span several discs; take the one this disc actually is.
                if (discId.Length == 0 || !MediumMatchesDisc(medium, discId)) continue;
                ReadTracks(medium, tracks);
                break;
            }

            // A title match identifies a release, not a particular disc in that release.
            if (tracks.Count == 0 && discId.Length == 0)
            {
                var candidates = media.EnumerateArray()
                    .Where(medium => MediumTrackCount(medium) == expectedTrackCount).ToArray();
                if (candidates.Length != 1) return null;
                ReadTracks(candidates[0], tracks);
            }

            // Only an omitted disc list permits this fallback; an explicit mismatch does not.
            if (tracks.Count == 0 && discId.Length > 0 && media.GetArrayLength() == 1 &&
                !media[0].TryGetProperty("discs", out _) &&
                MediumTrackCount(media[0]) == expectedTrackCount)
                ReadTracks(media[0], tracks);
        }

        if (album is null && artist is null && tracks.Count == 0) return null;
        return new AlbumMetadata(album, artist, tracks);
    }

    private static bool MediumMatchesDisc(JsonElement medium, string discId) =>
        medium.TryGetProperty("discs", out var discs) &&
        discs.EnumerateArray().Any(disc => GetString(disc, "id") == discId);

    private static int MediumTrackCount(JsonElement medium) =>
        medium.TryGetProperty("tracks", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.GetArrayLength()
            : -1;

    private static void ReadTracks(JsonElement medium, Dictionary<int, AlbumTrack> tracks)
    {
        if (!medium.TryGetProperty("tracks", out var list)) return;
        foreach (var track in list.EnumerateArray())
        {
            if (!track.TryGetProperty("position", out var position) ||
                position.ValueKind != JsonValueKind.Number || !position.TryGetInt32(out var number) || number is < 1 or > 99)
                continue;

            var title = GetString(track, "title");
            if (string.IsNullOrWhiteSpace(title)) continue;
            tracks[number] = new AlbumTrack(title, GetArtistCredit(track));
        }
    }

    /// <summary>Joins the credit as printed ("A feat. B"), which is what a listener expects.</summary>
    private static string? GetArtistCredit(JsonElement element)
    {
        if (!element.TryGetProperty("artist-credit", out var credits) ||
            credits.ValueKind != JsonValueKind.Array || credits.GetArrayLength() == 0)
            return null;

        var builder = new StringBuilder();
        foreach (var credit in credits.EnumerateArray())
        {
            builder.Append(GetString(credit, "name"));
            builder.Append(GetString(credit, "joinphrase"));
        }

        var text = builder.ToString().Trim();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

public sealed record AlbumMetadata(
    string? Album,
    string? Artist,
    IReadOnlyDictionary<int, AlbumTrack> Tracks);

public sealed record AlbumTrack(string Title, string? Artist);
