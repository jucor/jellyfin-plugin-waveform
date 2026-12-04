using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Jellyfin.Plugin.Waveform.Tests;

// 0.25 s per sample, 2 decimals and a 0.75 s loudness window, unlike the plugin's defaults.
public sealed class WaveformStoreTests : IDisposable
{
    private const double Slice = 0.25;
    private const int Decimals = 2;
    private const double Window = 0.75;

    private static readonly Guid Item = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
    private static readonly Guid Other = Guid.Parse("1e2d3c4b-5a69-4788-9900-aabbccddeeff");
    private static readonly FileStamp Source = new(new DateTime(2025, 7, 14, 9, 8, 7, DateTimeKind.Utc).AddTicks(1234567), 4_812_345);

    private readonly string _dir = Directory.CreateTempSubdirectory("waveform-store-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    private WaveformStore Store(double slice = Slice, double window = Window, int loudnessDecimals = 1)
        => new(_dir, slice, Decimals, window, loudnessDecimals);

    /// <summary>A file as versions 1.1 and 1.2 kept it: one JSON per track, named after its id.</summary>
    private string Legacy(Guid itemId, FileStamp source, double[] samples, double[]? loudness = null, double? window = Window)
    {
        var path = Path.Combine(_dir, itemId.ToString("N") + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(new StoredWaveform
        {
            DateModified = source.DateModified,
            Size = source.Size,
            SampleDuration = Slice,
            Samples = samples,
            LoudnessWindowDuration = loudness is null ? null : window,
            Loudness = loudness,
        }));
        return path;
    }

    private string[] Files() => Directory.GetFiles(_dir).Select(Path.GetFileName).Order().ToArray()!;

    [Fact]
    public void KeepsEveryTrackInOneDatabaseFile()
    {
        Store().Write(Item, Source, new[] { 0.5 }, new[] { -20.0 });
        Store().Write(Other, Source, new[] { 0.25 });

        Assert.Equal(Path.Combine(_dir, "waveforms.db"), Store().DatabasePath);
        Assert.True(File.Exists(Store().DatabasePath), "no database file");
        Assert.DoesNotContain(Files(), f => f.EndsWith(".json", StringComparison.Ordinal));
    }

    [Fact]
    public void ReadsBackTheStampAndTheRoundedSamples()
    {
        Store().Write(Item, Source, new[] { 0.123456, 0.98765, 0.5, 0.0 });

        var waveform = Store().ReadCurrent(Item, Source with { });

        Assert.NotNull(waveform);
        Assert.Equal(Source.DateModified, waveform!.DateModified);
        Assert.Equal(Source.Size, waveform.Size);
        Assert.Equal(Slice, waveform.SampleDuration);
        Assert.Equal(new[] { 0.12, 0.99, 0.5, 0.0 }, waveform.Samples);
        Assert.Null(waveform.Loudness);
    }

    [Fact]
    public void KeepsTheLoudnessRoundedWithItsWindow()
    {
        var store = Store(loudnessDecimals: 0);
        store.Write(Item, Source, new[] { 0.5, 0.25 }, new[] { -23.46, -70.0 });

        var waveform = store.ReadCurrent(Item, Source);
        Assert.NotNull(waveform);
        Assert.Equal(Window, waveform!.LoudnessWindowDuration);
        Assert.Equal(new[] { -23.0, -70.0 }, waveform.Loudness);
        Assert.True(store.HasCurrentLoudness(waveform), "the loudness just written is not served");
    }

    [Fact]
    public void WritingAgainReplaces()
    {
        Store().Write(Item, Source, new[] { 0.25 }, new[] { -30.0 });
        Store().Write(Item, Source, new[] { 0.5 });
        var waveform = Store().ReadCurrent(Item, Source);
        Assert.Equal(new[] { 0.5 }, waveform!.Samples);
        Assert.Null(waveform.Loudness);
    }

    [Fact]
    public void AWaveformOfAFileModifiedSinceIsStale()
    {
        Store().Write(Item, Source, new[] { 0.25 });
        Assert.Null(Store().ReadCurrent(Item, Source with { DateModified = Source.DateModified.AddTicks(1) }));
    }

    [Fact]
    public void AWaveformOfAFileOfAnotherSizeIsStale()
    {
        Store().Write(Item, Source, new[] { 0.25 });
        Assert.Null(Store().ReadCurrent(Item, Source with { Size = Source.Size + 1 }));
    }

    [Fact]
    public void AWaveformComputedWithAnotherSampleDurationIsStale()
    {
        Store(slice: 0.5).Write(Item, Source, new[] { 0.25 });
        Assert.Null(Store().ReadCurrent(Item, Source));
    }

    [Fact]
    public void NoWaveformWhenTheSourceFileIsGoneOrForAnItemNeverAnalysed()
    {
        Store().Write(Item, Source, new[] { 0.25 });
        Assert.Null(Store().ReadCurrent(Item, null));
        Assert.Null(Store().ReadCurrent(Guid.NewGuid(), Source));
    }

    [Fact]
    public void AWaveformWithoutLoudnessIsCurrentButHasNoLoudness()
    {
        Store().Write(Item, Source, new[] { 0.25 });
        var waveform = Store().ReadCurrent(Item, Source);
        Assert.NotNull(waveform);
        Assert.False(Store().HasCurrentLoudness(waveform!), "a waveform without loudness claims to have one");
    }

    [Fact]
    public void LoudnessMeasuredOverAnotherWindowIsStale()
    {
        Store(window: 0.75).Write(Item, Source, new[] { 0.25 }, new[] { -20.0 });
        var store = Store(window: 0.5);
        Assert.False(store.HasCurrentLoudness(store.ReadCurrent(Item, Source)!), "a loudness measured over 0.75 s is served as 0.5 s");
    }

    [Fact]
    public void LoudnessOfAnotherLengthThanThePeaksIsNotServed()
    {
        Store().Write(Item, Source, new[] { 0.25, 0.5 }, new[] { -20.0 });
        Assert.False(Store().HasCurrentLoudness(Store().ReadCurrent(Item, Source)!), "a loudness missing a value is served");
    }

    [Fact]
    public void TheWindowServedIsTheWindowMeasured()
    {
        // Windows are measured in whole slices: 0.25 s over 0.1 s slices is 3 slices.
        Assert.Equal(0.3, new WaveformStore(_dir, 0.1, Decimals, 0.25).LoudnessWindowDuration);
        Assert.Equal(0.4, new WaveformStore(_dir, 0.1, Decimals, 0.4).LoudnessWindowDuration);
    }

    [Fact]
    public void ATrackNeedsAnalysisUnlessItHasCurrentPeaksAndLoudness()
    {
        var store = Store();
        Assert.True(store.NeedsAnalysis(Item, Source), "never analysed");
        store.Write(Item, Source, new[] { 0.25 });
        Assert.True(store.NeedsAnalysis(Item, Source), "no loudness");
        store.Write(Item, Source, new[] { 0.25 }, new[] { -20.0 });
        Assert.False(store.NeedsAnalysis(Item, Source), "peaks and loudness, current");
        Assert.True(store.NeedsAnalysis(Item, Source with { Size = 1 }), "the file changed size");
        Assert.True(store.NeedsAnalysis(Item, Source with { DateModified = Source.DateModified.AddTicks(1) }), "the file was modified");
        Assert.True(Store(window: 0.5).NeedsAnalysis(Item, Source), "another loudness window");
        Assert.True(Store(slice: 0.5).NeedsAnalysis(Item, Source), "another slice length");
    }

    [Fact]
    public void LoudnessOfAnotherLengthThanThePeaksNeedsAnalysis()
    {
        Store().Write(Item, Source, new[] { 0.25, 0.5 }, new[] { -20.0 });
        Assert.True(Store().NeedsAnalysis(Item, Source));
    }

    [Fact]
    public void ADamagedDatabaseIsNoWaveformRatherThanAnError()
    {
        File.WriteAllText(Path.Combine(_dir, "waveforms.db"), "not a database, but quite long enough to be read as one: " + new string('x', 200));
        StoredWaveform? waveform = null;
        Assert.Null(Record.Exception(() => waveform = Store().ReadCurrent(Item, Source)));
        Assert.Null(waveform);
    }

    [Fact]
    public void ADamagedDatabaseCanBeSetAsideAndStartedAfresh()
    {
        File.WriteAllText(Path.Combine(_dir, "waveforms.db"), "not a database, but quite long enough to be read as one: " + new string('x', 200));
        var store = Store();
        Assert.ThrowsAny<SqliteException>(() => store.NeedsAnalysis(Item, Source));

        store.SetAsideDamagedDatabase();

        Assert.Single(Files(), f => f.StartsWith("waveforms.db.damaged-", StringComparison.Ordinal));
        store.Write(Item, Source, new[] { 0.25 }, new[] { -20.0 });
        Assert.False(store.NeedsAnalysis(Item, Source));
    }

    [Fact]
    public void ADatabaseDeletedWhileTheServerRunsIsCreatedAgain()
    {
        var store = Store();
        store.Write(Item, Source, new[] { 0.25 });
        SqliteConnection.ClearAllPools();
        foreach (var file in Directory.GetFiles(_dir, "waveforms.db*"))
        {
            File.Delete(file);
        }

        Assert.Null(Record.Exception(() => store.Write(Other, Source, new[] { 0.5 })));
        Assert.Equal(new[] { 0.5 }, store.ReadCurrent(Other, Source)?.Samples);
    }

    [Fact]
    public void AFileFromAnEarlierVersionIsServedUntilImported()
    {
        // Between the upgrade and the task's next run, the peaks must not disappear.
        Legacy(Item, Source, new[] { 0.3, 0.7 });
        Assert.Equal(new[] { 0.3, 0.7 }, Store().ReadCurrent(Item, Source)?.Samples);
        Assert.Null(Store().ReadCurrent(Item, Source with { Size = 1 }));
    }

    [Fact]
    public void ImportMovesEarlierFilesIntoTheDatabase()
    {
        Legacy(Item, Source, new[] { 0.3, 0.7 }, new[] { -12.5, -10.3 });
        Legacy(Other, Source, new[] { 0.4 });
        File.WriteAllText(Path.Combine(_dir, "deadbeef000040008000000000000000.json"), "{\"DateModified\":\"20");
        File.WriteAllText(Path.Combine(_dir, Other.ToString("N") + ".json.tmp"), "{\"Si");
        File.WriteAllText(Path.Combine(_dir, "notes.txt"), "not ours to delete");

        var imported = Store().ImportLegacyFiles();

        Assert.Equal(2, imported);
        Assert.Equal(new[] { "notes.txt", "waveforms.db" }, Files().Where(f => !f.StartsWith("waveforms.db-", StringComparison.Ordinal)));
        // Kept aside, not deleted: going back to 1.2 is moving them back, not hours of analysis.
        Assert.Equal(
            new[] { Item.ToString("N") + ".json", Other.ToString("N") + ".json", "deadbeef000040008000000000000000.json" }.Order(),
            Directory.GetFiles(Path.Combine(_dir, "imported-from-1.2")).Select(Path.GetFileName).Order());
        var waveform = Store().ReadCurrent(Item, Source);
        Assert.Equal(new[] { 0.3, 0.7 }, waveform?.Samples);
        Assert.Equal(new[] { -12.5, -10.3 }, waveform?.Loudness);
        Assert.True(Store().HasCurrentLoudness(waveform!), "the imported loudness is not served");
        Assert.Equal(new[] { 0.4 }, Store().ReadCurrent(Other, Source)?.Samples);
        Assert.Equal(0, Store().ImportLegacyFiles());
    }

    [Fact]
    public void ADamagedEarlierFileIsNoWaveformRatherThanAnError()
    {
        File.WriteAllText(Path.Combine(_dir, Item.ToString("N") + ".json"), "{\"DateModified\":\"2025-07-14T09:08:07.1234567Z\",\"Si");
        File.WriteAllText(
            Path.Combine(_dir, Other.ToString("N") + ".json"),
            "{\"DateModified\":\"2025-07-14T09:08:07.1234567Z\",\"Size\":4812345,\"SampleDuration\":0.25,\"Samples\":null}");
        StoredWaveform? first = null, second = null;
        Assert.Null(Record.Exception(() => first = Store().ReadCurrent(Item, Source)));
        Assert.Null(Record.Exception(() => second = Store().ReadCurrent(Other, Source)));
        Assert.Null(first);
        Assert.Null(second);
    }

    [Fact]
    public void CreatesItsFolderOnTheFirstWrite()
    {
        var store = new WaveformStore(Path.Combine(_dir, "not", "yet"), Slice, Decimals);
        Assert.Null(Record.Exception(() => store.Write(Item, Source, new[] { 0.25 })));
        Assert.NotNull(store.ReadCurrent(Item, Source));
    }

    [Fact]
    public void ReadingAStoreNeverWrittenCreatesNothing()
    {
        var store = new WaveformStore(Path.Combine(_dir, "never", "created"), Slice, Decimals);
        Assert.Null(store.ReadCurrent(Item, Source));
        Assert.True(store.NeedsAnalysis(Item, Source));
        Assert.False(Directory.Exists(Path.Combine(_dir, "never")), "a read created the folder");
    }

    [Fact]
    public void DeleteRemovesTheTrackWhereverItIsKept()
    {
        Store().Write(Item, Source, new[] { 0.25 });
        var legacy = Legacy(Other, Source, new[] { 0.5 });
        Store().Delete(Item);
        Store().Delete(Other);
        Assert.Null(Store().ReadCurrent(Item, Source));
        Assert.False(File.Exists(legacy), "the earlier file is still there");
    }

    [Fact]
    public void DeletingWhatWasNeverWrittenIsNotAnError()
    {
        var store = new WaveformStore(Path.Combine(_dir, "never", "created"), Slice, Decimals);
        Assert.Null(Record.Exception(() => store.Delete(Item)));
    }

    [Fact]
    public void PruneKeepsListedItemsAndDeletesTheRest()
    {
        var gone = Guid.Parse("2f2f2f2f-0000-4000-8000-123456789abc");
        Store().Write(Item, Source, new[] { 0.25 });
        Store().Write(Other, Source, new[] { 0.5 });
        var legacy = Legacy(gone, Source, new[] { 0.6 });
        File.WriteAllText(Path.Combine(_dir, "notes.txt"), "not ours to delete");

        Store().Prune(new[] { Item });

        Assert.NotNull(Store().ReadCurrent(Item, Source));
        Assert.Null(Store().ReadCurrent(Other, Source));
        Assert.False(File.Exists(legacy), "the earlier file of a removed track is still there");
        Assert.True(File.Exists(Path.Combine(_dir, "notes.txt")), "a file not ours was deleted");
    }

    [Fact]
    public void PruningAStoreNeverWrittenIsNotAnError()
    {
        var store = new WaveformStore(Path.Combine(_dir, "never", "created"), Slice, Decimals);
        Assert.Null(Record.Exception(() => store.Prune(new[] { Item })));
    }

    [Fact]
    public void AFileStampIsItsLastWriteTimeAndSize()
    {
        var file = Path.Combine(_dir, "track.flac");
        File.WriteAllBytes(file, new byte[1234]);
        var written = new DateTime(2024, 2, 29, 23, 59, 58, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(file, written);

        Assert.Equal(new FileStamp(written, 1234), FileStamp.Of(file));
    }

    [Fact]
    public void AMissingFileHasNoStamp()
    {
        Assert.Null(FileStamp.Of(Path.Combine(_dir, "gone.flac")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void NoPathHasNoStamp(string? path)
    {
        // Channel audio can have no path (ChannelManager sets it from an optional media source).
        FileStamp? stamp = Source;
        Assert.Null(Record.Exception(() => stamp = FileStamp.Of(path)));
        Assert.Null(stamp);
    }
}
