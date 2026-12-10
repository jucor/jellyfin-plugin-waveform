using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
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

public sealed class NewTrackWatcherTests : IDisposable
{
    // Not Tunables.NewTrackQuietPeriod, so no test can pass by falling back to it.
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(1);

    // Not Tunables.HeldRunWarning either.
    private static readonly TimeSpan HeldWarning = TimeSpan.FromMinutes(3);

    // Nor Tunables.CancelsBeforeWarning.
    private const int CancelWarning = 2;

    private readonly string _dir = Directory.CreateTempSubdirectory("waveform-watcher-").FullName;
    private readonly Mock<ILibraryManager> _library = new();
    private readonly Mock<ITaskManager> _tasks = new();
    private readonly Mock<IProviderManager> _providers = new();
    private readonly FakeTimeProvider _time = new();
    private readonly ListLogger _log = new();
    private readonly PluginConfiguration _settings = new() { QueueWaveformsOnNewTracks = true, QueueAudioNormalizationOnNewTracks = false };
    private readonly Mock<IScheduledTaskWorker> _normalization = Worker("AudioNormalization");
    private readonly WaveformStore _store;
    private readonly NewTrackWatcher _watcher;
    private readonly HashSet<Guid> _music = new();
    private bool _scanning;
    private TaskState _normalizationState = TaskState.Idle;

