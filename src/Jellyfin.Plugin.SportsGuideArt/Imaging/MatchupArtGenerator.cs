using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SportsGuideArt.Caching;
using Jellyfin.Plugin.SportsGuideArt.Logos;
using Jellyfin.Plugin.SportsGuideArt.Matching;

namespace Jellyfin.Plugin.SportsGuideArt.Imaging;

/// <summary>
/// Resolves both teams of a "Team A vs Team B" title and returns cached generated poster and
/// landscape images for it, drawing them once.
/// </summary>
public sealed class MatchupArtGenerator
{
    private readonly ImageCache _cache;
    private readonly TeamResolver _teams;
    private readonly MatchupImageRenderer _renderer;

    /// <summary>
    /// Initializes a new instance of the <see cref="MatchupArtGenerator"/> class.
    /// </summary>
    /// <param name="cache">Image cache.</param>
    /// <param name="teams">Team resolver.</param>
    /// <param name="renderer">Matchup renderer.</param>
    public MatchupArtGenerator(ImageCache cache, TeamResolver teams, MatchupImageRenderer renderer)
    {
        _cache = cache;
        _teams = teams;
        _renderer = renderer;
    }

    /// <summary>Gets ESPN's league logo URL for a league label, or null when ESPN has none.</summary>
    /// <param name="league">A league label such as "NHL".</param>
    /// <returns>The URL, or null.</returns>
    public static string? LeagueLogoUrl(string? league)
        => league?.Trim().ToUpperInvariant() switch
        {
            "NHL" or "NBA" or "NFL" or "MLB" or "WNBA" or "MLS" => $"https://a.espncdn.com/i/teamlogos/leagues/500/{league.Trim().ToLowerInvariant()}.png",
            _ => null
        };

    /// <summary>Generates (or reuses) matchup art for a title.</summary>
    /// <param name="title">The program or recording title.</param>
    /// <param name="hints">League hints such as the item's genres and tags.</param>
    /// <param name="normalizer">Title normalizer.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Local files by kind; empty when the title is not a matchup.</returns>
    public async Task<IReadOnlyDictionary<ArtKind, string>> GenerateAsync(
        string? title,
        IReadOnlyCollection<string> hints,
        TitleNormalizer normalizer,
        CancellationToken cancellationToken)
    {
        if (!normalizer.TryParseMatchup(title, out var firstName, out var secondName))
        {
            return new Dictionary<ArtKind, string>();
        }

        var first = await ResolveSideAsync(firstName, hints, cancellationToken).ConfigureAwait(false);
        var second = await ResolveSideAsync(secondName, hints, cancellationToken).ConfigureAwait(false);
        var label = first.League ?? second.League ?? hints.FirstOrDefault(h => LeagueLogoUrl(h) is not null);
        string? leagueLogo = null;
        if (LeagueLogoUrl(label) is { } leagueUrl)
        {
            leagueLogo = await _cache.EnsureLocalAsync(leagueUrl, _cache.LogosDir, cancellationToken).ConfigureAwait(false);
        }

        var league = new LeagueBadge(label, leagueLogo);
        var id = ImageCache.Hash(string.Join(
            '|',
            MatchupImageRenderer.Version,
            first.Side.Name,
            first.Side.LogoPath,
            first.Side.Color,
            second.Side.Name,
            second.Side.LogoPath,
            second.Side.Color,
            league.Label,
            league.LogoPath));

        var poster = await EnsureAsync(id + ".poster.png", () => _renderer.RenderPoster(first.Side, second.Side, league), cancellationToken)
            .ConfigureAwait(false);
        var landscape = await EnsureAsync(id + ".landscape.png", () => _renderer.RenderLandscape(first.Side, second.Side, league), cancellationToken)
            .ConfigureAwait(false);

        return new Dictionary<ArtKind, string>
        {
            [ArtKind.Primary] = poster,
            [ArtKind.Thumb] = landscape,
            [ArtKind.Backdrop] = landscape
        };
    }

    private async Task<string> EnsureAsync(string fileName, Func<byte[]> render, CancellationToken cancellationToken)
    {
        var path = Path.Combine(_cache.GeneratedDir, fileName);
        if (File.Exists(path))
        {
            ImageCache.Touch(path);
            return path;
        }

        return await ImageCache.WriteAsync(_cache.GeneratedDir, fileName, render(), cancellationToken).ConfigureAwait(false);
    }

    private async Task<(MatchupSide Side, string? League)> ResolveSideAsync(string name, IReadOnlyCollection<string> hints, CancellationToken cancellationToken)
    {
        var team = await _teams.FindAsync(name, hints, cancellationToken).ConfigureAwait(false);
        if (team is null)
        {
            return (new MatchupSide(name, Abbreviate(name), null, null), null);
        }

        string? logo = null;
        if (!string.IsNullOrEmpty(team.LogoUrl))
        {
            logo = await _cache.EnsureLocalAsync(team.LogoUrl, _cache.LogosDir, cancellationToken).ConfigureAwait(false);
        }

        return (new MatchupSide(team.Name, team.Abbreviation, logo, MatchupImageRenderer.PickColor(team.Color, team.AltColor)), team.League);
    }

    private static string Abbreviate(string name)
    {
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 1
            ? string.Concat(words.Take(3).Select(w => char.ToUpperInvariant(w[0])))
            : name[..Math.Min(3, name.Length)].ToUpperInvariant();
    }
}
