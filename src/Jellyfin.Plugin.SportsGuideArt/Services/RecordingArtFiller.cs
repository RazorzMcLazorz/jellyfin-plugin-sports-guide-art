using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.SportsGuideArt.Caching;
using Jellyfin.Plugin.SportsGuideArt.Configuration;
using Jellyfin.Plugin.SportsGuideArt.Imaging;
using Jellyfin.Plugin.SportsGuideArt.Matching;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SportsGuideArt.Services;

/// <summary>Counts from one recordings pass.</summary>
/// <param name="Scanned">Recordings looked at.</param>
/// <param name="Remembered">Filled from remembered guide art.</param>
/// <param name="Generated">Filled with a generated matchup image.</param>
/// <param name="Failed">Recordings that could not be filled.</param>
public sealed record RecordingFillReport(int Scanned, int Remembered, int Generated, int Failed);

/// <summary>
/// Gives Live TV recordings that have no poster the art their game had in the guide, or a
/// generated matchup image. Images are saved onto the recording itself, so they outlive the cache.
/// </summary>
public sealed class RecordingArtFiller : IDisposable
{
    private static readonly ArtKind[] Kinds = [ArtKind.Primary, ArtKind.Thumb, ArtKind.Backdrop];

    private readonly ILibraryManager _libraryManager;
    private readonly IRecordingsManager _recordingsManager;
    private readonly IProviderManager _providerManager;
    private readonly ArtIndex _index;
    private readonly MatchupArtGenerator _generator;
    private readonly ILogger<RecordingArtFiller> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="RecordingArtFiller"/> class.
    /// </summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="recordingsManager">Recordings manager.</param>
    /// <param name="providerManager">Provider manager, used to save images onto items.</param>
    /// <param name="index">Art index.</param>
    /// <param name="generator">Matchup art generator.</param>
    /// <param name="logger">Logger.</param>
    public RecordingArtFiller(
        ILibraryManager libraryManager,
        IRecordingsManager recordingsManager,
        IProviderManager providerManager,
        ArtIndex index,
        MatchupArtGenerator generator,
        ILogger<RecordingArtFiller> logger)
    {
        _libraryManager = libraryManager;
        _recordingsManager = recordingsManager;
        _providerManager = providerManager;
        _index = index;
        _generator = generator;
        _logger = logger;
    }

    /// <summary>Gets the folders Live TV records into.</summary>
    /// <returns>Absolute folder paths.</returns>
    public IReadOnlyList<string> RecordingFolders()
    {
        try
        {
            return _recordingsManager.GetRecordingFolders()
                .SelectMany(f => f.Locations ?? [])
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not read the recording folders");
            return [];
        }
    }

    /// <summary>Gets whether an item is a video inside one of the recording folders.</summary>
    /// <param name="item">The item.</param>
    /// <param name="folders">The recording folders.</param>
    /// <returns>True for a recording.</returns>
    public static bool IsRecording(BaseItem item, IReadOnlyList<string> folders)
        => item is Video { IsFolder: false } && folders.Any(f => ImageCache.IsIn(item.Path, f));

