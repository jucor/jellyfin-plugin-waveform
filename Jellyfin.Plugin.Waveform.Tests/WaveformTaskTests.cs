using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Waveform.Tests;

// 0.2 s slices and 1 decimal, unlike the plugin's defaults.
public sealed class WaveformTaskTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("waveform-task-").FullName;
    private readonly string _ffmpegLog;
    private readonly string _au;
    private readonly WaveformStore _store;
    private readonly Mock<ILibraryManager> _library = new();
    private readonly Mock<IUserManager> _users = new();
    private readonly Mock<IUserDataManager> _userData = new();
    private readonly List<double> _progress = new();
    private InternalItemsQuery? _query;

    public WaveformTaskTests()
    {
        _store = new WaveformStore(Path.Combine(_dir, "waveforms"), 0.2, 1);
        _ffmpegLog = Path.Combine(_dir, "ffmpeg.log");
        // 20 Hz mono, 8 frames: two 0.2 s slices peaking at 0.3 and 0.66.
        _au = Path.Combine(_dir, "out.au");
        File.WriteAllBytes(_au, TestAudio.Au(20, 1, new[] { 0.3f, 0f, 0f, 0f, -0.66f, 0f, 0f, 0f }));
    }

    private string Script => $"""
        while [ "$1" != "-i" ]; do shift; done
        printf '%s\n' "$2" >> '{_ffmpegLog}'
        {OnDecode}
        case "$2" in
          *bad*) echo 'Invalid data found when processing input' >&2; exit 1 ;;
          *slow*) exec sleep 60 ;;
        esac
        cat '{_au}'
        """;

    // Shell the fake ffmpeg runs as it starts decoding a file, which is "$2".
    private string OnDecode { get; set; } = string.Empty;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    private Audio Track(string name, int addedDaysAgo = 100)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, new byte[100 + name.Length]);
        // A fixed date: equal ones must keep the library's order.
        return new Audio { Id = Guid.NewGuid(), Path = path, DateCreated = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(-addedDaysAgo) };
    }

    /// <summary>A user who played these tracks, each so many hours ago.</summary>
    private User Listener(string name, params (Audio Track, double HoursAgo)[] plays)
    {
        var user = new User(name, "Default", "Default");
        _library.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.User == user && q.IsPlayed == true)))
            .Returns(plays.Select(p => (BaseItem)p.Track).ToList());
        foreach (var (track, hoursAgo) in plays)
        {
            _userData.Setup(d => d.GetUserData(user, track))
                .Returns(new UserItemData { Key = track.Id.ToString(), Played = true, PlayCount = 1, LastPlayedDate = DateTime.UtcNow.AddHours(-hoursAgo) });
        }

        return user;
    }

    private string[] Analysed() => File.Exists(_ffmpegLog) ? File.ReadAllLines(_ffmpegLog) : Array.Empty<string>();

    private Task Run(CancellationToken cancellationToken, params BaseItem[] tracks) => Run(cancellationToken, Array.Empty<User>(), tracks);

    private Task Run(CancellationToken cancellationToken, User[] users, params BaseItem[] tracks)
    {
        _library.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.User == null)))
            .Callback<InternalItemsQuery>(q => _query = q)
            .Returns(tracks);
        _users.Setup(u => u.GetUsers()).Returns(users);
        return NewTask().ExecuteAsync(new Recorder(_progress), cancellationToken);
    }

    // Not Tunables.TriesPerRun, so no test can pass by falling back to it.
    private const int TriesPerRun = 3;

    private WaveformTask NewTask() => new(
        _library.Object,
        _store,
        TestAudio.FakeFfmpeg(_dir, Script, TimeSpan.FromSeconds(30)),
        _users.Object,
        _userData.Object,
        Mock.Of<ILocalizationManager>(),
        NullLogger<WaveformTask>.Instance)
    {
        TriesPerRun = TriesPerRun,
    };

    private IReadOnlyList<double>? Samples(BaseItem track) => _store.ReadCurrent(track.Id, FileStamp.Of(track.Path))?.Samples;

    private IReadOnlyList<double>? Loudness(BaseItem track)
        => _store.ReadCurrent(track.Id, FileStamp.Of(track.Path)) is { } w && _store.HasCurrentLoudness(w) ? w.Loudness : null;

    [Fact]
    public async Task AnalysesEveryAudioTrackWithNoWaveformOrAStaleOne()
    {
        var fresh = Track("fresh.flac");
        var stale = Track("stale.flac");
        var added = Track("added.flac");
        _store.Write(fresh.Id, FileStamp.Of(fresh.Path)!, new[] { 0.9 }, new[] { -9.0 });
        _store.Write(stale.Id, FileStamp.Of(stale.Path)! with { Size = 1 }, new[] { 0.9 }, new[] { -9.0 });

        await Run(CancellationToken.None, fresh, stale, added);

        Assert.NotNull(_query);
        Assert.Equal(new[] { BaseItemKind.Audio }, _query!.IncludeItemTypes);
        Assert.True(_query.Recursive, "only the top level was asked for");
        Assert.False(_query.IsVirtualItem);
        Assert.Equal(new[] { stale.Path, added.Path }, Analysed());
        Assert.Equal(new[] { 0.3, 0.7 }, Samples(stale));
        Assert.Equal(new[] { 0.3, 0.7 }, Samples(added));
        Assert.Equal(new[] { 0.9 }, Samples(fresh));
        Assert.Equal(2, Loudness(added)?.Count);
    }

    [Fact]
    public async Task ATrackWithPeaksButNoLoudnessIsAnalysedAgain()
    {
        var old = Track("old.flac");
        _store.Write(old.Id, FileStamp.Of(old.Path)!, new[] { 0.9 });

        await Run(CancellationToken.None, old);

        Assert.Equal(new[] { old.Path }, Analysed());
        Assert.Equal(new[] { 0.3, 0.7 }, Samples(old));
        // 20 Hz mono, unweighted, two slices per window: slices 0-1, then 1 alone.
        Assert.Equal(new[] { -12.5, -10.3 }, Loudness(old));
    }

    [Fact]
    public async Task ATrackThatFailsIsSkippedAndTheOthersStillDone()
    {
        var bad = Track("bad.mp3");
        var good = Track("good.mp3");

        var exception = await Record.ExceptionAsync(() => Run(CancellationToken.None, bad, good));

        Assert.Null(exception);
        Assert.Equal(new[] { bad.Path, good.Path }, Analysed());
        Assert.Null(Samples(bad));
        Assert.Equal(new[] { 0.3, 0.7 }, Samples(good));
    }

    [Fact]
    public async Task ATrackWithNoPathIsLeftAlone()
    {
        var channel = new Audio { Id = Guid.NewGuid(), Path = null };
        var good = Track("good.flac");

        var exception = await Record.ExceptionAsync(() => Run(CancellationToken.None, channel, good));

        Assert.Null(exception);
        Assert.Equal(new[] { good.Path }, Analysed());
    }

    [Fact]
    public async Task AfterARunOnlyTheListedTracksKeepAWaveform()
    {
        var kept = Track("kept.flac");
        var removed = Guid.Parse("9f9f9f9f-0000-4000-8000-123456789abc");
        _store.Write(removed, FileStamp.Of(kept.Path)!, new[] { 0.4 });

        await Run(CancellationToken.None, kept);

        Assert.Null(_store.ReadCurrent(removed, FileStamp.Of(kept.Path)));
        Assert.NotNull(Samples(kept));
    }

    [Fact]
    public async Task ATrackWhoseFileIsGoneIsLeftAlone()
    {
        var gone = Track("gone.flac");
        File.Delete(gone.Path);
        var good = Track("good.flac");

        await Run(CancellationToken.None, gone, good);

        Assert.Equal(new[] { good.Path }, Analysed());
    }

    [Fact]
    public async Task TracksPlayedMostRecentlyComeFirstThenTheNewestAdded()
    {
        // A first pass over a whole library takes hours: what is played gets its waveform first.
        // The latest play by anyone counts: alice played "both" 30 h ago, bob 3 h ago, so it
        // comes before what alice alone played 10 h ago (first user, last user or earliest play
        // would all order these differently).
        var old = Track("old.flac", addedDaysAgo: 300);
        var playedLastWeek = Track("last-week.flac", addedDaysAgo: 200);
        var playedByBoth = Track("both.flac", addedDaysAgo: 250);
        var playedTenHoursAgo = Track("ten-hours.flac", addedDaysAgo: 260);
        var addedYesterday = Track("yesterday.flac", addedDaysAgo: 1);
        var alice = Listener("alice", (playedLastWeek, 24 * 7), (playedByBoth, 30), (playedTenHoursAgo, 10));
        var bob = Listener("bob", (playedByBoth, 3), (playedLastWeek, 24 * 8));

        await Run(CancellationToken.None, new[] { alice, bob }, old, playedLastWeek, addedYesterday, playedTenHoursAgo, playedByBoth);

        Assert.Equal(new[] { playedByBoth.Path, playedTenHoursAgo.Path, playedLastWeek.Path, addedYesterday.Path, old.Path }, Analysed());
    }

    [Fact]
    public async Task TracksAddedDuringARunAreDoneBeforeItEnds()
    {
        // A scan that ends during a long run cannot queue another (Jellyfin drops it), so the run
        // looks at the library again before it ends.
        var first = Track("first.flac");
        var added = Track("added.flac");
        _library.SetupSequence(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.User == null)))
            .Returns(new BaseItem[] { first })
            .Returns(new BaseItem[] { first, added })
            .Returns(new BaseItem[] { first, added });
        _users.Setup(u => u.GetUsers()).Returns(Array.Empty<User>());

        await NewTask().ExecuteAsync(new Recorder(_progress), CancellationToken.None);

        Assert.Equal(new[] { first.Path, added.Path }, Analysed());
        Assert.NotNull(Loudness(added));
    }

    [Fact]
    public async Task ATrackRewrittenBeforeTheRunReachesItIsStoredUnderItsNewStamp()
    {
        // A tagger rewrites the tracks of a batch while the run that analyses them goes on: what
        // the run decodes is the new file, so it must be stored under the new file's stamp.
        var first = Track("first.flac");
        var later = Track("later.flac");
        OnDecode = $"case \"$2\" in *first*) printf 'tags' >> '{later.Path}' ;; esac";

        await Run(CancellationToken.None, first, later);

        Assert.NotNull(Samples(later));
        Assert.Equal(new[] { first.Path, later.Path }, Analysed()); // each decoded once
    }

    [Fact]
    public async Task ATrackRewrittenAfterItWasDoneIsDoneAgainBeforeTheRunEnds()
    {
        // The watcher's request for another run is dropped if some other task ends while this
        // one runs (TaskManager.ExecuteQueuedTasks), so the run itself must look again.
        var first = Track("first.flac");
        var second = Track("second.flac");
        OnDecode = $"case \"$2\" in *second*) printf 'tags' >> '{first.Path}' ;; esac";

        await Run(CancellationToken.None, first, second);

        Assert.NotNull(Samples(first));
        Assert.Equal(new[] { first.Path, second.Path, first.Path }, Analysed());
    }

    [Fact]
    public async Task AFileStillBeingWrittenEndsTheRunAfterSoManyTries()
    {
        // A download or a copy still writing into the library changes the file during every
        // decode: the run must end all the same, and leave it to the next run.
        var growing = Track("growing.flac");
        OnDecode = "printf 'more' >> \"$2\"";
        using var cancel = new CancellationTokenSource();
        var run = Run(cancel.Token, growing);

        var ended = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10))) == run;
        await cancel.CancelAsync();
        await Record.ExceptionAsync(() => run);

        Assert.True(ended, "the run never ended");
        Assert.Equal(Enumerable.Repeat(growing.Path, TriesPerRun), Analysed());
    }

    [Fact]
    public async Task AStoreThatCannotWriteStopsTheRun()
    {
        // Rather than decode the whole library for nothing.
        Directory.CreateDirectory(Path.Combine(_dir, "waveforms", "waveforms.db"));

        await Assert.ThrowsAnyAsync<SqliteException>(() => Run(CancellationToken.None, Track("one.flac"), Track("two.flac")));

        Assert.Single(Analysed());
    }

    [Fact]
    public async Task ADamagedDatabaseIsSetAsideAndTheRunGoesOn()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "waveforms"));
        File.WriteAllText(Path.Combine(_dir, "waveforms", "waveforms.db"), "not a database, but quite long enough to be read as one: " + new string('x', 200));
        var track = Track("one.flac");

        await Run(CancellationToken.None, track);

        Assert.Equal(new[] { track.Path }, Analysed());
        Assert.NotNull(Loudness(track));
        Assert.Single(Directory.GetFiles(Path.Combine(_dir, "waveforms"), "waveforms.db.damaged-*"));
    }

    [Fact]
    public async Task ReportsProgressAfterEachTrack()
    {
        await Run(CancellationToken.None, Track("one.flac"), Track("two.flac"), Track("three.flac"), Track("four.flac"));
        Assert.Equal(new[] { 25.0, 50.0, 75.0, 100.0 }, _progress);
    }

    [Fact]
    public async Task StopsWhenCancelled()
    {
        var slow = Track("slow.flac");
        var next = Track("next.flac");
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(cancel.Token, slow, next));

        Assert.Equal(new[] { slow.Path }, Analysed());
        Assert.Null(Samples(next));
    }

    private sealed class Recorder(List<double> values) : IProgress<double>
    {
        public void Report(double value) => values.Add(value);
    }
}
