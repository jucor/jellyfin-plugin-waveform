using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Waveform;

/// <summary>
/// Queues the waveform task, and Jellyfin's Audio Normalization if asked, once music tracks have
/// been added and none has arrived for a while. A folder moved into the library is picked up by
/// the realtime monitor's refresh of that folder, which never runs the post-scan hook
/// (<see cref="WaveformPostScanTask"/>): Jellyfin runs those only at the end of a full library
/// scan (LibraryManager.PerformLibraryValidation).
/// </summary>
/// <remarks>
/// It only queues tasks. The waveforms are written by the waveform task, and the volume levels by
/// Jellyfin's own task, into Jellyfin's database like any other track's.
/// </remarks>
public sealed class NewTrackWatcher : IHostedService
{
    /// <summary>Key of Jellyfin's task that measures each track's loudness (AudioNormalizationTask.Key).</summary>
    internal const string AudioNormalizationKey = "AudioNormalization";

    private readonly ILibraryManager _libraryManager;
    private readonly ITaskManager _taskManager;
    private readonly ILogger<NewTrackWatcher> _logger;
    private readonly Lock _lock = new();
    private ITimer? _timer;
    private int _added; // tracks added since the last run was queued: 0 when nothing is pending

    /// <summary>
    /// Initializes a new instance of the <see cref="NewTrackWatcher"/> class.
    /// </summary>
    /// <param name="libraryManager">Reports added and updated items.</param>
    /// <param name="taskManager">Runs the scheduled tasks.</param>
    /// <param name="logger">Where each queued run, and any failure to queue it, is reported.</param>
    public NewTrackWatcher(ILibraryManager libraryManager, ITaskManager taskManager, ILogger<NewTrackWatcher> logger)
    {
        _libraryManager = libraryManager;
        _taskManager = taskManager;
        _logger = logger;
    }

    /// <summary>Gets how long no track may arrive before the tasks are queued.</summary>
    internal TimeSpan QuietPeriod { get; init; } = Tunables.NewTrackQuietPeriod;

    /// <summary>Gets the clock that times the quiet period.</summary>
    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Gets the settings, read when the quiet period ends, so a change needs no restart.</summary>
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
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded -= OnItemAdded;
        _libraryManager.ItemUpdated -= OnItemUpdated;
        lock (_lock)
        {
            // A callback already started finds no timer and does nothing.
            _timer?.Dispose();
            _timer = null;
            _added = 0;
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

    // Jellyfin creates a folder's new tracks first and reads their tags afterwards
    // (Folder.ValidateChildrenInternal2). Audio Normalization saves whole items it read before
    // measuring them, so it must not start while those tags are still being saved: each save of a
    // track restarts the wait, but only while a run is pending.
    private void OnItemUpdated(object? sender, ItemChangeEventArgs e)
    {
        if (!IsTrack(e.Item))
        {
            return;
        }

        lock (_lock)
        {
            if (_timer is not null && _added > 0)
            {
                _timer.Change(QuietPeriod, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void OnQuiet()
    {
        int added;
        lock (_lock)
        {
            if (_timer is null || _added == 0)
            {
                return;
            }

            added = _added;
            _added = 0;
        }

        // QueueScheduledTask starts a task at once if it is idle. If it is running, the request
        // waits in a queue that Jellyfin empties each time any task ends, starting each task that
        // is idle by then and dropping the others (TaskManager.QueueScheduledTask and
        // ExecuteQueuedTasks). So a request made during a run of the same task gives one more run
        // after it, unless another task ends first. The waveform task also looks at the library
        // again before it ends, for tracks added meanwhile.
        try
        {
            var settings = Settings();
            if (settings.QueueWaveformsOnNewTracks)
            {
                Queue(added, "Compute audio waveforms", () => _taskManager.QueueScheduledTask<WaveformTask>());
            }

            if (settings.QueueAudioNormalizationOnNewTracks)
            {
                var worker = _taskManager.ScheduledTasks.FirstOrDefault(w => w.ScheduledTask.Key == AudioNormalizationKey);
                if (worker is null)
                {
                    _logger.LogWarning("This server has no task {Key}: the new tracks' volume levels wait for its next run", AudioNormalizationKey);
                }
                else
                {
                    Queue(added, worker.Name, () => _taskManager.QueueScheduledTask(worker.ScheduledTask, new TaskOptions()));
                }
            }
        }
#pragma warning disable CA1031 // A timer callback that throws brings the whole server down.
        catch (Exception e)
#pragma warning restore CA1031
        {
            _logger.LogError(e, "Could not queue the tasks for the {Count} music tracks added", added);
        }
    }

    private void Queue(int added, string task, Action queue)
    {
        try
        {
            queue();
            _logger.LogInformation("{Count} music tracks added, then none for {Seconds} s: queued {Task}", added, QuietPeriod.TotalSeconds, task);
        }
#pragma warning disable CA1031 // As above; and one task failing must not stop the other.
        catch (Exception e)
#pragma warning restore CA1031
        {
            _logger.LogError(e, "Could not queue {Task} for the {Count} music tracks added", task, added);
        }
    }
}
