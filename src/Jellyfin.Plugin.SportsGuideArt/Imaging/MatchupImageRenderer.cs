using System;
using System.Globalization;
using System.IO;
using SkiaSharp;

namespace Jellyfin.Plugin.SportsGuideArt.Imaging;

/// <summary>One side of a matchup image.</summary>
/// <param name="Name">The team's display name.</param>
/// <param name="Abbreviation">Short code shown in the tile when there is no logo.</param>
/// <param name="LogoPath">A cached local logo file, if any.</param>
/// <param name="Color">Hex color without '#', if known.</param>
public sealed record MatchupSide(string Name, string Abbreviation, string? LogoPath, string? Color);

/// <summary>The league badge shown between the teams.</summary>
/// <param name="Label">The league label, e.g. "NHL", drawn when there is no logo.</param>
/// <param name="LogoPath">A cached local league logo file, if any.</param>
public sealed record LeagueBadge(string? Label, string? LogoPath);

/// <summary>
/// Draws "Team A vs Team B" artwork with SkiaSharp in the style common to IPTV sports guides:
/// two team-colored halves split on a diagonal, logos on white rounded tiles, a league tile
/// and condensed team names.
/// </summary>
public sealed class MatchupImageRenderer
{
    /// <summary>Bump when the drawing changes so cached images are redrawn.</summary>
    public const int Version = 4;

    /// <summary>Poster size (2:3).</summary>
    public const int PosterWidth = 1000;

    /// <summary>Poster height.</summary>
    public const int PosterHeight = 1500;

    /// <summary>Landscape size (16:9).</summary>
    public const int LandscapeWidth = 1920;

    /// <summary>Landscape height.</summary>
    public const int LandscapeHeight = 1080;

