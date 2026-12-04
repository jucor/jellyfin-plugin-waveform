using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Waveform;

/// <summary>
/// Computes the waveform and loudness of every music track that has none, or whose file changed since.
/// </summary>
public class WaveformTask : IScheduledTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly WaveformStore _store;
    private readonly PeakExtractor _extractor;
    private readonly ILocalizationManager _localization;
    private readonly ILogger<WaveformTask> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="WaveformTask"/> class.
    /// </summary>
    /// <param name="libraryManager">Lists the tracks.</param>
    /// <param name="store">The computed waveforms.</param>
    /// <param name="extractor">Runs ffmpeg on a track.</param>
    /// <param name="localization">Names the dashboard's task category.</param>
    /// <param name="logger">Where progress and skipped tracks are reported.</param>
    public WaveformTask(
        ILibraryManager libraryManager,
        WaveformStore store,
        PeakExtractor extractor,
        ILocalizationManager localization,
        ILogger<WaveformTask> logger)
    {
        _libraryManager = libraryManager;
        _store = store;
        _extractor = extractor;
        _localization = localization;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Compute audio waveforms";

    /// <inheritdoc />
    public string Key => "WaveformPeaks";

    /// <inheritdoc />
    public string Description => "Computes the waveform and loudness of each music track not analysed yet or changed since, for GET /Waveform/{itemId} and /Waveform/{itemId}/Loudness.";

    /// <inheritdoc />
    public string Category => _localization.GetLocalizedString("TasksLibraryCategory");

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var tracks = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            IsVirtualItem = false,
            Recursive = true,
        });
        var clock = Stopwatch.StartNew();
        int analysed = 0, failed = 0;
        for (var i = 0; i < tracks.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var track = tracks[i];
            try
            {
                // A track that is not a file here (no path, a stream URL, a missing file) has no stamp.
                if (FileStamp.Of(track.Path) is { } source
                    && (_store.ReadCurrent(track.Id, source) is not { } current || !_store.HasCurrentLoudness(current)))
                {
                    var envelopes = await _extractor.ExtractAsync(track.Path, _store.SampleDuration, _store.LoudnessWindowDuration, cancellationToken).ConfigureAwait(false);
                    _store.Write(track.Id, source, envelopes.Peaks, envelopes.Loudness);
                    analysed++;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // One bad file must not stop the others; it is tried again on the next run.
                failed++;
                _logger.LogWarning("No waveform for {Path}: {Error}", track.Path, e.Message);
            }

            progress.Report(100.0 * (i + 1) / tracks.Count);
        }

        // Tracks removed while the server ran without the plugin, or during this run.
        try
        {
            _store.Prune(tracks.Select(t => t.Id));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(e, "Could not delete the waveforms of removed tracks");
        }

        _logger.LogInformation(
            "Computed {Analysed} waveforms in {Seconds:F1} s, {Failed} failed, out of {Tracks} tracks",
            analysed,
            clock.Elapsed.TotalSeconds,
            failed,
            tracks.Count);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = Tunables.TaskInterval.Ticks };
    }
}
