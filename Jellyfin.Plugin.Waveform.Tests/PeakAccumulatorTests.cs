using System;
using System.Linq;
using Xunit;

namespace Jellyfin.Plugin.Waveform.Tests;

// 16 frames per second and 0.25 s slices: 4 frames per slice, unlike the plugin's defaults.
public class PeakAccumulatorTests
{
    private const int Rate = 16;
    private const double Slice = 0.25;

    private static double[] Peaks(int channels, params float[] samples)
    {
        var accumulator = new PeakAccumulator(Rate, channels, Slice);
        accumulator.Add(samples);
        return accumulator.Finish();
    }

    private static void AssertPeaks(double[] expected, double[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i], actual[i], 6);
        }
    }

    [Fact]
    public void GivesThePeakMagnitudeOfEachSlice()
    {
        var peaks = Peaks(
            1,
            0.1f, -0.5f, 0.2f, 0.3f,
            0.05f, 0.02f, -0.04f, 0.01f,
            0.7f, 0f, 0f, -0.9f);
        AssertPeaks(new[] { 0.5, 0.05, 0.9 }, peaks);
    }

    [Fact]
    public void TakesTheLoudestChannel()
    {
        // Left, right, left, right... The right channel is louder in the first slice only.
        var peaks = Peaks(
            2,
            0.1f, 0.6f, 0.2f, -0.2f, 0.1f, 0.1f, 0.1f, 0.1f,
            -0.8f, 0.3f, 0.2f, 0.2f, 0.2f, 0.2f, 0.2f, 0.2f);
        AssertPeaks(new[] { 0.6, 0.8 }, peaks);
    }

    [Fact]
    public void HandlesMoreThanTwoChannels()
    {
        var peaks = Peaks(
            3,
            0.1f, 0.1f, 0.4f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f);
        AssertPeaks(new[] { 0.4 }, peaks);
    }

    [Fact]
    public void KeepsAPartialLastSlice()
    {
        var peaks = Peaks(1, 0.1f, 0.2f, 0.3f, 0.4f, 0.25f, -0.35f);
        AssertPeaks(new[] { 0.4, 0.35 }, peaks);
    }

    [Fact]
    public void GivesTheSameResultWhateverTheChunksItIsFedIn()
    {
        float[] samples = Enumerable.Range(0, 40).Select(i => (float)((i * 37 % 19) / 20.0)).ToArray();
        var whole = Peaks(2, samples);

        var accumulator = new PeakAccumulator(Rate, 2, Slice);
        accumulator.Add(samples.AsSpan(0, 3)); // ends mid-frame
        accumulator.Add(samples.AsSpan(3, 14)); // ends mid-slice
        accumulator.Add(samples.AsSpan(17));
        var chunked = accumulator.Finish();

        Assert.Equal(5, whole.Length); // 40 samples = 20 stereo frames = 5 slices of 4 frames
        AssertPeaks(whole, chunked);
    }

    [Fact]
    public void ClampsOversToFullScale()
    {
        AssertPeaks(new[] { 1.0 }, Peaks(1, 0.2f, 1.3f, -1.1f, 0f));
    }

    [Fact]
    public void IgnoresNaN()
    {
        AssertPeaks(new[] { 0.3 }, Peaks(1, float.NaN, 0.3f, 0f, 0f));
    }

    [Fact]
    public void SlicesOfAFractionalNumberOfFramesStillAddUpToTheDuration()
    {
        // 10 frames per second and 0.15 s slices: 1.5 frames per slice; 3 s of audio is 20 slices.
        var accumulator = new PeakAccumulator(10, 1, 0.15);
        accumulator.Add(Enumerable.Repeat(0.25f, 30).ToArray());
        var peaks = accumulator.Finish();
        Assert.Equal(20, peaks.Length);
        Assert.All(peaks, p => Assert.Equal(0.25, p, 6));
    }

    [Fact]
    public void NoSamplesIsNoSlices()
    {
        Assert.Empty(Peaks(2));
    }
}
