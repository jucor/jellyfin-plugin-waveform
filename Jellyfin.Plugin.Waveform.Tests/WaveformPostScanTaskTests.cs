using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Tasks;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Waveform.Tests;

public class WaveformPostScanTaskTests
{
    [Fact]
    public async Task AfterALibraryScanTheWaveformTaskIsQueued()
    {
        // Queued, not run inline: a full pass takes hours and must not hold up the scan. Jellyfin
        // starts a queued task at once if it is idle, or when the next task ends if it is idle then.
        var tasks = new Mock<ITaskManager>();
        await new WaveformPostScanTask(tasks.Object).Run(new Progress<double>(), CancellationToken.None);
        tasks.Verify(t => t.QueueScheduledTask<WaveformTask>(), Times.Once);
    }
}
