using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.Waveform;

/// <summary>
/// After each library scan, queues the waveform task, so new or changed tracks get their waveform
/// soon rather than at its next scheduled run. Queued, not run here: a first pass takes hours
/// and must not hold up the scan. Jellyfin starts a queued task at once if it is idle; if it is
/// running, the request waits until the next task to end, any task, and is then started if idle,
/// dropped otherwise (TaskManager.QueueScheduledTask and ExecuteQueuedTasks).
/// </summary>
public class WaveformPostScanTask : ILibraryPostScanTask
{
    private readonly ITaskManager _taskManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="WaveformPostScanTask"/> class.
    /// </summary>
    /// <param name="taskManager">Runs the scheduled tasks.</param>
    public WaveformPostScanTask(ITaskManager taskManager)
    {
        _taskManager = taskManager;
    }

    /// <inheritdoc />
    public Task Run(IProgress<double> progress, CancellationToken cancellationToken)
    {
        _taskManager.QueueScheduledTask<WaveformTask>();
        return Task.CompletedTask;
    }
}
