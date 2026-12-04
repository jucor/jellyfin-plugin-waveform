using System;
using System.IO;
using System.Linq;
using Xunit;

namespace Jellyfin.Plugin.Waveform.Tests;

// 0.25 s per sample and 2 decimals, unlike the plugin's defaults.
public sealed class WaveformStoreTests : IDisposable
{
    private const double Slice = 0.25;
    private const int Decimals = 2;

    private static readonly Guid Item = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
    private static readonly FileStamp Source = new(new DateTime(2025, 7, 14, 9, 8, 7, DateTimeKind.Utc).AddTicks(1234567), 4_812_345);

    private readonly string _dir = Directory.CreateTempSubdirectory("waveform-store-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private WaveformStore Store(double slice = Slice) => new(_dir, slice, Decimals);

    [Fact]
    public void WritesOneJsonFilePerItemWithTheSourceStampAndRoundedSamples()
    {
        Store().Write(Item, Source, new[] { 0.123456, 0.98765, 0.5, 0.0 });

        var file = Path.Combine(_dir, "0f8fad5bd9cb469fa16570867728950e.json");
        Assert.Equal(file, Store().PathOf(Item));
        Assert.True(File.Exists(file), "no file named after the item id");
        Assert.Equal(
            "{\"DateModified\":\"2025-07-14T09:08:07.1234567Z\",\"Size\":4812345,\"SampleDuration\":0.25,\"Samples\":[0.12,0.99,0.5,0]}",
            File.ReadAllText(file));
    }

    [Fact]
    public void KeepsTheLoudnessRoundedWithItsWindow()
    {
        var store = new WaveformStore(_dir, Slice, Decimals, loudnessWindowDuration: 0.75, loudnessDecimals: 0);
        store.Write(Item, Source, new[] { 0.5, 0.25 }, new[] { -23.46, -70.0 });

        Assert.Equal(
            "{\"DateModified\":\"2025-07-14T09:08:07.1234567Z\",\"Size\":4812345,\"SampleDuration\":0.25,\"Samples\":[0.5,0.25],"
            + "\"LoudnessWindowDuration\":0.75,\"Loudness\":[-23,-70]}",
            File.ReadAllText(store.PathOf(Item)));
        var waveform = store.ReadCurrent(Item, Source);
        Assert.NotNull(waveform);
        Assert.True(store.HasCurrentLoudness(waveform!), "the loudness just written is not served");
        Assert.Equal(new[] { -23.0, -70.0 }, waveform!.Loudness);
    }

    [Fact]
    public void TheWindowServedIsTheWindowMeasured()
    {
        // Windows are measured in whole slices: 0.25 s over 0.1 s slices is 3 slices.
        Assert.Equal(0.3, new WaveformStore(_dir, 0.1, Decimals, loudnessWindowDuration: 0.25).LoudnessWindowDuration);
        Assert.Equal(0.4, new WaveformStore(_dir, 0.1, Decimals, loudnessWindowDuration: 0.4).LoudnessWindowDuration);
    }

    [Fact]
    public void AFileWithNoSamplesIsNoWaveformRatherThanAnError()
    {
        // Valid JSON the plugin never writes.
        File.WriteAllText(Store().PathOf(Item), "{\"DateModified\":\"2025-07-14T09:08:07.1234567Z\",\"Size\":4812345,\"SampleDuration\":0.25,\"Samples\":null}");
        StoredWaveform? waveform = null;
        Assert.Null(Record.Exception(() => waveform = Store().ReadCurrent(Item, Source)));
        Assert.Null(waveform);
    }

    [Fact]
    public void AWaveformWithoutLoudnessIsCurrentButHasNoLoudness()
    {
        // Written by version 1.1: the peaks are still served while the loudness is computed.
        var store = new WaveformStore(_dir, Slice, Decimals, loudnessWindowDuration: 0.75);
        store.Write(Item, Source, new[] { 0.25 });

        var waveform = store.ReadCurrent(Item, Source);
        Assert.NotNull(waveform);
        Assert.False(store.HasCurrentLoudness(waveform!), "a waveform without loudness claims to have one");
    }

    [Fact]
    public void LoudnessMeasuredOverAnotherWindowIsStale()
    {
        new WaveformStore(_dir, Slice, Decimals, loudnessWindowDuration: 0.75).Write(Item, Source, new[] { 0.25 }, new[] { -20.0 });

        var store = new WaveformStore(_dir, Slice, Decimals, loudnessWindowDuration: 0.5);
        var waveform = store.ReadCurrent(Item, Source);
        Assert.NotNull(waveform);
        Assert.False(store.HasCurrentLoudness(waveform!), "a loudness measured over 0.75 s is served as 0.5 s");
    }

    [Fact]
    public void LoudnessOfAnotherLengthThanThePeaksIsNotServed()
    {
        var store = new WaveformStore(_dir, Slice, Decimals, loudnessWindowDuration: 0.75);
        store.Write(Item, Source, new[] { 0.25, 0.5 }, new[] { -20.0 });
        Assert.False(store.HasCurrentLoudness(store.ReadCurrent(Item, Source)!), "a loudness missing a value is served");
    }

    [Fact]
    public void ReadsBackTheWaveformOfAnUnchangedFile()
    {
        Store().Write(Item, Source, new[] { 0.25, 0.75 });

        var waveform = Store().ReadCurrent(Item, Source with { });

        Assert.NotNull(waveform);
        Assert.Equal(Slice, waveform!.SampleDuration);
        Assert.Equal(new[] { 0.25, 0.75 }, waveform.Samples);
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
    public void NoWaveformWhenTheSourceFileIsGone()
    {
        Store().Write(Item, Source, new[] { 0.25 });
        Assert.Null(Store().ReadCurrent(Item, null));
    }

    [Fact]
    public void NoWaveformForAnItemNeverAnalysed()
    {
        var exception = Record.Exception(() => Assert.Null(Store().ReadCurrent(Guid.NewGuid(), Source)));
        Assert.Null(exception);
    }

    [Fact]
    public void ACorruptFileIsNoWaveformRatherThanAnError()
    {
        File.WriteAllText(Store().PathOf(Item), "{\"DateModified\":\"2025-07-14T09:08:07.1234567Z\",\"Si");
        StoredWaveform? waveform = null;
        var exception = Record.Exception(() => waveform = Store().ReadCurrent(Item, Source));
        Assert.Null(exception);
        Assert.Null(waveform);
    }

    [Fact]
    public void CreatesItsFolderOnTheFirstWrite()
    {
        var store = new WaveformStore(Path.Combine(_dir, "not", "yet"), Slice, Decimals);
        var exception = Record.Exception(() => store.Write(Item, Source, new[] { 0.25 }));
        Assert.Null(exception);
        Assert.NotNull(store.ReadCurrent(Item, Source));
    }

    [Fact]
    public void LeavesNoTemporaryFileBehind()
    {
        Store().Write(Item, Source, new[] { 0.25 });
        Store().Write(Item, Source, new[] { 0.5 });
        Assert.Equal(new[] { Path.GetFileName(Store().PathOf(Item)) }, Directory.GetFiles(_dir).Select(Path.GetFileName));
        Assert.Equal(new[] { 0.5 }, Store().ReadCurrent(Item, Source)!.Samples);
    }

    [Fact]
    public void DeleteRemovesTheFile()
    {
        Store().Write(Item, Source, new[] { 0.25 });
        Store().Delete(Item);
        Assert.False(File.Exists(Store().PathOf(Item)), "the waveform file is still there");
    }

    [Fact]
    public void DeletingWhatWasNeverWrittenIsNotAnError()
    {
        var store = new WaveformStore(Path.Combine(_dir, "never", "created"), Slice, Decimals);
        Assert.Null(Record.Exception(() => store.Delete(Item)));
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

    [Fact]
    public void PruneKeepsListedItemsAndDeletesTheRest()
    {
        var other = Guid.Parse("1e2d3c4b-5a69-4788-9900-aabbccddeeff");
        Store().Write(Item, Source, new[] { 0.25 });
        Store().Write(other, Source, new[] { 0.5 });
        File.WriteAllText(Store().PathOf(other) + ".tmp", "{\"Si");
        File.WriteAllText(Path.Combine(_dir, "notes.txt"), "not ours to delete");

        Store().Prune(new[] { Item });

        Assert.Equal(
            new[] { "0f8fad5bd9cb469fa16570867728950e.json", "notes.txt" },
            Directory.GetFiles(_dir).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void PruningAStoreNeverWrittenIsNotAnError()
    {
        var store = new WaveformStore(Path.Combine(_dir, "never", "created"), Slice, Decimals);
        Assert.Null(Record.Exception(() => store.Prune(new[] { Item })));
    }
}
