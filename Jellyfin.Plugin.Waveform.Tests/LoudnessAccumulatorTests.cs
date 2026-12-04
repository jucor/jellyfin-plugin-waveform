using System;
using System.Linq;
using Xunit;

namespace Jellyfin.Plugin.Waveform.Tests;

public class LoudnessAccumulatorTests
{
    private const int Rate = 48000;
    private const double Slice = 0.1;
    private const double Window = 0.4;
    private const double Floor = Tunables.LoudnessFloor;

    /// <summary>A sine of the given peak level in dBFS in the listed channels, silence elsewhere and before <paramref name="start"/>.</summary>
    private static float[] Sine(int rate, int channels, double seconds, double dbfs, double start = 0, int[]? only = null, double hz = 1000)
    {
        var frames = (int)Math.Round(seconds * rate);
        var amplitude = Math.Pow(10, dbfs / 20);
        var samples = new float[frames * channels];
        for (var f = 0; f < frames; f++)
        {
            var t = (double)f / rate;
            var value = t < start ? 0f : (float)(amplitude * Math.Sin(2 * Math.PI * hz * (t - start)));
            for (var c = 0; c < channels; c++)
            {
                samples[(f * channels) + c] = only is null || only.Contains(c) ? value : 0f;
            }
        }

        return samples;
    }

    private static double[] Loudness(int rate, int channels, float[] samples, double slice = Slice, double window = Window)
    {
        var accumulator = new LoudnessAccumulator(rate, channels, slice, window);
        accumulator.Add(samples);
        return accumulator.Finish();
    }

    private static void AssertNear(double expected, double actual, double tolerance, string what)
        => Assert.True(Math.Abs(expected - actual) <= tolerance, $"{what}: expected {expected:F3} ± {tolerance}, got {actual:F3}");

    [Fact]
    public void AtFortyEightKilohertzTheFiltersAreThoseTabulatedInBs1770()
    {
        // ITU-R BS.1770-5, Annex 1, Tables 1 and 2.
        var shelf = KWeighting.Shelf(48000);
        var highPass = KWeighting.HighPass(48000);
        var expected = new[]
        {
            (1.53512485958697, shelf.B0), (-2.69169618940638, shelf.B1), (1.19839281085285, shelf.B2),
            (-1.69065929318241, shelf.A1), (0.73248077421585, shelf.A2),
            (1.0, highPass.B0), (-2.0, highPass.B1), (1.0, highPass.B2),
            (-1.99004745483398, highPass.A1), (0.99007225036621, highPass.A2),
        };
        foreach (var (want, got) in expected)
        {
            Assert.Equal(want, got, 12);
        }
    }

    [Theory]
    [InlineData(48000, -23.0)]
    [InlineData(44100, -23.0)]
    [InlineData(44100, -33.0)]
    public void AStereoKilohertzSineReadsItsLevelInLufs(int rate, double dbfs)
    {
        // EBU Tech 3341, test 1: a 1 kHz stereo sine at -23.0 dBFS reads M = -23.0 ± 0.1 LUFS.
        var values = Loudness(rate, 2, Sine(rate, 2, 3, dbfs));

        Assert.Equal(30, values.Length);
        foreach (var value in values[2..^3])
        {
            AssertNear(dbfs, value, 0.1, "steady tone");
        }
    }

    [Fact]
    public void EachValueCoversItsSliceTheOneBeforeAndTheTwoAfter()
    {
        // Silence until 1.0 s, then the tone: slice k's window is [(k - 1) * 0.1, (k + 3) * 0.1).
        var values = Loudness(Rate, 2, Sine(Rate, 2, 2, -23, start: 1.0));

        Assert.Equal(Floor, values[7]);
        AssertNear(-23 + (10 * Math.Log10(0.25)), values[8], 0.15, "slice 8, a quarter of its window in the tone");
        AssertNear(-23 + (10 * Math.Log10(0.50)), values[9], 0.15, "slice 9, half");
        AssertNear(-23 + (10 * Math.Log10(0.75)), values[10], 0.15, "slice 10, three quarters");
        AssertNear(-23, values[11], 0.1, "slice 11, all of it");
    }