    public NewTrackWatcherTests()
    {
        _store = new WaveformStore(Path.Combine(_dir, "waveforms"), 0.25, 2);
        _tasks.SetupGet(t => t.ScheduledTasks).Returns(new[] { Worker("RefreshLibrary").Object, _normalization.Object });
        _library.SetupGet(l => l.IsScanRunning).Returns(() => _scanning);
        _normalization.SetupGet(w => w.State).Returns(() => _normalizationState);
        _library.Setup(l => l.GetContentType(It.IsAny<BaseItem>()))
            .Returns((BaseItem i) => _music.Contains(i.Id) ? CollectionType.music : CollectionType.movies);
        _watcher = Watcher(_library.Object, _tasks.Object, _providers.Object);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    private NewTrackWatcher Watcher(ILibraryManager library, ITaskManager tasks, IProviderManager providers) =>
        new(library, tasks, providers, _store, _log)
        {
            QuietPeriod = Quiet,
            HeldWarningAfter = HeldWarning,
            CancelsBeforeWarning = CancelWarning,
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

    // A folder inside a music library.
    private T InMusic<T>(T folder)
        where T : BaseItem
    {
        _music.Add(folder.Id);
        return folder;
    }

    private void Completes(Mock<IScheduledTaskWorker> worker, TaskCompletionStatus status) =>
        _tasks.Raise(
            t => t.TaskCompleted += null,
            worker.Object,
            new TaskCompletionEventArgs(worker.Object, new TaskResult { Key = worker.Object.ScheduledTask.Key, Status = status }));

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
        worker.SetupGet(w => w.Name).Returns(key == "AudioNormalization" ? "Audio Normalization" : key);
        return worker;
    }

    private static Audio Track() => new() { Id = Guid.NewGuid() };

    private void Add(BaseItem item) =>
        _library.Raise(l => l.ItemAdded += null, _library.Object, new ItemChangeEventArgs { Item = item });

    private void Update(BaseItem item) =>
        _library.Raise(l => l.ItemUpdated += null, _library.Object, new ItemChangeEventArgs { Item = item });

    // A track analysed from a real file, whose stamp the watcher can compare with the store's.
    private Audio AnalysedTrack()
    {
        var track = new Audio { Id = Guid.NewGuid(), Path = Path.Combine(_dir, $"{Guid.NewGuid():N}.mp3") };
        File.WriteAllBytes(track.Path, new byte[321]);
        _store.Write(track.Id, FileStamp.Of(track.Path)!, new[] { 0.5 }, new[] { -20.0 });
        return track;
    }

    // New tags or lyrics written into the file: another size.
    private static void Rewrite(Audio track) => File.WriteAllBytes(track.Path, new byte[654]);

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
    public async Task ATrackWhoseFileWasRewrittenGetsItsWaveformAgainButNoNewLevel()
    {
        // New tags or lyrics written into an analysed track's file: Jellyfin refreshes that item
        // alone and saves it (ItemUpdated), adding nothing, and its waveform no longer matches.
        _settings.QueueAudioNormalizationOnNewTracks = true;
        await _watcher.StartAsync(CancellationToken.None);
        var track = AnalysedTrack();
        Rewrite(track);
        Update(track);
        _time.Advance(Quiet - Tick);
        Update(track); // saved again: still one track
        _time.Advance(Quiet - Tick);
        WaveformsQueued(Times.Never());
        _time.Advance(Tick);
        WaveformsQueued(Times.Once());

        // Its level stays: Audio Normalization only measures tracks that have none.
        NormalizationQueued(Times.Never());
        var queued = Assert.Single(_log.Entries);
        Assert.Equal("1 music tracks whose file changed, then the library quiet for 7 s: queued Compute audio waveforms", queued.Message);
    }

    [Fact]
    public async Task AddedAndRewrittenTracksShareOneRun()
    {
        await _watcher.StartAsync(CancellationToken.None);
        var track = AnalysedTrack();
        Add(Track());
        Add(Track());
        Rewrite(track);
        Update(track);
        _time.Advance(Quiet);

        WaveformsQueued(Times.Once());
        var queued = Assert.Single(_log.Entries);
        Assert.Equal("2 music tracks added and 1 whose file changed, then the library quiet for 7 s: queued Compute audio waveforms", queued.Message);
    }

    [Fact]
    public async Task ASavedTrackWhoseFileIsAsAnalysedOrNeverAnalysedQueuesNothing()
    {
        // A dashboard edit, or tags read again from an unchanged file. A track never analysed was
        // counted when it was added, or is left to the next scheduled run or library scan (a file
        // ffmpeg cannot read).
        await _watcher.StartAsync(CancellationToken.None);
        Update(AnalysedTrack());
        var never = new Audio { Id = Guid.NewGuid(), Path = Path.Combine(_dir, "never.mp3") };
        File.WriteAllBytes(never.Path, new byte[99]);
        Update(never);
        _time.Advance(Quiet * 3);

        WaveformsQueued(Times.Never());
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
        var downloads = InMusic(new Folder { Id = Guid.NewGuid() });
        var album = InMusic(new MusicAlbum { Id = Guid.NewGuid() });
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
        var artist = InMusic(new MusicArtist { Id = Guid.NewGuid() });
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
        // The music library's folder ends its refresh before the scan ends: the root's refresh,
        // and then the post-scan tasks, still go on (LibraryManager.PerformLibraryValidation).
        var root = InMusic(new Folder { Id = Guid.NewGuid() });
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
        var album = InMusic(new MusicAlbum { Id = Guid.NewGuid() });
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
        Update(Track()); // a track it could be holding is saved: not its business with the option off
        Pass(Quiet);
        WaveformsQueued(Times.Once());
        _tasks.Verify(t => t.Cancel(It.IsAny<IScheduledTaskWorker>()), Times.Never());
    }

    [Fact]
    public async Task AudioNormalizationIsCancelledWhenATrackItMayHoldIsSavedAndRunsAgainLater()
    {
        // It saves whole rows of every track it measured (those with no level yet): a tag fix or
        // lyrics written meanwhile would be undone. Jellyfin raises ItemUpdated after the save
        // (LibraryManager.UpdateItemsAsync); Audio Normalization's own saves raise none.
        _settings.QueueAudioNormalizationOnNewTracks = true;
        _normalizationState = TaskState.Running;
        await _watcher.StartAsync(CancellationToken.None);
        Update(new Audio { Id = Guid.NewGuid(), Name = "Tag fixed" });
        _tasks.Verify(t => t.Cancel(_normalization.Object), Times.Once());
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("Tag fixed", StringComparison.Ordinal));

        _normalizationState = TaskState.Idle;
        Pass(Quiet - Tick);
        NormalizationQueued(Times.Never());
        Pass(Tick);
        NormalizationQueued(Times.Once());
        WaveformsQueued(Times.Never()); // no track was added
        // Said as a rerun, not as "0 music tracks added".
        var queued = Assert.Single(_log.Entries, e => e.Message.Contains("queued", StringComparison.Ordinal));
        Assert.Equal("Audio Normalization was cancelled while it ran, then the library quiet for 7 s: queued Audio Normalization again", queued.Message);
    }

