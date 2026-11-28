using Jellyfin.Plugin.SportsGuideArt.Caching;
using Jellyfin.Plugin.SportsGuideArt.Imaging;
using Jellyfin.Plugin.SportsGuideArt.Logos;
using SkiaSharp;
using Xunit;

namespace Jellyfin.Plugin.SportsGuideArt.Tests;

public class TeamNameTests
{
    private const string EspnJson = """
    {"sports":[{"leagues":[{"abbreviation":"NHL","teams":[
      {"team":{"displayName":"Anaheim Ducks","shortDisplayName":"Ducks","name":"Ducks","location":"Anaheim","abbreviation":"ANA","color":"fc4c02","alternateColor":"000000","logos":[{"href":"https://a.espncdn.com/i/teamlogos/nhl/500/ana.png"}]}},
      {"team":{"displayName":"Utah Mammoth","shortDisplayName":"Mammoth","name":"Mammoth","location":"Utah","abbreviation":"UTA","color":"71afe5","logos":[{"href":"https://a.espncdn.com/i/teamlogos/nhl/500/utah.png"}]}},
      {"team":{"displayName":"New York Rangers","shortDisplayName":"Rangers","name":"Rangers","location":"New York","abbreviation":"NYR","logos":[]}},
      {"team":{"displayName":"New York Islanders","shortDisplayName":"Islanders","name":"Islanders","location":"New York","abbreviation":"NYI","logos":[]}}
    ]}]}]}
    """;

    private static readonly IReadOnlyList<EspnTeamLookup.EspnTeam> Teams = EspnTeamLookup.Parse(EspnJson, "hockey/nhl");

    private static EspnTeamLookup.EspnTeam? Pick(string name) => TeamNames.Pick(
        name,
        Teams,
        t => [t.DisplayName, t.Location + " " + t.Name],
        t => [t.ShortDisplayName, t.Name, t.Location, t.Abbreviation]);

    [Fact]
    public void Parses_espn_teams()
    {
        Assert.Equal(4, Teams.Count);
        Assert.Equal("https://a.espncdn.com/i/teamlogos/nhl/500/ana.png", Teams[0].LogoUrl);
        Assert.Equal("NHL", Teams[0].League);
    }

    [Theory]
    [InlineData("Anaheim Ducks", "ANA")]
    [InlineData("anaheim ducks", "ANA")]
    [InlineData("Ducks", "ANA")]
    [InlineData("Utah", "UTA")]
    [InlineData("NYR", "NYR")]
    public void Picks_by_full_or_unique_short_name(string name, string abbreviation)
    {
        Assert.Equal(abbreviation, Pick(name)?.Abbreviation);
    }

    [Fact]
    public void Ambiguous_short_name_is_not_guessed()
    {
        Assert.Null(Pick("New York"));
    }

    [Fact]
    public void Parses_thesportsdb_teams()
    {
        const string json = """{"teams":[{"strTeam":"Anaheim Ducks","strTeamShort":"ANA","strBadge":"https://r2.thesportsdb.com/badge.png","strColour1":"#cf4520","strLeague":"NHL"}]}""";
        var team = Assert.Single(TheSportsDbTeamLookup.Parse(json));
        Assert.Equal("cf4520", team.Color1);
        Assert.Equal("https://r2.thesportsdb.com/badge.png", team.Badge);
        Assert.Empty(TheSportsDbTeamLookup.Parse("""{"teams":null}"""));
    }
}

public class ImageTests
{
    [Fact]
    public void Detects_image_types()
    {
        Assert.Equal(".png", ImageCache.DetectExtension([0x89, 0x50, 0x4E, 0x47, 0, 0, 0, 0, 0, 0, 0, 0]));
        Assert.Equal(".jpg", ImageCache.DetectExtension([0xFF, 0xD8, 0xFF, 0, 0, 0, 0, 0, 0, 0, 0, 0]));
        Assert.Null(ImageCache.DetectExtension("<html></html>"u8));
    }

    [Theory]
    [InlineData("000000", "71afe5", "71afe5")]
    [InlineData("fc4c02", "000000", "fc4c02")]
    [InlineData("ffffff", null, "ffffff")]
    [InlineData(null, "123456", "123456")]
    public void Picks_a_usable_team_color(string? color, string? alt, string? expected)
    {
        Assert.Equal(expected, MatchupImageRenderer.PickColor(color, alt));
    }

    [Fact]
    public void Path_containment_is_folder_aware()
    {
        Assert.True(ImageCache.IsIn("/data/sga/generated/a.png", "/data/sga/generated"));
        Assert.False(ImageCache.IsIn("/data/sga/generated-old/a.png", "/data/sga/generated"));
        Assert.False(ImageCache.IsIn(null, "/data/sga"));
    }