    [Fact]
    public void AtTheEdgesOnlyTheAudioThereIsCounts()
    {
        // No silence is assumed before the start or after the end: the tone reads -23 throughout.
        var values = Loudness(Rate, 2, Sine(Rate, 2, 1, -23));

        Assert.Equal(10, values.Length);
        AssertNear(-23, values[0], 0.15, "first slice");
        AssertNear(-23, values[^1], 0.1, "last slice");
        AssertNear(-23, values[^2], 0.1, "last but one");
    }

    [Fact]
    public void WindowsAreRoundedToWholeSlices()
    {
        // 0.2 s slices: a 0.4 s window is two slices, [k * 0.2, (k + 2) * 0.2).
        var values = Loudness(8000, 2, Sine(8000, 2, 2, -23, start: 1.0), slice: 0.2, window: 0.4);

        Assert.Equal(10, values.Length);
        Assert.Equal(Floor, values[3]);
        AssertNear(-23 + (10 * Math.Log10(0.5)), values[4], 0.15, "slice 4, half its window in the tone");
        AssertNear(-23, values[5], 0.1, "slice 5");
    }

    [Fact]
    public void AWindowOfHalfASliceMoreIsRoundedUp()
    {
        // 0.25 s over 0.1 s slices is 3 slices, k - 1 to k + 1 (not 2, as banker's rounding would give).
        var values = Loudness(Rate, 2, Sine(Rate, 2, 2, -23, start: 1.0), window: 0.25);

        AssertNear(-23 + (10 * Math.Log10(1.0 / 3)), values[9], 0.15, "slice 9, a third of its window in the tone");
        AssertNear(-23 + (10 * Math.Log10(2.0 / 3)), values[10], 0.15, "slice 10, two thirds");
        AssertNear(-23, values[11], 0.1, "slice 11");
    }

    [Fact]
    public void SilenceAfterAudioLeavesTheFiltersAtExactlyZero()
    {
        // Otherwise their memory decays into denormal numbers, which x86 computes very slowly,
        // for as long as the silence lasts.
        var accumulator = new LoudnessAccumulator(44100, 2, Slice, Window);
        accumulator.Add(Sine(44100, 2, 1, -6));
        accumulator.Add(new float[44100 * 2 * 3]);
        Assert.True(accumulator.FiltersAtRest, "the filters' memory is not exactly zero after 3 s of silence");
    }

    [Fact]
    public void FeedingInChunksThatSplitFramesChangesNothing()
    {
        // ffmpeg's output is read 16,384 floats at a time: not a whole number of 6-channel frames.
        var samples = Sine(Rate, 6, 2, -20, only: new[] { 0, 2, 4 });
        var whole = Loudness(Rate, 6, samples);
        var chunked = new LoudnessAccumulator(Rate, 6, Slice, Window);
        for (var i = 0; i < samples.Length; i += 16384)
        {
            chunked.Add(samples.AsSpan(i, Math.Min(16384, samples.Length - i)));
        }

        Assert.Equal(whole, chunked.Finish());
    }

    [Fact]
    public void SilenceAndAnythingQuieterThanTheFloorReadTheFloor()
    {
        Assert.Equal(Enumerable.Repeat(Floor, 10), Loudness(Rate, 2, new float[Rate * 2]));
        Assert.Equal(Enumerable.Repeat(Floor, 10), Loudness(Rate, 2, Sine(Rate, 2, 1, -90)));
    }

    [Theory]
    [InlineData(48000, 4800, 0)]
    [InlineData(48000, 4801, 0)]
    [InlineData(48000, 4850, 0)]
    [InlineData(48000, 4899, 0)]
    [InlineData(48000, 1, 0)]
    [InlineData(11025, 11025, 0)]   // 1102.5 frames per slice
    [InlineData(11025, 1103, 0)]
    [InlineData(11025, 2205, 0)]
    [InlineData(48000, 4800, 1)]    // ends with half a stereo frame
    [InlineData(48000, 4799, 1)]
    public void GivesOneValuePerSliceLikeThePeaks(int rate, int frames, int extraSamples)
    {
        var samples = Sine(rate, 2, (double)frames / rate, -20).Concat(Enumerable.Repeat(0.25f, extraSamples)).ToArray();
        var peaks = new PeakAccumulator(rate, 2, Slice);
        peaks.Add(samples);
        Assert.Equal(peaks.Finish().Length, Loudness(rate, 2, samples).Length);
    }

