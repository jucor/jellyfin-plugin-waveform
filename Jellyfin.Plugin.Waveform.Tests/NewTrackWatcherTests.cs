using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Waveform.Tests;

public sealed class NewTrackWatcherTests
{
    // Not Tunables.NewTrackQuietPeriod, so no test can pass by falling back to it.
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(1);

    private readonly Mock<ILibraryManager> _library = new();
    private readonly Mock<ITaskManager> _tasks = new();
    private readonly FakeTimeProvider _time = new();
    private readonly PluginConfiguration _settings = new() { QueueWaveformsOnNewTracks = true, QueueAudioNormalizationOnNewTracks = false };
    private readonly Mock<IScheduledTaskWorker> _normalization = Worker("AudioNormalization");
    private readonly NewTrackWatcher _watcher;

    public NewTrackWatcherTests()
    {
        _tasks.SetupGet(t => t.ScheduledTasks).Returns(new[] { Worker("RefreshLibrary").Object, _normalization.Object });
        _watcher = Watcher(_library.Object, _tasks.Object);
    }

    private NewTrackWatcher Watcher(ILibraryManager library, ITaskManager tasks) =>
        new(library, tasks, NullLogger<NewTrackWatcher>.Instance)
        {
            QuietPeriod = Quiet,
            Time = _time,
            Settings = () => _settings,
        };

    private static Mock<IScheduledTaskWorker> Worker(string key)
    {
        var task = new Mock<IScheduledTask>();
        task.SetupGet(t => t.Key).Returns(key);
        var worker = new Mock<IScheduledTaskWorker>();
        worker.SetupGet(w => w.ScheduledTask).Returns(task.Object);
        return worker;
    }

    private static Audio Track() => new() { Id = Guid.NewGuid() };

    private void Add(BaseItem item) =>
        _library.Raise(l => l.ItemAdded += null, _library.Object, new ItemChangeEventArgs { Item = item });

    private void Update(BaseItem item) =>
        _library.Raise(l => l.ItemUpdated += null, _library.Object, new ItemChangeEventArgs { Item = item });

    private void WaveformsQueued(Times times) => _tasks.Verify(t => t.QueueScheduledTask<WaveformTask>(), times);

    private void NormalizationQueued(Times times) =>
        _tasks.Verify(t => t.QueueScheduledTask(_normalization.Object.ScheduledTask, It.IsAny<TaskOptions>()), times);

    [Fact]
    public async Task AnAddedTrackQueuesTheWaveformTaskOnceTheQuietPeriodHasPassed()
    {
        await _watcher.StartAsync(CancellationToken.None);
        Add(Track());

        _time.Advance(Quiet - Tick);
        WaveformsQueued(Times.Never());
        _time.Advance(Tick);
        WaveformsQueued(Times.Once());
        _time.Advance(Quiet * 10);
        WaveformsQueued(Times.Once());
    }

    [Fact]
    public async Task AnAlbumOf25TracksQueuesItOnceAfterTheLastTrack()
    {
        var spacing = TimeSpan.FromSeconds(1);
        await _watcher.StartAsync(CancellationToken.None);
        for (var i = 0; i < 25; i++)
        {
            Add(Track());
            _time.Advance(spacing);
        }

        // 25 s since the first track, far longer than the quiet period: each track restarted it.
        WaveformsQueued(Times.Never());
        _time.Advance(Quiet - spacing - Tick);
        WaveformsQueued(Times.Never());
        _time.Advance(Tick);
        WaveformsQueued(Times.Once());

        // The next album, later, gets its own run.
        Add(Track());
        _time.Advance(Quiet);
        WaveformsQueued(Times.Exactly(2));
    }

    [Fact]
    public async Task ItemsThatAreNotMusicTracksAreIgnored()
    {
        await _watcher.StartAsync(CancellationToken.None);
        // A file in a books library is an AudioBook, which the task does not analyse either.
        Add(new AudioBook { Id = Guid.NewGuid() });
        Add(new MusicAlbum { Id = Guid.NewGuid() });
        Add(new Movie { Id = Guid.NewGuid() });
        Add(new Audio { Id = Guid.NewGuid(), IsVirtualItem = true });
        _time.Advance(Quiet * 2);
        WaveformsQueued(Times.Never());

        Add(Track());
        _time.Advance(Quiet);
        WaveformsQueued(Times.Once());
    }

