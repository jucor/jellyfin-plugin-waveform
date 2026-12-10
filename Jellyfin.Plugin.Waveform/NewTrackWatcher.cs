using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Data.Events;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Waveform;

/// <summary>
/// Queues the waveform task, and Jellyfin's Audio Normalization if asked, once music tracks have
/// been added and the library has been quiet for a while; the waveform task alone for tracks whose
/// file was rewritten since their waveform was computed. A folder moved into the library is
/// picked up by the realtime monitor's refresh of that folder, which never runs the post-scan hook
/// (<see cref="WaveformPostScanTask"/>): Jellyfin runs those only at the end of a full library
/// scan (LibraryManager.PerformLibraryValidation).
/// </summary>
/// <remarks>
/// It only queues tasks, and cancels Audio Normalization when an item it may be about to write
/// back is saved under it. The waveforms are written by the waveform task, and the volume levels
/// by Jellyfin's own task, into Jellyfin's database like any other track's.
/// </remarks>
public sealed class NewTrackWatcher : IHostedService
{
    /// <summary>Key of Jellyfin's task that measures each track's loudness (AudioNormalizationTask.Key).</summary>
    internal const string AudioNormalizationKey = "AudioNormalization";

    private readonly ILibraryManager _libraryManager;
    private readonly ITaskManager _taskManager;
    private readonly IProviderManager _providerManager;
    private readonly IAnalysedFiles _analysedFiles;
    private readonly ILogger<NewTrackWatcher> _logger;
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, int> _refreshing = new(); // music folders being refreshed, and how many times over
    private readonly HashSet<Guid> _rewritten = new(); // tracks whose file changed since their waveform was computed, since the last run was queued
    private ITimer? _timer;
    private int _added; // tracks added since the last run was queued
    private bool _normalizeAgain; // Audio Normalization was cancelled: run it again
    private bool _held; // a scan or a refresh held the run: it needs a whole quiet period without
    private DateTimeOffset? _heldSince; // when the pending run was first held
    private bool _reportedHeld;
    private int _cancels; // of Audio Normalization since it last completed
    private DateTimeOffset? _firstCancel;

    /// <summary>
    /// Initializes a new instance of the <see cref="NewTrackWatcher"/> class.
    /// </summary>
    /// <param name="libraryManager">Reports added and updated items, whether a scan runs, and each folder's library type.</param>
    /// <param name="taskManager">Runs, and cancels, the scheduled tasks.</param>
    /// <param name="providerManager">Reports when a folder's refresh starts and ends.</param>
    /// <param name="analysedFiles">Tells a track whose file was rewritten since its waveform was computed.</param>
    /// <param name="logger">Where each queued run, and any failure to queue it, is reported.</param>
    public NewTrackWatcher(ILibraryManager libraryManager, ITaskManager taskManager, IProviderManager providerManager, IAnalysedFiles analysedFiles, ILogger<NewTrackWatcher> logger)
    {
        _libraryManager = libraryManager;
        _taskManager = taskManager;
        _providerManager = providerManager;
        _analysedFiles = analysedFiles;
        _logger = logger;
    }

    /// <summary>Gets how long the library must be quiet before the tasks are queued.</summary>
    internal TimeSpan QuietPeriod { get; init; } = Tunables.NewTrackQuietPeriod;

    /// <summary>Gets how long a run may be held before the log says what holds it.</summary>
    internal TimeSpan HeldWarningAfter { get; init; } = Tunables.HeldRunWarning;

    /// <summary>Gets from which cancel in a row of Audio Normalization the log warns.</summary>
    internal int CancelsBeforeWarning { get; init; } = Tunables.CancelsBeforeWarning;