    private static readonly SKSamplingOptions Sampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);
    private static readonly SKColor DarkText = new(17, 17, 17);
    private static readonly Lazy<SKTypeface> Display = new(LoadDisplayFont);

    /// <summary>Renders a portrait poster (2:3).</summary>
    /// <param name="first">The first team (top).</param>
    /// <param name="second">The second team (bottom).</param>
    /// <param name="league">The league badge.</param>
    /// <returns>PNG bytes.</returns>
    public byte[] RenderPoster(MatchupSide first, MatchupSide second, LeagueBadge league)
        => Render(PosterWidth, PosterHeight, portrait: true, first, second, league);

    /// <summary>Renders a landscape thumbnail/backdrop (16:9).</summary>
    /// <param name="first">The first team (left).</param>
    /// <param name="second">The second team (right).</param>
    /// <param name="league">The league badge.</param>
    /// <returns>PNG bytes.</returns>
    public byte[] RenderLandscape(MatchupSide first, MatchupSide second, LeagueBadge league)
        => Render(LandscapeWidth, LandscapeHeight, portrait: false, first, second, league);

    private static byte[] Render(int width, int height, bool portrait, MatchupSide first, MatchupSide second, LeagueBadge league)
    {
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var canvas = surface.Canvas;
        canvas.Clear(new SKColor(40, 44, 52));

        var baseA = Mute(ParseColor(first.Color, new SKColor(60, 90, 160)));
        var baseB = Mute(ParseColor(second.Color, new SKColor(170, 60, 60)));

        // Two team-colored halves split on a diagonal, each with a light-to-dark gradient.
        using (var pathA = new SKPath())
        using (var pathB = new SKPath())
        {
            if (portrait)
            {
                pathA.MoveTo(0, 0);
                pathA.LineTo(width, 0);
                pathA.LineTo(width, height * 0.467f);
                pathA.LineTo(0, height * 0.533f);
                pathA.Close();
                pathB.MoveTo(0, height * 0.533f);
                pathB.LineTo(width, height * 0.467f);
                pathB.LineTo(width, height);
                pathB.LineTo(0, height);
                pathB.Close();
            }
            else
            {
                pathA.MoveTo(0, 0);
                pathA.LineTo(width * 0.555f, 0);
                pathA.LineTo(width * 0.443f, height);
                pathA.LineTo(0, height);
                pathA.Close();
                pathB.MoveTo(width * 0.555f, 0);
                pathB.LineTo(width, 0);
                pathB.LineTo(width, height);
                pathB.LineTo(width * 0.443f, height);
                pathB.Close();
            }

            using var fillA = new SKPaint { IsAntialias = true, Shader = Gradient(baseA, width, height) };
            using var fillB = new SKPaint { IsAntialias = true, Shader = Gradient(baseB, width, height) };
            canvas.DrawPath(pathA, fillA);
            canvas.DrawPath(pathB, fillB);
        }

        if (portrait)
        {
            var tile = width * 0.37f;
            var nameSize = height * 0.05f;
            DrawName(canvas, first, baseA, width / 2f, height * 0.063f, nameSize, width * 0.9f);
            DrawLogoTile(canvas, SKRect.Create((width - tile) / 2f, height * 0.113f, tile, tile), first);
            DrawLeagueTile(canvas, SKRect.Create(width * 0.33f, height * 0.41f, width * 0.34f, height * 0.18f), league);
            DrawLogoTile(canvas, SKRect.Create((width - tile) / 2f, height * 0.64f, tile, tile), second);
            DrawName(canvas, second, baseB, width / 2f, height * 0.937f, nameSize, width * 0.9f);
        }
        else
        {
            var tile = height * 0.389f;
            var nameSize = height * 0.088f;
            DrawLeagueTile(canvas, SKRect.Create(width * 0.396f, height * 0.037f, width * 0.208f, height * 0.287f), league);
            DrawLogoTile(canvas, SKRect.Create((width * 0.3125f) - (tile / 2f), height * 0.361f, tile, tile), first);
            DrawLogoTile(canvas, SKRect.Create((width * 0.6875f) - (tile / 2f), height * 0.361f, tile, tile), second);
            DrawName(canvas, first, baseA, width * 0.3125f, height * 0.838f, nameSize, width * 0.42f);
            DrawName(canvas, second, baseB, width * 0.6875f, height * 0.838f, nameSize, width * 0.42f);
        }

        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 90);
        return data.ToArray();
    }

    private static SKShader Gradient(SKColor color, int width, int height)
        => SKShader.CreateLinearGradient(
            new SKPoint(0, 0),
            new SKPoint(width, height),
            [Mix(color, SKColors.White, 0.12f), Mix(color, SKColors.Black, 0.2f)],
            SKShaderTileMode.Clamp);

    private static void DrawTile(SKCanvas canvas, SKRect rect)
    {
        var radius = Math.Min(rect.Width, rect.Height) * 0.2f;
        using var shadow = new SKPaint { IsAntialias = true, Color = new SKColor(0, 0, 0, 70) };
        var shadowRect = rect;
        shadowRect.Offset(0, Math.Min(rect.Width, rect.Height) * 0.035f);
        canvas.DrawRoundRect(shadowRect, radius, radius, shadow);

        using var fill = new SKPaint { IsAntialias = true, Color = SKColors.White };
        canvas.DrawRoundRect(rect, radius, radius, fill);
    }

    private static void DrawLogoTile(SKCanvas canvas, SKRect rect, MatchupSide side)
    {
        DrawTile(canvas, rect);
        using var logo = LoadImage(side.LogoPath);
        if (logo is not null)
        {
            DrawFitted(canvas, logo, rect, 0.62f);
        }
        else
        {
            DrawText(canvas, side.Abbreviation.ToUpperInvariant(), rect.MidX, rect.MidY, rect.Height * 0.4f, rect.Width * 0.8f, DarkText, shadow: false);
        }
    }

    private static void DrawLeagueTile(SKCanvas canvas, SKRect rect, LeagueBadge league)
    {
        using var logo = LoadImage(league.LogoPath);
        if (logo is null && string.IsNullOrWhiteSpace(league.Label))
        {
            return;
        }

        DrawTile(canvas, rect);
        if (logo is not null)
        {
            DrawFitted(canvas, logo, rect, 0.75f);
        }
        else
        {
            DrawText(canvas, league.Label!.ToUpperInvariant(), rect.MidX, rect.MidY, rect.Height * 0.45f, rect.Width * 0.85f, DarkText, shadow: false);
        }
    }

    private static void DrawFitted(SKCanvas canvas, SKImage image, SKRect box, float fraction)
    {
        var max = Math.Min(box.Width, box.Height) * fraction;
        var scale = Math.Min(max / image.Width, max / image.Height);
        var w = image.Width * scale;
        var h = image.Height * scale;
        canvas.DrawImage(image, SKRect.Create(box.MidX - (w / 2f), box.MidY - (h / 2f), w, h), Sampling);
    }

    private static void DrawName(SKCanvas canvas, MatchupSide side, SKColor background, float x, float y, float size, float maxWidth)
    {
        var light = Luminance(background) > 0.55;
        DrawText(canvas, side.Name.ToUpperInvariant(), x, y, size, maxWidth, light ? DarkText : SKColors.White, shadow: !light);
    }

    private static void DrawText(SKCanvas canvas, string text, float x, float y, float size, float maxWidth, SKColor color, bool shadow)
    {
        using var font = new SKFont(Display.Value, size) { Subpixel = true, Edging = SKFontEdging.Antialias, Embolden = true };

        var measured = font.MeasureText(text);
        if (measured > maxWidth)
        {
            font.Size = size * maxWidth / measured;
        }

        font.GetFontMetrics(out var metrics);
        var baseline = y - ((metrics.Ascent + metrics.Descent) / 2);

        if (shadow)
        {
            using var shade = new SKPaint { IsAntialias = true, Color = new SKColor(0, 0, 0, 90) };
            canvas.DrawText(text, x, baseline + (font.Size * 0.04f), SKTextAlign.Center, font, shade);
        }

        using var paint = new SKPaint { IsAntialias = true, Color = color };
        canvas.DrawText(text, x, baseline, SKTextAlign.Center, font, paint);
    }

    private static SKImage? LoadImage(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            using var data = SKData.Create(path);
            return data is null ? null : SKImage.FromEncodedData(data);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static SKTypeface LoadDisplayFont()
    {
        var assembly = typeof(MatchupImageRenderer).Assembly;
        using var stream = assembly.GetManifestResourceStream("Jellyfin.Plugin.SportsGuideArt.Imaging.Fonts.BebasNeue-Regular.ttf");
        if (stream is not null)
        {
            using var data = SKData.Create(stream);
            var typeface = data is null ? null : SKTypeface.FromData(data);
            if (typeface is not null)
            {
                return typeface;
            }
        }

        return SKTypeface.FromFamilyName(null, SKFontStyle.Bold) ?? SKTypeface.Default;
    }

    /// <summary>
    /// Picks the team color for the background: the primary color, unless it is near black or white
    /// and the alternate color has more character.
    /// </summary>
    /// <param name="color">Primary hex color.</param>
    /// <param name="altColor">Alternate hex color.</param>
    /// <returns>The chosen hex color, or null.</returns>
    public static string? PickColor(string? color, string? altColor)
    {
        static bool Flat(string? hex)
        {
            var c = ParseColor(hex, SKColors.Transparent);
            if (c == SKColors.Transparent)
            {
                return true;
            }

            var luminance = Luminance(c);
            return luminance < 0.08 || luminance > 0.92;
        }

        return Flat(color) && !Flat(altColor) ? altColor : color;
    }

    /// <summary>Gets the relative luminance (0-1) of a color.</summary>
    /// <param name="c">The color.</param>
    /// <returns>The luminance.</returns>
    internal static double Luminance(SKColor c)
        => ((0.2126 * c.Red) + (0.7152 * c.Green) + (0.0722 * c.Blue)) / 255;

    /// <summary>Softens a team color toward grey so saturated colors read as a calm background.</summary>
    /// <param name="color">The team color.</param>
    /// <returns>The muted color.</returns>
    internal static SKColor Mute(SKColor color) => Mix(color, new SKColor(170, 170, 170), 0.15f);

    private static SKColor Mix(SKColor a, SKColor b, float amount)
        => new(
            (byte)Math.Round(a.Red + ((b.Red - a.Red) * amount)),
            (byte)Math.Round(a.Green + ((b.Green - a.Green) * amount)),
            (byte)Math.Round(a.Blue + ((b.Blue - a.Blue) * amount)));

    private static SKColor ParseColor(string? hex, SKColor fallback)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return fallback;
        }

        var value = hex.Trim().TrimStart('#');
        return value.Length == 6 && uint.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb)
            ? new SKColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)
            : fallback;
    }
}