    [Fact]
    public void NoAudioGivesNoValues()
    {
        Assert.Empty(new LoudnessAccumulator(Rate, 2, Slice, Window).Finish());
    }

    [Fact]
    public void ADamagedSampleCountsAsSilenceAndSpoilsNothingElse()
    {
        var samples = Sine(Rate, 2, 3, -23);
        samples[Rate] = float.NaN;
        samples[Rate + 3] = float.PositiveInfinity;

        var values = Loudness(Rate, 2, samples);

        foreach (var value in values[20..^3])
        {
            AssertNear(-23, value, 0.1, "a second after the damaged samples");
        }
    }

    [Theory]
    [InlineData(1, new[] { 1.0 })]                                               // mono
    [InlineData(2, new[] { 1.0, 1.0 })]                                          // stereo
    [InlineData(3, new[] { 1.0, 1.0, 0.0 })]                                     // 2.1: FL FR LFE
    [InlineData(4, new[] { 1.0, 1.0, 1.0, 1.41 })]                               // 4.0: FL FR FC BC
    [InlineData(5, new[] { 1.0, 1.0, 1.0, 1.41, 1.41 })]                         // 5.0: FL FR FC BL BR
    [InlineData(6, new[] { 1.0, 1.0, 1.0, 0.0, 1.41, 1.41 })]                    // 5.1: FL FR FC LFE BL BR
    [InlineData(7, new[] { 1.0, 1.0, 1.0, 0.0, 1.41, 1.41, 1.41 })]              // 6.1: FL FR FC LFE BC SL SR
    [InlineData(8, new[] { 1.0, 1.0, 1.0, 0.0, 1.41, 1.41, 1.41, 1.41 })]        // 7.1: FL FR FC LFE BL BR SL SR
    [InlineData(9, new[] { 1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0 })]
    public void WeighsChannelsAsFfmpegDoesForItsDefaultLayout(int channels, double[] weights)
    {
        // ffmpeg's ebur128 weights (libavfilter/f_ebur128.c): 0 for the LFE, 1.41 for back, side
        // and surround channels, 1 otherwise, applied to the layout ffmpeg assumes for that
        // channel count (av_channel_layout_default).
        Assert.Equal(weights, LoudnessAccumulator.ChannelWeights(channels));
    }

    [Fact]
    public void InFiveOneTheLfeIsIgnoredAndASurroundWeighsMore()
    {
        double Steady(int channel) => Loudness(Rate, 6, Sine(Rate, 6, 2, -20, only: new[] { channel }))[10];

        Assert.Equal(Floor, Steady(3));
        AssertNear(10 * Math.Log10(1.41), Steady(4) - Steady(0), 0.01, "surround minus front");
    }

    [Fact]
    public void TheFiltersAreUsedDownToTwiceTheShelfFrequency()
    {
        // At 6 kHz a 1 kHz stereo sine at -23 dBFS reads -23.05 weighted (-23.69 unweighted).
        var values = Loudness(6000, 2, Sine(6000, 2, 3, -23));
        AssertNear(-23.05, values[15], 0.05, "1 kHz at 6 kHz");
    }

    [Fact]
    public void BelowThatTheSignalIsMeasuredUnweighted()
    {
        // The shelf would sit above the Nyquist frequency: plain mean square, -0.691 + 10 log10(0.25).
        var dc = Enumerable.Repeat(0.5f, 1000).ToArray();
        var values = Loudness(1000, 1, dc);
        Assert.Equal(10, values.Length);
        Assert.All(values, v => AssertNear(-6.712, v, 0.001, "DC at 0.5"));
    }
}
