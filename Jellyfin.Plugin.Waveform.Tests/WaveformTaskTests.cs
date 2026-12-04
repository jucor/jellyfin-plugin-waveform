using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Waveform.Tests;

// 0.2 s slices and 1 decimal, unlike the plugin's defaults.
public sealed class WaveformTaskTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("waveform-task-").FullName;
    private readonly string _ffmpegLog;
    private readonly WaveformStore _store;
    private readonly Mock<ILibraryManager> _library = new();
    private readonly List<double> _progress = new();
    private InternalItemsQuery? _query;

    public WaveformTaskTests()
    {
        _store = new WaveformStore(Path.Combine(_dir, "waveforms"), 0.2, 1);
        _ffmpegLog = Path.Combine(_dir, "ffmpeg.log");
        // 20 Hz mono, 8 frames: two 0.2 s slices peaking at 0.3 and 0.66.
        var au = Path.Combine(_dir, "out.au");
        File.WriteAllBytes(au, TestAudio.Au(20, 1, new[] { 0.3f, 0f, 0f, 0f, -0.66f, 0f, 0f, 0f }));
        Script = $"""
            while [ "$1" != "-i" ]; do shift; done
            printf '%s\n' "$2" >> '{_ffmpegLog}'
            case "$2" in
              *bad*) echo 'Invalid data found when processing input' >&2; exit 1 ;;
              *slow*) exec sleep 60 ;;
            esac
            cat '{au}'
            """;
    }

    private string Script { get; }

    public void Dispose() => Directory.Delete(_dir, true);

    private Audio Track(string name)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, new byte[100 + name.Length]);
        return new Audio { Id = Guid.NewGuid(), Path = path };
    }

    private string[] Analysed() => File.Exists(_ffmpegLog) ? File.ReadAllLines(_ffmpegLog) : Array.Empty<string>();

    private Task Run(CancellationToken cancellationToken, params BaseItem[] tracks)
    {
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Callback<InternalItemsQuery>(q => _query = q)
            .Returns(tracks);
        var task = new WaveformTask(
            _library.Object,
            _store,
            TestAudio.FakeFfmpeg(_dir, Script, TimeSpan.FromSeconds(30)),
            Mock.Of<ILocalizationManager>(),
            NullLogger<WaveformTask>.Instance);
        return task.ExecuteAsync(new Recorder(_progress), cancellationToken);
    }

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

        Assert.False(File.Exists(_store.PathOf(removed)), "the waveform of a track no longer in the library is still there");
        Assert.True(File.Exists(_store.PathOf(kept.Id)), "the listed track has no waveform");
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