    /// <summary>Gets the clock that times the quiet period.</summary>
    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Gets the settings, read each time they are used, so a change needs no restart.</summary>
    internal Func<PluginConfiguration> Settings { get; init; } = () => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _timer = Time.CreateTimer(_ => OnQuiet(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        _libraryManager.ItemAdded += OnItemAdded;
        _libraryManager.ItemUpdated += OnItemUpdated;
        _providerManager.RefreshStarted += OnRefreshStarted;
        _providerManager.RefreshCompleted += OnRefreshCompleted;
        _taskManager.TaskCompleted += OnTaskCompleted;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded -= OnItemAdded;
        _libraryManager.ItemUpdated -= OnItemUpdated;
        _providerManager.RefreshStarted -= OnRefreshStarted;
        _providerManager.RefreshCompleted -= OnRefreshCompleted;
        _taskManager.TaskCompleted -= OnTaskCompleted;
        lock (_lock)
        {
            // A callback that has not reached its check yet finds no timer and does nothing; one
            // already past it can still queue the tasks once, after this returns.
            _timer?.Dispose();
            _timer = null;
            _added = 0;
            _rewritten.Clear();
            _normalizeAgain = false;
            _held = false;
            _heldSince = null;
            _reportedHeld = false;
            _refreshing.Clear();
        }

        return Task.CompletedTask;
    }

    // The tracks the waveform task analyses (WaveformTask.ListTracks), as does Audio Normalization:
    // music tracks that are real files. A file in a books library is an AudioBook (AudioResolver),
    // which neither counts.
    private static bool IsTrack(BaseItem item) => item.GetBaseItemKind() == BaseItemKind.Audio && !item.IsVirtualItem;

    // Raised on library threads, once per new item (LibraryManager.CreateItems): a folder's tracks
    // come in one burst.
    private void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        if (!IsTrack(e.Item))
        {
            return;
        }

        lock (_lock)
        {
            if (_timer is not null)
            {
                _added++;
                _timer.Change(QuietPeriod, Timeout.InfiniteTimeSpan);
            }
        }
    }

    // Raised after each save of an item's metadata (LibraryManager.UpdateItemsAsync): the tags
    // of a folder's new tracks, read after the tracks were created (Folder.ValidateChildrenInternal2),
    // then the album; a tag fix or lyrics written to a file, which the realtime monitor refreshes
    // as that one item, raising no RefreshStarted; an edit in the dashboard. Each restarts the
    // wait; whether anything runs is decided when it ends.
    private void OnItemUpdated(object? sender, ItemChangeEventArgs e)
    {
        var kind = e.Item.GetBaseItemKind();
        if (IsTrack(e.Item) || kind == BaseItemKind.MusicAlbum)
        {
            // Outside the lock: it reads the file's stamp and the database.
            var rewritten = IsTrack(e.Item) && WasRewritten(e.Item);
            lock (_lock)
            {
                if (_timer is not null)
                {
                    if (rewritten)
                    {
                        _rewritten.Add(e.Item.Id);
                    }

                    _timer.Change(QuietPeriod, Timeout.InfiniteTimeSpan);
                }
            }
        }

        // Audio Normalization measures the tracks and albums with no level yet and saves the
        // copies it read, whole (AudioNormalizationTask.ExecuteAsync; ItemPersistenceService): one
        // saved meanwhile would get its older copy back. Its own saves raise no ItemUpdated.
        if ((kind == BaseItemKind.Audio || kind == BaseItemKind.MusicAlbum) && e.Item.LUFS is null)
        {
            CancelAudioNormalization(e.Item.Name);
        }
    }

