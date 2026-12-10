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
using Microsoft.Data.Sqlite;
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
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly ILocalizationManager _localization;
    private readonly ILogger<WaveformTask> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="WaveformTask"/> class.
    /// </summary>
    /// <param name="libraryManager">Lists the tracks.</param>
    /// <param name="store">The computed waveforms.</param>
    /// <param name="extractor">Runs ffmpeg on a track.</param>
    /// <param name="userManager">Lists the users, whose plays set the order.</param>
    /// <param name="userDataManager">Tells when each user last played a track.</param>
    /// <param name="localization">Names the dashboard's task category.</param>
    /// <param name="logger">Where progress and skipped tracks are reported.</param>
    public WaveformTask(
        ILibraryManager libraryManager,
        WaveformStore store,
        PeakExtractor extractor,
        IUserManager userManager,
        IUserDataManager userDataManager,
        ILocalizationManager localization,
        ILogger<WaveformTask> logger)
    {
        _libraryManager = libraryManager;
        _store = store;
        _extractor = extractor;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _localization = localization;
        _logger = logger;
    }

    /// <summary>Gets how many times one run decodes a track whose file keeps changing.</summary>
    internal int TriesPerRun { get; init; } = Tunables.TriesPerRun;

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
        var clock = Stopwatch.StartNew();
        // Rounds: a library scan that ends while a long run goes on may not get another run
        // (Jellyfin drops a queued task still running when some other task ends first), so before
        // ending, the run looks at the library again for tracks added meanwhile, or whose file was
        // rewritten meanwhile (the watcher's own request to run again is dropped the same way). A
        // track is not tried twice in a run from the same file, nor more than TriesPerRun times.
        var tried = new Dictionary<Guid, (FileStamp Source, int Times)>();
        IReadOnlyList<BaseItem> tracks;
        int analysed = 0, failed = 0, round = 0;
        double reported = 0;
        while (true)
        {
            tracks = ListTracks();
            var todo = InPlayOrder(ToAnalyse(tracks, tried, TriesPerRun));
            if (todo.Count == 0)
            {
                break;
            }

            round++;
            for (var i = 0; i < todo.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // The file as it is now, not as listed: a tagger may have rewritten it since, and the
                // waveform must be stored under the stamp of the file decoded.
                var (track, listed) = todo[i];
                var source = FileStamp.Of(track.Path) ?? listed;
                tried[track.Id] = (source, tried.GetValueOrDefault(track.Id).Times + 1);
                Envelopes? envelopes;
                try
                {
                    envelopes = await _extractor.ExtractAsync(track.Path, _store.SampleDuration, _store.LoudnessWindowDuration, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // One bad file must not stop the others; it is tried again on the next run.
                    failed++;
                    _logger.LogWarning("No waveform for {Path}: {Error}", track.Path, e.Message);
                    envelopes = null;
                }

                if (envelopes is not null)
                {
                    // Not caught: a store that cannot write ends the run, rather than letting it
                    // decode the whole library for nothing.
                    _store.Write(track.Id, source, envelopes.Peaks, envelopes.Loudness);
                    analysed++;
                }

                // Only the first round moves the bar: later ones (tracks added or rewritten
                // meanwhile) come after it shows 100 %.
                if (round == 1)
                {
                    reported = 100.0 * (i + 1) / todo.Count;
                    progress.Report(reported);
                }
            }
        }

        if (reported < 100)
        {
            progress.Report(100);
        }

        // Tracks removed while the server ran without the plugin, or during this run.
        try
        {
            _store.Prune(tracks.Select(t => t.Id));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException)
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

    private IReadOnlyList<BaseItem> ListTracks() => _libraryManager.GetItemList(new InternalItemsQuery
    {
        IncludeItemTypes = [BaseItemKind.Audio],
        IsVirtualItem = false,
        Recursive = true,
    });

    /// <summary>
    /// Lists the tracks whose waveform or loudness is missing or out of date, and not tried yet in
    /// this run from their file as it is now, nor <paramref name="triesPerRun"/> times already. A
    /// damaged database is set aside first, and everything is then to do.
    /// </summary>
    private List<(BaseItem Track, FileStamp Source)> ToAnalyse(IReadOnlyList<BaseItem> tracks, Dictionary<Guid, (FileStamp Source, int Times)> tried, int triesPerRun)
    {
        try
        {
            return Stamped(tracks, tried, triesPerRun).Where(t => _store.NeedsAnalysis(t.Track.Id, t.Source)).ToList();
        }
        catch (SqliteException e) when (e.SqliteErrorCode is 11 or 26)
        {
            // SQLITE_CORRUPT or SQLITE_NOTADB: only computed data is lost, and computed again.
            _logger.LogError(e, "The waveform database is damaged: setting it aside and starting a new one");
            _store.SetAsideDamagedDatabase();
            return Stamped(tracks, tried, triesPerRun).Where(t => _store.NeedsAnalysis(t.Track.Id, t.Source)).ToList();
        }
    }

    // A track that is not a file here (no path, a stream URL, a missing file) has no stamp.
    private static IEnumerable<(BaseItem Track, FileStamp Source)> Stamped(IReadOnlyList<BaseItem> tracks, Dictionary<Guid, (FileStamp Source, int Times)> tried, int triesPerRun)
    {
        foreach (var track in tracks)
        {
            if (FileStamp.Of(track.Path) is { } source
                && !(tried.TryGetValue(track.Id, out var before) && (before.Source == source || before.Times >= triesPerRun)))
            {
                yield return (track, source);
            }
        }
    }

    /// <summary>
    /// Orders the tracks to analyse: those played most recently, by any user, first; then the
    /// others, newest added first. A first pass over a library takes hours, and what is being
    /// listened to, or was just added, should not wait for the rest. Ties keep the library's order.
    /// </summary>
    private List<(BaseItem Track, FileStamp Source)> InPlayOrder(List<(BaseItem Track, FileStamp Source)> todo)
    {
        if (todo.Count < 2)
        {
            return todo;
        }

        var lastPlayed = new Dictionary<Guid, DateTime>();
        try
        {
            var wanted = todo.Select(t => t.Track.Id).ToHashSet();
            foreach (var user in JellyfinCompat.Users(_userManager))
            {
                var played = _libraryManager.GetItemList(new InternalItemsQuery(user)
                {
                    IncludeItemTypes = [BaseItemKind.Audio],
                    IsVirtualItem = false,
                    IsPlayed = true,
                    Recursive = true,
                });
                foreach (var item in played.Where(i => wanted.Contains(i.Id)))
                {
                    if (_userDataManager.GetUserData(user, item)?.LastPlayedDate is { } date
                        && (!lastPlayed.TryGetValue(item.Id, out var known) || date > known))
                    {
                        lastPlayed[item.Id] = date;
                    }
                }
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The order is a convenience: never a reason to skip the run.
            _logger.LogWarning(e, "Could not read play dates; analysing in library order");
            return todo;
        }

        return todo
            .OrderByDescending(t => lastPlayed.TryGetValue(t.Track.Id, out var date) ? date : DateTime.MinValue)
            .ThenByDescending(t => t.Track.DateCreated)
            .ToList();
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = Tunables.TaskInterval.Ticks };
    }
}
