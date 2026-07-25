using AuroraCDPlayer.Models;
using AuroraCDPlayer.Services;
using Xunit;

namespace AuroraCDPlayer.Tests;

public sealed class DurationFormattingTests
{
    [Theory]
    [InlineData(-1, "0:00")]
    [InlineData(0, "0:00")]
    [InlineData(59, "0:59")]
    [InlineData(60, "1:00")]
    [InlineData(3600, "1:00:00")]
    [InlineData(90061, "25:01:01")]
    public void FormatDuration_DoesNotWrapOrRenderNegativeTime(int seconds, string expected)
    {
        Assert.Equal(expected, TrackInfo.FormatDuration(TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void FormatDuration_HandlesMaximumTimeSpan()
    {
        Assert.Equal("256204778:48:05", TrackInfo.FormatDuration(TimeSpan.MaxValue));
    }
}

public sealed class CdTocTests
{
    [Fact]
    public void Constructor_CopiesOffsets()
    {
        var offsets = new[] { 0, 4_500 };

        var toc = new CdToc(1, 2, 9_000, offsets);
        offsets[0] = 123;

        Assert.Equal(0, toc.TrackOffsets[0]);
    }

    [Theory]
    [MemberData(nameof(InvalidTocs))]
    public void Constructor_RejectsInvalidDiscGeometry(
        int firstTrack,
        int lastTrack,
        int leadOut,
        int[] offsets)
    {
        Assert.ThrowsAny<ArgumentException>(
            () => new CdToc(firstTrack, lastTrack, leadOut, offsets));
    }

    public static TheoryData<int, int, int, int[]> InvalidTocs => new()
    {
        { 1, 1, 1_000, [] },
        { 0, 1, 1_000, [0, 500] },
        { 1, 100, 1_000, Enumerable.Range(0, 100).ToArray() },
        { 2, 1, 1_000, [] },
        { 1, 2, 1_000, [0] },
        { 1, 2, 1_000, [0, 0] },
        { 1, 2, 1_000, [500, 100] },
        { 1, 1, 1_000, [-1] },
        { 1, 1, 1_000, [1_000] }
    };

    [Fact]
    public void Constructor_RejectsNullOffsets()
    {
        Assert.Throws<ArgumentNullException>(() => new CdToc(1, 1, 1_000, null!));
    }
}

public sealed class MetadataTests
{
    [Fact]
    public void GnuDbDiscId_UsesTrackStartsAndLeadout()
    {
        var toc = new CdToc(1, 2, 9_000, [0, 4_500]);

        Assert.Equal("0a007802", GnuDbService.ComputeDiscId(toc));
    }

    [Fact]
    public void ExactMusicBrainzLookup_DoesNotFallBackToTrackCount()
    {
        const string json = """
            {
              "releases": [{
                "title": "Album",
                "media": [
                  {
                    "discs": [{ "id": "another-disc" }],
                    "tracks": [
                      { "position": 1, "title": "Wrong One" },
                      { "position": 2, "title": "Wrong Two" }
                    ]
                  },
                  {
                    "discs": [{ "id": "expected-disc" }],
                    "tracks": []
                  }
                ]
              }]
            }
            """;

        var result = MusicBrainzService.Parse(json, "expected-disc", 2);

        Assert.NotNull(result);
        Assert.Empty(result.Tracks);
    }

    [Fact]
    public void FuzzyMusicBrainzLookup_UsesUnambiguousTrackCountMatch()
    {
        const string json = """
            {
              "releases": [{
                "title": "Album",
                "artist-credit": [{ "name": "Artist" }],
                "media": [
                  {
                    "tracks": [{ "position": 1, "title": "Wrong Count" }]
                  },
                  {
                    "tracks": [
                      { "position": 1, "title": "One" },
                      { "position": 2, "title": "Two" }
                    ]
                  }
                ]
              }]
            }
            """;

        var result = MusicBrainzService.Parse(json, string.Empty, 2);

        Assert.NotNull(result);
        Assert.Equal("One", result.Tracks[1].Title);
        Assert.Equal("Two", result.Tracks[2].Title);
    }

    [Fact]
    public void FuzzyMusicBrainzLookup_RejectsAmbiguousAlbums()
    {
        const string json = """
            {
              "releases": [
                { "title": "First Album", "media": [] },
                { "title": "Second Album", "media": [] }
              ]
            }
            """;

        Assert.Null(MusicBrainzService.Parse(json, string.Empty, 2));
    }
}