    // A file changed since its waveform was computed (new tags or lyrics written into it): the
    // stamps differ, so the waveform is no longer served until a run computes it again. A track
    // with no waveform yet is not counted: it was counted when added, or is left to the next
    // scheduled run or library scan.
    private bool WasRewritten(BaseItem track)
    {
        try
        {
            return FileStamp.Of(track.Path) is { } source && _analysedFiles.FileChangedSinceAnalysis(track.Id, source);
        }
#pragma warning disable CA1031 // An event handler must not throw into the save.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _logger.LogWarning(ex, "Could not tell whether the file of {Item} changed since its waveform was computed", track.Name);
            return false;
        }
    }

    // Raised for each folder validated recursively (Folder.ValidateChildrenInternal): the folder a
    // refresh starts from, and every subfolder. Its tracks are created and their tags read before
    // its refresh ends. Only folders of music libraries count: every library's own folder is a
    // plain Folder (FolderResolver), and film or subtitle downloads must not hold the run.
    private void OnRefreshStarted(object? sender, GenericEventArgs<BaseItem> e)
    {
        if (_libraryManager.GetContentType(e.Argument) != CollectionType.music)
        {
            return;
        }

        lock (_lock)
        {
            _refreshing[e.Argument.Id] = _refreshing.GetValueOrDefault(e.Argument.Id) + 1;
            _held = true;
        }
    }

    private void OnRefreshCompleted(object? sender, GenericEventArgs<BaseItem> e)
    {
        lock (_lock)
        {
            // Counted per folder, as Jellyfin may refresh the same one twice at once. One not
            // counted at its start (not music, or started before the plugin) has nothing to remove.
            if (!_refreshing.TryGetValue(e.Argument.Id, out var count))
            {
                return;
            }

            if (count > 1)
            {
                _refreshing[e.Argument.Id] = count - 1;
            }
            else
            {
                _refreshing.Remove(e.Argument.Id);
            }

            // The last refresh just ended: a whole quiet period from now. Not during a scan,
            // though: its folders end before the post-scan tasks run (PerformLibraryValidation),
            // and the scan's own end raises no event, so that wait starts once a check sees it
            // over (OnQuiet).
            if (_refreshing.Count == 0 && !_libraryManager.IsScanRunning)
            {
                _held = false;
            }

            _timer?.Change(QuietPeriod, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnTaskCompleted(object? sender, TaskCompletionEventArgs e)
    {
        if (e.Task.ScheduledTask.Key == AudioNormalizationKey && e.Result.Status == TaskCompletionStatus.Completed)
        {
            lock (_lock)
            {
                _cancels = 0;
                _firstCancel = null;
            }
        }
    }

    // Only while the volume option is on, since the plugin then runs it again. Cancelled, it saves
    // nothing more: each save checks the token before writing (ItemPersistenceService.
    // UpdateOrInsertItems), and ffmpeg's output is read with it.
    private void CancelAudioNormalization(string item)
    {
        try
        {
            if (!Settings().QueueAudioNormalizationOnNewTracks
                || AudioNormalization() is not { State: TaskState.Running } worker)
            {
                return;
            }

            _taskManager.Cancel(worker);
            int cancels;
            DateTimeOffset first;
            lock (_lock)
            {
                _cancels++;
                _firstCancel ??= Time.GetUtcNow();
                cancels = _cancels;
                first = _firstCancel.Value;
                if (_timer is not null)
                {
                    _normalizeAgain = true;
                    _timer.Change(QuietPeriod, Timeout.InfiniteTimeSpan);
                }
            }

            // Cancelled again and again, it would never complete: say so.
            _logger.Log(
                cancels >= CancelsBeforeWarning ? LogLevel.Warning : LogLevel.Information,
                "Cancelled {Task} (cancel {Count} since it last completed, the first at {First:u}): {Item} was saved while it ran, and could have been written back as it was before. It runs again once the library is quiet",
                worker.Name,
                cancels,
                first,
                item);
        }
#pragma warning disable CA1031 // An event handler must not throw into the save.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // Includes a run that ended between the check and the cancel (ScheduledTaskWorker.Cancel).
            _logger.LogWarning(ex, "Could not cancel Audio Normalization after {Item} was saved", item);
        }
    }

    private IScheduledTaskWorker? AudioNormalization() =>
        _taskManager.ScheduledTasks.FirstOrDefault(w => w.ScheduledTask.Key == AudioNormalizationKey);

    private void OnQuiet()
    {
        try
        {
            lock (_lock)
            {
                if (_timer is null || (_added == 0 && _rewritten.Count == 0 && !_normalizeAgain))
                {
                    return;
                }
            }

            var settings = Settings();
            var normalization = settings.QueueAudioNormalizationOnNewTracks ? AudioNormalization() : null;
            int added;
            int rewritten;
            bool normalizeAgain;
            lock (_lock)
            {
                if (_timer is null || (_added == 0 && _rewritten.Count == 0 && !_normalizeAgain))
                {
                    return;
                }

                // A full scan creates every new track long before it reads their tags, and tracks
                // whose file did not change send no update meanwhile, so the wait alone can end
                // mid-scan or mid-refresh: wait again, and once that is over, a whole quiet period.
                var scanning = _libraryManager.IsScanRunning;
                var busy = _refreshing.Count > 0 || scanning;
                // Queued while it runs, Audio Normalization would be parked and started the
                // moment that run ends, past every check here (TaskManager.ExecuteQueuedTasks).
                var normalizing = normalization is not null && normalization.State != TaskState.Idle;
                if (busy || normalizing)
                {
                    _held |= busy;
                    Hold(scanning, normalizing);
                    return;
                }

                if (_held)
                {
                    _held = false;
                    _timer.Change(QuietPeriod, Timeout.InfiniteTimeSpan);
                    return;
                }

                added = _added;
                rewritten = _rewritten.Count;
                normalizeAgain = _normalizeAgain;
                _added = 0;
                _rewritten.Clear();
                _normalizeAgain = false;
                _heldSince = null;
                _reportedHeld = false;
            }

            // QueueScheduledTask starts a task at once if it is idle. If it is running, the
            // request waits in a queue that Jellyfin empties each time any task ends, starting
            // each task that is idle by then and dropping the others (TaskManager.QueueScheduledTask
            // and ExecuteQueuedTasks). The waveform task may be parked so: it writes only its own
            // database, and looks at the library again before it ends.
            if ((added > 0 || rewritten > 0) && settings.QueueWaveformsOnNewTracks)
            {
                Queue(added, rewritten, "Compute audio waveforms", () => _taskManager.QueueScheduledTask<WaveformTask>());
            }

            // Not for a rewritten track: its level is kept, and the task measures only tracks
            // that have none (AudioNormalizationTask).
            if ((added > 0 || normalizeAgain) && settings.QueueAudioNormalizationOnNewTracks)
            {
                if (normalization is null)
                {
                    _logger.LogWarning("This server has no task {Key}: the new tracks' volume levels wait for its next run", AudioNormalizationKey);
                }
                else
                {
                    Queue(added, 0, normalization.Name, () => _taskManager.QueueScheduledTask(normalization.ScheduledTask, new TaskOptions()));
                }
            }
        }
#pragma warning disable CA1031 // A timer callback that throws brings the whole server down.
        catch (Exception e)
#pragma warning restore CA1031
        {
            _logger.LogError(e, "Could not queue the tasks for new music tracks");
        }
    }

    // Called under the lock: waits another quiet period, and says once in the log what holds the
    // run if it has waited long. No cap: running anyway is what the wait is there to prevent.
    private void Hold(bool scanning, bool normalizing)
    {
        var now = Time.GetUtcNow();
        _heldSince ??= now;
        if (!_reportedHeld && now - _heldSince.Value >= HeldWarningAfter)
        {
            _reportedHeld = true;
            _logger.LogWarning(
                "Music tracks, new or rewritten, have waited {Minutes:F0} min for their tasks: {Refreshes} folder refresh(es) in flight ({Folders}), library scan running: {Scan}, Audio Normalization running: {Normalizing}",
                (now - _heldSince.Value).TotalMinutes,
                _refreshing.Count,
                string.Join(", ", _refreshing.Keys),
                scanning,
                normalizing);
        }

        _timer?.Change(QuietPeriod, Timeout.InfiniteTimeSpan);
    }

    private void Queue(int added, int rewritten, string task, Action queue)
    {
        try
        {
            queue();
            if (rewritten > 0 && added > 0)
            {
                _logger.LogInformation("{Added} music tracks added and {Rewritten} whose file changed, then the library quiet for {Seconds} s: queued {Task}", added, rewritten, QuietPeriod.TotalSeconds, task);
            }
            else if (rewritten > 0)
            {
                _logger.LogInformation("{Count} music tracks whose file changed, then the library quiet for {Seconds} s: queued {Task}", rewritten, QuietPeriod.TotalSeconds, task);
            }
            else if (added > 0)
            {
                _logger.LogInformation("{Count} music tracks added, then the library quiet for {Seconds} s: queued {Task}", added, QuietPeriod.TotalSeconds, task);
            }
            else
            {
                // Only Audio Normalization, run again after a cancel (CancelAudioNormalization).
                _logger.LogInformation("{Cancelled} was cancelled while it ran, then the library quiet for {Seconds} s: queued {Task} again", task, QuietPeriod.TotalSeconds, task);
            }
        }
#pragma warning disable CA1031 // As above; and one task failing must not stop the other.
        catch (Exception e)
#pragma warning restore CA1031
        {
            if (rewritten > 0)
            {
                _logger.LogError(e, "Could not queue {Task} for the {Count} music tracks added and {Rewritten} whose file changed", task, added, rewritten);
            }
            else
            {
                _logger.LogError(e, "Could not queue {Task} for the {Count} music tracks added", task, added);
            }
        }
    }
}