    [Fact]
    public void Renders_poster_and_landscape_with_and_without_logos()
    {
        var dir = Directory.CreateTempSubdirectory("sga-test").FullName;
        var logo = Path.Combine(dir, "logo.png");
        using (var bitmap = new SKBitmap(64, 64))
        {
            bitmap.Erase(SKColors.Orange);
            using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(logo, data.ToArray());
        }

        var renderer = new MatchupImageRenderer();
        var first = new MatchupSide("Anaheim Ducks", "ANA", logo, "fc4c02");
        var second = new MatchupSide("Utah Mammoth", "UTA", null, null);
        var league = new LeagueBadge("NHL", null);

        using var poster = SKBitmap.Decode(renderer.RenderPoster(first, second, league));
        using var landscape = SKBitmap.Decode(renderer.RenderLandscape(first, second, new LeagueBadge(null, logo)));

        Assert.Equal((1000, 1500), (poster.Width, poster.Height));
        Assert.Equal((1920, 1080), (landscape.Width, landscape.Height));

        // The logo tile is white and the first team's half is a muted orange.
        Assert.Equal(SKColors.White, poster.GetPixel(500, 200));
        var half = poster.GetPixel(40, 300);
        Assert.True(half.Red > half.Blue + 60, $"expected an orange half, got {half}");

        var outDir = Environment.GetEnvironmentVariable("SGA_RENDER_OUT");
        if (!string.IsNullOrEmpty(outDir))
        {
            var espnLogos = Environment.GetEnvironmentVariable("SGA_RENDER_LOGOS");
            if (!string.IsNullOrEmpty(espnLogos))
            {
                first = first with { LogoPath = Path.Combine(espnLogos, "ana.png") };
                second = new MatchupSide("Utah Mammoth", "UTA", Path.Combine(espnLogos, "utah.png"), "7ab2e1");
                league = new LeagueBadge("NHL", Path.Combine(espnLogos, "nhl.png"));
            }

            File.WriteAllBytes(Path.Combine(outDir, "poster.png"), renderer.RenderPoster(first, second, league));
            File.WriteAllBytes(Path.Combine(outDir, "landscape.png"), renderer.RenderLandscape(first, second, league));
        }
    }
}

public class RecordingTests
{
    private static readonly IReadOnlyList<string> Folders = ["/config/data/livetv/recordings"];

    [Fact]
    public void Recognizes_videos_inside_the_recording_folders()
    {
        var recording = new MediaBrowser.Controller.Entities.Movies.Movie
        {
            Path = "/config/data/livetv/recordings/Anaheim Ducks vs Utah Mammoth/Anaheim Ducks vs Utah Mammoth 2026_11_21_18_00_00.ts"
        };
        var movie = new MediaBrowser.Controller.Entities.Movies.Movie { Path = "/media/Movies/Heat (1995)/Heat.mkv" };
        var lookalike = new MediaBrowser.Controller.Entities.Movies.Movie { Path = "/config/data/livetv/recordings-old/a.ts" };

        Assert.True(Jellyfin.Plugin.SportsGuideArt.Services.RecordingArtFiller.IsRecording(recording, Folders));
        Assert.False(Jellyfin.Plugin.SportsGuideArt.Services.RecordingArtFiller.IsRecording(movie, Folders));
        Assert.False(Jellyfin.Plugin.SportsGuideArt.Services.RecordingArtFiller.IsRecording(lookalike, Folders));
    }

    [Theory]
    [InlineData(640, 360, true)]
    [InlineData(1000, 1500, false)]
    [InlineData(0, 0, false)]
    public void Landscape_primary_images_are_frame_grabs(int width, int height, bool frameGrab)
    {
        var image = new MediaBrowser.Controller.Entities.ItemImageInfo { Path = "/x/poster.jpg", Width = width, Height = height };
        Assert.Equal(frameGrab, Jellyfin.Plugin.SportsGuideArt.Services.RecordingArtFiller.IsFrameGrab(image));
    }

    [Theory]
    [InlineData("NHL", "https://a.espncdn.com/i/teamlogos/leagues/500/nhl.png")]
    [InlineData(" mls ", "https://a.espncdn.com/i/teamlogos/leagues/500/mls.png")]
    [InlineData("NCAAF", null)]
    [InlineData(null, null)]
    public void Maps_leagues_to_espn_logos(string? league, string? expected)
    {
        Assert.Equal(expected, MatchupArtGenerator.LeagueLogoUrl(league));
    }
}
