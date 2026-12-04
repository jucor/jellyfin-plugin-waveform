using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Waveform;

/// <summary>
/// Deletes a track's waveform when the track leaves the library.
/// </summary>
public sealed class WaveformCleanup : IHostedService
{
    private readonly ILibraryManager _libraryManager;
    private readonly WaveformStore _store;
    private readonly ILogger<WaveformCleanup> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="WaveformCleanup"/> class.
    /// </summary>
    /// <param name="libraryManager">Reports removed items.</param>
    /// <param name="store">The computed waveforms.</param>
    /// <param name="logger">Where a failed deletion is reported.</param>
    public WaveformCleanup(ILibraryManager libraryManager, WaveformStore store, ILogger<WaveformCleanup> logger)
    {
        _libraryManager = libraryManager;
        _store = store;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemRemoved += OnItemRemoved;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemRemoved -= OnItemRemoved;
        return Task.CompletedTask;
    }

    private void OnItemRemoved(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            _store.Delete(e.Item.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            _logger.LogWarning(ex, "Could not delete the waveform of removed item {ItemId}", e.Item.Id);
        }
    }
}
