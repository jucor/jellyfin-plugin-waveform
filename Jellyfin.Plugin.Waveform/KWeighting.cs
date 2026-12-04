using System;

namespace Jellyfin.Plugin.Waveform;

/// <summary>A second-order IIR filter: y = b0 x + b1 x[-1] + b2 x[-2] - a1 y[-1] - a2 y[-2].</summary>
/// <param name="B0">Feed-forward coefficient of the current sample.</param>
/// <param name="B1">Feed-forward coefficient of the previous sample.</param>
/// <param name="B2">Feed-forward coefficient of the sample before.</param>
/// <param name="A1">Feedback coefficient of the previous output.</param>
/// <param name="A2">Feedback coefficient of the output before.</param>
public readonly record struct Biquad(double B0, double B1, double B2, double A1, double A2);

/// <summary>
/// The K-weighting of ITU-R BS.1770: a high shelf, then a high-pass, as two biquads.
/// </summary>
/// <remarks>
/// BS.1770 tabulates the coefficients at 48 kHz only. The analog parameters below are those of
/// ffmpeg's ebur128 filter (libavfilter/f_ebur128.c, <c>config_audio_input</c>): they give back
/// the tabulated coefficients at 48 kHz (to 1e-15) and the same filters at any other rate.
/// </remarks>
public static class KWeighting
{
    private const double ShelfFrequency = 1681.974450955533;
    private const double ShelfGainDb = 3.999843853973347;
    private const double ShelfQ = 0.7071752369554196;
    private const double ShelfBandExponent = 0.4996667741545416;
    private const double HighPassFrequency = 38.13547087602444;
    private const double HighPassQ = 0.5003270373238773;

    /// <summary>
    /// Tells whether the filters can be built at a sample rate: the shelf must sit below the
    /// Nyquist frequency, so above 3,364 Hz. No music file uses a lower rate.
    /// </summary>
    /// <param name="sampleRate">Frames per second.</param>
    /// <returns><c>true</c> if <see cref="Shelf"/> and <see cref="HighPass"/> are valid there.</returns>
    public static bool CanFilter(int sampleRate) => sampleRate > 2 * ShelfFrequency;

    /// <summary>The first stage, a high shelf of about +4 dB above 2 kHz.</summary>
    /// <param name="sampleRate">Frames per second, where <see cref="CanFilter"/> holds.</param>
    /// <returns>Its coefficients at that rate.</returns>
    public static Biquad Shelf(int sampleRate)
    {
        var k = Math.Tan(Math.PI * ShelfFrequency / sampleRate);
        var vh = Math.Pow(10, ShelfGainDb / 20);
        var vb = Math.Pow(vh, ShelfBandExponent);
        var a0 = 1 + (k / ShelfQ) + (k * k);
        return new Biquad(
            (vh + (vb * k / ShelfQ) + (k * k)) / a0,
            2 * ((k * k) - vh) / a0,
            (vh - (vb * k / ShelfQ) + (k * k)) / a0,
            2 * ((k * k) - 1) / a0,
            (1 - (k / ShelfQ) + (k * k)) / a0);
    }

    /// <summary>The second stage, the RLB high-pass.</summary>
    /// <param name="sampleRate">Frames per second, where <see cref="CanFilter"/> holds.</param>
    /// <returns>Its coefficients at that rate.</returns>
    public static Biquad HighPass(int sampleRate)
    {
        var k = Math.Tan(Math.PI * HighPassFrequency / sampleRate);
        var a0 = 1 + (k / HighPassQ) + (k * k);
        return new Biquad(1, -2, 1, 2 * ((k * k) - 1) / a0, (1 - (k / HighPassQ) + (k * k)) / a0);
    }
}
