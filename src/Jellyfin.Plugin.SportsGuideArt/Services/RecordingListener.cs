using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SportsGuideArt.Services;

/// <summary>
/// Fills a new recording's art shortly after it is added to the library. The delay lets
/// Jellyfin save any art the recording brought from the guide first.
/// </summary>
public sealed class RecordingListener : IHostedService, IDisposable
{
    /// <summary>How long to wait after a recording appears before filling it.</summary>
    public static readonly TimeSpan Delay = TimeSpan.FromMinutes(2);

    private readonly ILibraryManager _libraryManager;
    private readonly RecordingArtFiller _filler;
    private readonly ILogger<RecordingListener> _logger;
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="RecordingListener"/> class.
    /// </summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="filler">Recording art filler.</param>
    /// <param name="logger">Logger.</param>
    public RecordingListener(ILibraryManager libraryManager, RecordingArtFiller filler, ILogger<RecordingListener> logger)
    {
        _libraryManager = libraryManager;
        _filler = filler;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded += OnItemAdded;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded -= OnItemAdded;
        await _stopping.CancelAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose() => _stopping.Dispose();

    private void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        if (Plugin.Instance?.Configuration.FillRecordings == false
            || e.Item is null
            || !RecordingArtFiller.IsRecording(e.Item, _filler.RecordingFolders()))
        {
            return;
        }

        var id = e.Item.Id;
        _ = Task.Run(() => FillLaterAsync(id, _stopping.Token));
    }

    private async Task FillLaterAsync(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Delay, cancellationToken).ConfigureAwait(false);
            if (_libraryManager.GetItemById(id) is { } recording)
            {
                await _filler.FillAsync(recording, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not fill art for new recording {Id}", id);
        }
    }
}