    [Fact]
    public async Task AudioNormalizationIsCancelledOnlyForSavesOfItemsItMayHold()
    {
        _settings.QueueAudioNormalizationOnNewTracks = true;
        _normalizationState = TaskState.Running;
        await _watcher.StartAsync(CancellationToken.None);
        // Starting, or running beside a refresh, new tracks, or saves of items it never rewrites:
        // none of these is a reason.
        _tasks.Raise(t => t.TaskExecuting += null, _tasks.Object, new GenericEventArgs<IScheduledTaskWorker>(_normalization.Object));
        RefreshStarts(InMusic(new MusicAlbum { Id = Guid.NewGuid() }));
        Add(Track());
        Update(new Audio { Id = Guid.NewGuid(), LUFS = -14.2f });
        Update(new MusicAlbum { Id = Guid.NewGuid(), LUFS = -11.7f });
        Update(new Movie { Id = Guid.NewGuid() });
        Update(new AudioBook { Id = Guid.NewGuid() });
        _tasks.Verify(t => t.Cancel(It.IsAny<IScheduledTaskWorker>()), Times.Never());

        // An album with no level yet is one it may hold.
        Update(new MusicAlbum { Id = Guid.NewGuid() });
        _tasks.Verify(t => t.Cancel(_normalization.Object), Times.Once());
    }

    [Fact]
    public async Task NoCancellingUnlessItIsRunning()
    {
        _settings.QueueAudioNormalizationOnNewTracks = true;
        await _watcher.StartAsync(CancellationToken.None);
        Update(Track());
        _normalizationState = TaskState.Cancelling;
        Update(Track());
        _tasks.Verify(t => t.Cancel(It.IsAny<IScheduledTaskWorker>()), Times.Never());
    }