    [Fact]
    public async Task NothingIsQueuedWhileBothOptionsAreOff()
    {
        _settings.QueueWaveformsOnNewTracks = false;
        await _watcher.StartAsync(CancellationToken.None);
        Add(Track());
        _time.Advance(Quiet * 2);
        _tasks.Verify(t => t.QueueScheduledTask<WaveformTask>(), Times.Never());
        _tasks.Verify(t => t.QueueScheduledTask(It.IsAny<IScheduledTask>(), It.IsAny<TaskOptions>()), Times.Never());

        // Turned on in the dashboard: the next tracks are handled, with no restart.
        _settings.QueueWaveformsOnNewTracks = true;
        Add(Track());
        _time.Advance(Quiet);
        WaveformsQueued(Times.Once());
    }

    [Fact]
    public async Task TheSettingsAreReadWhenTheRunIsDueNotWhenTracksArrive()
    {
        _settings.QueueWaveformsOnNewTracks = false;
        await _watcher.StartAsync(CancellationToken.None);
        Add(Track());
        _settings.QueueWaveformsOnNewTracks = true;
        _time.Advance(Quiet);
        WaveformsQueued(Times.Once());

        Add(Track());
        _settings.QueueWaveformsOnNewTracks = false;
        _time.Advance(Quiet);
        WaveformsQueued(Times.Once());
    }

    [Fact]
    public async Task TheLoudnessOptionQueuesJellyfinsAudioNormalizationToo()
    {
        _settings.QueueAudioNormalizationOnNewTracks = true;
        await _watcher.StartAsync(CancellationToken.None);
        Add(Track());

        _time.Advance(Quiet - Tick);
        NormalizationQueued(Times.Never());
        _time.Advance(Tick);
        NormalizationQueued(Times.Once());
        WaveformsQueued(Times.Once());
        // That task alone, not the library scan listed beside it.
        _tasks.Verify(t => t.QueueScheduledTask(It.IsAny<IScheduledTask>(), It.IsAny<TaskOptions>()), Times.Once());
    }

    [Fact]
    public async Task TheLoudnessOptionWorksWithoutTheWaveformOne()
    {
        _settings.QueueWaveformsOnNewTracks = false;
        _settings.QueueAudioNormalizationOnNewTracks = true;
        await _watcher.StartAsync(CancellationToken.None);
        Add(Track());
        _time.Advance(Quiet);

        NormalizationQueued(Times.Once());
        WaveformsQueued(Times.Never());
    }

    [Fact]
    public async Task TheLoudnessOptionOffLeavesAudioNormalizationAlone()
    {
        await _watcher.StartAsync(CancellationToken.None);
        Add(Track());
        _time.Advance(Quiet);

        WaveformsQueued(Times.Once());
        _tasks.Verify(t => t.QueueScheduledTask(It.IsAny<IScheduledTask>(), It.IsAny<TaskOptions>()), Times.Never());
    }

    [Fact]
    public async Task AServerWithoutAudioNormalizationIsNotAnError()
    {
        _tasks.SetupGet(t => t.ScheduledTasks).Returns(new[] { Worker("RefreshLibrary").Object });
        _settings.QueueAudioNormalizationOnNewTracks = true;
        await _watcher.StartAsync(CancellationToken.None);
        Add(Track());

        Assert.Null(Record.Exception(() => _time.Advance(Quiet)));
        WaveformsQueued(Times.Once());
        _tasks.Verify(t => t.QueueScheduledTask(It.IsAny<IScheduledTask>(), It.IsAny<TaskOptions>()), Times.Never());
    }

    [Fact]
    public async Task AFailureToQueueIsLoggedNeverThrown()
    {
        // An exception thrown from a timer callback would bring the whole server down.
        _tasks.Setup(t => t.QueueScheduledTask<WaveformTask>()).Throws(new InvalidOperationException("queue refused"));
        _settings.QueueAudioNormalizationOnNewTracks = true;
        await _watcher.StartAsync(CancellationToken.None);
        Add(Track());

        Assert.Null(Record.Exception(() => _time.Advance(Quiet)));
        WaveformsQueued(Times.Once());
        NormalizationQueued(Times.Once());
    }

