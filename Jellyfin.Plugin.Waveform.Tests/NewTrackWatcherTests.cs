using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Events;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Waveform.Tests;

public sealed class NewTrackWatcherTests
{
    // Not Tunables.NewTrackQuietPeriod, so no test can pass by falling back to it.
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(1);

    // Not Tunables.HeldRunWarning either.
    private static readonly TimeSpan HeldWarning = TimeSpan.FromMinutes(3);

    private readonly Mock<ILibraryManager> _library = new();
    private readonly Mock<ITaskManager> _tasks = new();
    private readonly Mock<IProviderManager> _providers = new();
    private readonly FakeTimeProvider _time = new();
    private readonly ListLogger _log = new();
    private readonly PluginConfiguration _settings = new() { QueueWaveformsOnNewTracks = true, QueueAudioNormalizationOnNewTracks = false };
    private readonly Mock<IScheduledTaskWorker> _normalization = Worker("AudioNormalization");
    private readonly NewTrackWatcher _watcher;
    private bool _scanning;
    private TaskState _normalizationState = TaskState.Idle;

    public NewTrackWatcherTests()
    {
        _tasks.SetupGet(t => t.ScheduledTasks).Returns(new[] { Worker("RefreshLibrary").Object, _normalization.Object });
        _library.SetupGet(l => l.IsScanRunning).Returns(() => _scanning);
        _normalization.SetupGet(w => w.State).Returns(() => _normalizationState);
        _watcher = Watcher(_library.Object, _tasks.Object, _providers.Object);
    }

    private NewTrackWatcher Watcher(ILibraryManager library, ITaskManager tasks, IProviderManager providers) =>
        new(library, tasks, providers, _log)
        {
            QuietPeriod = Quiet,
            HeldWarningAfter = HeldWarning,
            Time = _time,
            Settings = () => _settings,
        };

    // Moves the clock a second at a time, so that a wait the watcher starts again from its own
    // timer callback (a scan or refresh still going) is timed from when it fired, whatever time the
    // fake clock reports to that callback during one long Advance.
    private void Pass(TimeSpan span)
    {
        var step = TimeSpan.FromSeconds(1);
        for (; span > step; span -= step)
        {
            _time.Advance(step);
        }

        _time.Advance(span);
    }

    private void RefreshStarts(BaseItem folder) =>
        _providers.Raise(p => p.RefreshStarted += null, _providers.Object, new GenericEventArgs<BaseItem>(folder));