    /// <summary>Fills every recording that has no poster.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The run's counts.</returns>
    public async Task<RecordingFillReport> RunAsync(CancellationToken cancellationToken)
    {
        var folders = RecordingFolders();
        if (Plugin.Instance?.Configuration.FillRecordings == false || folders.Count == 0)
        {
            return new RecordingFillReport(0, 0, 0, 0);
        }

        var recordings = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.Video],
            IsFolder = false,
            Recursive = true,
            DtoOptions = new DtoOptions(true)
        }).Where(i => IsRecording(i, folders)).ToList();

        int remembered = 0, generated = 0, failed = 0;
        foreach (var recording in recordings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (await FillAsync(recording, cancellationToken).ConfigureAwait(false))
            {
                case MatchSource.Remembered: remembered++; break;
                case MatchSource.Generated: generated++; break;
                case null when !HasPoster(recording): failed++; break;
            }
        }

        var report = new RecordingFillReport(recordings.Count, remembered, generated, failed);
        _logger.LogInformation(
            "Sports Guide Art: scanned {Scanned} recordings; filled {Remembered} from remembered art, {Generated} generated; {Failed} left without art",
            report.Scanned,
            report.Remembered,
            report.Generated,
            report.Failed);
        return report;
    }

    /// <summary>Fills one recording if it has no poster.</summary>
    /// <param name="recording">The recording.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Where the art came from, or null when nothing was done.</returns>
    public async Task<MatchSource?> FillAsync(BaseItem recording, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (!config.FillRecordings || HasPoster(recording))
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (HasPoster(recording))
            {
                return null;
            }

            var normalizer = new TitleNormalizer(config.TitlePrefixes ?? [], config.StripTrailingBrackets);
            var titles = Titles(recording).ToList();

            MatchSource? source = null;
            IReadOnlyDictionary<ArtKind, string>? files = null;
            if (config.UseRememberedArt)
            {
                files = titles.Select(t => _index.Get(normalizer.Key(t))).FirstOrDefault(f => f is not null && f.ContainsKey(ArtKind.Primary));
                source = files is null ? null : MatchSource.Remembered;
            }

            if (files is null && config.GenerateMatchupImages)
            {
                var hints = (recording.Genres ?? []).Concat(recording.Tags ?? []).Where(h => !string.IsNullOrWhiteSpace(h)).ToList();
                foreach (var title in titles)
                {
                    var made = await _generator.GenerateAsync(title, hints, normalizer, cancellationToken).ConfigureAwait(false);
                    if (made.ContainsKey(ArtKind.Primary))
                    {
                        files = made;
                        source = MatchSource.Generated;
                        break;
                    }
                }
            }

            if (files is null)
            {
                return null;
            }

            await SaveAsync(recording, files, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Sports Guide Art: gave recording {Name} {Source} art", recording.Name, source == MatchSource.Remembered ? "remembered" : "generated");
            return source;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not fill art for recording {Name}", recording.Name);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task SaveAsync(BaseItem recording, IReadOnlyDictionary<ArtKind, string> files, CancellationToken cancellationToken)
    {
        foreach (var kind in Kinds)
        {
            var type = ToImageType(kind);
            if (!files.TryGetValue(kind, out var file)
                || (kind == ArtKind.Primary ? HasPoster(recording) : HasImage(recording, type)))
            {
                continue;
            }

            var stream = File.OpenRead(file);
            await using (stream.ConfigureAwait(false))
            {
                await _providerManager.SaveImage(recording, stream, MimeType(file), type, null, cancellationToken).ConfigureAwait(false);
            }
        }

        await recording.UpdateToRepositoryAsync(ItemUpdateType.ImageUpdate, cancellationToken).ConfigureAwait(false);
    }

    private static IEnumerable<string> Titles(BaseItem recording)
    {
        if (!string.IsNullOrWhiteSpace(recording.Name))
        {
            yield return recording.Name;
        }

        if (recording is Episode { SeriesName: { } series } && !string.IsNullOrWhiteSpace(series))
        {
            yield return series;
        }
    }

    /// <summary>
    /// Gets whether a recording has a real poster. A landscape primary image is a frame grabbed
    /// from the video (Jellyfin's screen grabber), not a poster, so it does not count.
    /// </summary>
    /// <param name="item">The recording.</param>
    /// <returns>True when a portrait (or unmeasured) primary image exists.</returns>
    internal static bool HasPoster(BaseItem item)
        => item.GetImages(ImageType.Primary).Any(i => Exists(i) && !IsFrameGrab(i));

    /// <summary>Gets whether a primary image looks like a video frame rather than a poster.</summary>
    /// <param name="image">The image.</param>
    /// <returns>True for a landscape image with known size.</returns>
    internal static bool IsFrameGrab(ItemImageInfo image)
        => image.Width > 0 && image.Height > 0 && image.Width > image.Height;

    private static bool HasImage(BaseItem item, ImageType type) => item.GetImages(type).Any(Exists);

    private static bool Exists(ItemImageInfo image)
        => !string.IsNullOrEmpty(image.Path) && (!image.IsLocalFile || File.Exists(image.Path));

    private static string MimeType(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        _ => "image/png"
    };

    private static ImageType ToImageType(ArtKind kind) => kind switch
    {
        ArtKind.Thumb => ImageType.Thumb,
        ArtKind.Backdrop => ImageType.Backdrop,
        _ => ImageType.Primary
    };

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();
}