    [Fact]
    public async Task TagsBeingReadAfterTheAddKeepTheRunWaiting()
    {
        // Jellyfin adds a folder's tracks first and reads their tags afterwards; Audio
        // Normalization must not read and rewrite tracks whose tags are still being saved.
        await _watcher.StartAsync(CancellationToken.None);
        Add(Track());
        _time.Advance(Quiet - Tick);
        Update(Track());
        _time.Advance(Quiet - Tick);
        WaveformsQueued(Times.Never());
        _time.Advance(Tick);
        WaveformsQueued(Times.Once());
    }

    [Fact]
    public async Task AnUpdateWithNoTrackAddedStartsNothing()
    {
        await _watcher.StartAsync(CancellationToken.None);
        Update(Track());
        _time.Advance(Quiet * 2);
        WaveformsQueued(Times.Never());

        Add(Track());
        _time.Advance(Quiet);
        WaveformsQueued(Times.Once());
    }

    [Fact]
    public async Task NothingFiresOnceStopped()
    {
        await _watcher.StartAsync(CancellationToken.None);
        Add(Track());
        _time.Advance(Quiet);
        WaveformsQueued(Times.Once());

        Add(Track());
        await _watcher.StopAsync(CancellationToken.None);
        _time.Advance(Quiet * 2);
        Add(Track());
        _time.Advance(Quiet * 2);
        WaveformsQueued(Times.Once());
    }

    [Fact]
    public async Task ItOnlyQueuesTasksAndWritesNothingItself()
    {
        // Loudness levelling is Jellyfin's own task, which stores each track's level in Jellyfin's
        // database; the plugin never writes an item, nor anything of its own, for it.
        var library = new Mock<ILibraryManager>(MockBehavior.Strict);
        library.SetupAdd(l => l.ItemAdded += It.IsAny<EventHandler<ItemChangeEventArgs>>());
        library.SetupAdd(l => l.ItemUpdated += It.IsAny<EventHandler<ItemChangeEventArgs>>());
        library.SetupRemove(l => l.ItemAdded -= It.IsAny<EventHandler<ItemChangeEventArgs>>());
        library.SetupRemove(l => l.ItemUpdated -= It.IsAny<EventHandler<ItemChangeEventArgs>>());
        var tasks = new Mock<ITaskManager>(MockBehavior.Strict);
        tasks.Setup(t => t.QueueScheduledTask<WaveformTask>());
        tasks.SetupGet(t => t.ScheduledTasks).Returns(new[] { _normalization.Object });
        tasks.Setup(t => t.QueueScheduledTask(_normalization.Object.ScheduledTask, It.IsAny<TaskOptions>()));
        _settings.QueueAudioNormalizationOnNewTracks = true;
        var watcher = Watcher(library.Object, tasks.Object);

        await watcher.StartAsync(CancellationToken.None);
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = Track() });
        library.Raise(l => l.ItemUpdated += null, library.Object, new ItemChangeEventArgs { Item = Track() });
        _time.Advance(Quiet);
        await watcher.StopAsync(CancellationToken.None);

        tasks.Verify(t => t.QueueScheduledTask<WaveformTask>(), Times.Once());
        tasks.Verify(t => t.QueueScheduledTask(_normalization.Object.ScheduledTask, It.IsAny<TaskOptions>()), Times.Once());
        tasks.VerifyGet(t => t.ScheduledTasks, Times.Once());
        tasks.VerifyNoOtherCalls();
        library.VerifyAdd(l => l.ItemAdded += It.IsAny<EventHandler<ItemChangeEventArgs>>(), Times.Once());
        library.VerifyAdd(l => l.ItemUpdated += It.IsAny<EventHandler<ItemChangeEventArgs>>(), Times.Once());
        library.VerifyRemove(l => l.ItemAdded -= It.IsAny<EventHandler<ItemChangeEventArgs>>(), Times.Once());
        library.VerifyRemove(l => l.ItemUpdated -= It.IsAny<EventHandler<ItemChangeEventArgs>>(), Times.Once());
        library.VerifyNoOtherCalls();

        // And it is given nothing it could write with: no store, no item repository.
        var needs = typeof(NewTrackWatcher).GetConstructors().Single().GetParameters().Select(p => p.ParameterType);
        Assert.Equal(new[] { typeof(ILibraryManager), typeof(ITaskManager), typeof(ILogger<NewTrackWatcher>) }, needs);
    }

    [Fact]
    public void BothOptionsAreOnByDefault()
    {
        var defaults = new PluginConfiguration();
        Assert.True(defaults.QueueWaveformsOnNewTracks);
        Assert.True(defaults.QueueAudioNormalizationOnNewTracks);
    }
}