    private void RefreshEnds(BaseItem folder) =>
        _providers.Raise(p => p.RefreshCompleted += null, _providers.Object, new GenericEventArgs<BaseItem>(folder));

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
        var error = Assert.Single(_log.Entries, e => e.Level == LogLevel.Error);
        Assert.Equal("Could not queue Compute audio waveforms for the 1 music tracks added", error.Message);
        Assert.Equal("queue refused", error.Exception?.Message);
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
        Update(new MusicAlbum { Id = Guid.NewGuid() }); // the album is saved after its tracks
        _time.Advance(Quiet - Tick);
        Update(new Movie { Id = Guid.NewGuid() }); // not music: no reason to wait
        WaveformsQueued(Times.Never());
        _time.Advance(Tick);
        WaveformsQueued(Times.Once());
    }

    [Fact]
    public async Task NoRunWhileALibraryScanGoesOnNorUntilAQuietPeriodAfterIt()
    {
        // A full scan creates every new track long before it reads their tags, and tracks whose
        // file did not change send no update meanwhile: the wait alone could end mid-scan.
        await _watcher.StartAsync(CancellationToken.None);
        Add(Track());
        _scanning = true;
        Pass(Quiet * 3.5);
        WaveformsQueued(Times.Never());

        _scanning = false;
        Pass(Quiet - Tick);
        WaveformsQueued(Times.Never());
        Pass(Quiet + Tick);
        WaveformsQueued(Times.Once());
    }

    [Fact]
    public async Task NoRunWhileAFolderIsRefreshedNorUntilAQuietPeriodAfterIt()
    {
        // The realtime monitor's refresh of a folder: its tracks are created, then their tags read,
        // all before the refresh ends.
        var downloads = new Folder { Id = Guid.NewGuid() };
        var album = new MusicAlbum { Id = Guid.NewGuid() };
        await _watcher.StartAsync(CancellationToken.None);
        RefreshStarts(downloads);
        RefreshStarts(album);
        Add(Track());
        Pass(Quiet * 2.5);
        RefreshEnds(album);
        Pass(Quiet * 2);
        WaveformsQueued(Times.Never());

        RefreshEnds(downloads);
        Pass(Quiet - Tick);
        WaveformsQueued(Times.Never());
        Pass(Tick);
        WaveformsQueued(Times.Once());
    }

    [Fact]
    public async Task ARefreshOfAnArtistHoldsTheRun()
    {
        // The realtime monitor usually refreshes the artist a new album folder lands in.
        var artist = new MusicArtist { Id = Guid.NewGuid() };
        await _watcher.StartAsync(CancellationToken.None);
        RefreshStarts(artist);
        Add(Track());
        Pass(Quiet * 3);
        WaveformsQueued(Times.Never());

        RefreshEnds(artist);
        Pass(Quiet);
        WaveformsQueued(Times.Once());
    }

    [Fact]
    public async Task TheScansTopFolderEndingBeforeTheScanDoesNotShortenTheWait()
    {
        // The root's refresh ends (LibraryManager.PerformLibraryValidation) before the post-scan
        // tasks run, while the scan still runs.
        var root = new AggregateFolder { Id = Guid.NewGuid() };
        await _watcher.StartAsync(CancellationToken.None);
        _scanning = true;
        RefreshStarts(root);
        Add(Track());
        Pass(Quiet * 2);
        RefreshEnds(root);
        Pass(Quiet / 2);
        _scanning = false;

        Pass(Quiet - Tick);
        WaveformsQueued(Times.Never());
        Pass(Quiet + Tick);
        WaveformsQueued(Times.Once());
    }

    [Fact]
    public async Task TwoRefreshesOfTheSameFolderHoldTheRunUntilBothEnd()
    {
        var album = new MusicAlbum { Id = Guid.NewGuid() };
        await _watcher.StartAsync(CancellationToken.None);
        RefreshStarts(album);
        RefreshStarts(album);
        Add(Track());
        RefreshEnds(album);
        Pass(Quiet * 3);
        WaveformsQueued(Times.Never());

        RefreshEnds(album);
        Pass(Quiet - Tick);
        WaveformsQueued(Times.Never());
        Pass(Tick);
        WaveformsQueued(Times.Once());
    }

    [Fact]
    public async Task AudioNormalizationStillRunningHoldsTheRun()
    {
        // Queued while it runs, it would be parked and started the moment the run ends
        // (TaskManager.ExecuteQueuedTasks), past every check made here.
        _settings.QueueAudioNormalizationOnNewTracks = true;
        _normalizationState = TaskState.Running;
        await _watcher.StartAsync(CancellationToken.None);
        Add(Track());
        Pass(Quiet * 3);
        NormalizationQueued(Times.Never());
        WaveformsQueued(Times.Never());

        _normalizationState = TaskState.Idle;
        Pass(Quiet);
        NormalizationQueued(Times.Once());
        WaveformsQueued(Times.Once());
    }

    [Fact]
    public async Task AudioNormalizationRunningDoesNotHoldWaveformsWhenItsOptionIsOff()
    {
        _normalizationState = TaskState.Running;
        await _watcher.StartAsync(CancellationToken.None);
        Add(Track());
        Pass(Quiet);
        WaveformsQueued(Times.Once());
        _tasks.Verify(t => t.Cancel(It.IsAny<IScheduledTaskWorker>()), Times.Never());
    }

    [Fact]
    public async Task ARefreshStartingDuringAudioNormalizationCancelsItAndItRunsAgainLater()
    {
        // Its track list is read after its album pass, so a run going on could read tracks the
        // refresh creates before their tags, and save them back without.
        _settings.QueueAudioNormalizationOnNewTracks = true;
        _normalizationState = TaskState.Running;
        var album = new MusicAlbum { Id = Guid.NewGuid(), Name = "Moved in" };
        await _watcher.StartAsync(CancellationToken.None);
        RefreshStarts(album);
        _tasks.Verify(t => t.Cancel(_normalization.Object), Times.Once());
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("Moved in", StringComparison.Ordinal));

        _normalizationState = TaskState.Idle;
        Pass(Quiet * 2);
        RefreshEnds(album);
        Pass(Quiet - Tick);
        NormalizationQueued(Times.Never());
        Pass(Tick);
        NormalizationQueued(Times.Once());
    }

    [Fact]
    public async Task AudioNormalizationStartingDuringARefreshIsCancelledAndRunsAgainLater()
    {
        // Started by its own schedule or by hand while a folder's new tracks have their tags read.
        _settings.QueueAudioNormalizationOnNewTracks = true;
        var album = new MusicAlbum { Id = Guid.NewGuid() };
        await _watcher.StartAsync(CancellationToken.None);
        RefreshStarts(album);
        _normalizationState = TaskState.Running;
        _tasks.Raise(t => t.TaskExecuting += null, _tasks.Object, new GenericEventArgs<IScheduledTaskWorker>(_normalization.Object));
        _tasks.Verify(t => t.Cancel(_normalization.Object), Times.Once());

        // Another task starting is none of its business.
        _tasks.Raise(t => t.TaskExecuting += null, _tasks.Object, new GenericEventArgs<IScheduledTaskWorker>(Worker("RefreshLibrary").Object));
        _tasks.Verify(t => t.Cancel(It.IsAny<IScheduledTaskWorker>()), Times.Once());

        _normalizationState = TaskState.Idle;
        RefreshEnds(album);
        Pass(Quiet);
        NormalizationQueued(Times.Once());
    }

    [Fact]
    public async Task NoCancellingWhenTheLoudnessOptionIsOffOrTheFolderHoldsNoMusic()
    {
        _normalizationState = TaskState.Running;
        await _watcher.StartAsync(CancellationToken.None);
        RefreshStarts(new MusicAlbum { Id = Guid.NewGuid() });
        _settings.QueueAudioNormalizationOnNewTracks = true;
        RefreshStarts(new Season { Id = Guid.NewGuid() });
        _tasks.Verify(t => t.Cancel(It.IsAny<IScheduledTaskWorker>()), Times.Never());
    }

    [Fact]
    public async Task ARunHeldTooLongIsReportedOnce()
    {
        // A refresh whose end never comes would hold new tracks for ever: say so in the log.
        await _watcher.StartAsync(CancellationToken.None);
        RefreshStarts(new MusicAlbum { Id = Guid.NewGuid() });
        Add(Track());
        Pass(HeldWarning - Quiet);
        Assert.DoesNotContain(_log.Entries, e => e.Level == LogLevel.Warning);
        Pass(HeldWarning * 4);
        var warning = Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("1 folder refresh", warning.Message, StringComparison.Ordinal);
        WaveformsQueued(Times.Never());
    }

    [Fact]
    public async Task RefreshesOfFoldersThatHoldNoMusicDoNotHoldTheRun()
    {
        await _watcher.StartAsync(CancellationToken.None);
        RefreshStarts(new Season { Id = Guid.NewGuid() });
        Add(Track());
        _time.Advance(Quiet);
        WaveformsQueued(Times.Once());
    }

    [Fact]
    public async Task AnUpdateWithNoTrackAddedStartsNothing()
    {
        // An update restarts the wait whatever is pending; whether anything runs is decided when
        // the wait ends, and nothing was added.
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
        library.SetupGet(l => l.IsScanRunning).Returns(false);
        var providers = new Mock<IProviderManager>(MockBehavior.Strict);
        providers.SetupAdd(p => p.RefreshStarted += It.IsAny<EventHandler<GenericEventArgs<BaseItem>>>());
        providers.SetupAdd(p => p.RefreshCompleted += It.IsAny<EventHandler<GenericEventArgs<BaseItem>>>());
        providers.SetupRemove(p => p.RefreshStarted -= It.IsAny<EventHandler<GenericEventArgs<BaseItem>>>());
        providers.SetupRemove(p => p.RefreshCompleted -= It.IsAny<EventHandler<GenericEventArgs<BaseItem>>>());
        var tasks = new Mock<ITaskManager>(MockBehavior.Strict);
        tasks.SetupAdd(t => t.TaskExecuting += It.IsAny<EventHandler<GenericEventArgs<IScheduledTaskWorker>>>());
        tasks.SetupRemove(t => t.TaskExecuting -= It.IsAny<EventHandler<GenericEventArgs<IScheduledTaskWorker>>>());
        tasks.Setup(t => t.QueueScheduledTask<WaveformTask>());
        tasks.SetupGet(t => t.ScheduledTasks).Returns(new[] { _normalization.Object });
        tasks.Setup(t => t.QueueScheduledTask(_normalization.Object.ScheduledTask, It.IsAny<TaskOptions>()));
        _settings.QueueAudioNormalizationOnNewTracks = true;
        var watcher = Watcher(library.Object, tasks.Object, providers.Object);
        var album = new MusicAlbum { Id = Guid.NewGuid() };

        await watcher.StartAsync(CancellationToken.None);
        providers.Raise(p => p.RefreshStarted += null, providers.Object, new GenericEventArgs<BaseItem>(album));
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = Track() });
        library.Raise(l => l.ItemUpdated += null, library.Object, new ItemChangeEventArgs { Item = Track() });
        providers.Raise(p => p.RefreshCompleted += null, providers.Object, new GenericEventArgs<BaseItem>(album));
        _time.Advance(Quiet);
        await watcher.StopAsync(CancellationToken.None);

        tasks.Verify(t => t.QueueScheduledTask<WaveformTask>(), Times.Once());
        tasks.Verify(t => t.QueueScheduledTask(_normalization.Object.ScheduledTask, It.IsAny<TaskOptions>()), Times.Once());
        tasks.VerifyGet(t => t.ScheduledTasks, Times.AtLeastOnce());
        tasks.VerifyAdd(t => t.TaskExecuting += It.IsAny<EventHandler<GenericEventArgs<IScheduledTaskWorker>>>(), Times.Once());
        tasks.VerifyRemove(t => t.TaskExecuting -= It.IsAny<EventHandler<GenericEventArgs<IScheduledTaskWorker>>>(), Times.Once());
        tasks.VerifyNoOtherCalls();
        library.VerifyAdd(l => l.ItemAdded += It.IsAny<EventHandler<ItemChangeEventArgs>>(), Times.Once());
        library.VerifyAdd(l => l.ItemUpdated += It.IsAny<EventHandler<ItemChangeEventArgs>>(), Times.Once());
        library.VerifyRemove(l => l.ItemAdded -= It.IsAny<EventHandler<ItemChangeEventArgs>>(), Times.Once());
        library.VerifyRemove(l => l.ItemUpdated -= It.IsAny<EventHandler<ItemChangeEventArgs>>(), Times.Once());
        library.VerifyGet(l => l.IsScanRunning, Times.AtLeastOnce());
        library.VerifyNoOtherCalls();
        providers.VerifyAdd(p => p.RefreshStarted += It.IsAny<EventHandler<GenericEventArgs<BaseItem>>>(), Times.Once());
        providers.VerifyAdd(p => p.RefreshCompleted += It.IsAny<EventHandler<GenericEventArgs<BaseItem>>>(), Times.Once());
        providers.VerifyRemove(p => p.RefreshStarted -= It.IsAny<EventHandler<GenericEventArgs<BaseItem>>>(), Times.Once());
        providers.VerifyRemove(p => p.RefreshCompleted -= It.IsAny<EventHandler<GenericEventArgs<BaseItem>>>(), Times.Once());
        providers.VerifyNoOtherCalls();

        // And it is given nothing it could write with: no store, no item repository.
        var needs = typeof(NewTrackWatcher).GetConstructors().Single().GetParameters().Select(p => p.ParameterType);
        Assert.Equal(new[] { typeof(ILibraryManager), typeof(ITaskManager), typeof(IProviderManager), typeof(ILogger<NewTrackWatcher>) }, needs);
    }

    [Fact]
    public void BothOptionsAreOnByDefault()
    {
        var defaults = new PluginConfiguration();
        Assert.True(defaults.QueueWaveformsOnNewTracks);
        Assert.True(defaults.QueueAudioNormalizationOnNewTracks);
    }

    /// <summary>Keeps what is logged, to check it.</summary>
    private sealed class ListLogger : ILogger<NewTrackWatcher>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add((logLevel, formatter(state, exception), exception));
            }
        }
    }
}