    [Fact]
    public async Task ACancelThatFailsIsLoggedNeverThrown()
    {
        // The run may end between the check and the cancel (ScheduledTaskWorker.Cancel throws).
        _settings.QueueAudioNormalizationOnNewTracks = true;
        _normalizationState = TaskState.Running;
        _tasks.Setup(t => t.Cancel(It.IsAny<IScheduledTaskWorker>())).Throws(new InvalidOperationException("not running"));
        await _watcher.StartAsync(CancellationToken.None);

        Assert.Null(Record.Exception(() => Update(Track())));
        var warning = Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning);
        Assert.Equal("not running", warning.Exception?.Message);
    }

    [Fact]
    public async Task RepeatedCancelsAreWarnedAboutUntilItCompletes()
    {
        _settings.QueueAudioNormalizationOnNewTracks = true;
        _normalizationState = TaskState.Running;
        await _watcher.StartAsync(CancellationToken.None);
        Update(Track());
        Update(Track());
        Assert.Equal(
            new[] { LogLevel.Information, LogLevel.Warning },
            _log.Entries.Where(e => e.Message.StartsWith("Cancelled", StringComparison.Ordinal)).Select(e => e.Level));
        Assert.Contains("cancel 2 since", _log.Entries[^1].Message, StringComparison.Ordinal);

        // A cancelled or failed end is not a completion; a completed one starts the count again.
        Completes(_normalization, TaskCompletionStatus.Cancelled);
        Update(Track());
        Completes(_normalization, TaskCompletionStatus.Completed);
        Completes(Worker("RefreshLibrary"), TaskCompletionStatus.Completed);
        Update(Track());
        Assert.Equal(
            new[] { LogLevel.Information, LogLevel.Warning, LogLevel.Warning, LogLevel.Information },
            _log.Entries.Where(e => e.Message.StartsWith("Cancelled", StringComparison.Ordinal)).Select(e => e.Level));
    }

    [Fact]
    public async Task ARunHeldTooLongIsReportedOnce()
    {
        // A refresh whose end never comes would hold new tracks for ever: say so in the log.
        await _watcher.StartAsync(CancellationToken.None);
        RefreshStarts(InMusic(new MusicAlbum { Id = Guid.NewGuid() }));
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
        // Every library's own folder is a plain Folder (FolderResolver): only those of music
        // libraries count, or film and subtitle downloads would hold the run.
        await _watcher.StartAsync(CancellationToken.None);
        RefreshStarts(new Season { Id = Guid.NewGuid() });
        RefreshStarts(new Folder { Id = Guid.NewGuid() });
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
        library.Setup(l => l.GetContentType(It.IsAny<BaseItem>())).Returns(CollectionType.music);
        var providers = new Mock<IProviderManager>(MockBehavior.Strict);
        providers.SetupAdd(p => p.RefreshStarted += It.IsAny<EventHandler<GenericEventArgs<BaseItem>>>());
        providers.SetupAdd(p => p.RefreshCompleted += It.IsAny<EventHandler<GenericEventArgs<BaseItem>>>());
        providers.SetupRemove(p => p.RefreshStarted -= It.IsAny<EventHandler<GenericEventArgs<BaseItem>>>());
        providers.SetupRemove(p => p.RefreshCompleted -= It.IsAny<EventHandler<GenericEventArgs<BaseItem>>>());
        var tasks = new Mock<ITaskManager>(MockBehavior.Strict);
        tasks.SetupAdd(t => t.TaskCompleted += It.IsAny<EventHandler<TaskCompletionEventArgs>>());
        tasks.SetupRemove(t => t.TaskCompleted -= It.IsAny<EventHandler<TaskCompletionEventArgs>>());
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
        tasks.VerifyAdd(t => t.TaskCompleted += It.IsAny<EventHandler<TaskCompletionEventArgs>>(), Times.Once());
        tasks.VerifyRemove(t => t.TaskCompleted -= It.IsAny<EventHandler<TaskCompletionEventArgs>>(), Times.Once());
        tasks.VerifyNoOtherCalls();
        library.VerifyAdd(l => l.ItemAdded += It.IsAny<EventHandler<ItemChangeEventArgs>>(), Times.Once());
        library.VerifyAdd(l => l.ItemUpdated += It.IsAny<EventHandler<ItemChangeEventArgs>>(), Times.Once());
        library.VerifyRemove(l => l.ItemAdded -= It.IsAny<EventHandler<ItemChangeEventArgs>>(), Times.Once());
        library.VerifyRemove(l => l.ItemUpdated -= It.IsAny<EventHandler<ItemChangeEventArgs>>(), Times.Once());
        library.VerifyGet(l => l.IsScanRunning, Times.AtLeastOnce());
        library.Verify(l => l.GetContentType(album), Times.Once());
        library.VerifyNoOtherCalls();
        providers.VerifyAdd(p => p.RefreshStarted += It.IsAny<EventHandler<GenericEventArgs<BaseItem>>>(), Times.Once());
        providers.VerifyAdd(p => p.RefreshCompleted += It.IsAny<EventHandler<GenericEventArgs<BaseItem>>>(), Times.Once());
        providers.VerifyRemove(p => p.RefreshStarted -= It.IsAny<EventHandler<GenericEventArgs<BaseItem>>>(), Times.Once());
        providers.VerifyRemove(p => p.RefreshCompleted -= It.IsAny<EventHandler<GenericEventArgs<BaseItem>>>(), Times.Once());
        providers.VerifyNoOtherCalls();

        // And it is given nothing it could write with: no item repository, and of the store only
        // its read-only question.
        var needs = typeof(NewTrackWatcher).GetConstructors().Single().GetParameters().Select(p => p.ParameterType);
        Assert.Equal(new[] { typeof(ILibraryManager), typeof(ITaskManager), typeof(IProviderManager), typeof(IAnalysedFiles), typeof(ILogger<NewTrackWatcher>) }, needs);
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
