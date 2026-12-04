using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.Waveform;

/// <summary>
/// Reduces interleaved PCM to one loudness value per slice of time: the ITU-R BS.1770 loudness
/// (EBU R128's momentary loudness with a 0.4 s window) of a window of whole slices around it.
/// </summary>
/// <remarks>
/// A window of n slices starts (n - 1) / 2 slices before its own (integer division). With 0.1 s
/// slices and a 0.4 s window, value k covers slices k - 1 to k + 2, which is exactly what
/// ffmpeg's ebur128 filter reports as M at time (k + 3) × 0.1 s. At the start and end of the
/// track the window holds less audio, and only the audio there is counts: no silence is assumed
/// outside the track.
/// </remarks>
public sealed class LoudnessAccumulator
{
    private readonly int _channels;
    private readonly double[] _weights;
    private readonly bool _weighted;
    private readonly Biquad _shelf;
    private readonly Biquad _highPass;
    private readonly double[] _state;
    private readonly double _framesPerSlice;
    private readonly int _windowSlices;
    private readonly List<double> _energies = new();
    private readonly List<long> _sliceFrames = new();
    private long _frames;
    private long _sliceStart;
    private long _sliceEnd;
    private int _channel;
    private double _energy;
    private double _frameEnergy;

    /// <summary>
    /// Initializes a new instance of the <see cref="LoudnessAccumulator"/> class.
    /// </summary>
    /// <param name="sampleRate">Frames per second.</param>
    /// <param name="channels">Samples per frame.</param>
    /// <param name="sliceDuration">Seconds per slice.</param>
    /// <param name="windowDuration">Seconds of audio in each value, rounded to whole slices.</param>
    public LoudnessAccumulator(int sampleRate, int channels, double sliceDuration, double windowDuration)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sliceDuration);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(windowDuration);
        _channels = channels;
        _weights = ChannelWeights(channels);
        _weighted = KWeighting.CanFilter(sampleRate);
        _shelf = KWeighting.Shelf(sampleRate);
        _highPass = KWeighting.HighPass(sampleRate);
        _state = new double[channels * 4];
        _framesPerSlice = sampleRate * sliceDuration;
        _windowSlices = WindowSlices(windowDuration, sliceDuration);
        _sliceEnd = SliceEnd(0);
    }

    /// <summary>
    /// Gives the weight of each channel in the loudness sum, as ffmpeg's ebur128 filter does: 0 for
    /// the LFE, 1.41 for back, side and surround channels, 1 for the others. The decoded audio does
    /// not say its layout, so it is the one ffmpeg assumes for that channel count: mono, stereo,
    /// 2.1, 4.0, 5.0, 5.1, 6.1, 7.1; beyond 8 channels, 1 throughout. (BS.1770 itself weighs the
    /// 7.1 back pair 1, where ffmpeg uses 1.41.)
    /// </summary>
    /// <param name="channels">Channels in the stream.</param>
    /// <returns>One weight per channel.</returns>
    public static double[] ChannelWeights(int channels)
    {
        const double S = 1.41;
        double[]? known = channels switch
        {
            3 => [1, 1, 0],                     // FL FR LFE
            4 => [1, 1, 1, S],                  // FL FR FC BC
            5 => [1, 1, 1, S, S],               // FL FR FC BL BR
            6 => [1, 1, 1, 0, S, S],            // FL FR FC LFE BL BR
            7 => [1, 1, 1, 0, S, S, S],         // FL FR FC LFE BC SL SR
            8 => [1, 1, 1, 0, S, S, S, S],      // FL FR FC LFE BL BR SL SR
            _ => null,
        };
        if (known is not null)
        {
            return known;
        }

        var weights = new double[channels];
        Array.Fill(weights, 1.0);
        return weights;
    }

    /// <summary>Gives the whole number of slices a window is measured over, halves rounded up.</summary>
    /// <param name="windowDuration">Seconds of audio wanted in each value.</param>
    /// <param name="sliceDuration">Seconds per slice.</param>
    /// <returns>At least one.</returns>
    public static int WindowSlices(double windowDuration, double sliceDuration)
        => Math.Max(1, (int)Math.Round(windowDuration / sliceDuration, MidpointRounding.AwayFromZero));

    /// <summary>Gets a value indicating whether the filters' memory is exactly zero (for the tests).</summary>
    internal bool FiltersAtRest => Array.TrueForAll(_state, s => s == 0);

    /// <summary>Feeds the next samples, interleaved by channel.</summary>
    /// <param name="samples">Samples, full scale being 1.</param>
    public void Add(ReadOnlySpan<float> samples)
    {
        foreach (var sample in samples)
        {
            // A damaged sample would poison the filters' memory for the rest of the track.
            double y = float.IsFinite(sample) ? sample : 0;
            if (_weighted)
            {
                var s = _channel * 4;
                y = Filter(_shelf, y, ref _state[s], ref _state[s + 1]);
                y = Filter(_highPass, y, ref _state[s + 2], ref _state[s + 3]);
            }

            _frameEnergy += _weights[_channel] * y * y;
            if (++_channel < _channels)
            {
                continue;
            }

            _channel = 0;
            _energy += _frameEnergy;
            _frameEnergy = 0;
            if (++_frames >= _sliceEnd)
            {
                CloseSlice();
            }
        }
    }

    /// <summary>Returns one loudness value per slice, including a last, partial one.</summary>
    /// <returns>The values in LUFS, never below <see cref="Tunables.LoudnessFloor"/>.</returns>
    public double[] Finish()
    {
        // A truncated last frame counts, as it does for the peaks.
        if (_channel > 0)
        {
            _energy += _frameEnergy;
            _frameEnergy = 0;
            _channel = 0;
            _frames++;
        }

        if (_frames > _sliceStart)
        {
            CloseSlice();
        }

        var lead = (_windowSlices - 1) / 2;
        var values = new double[_energies.Count];
        for (var k = 0; k < values.Length; k++)
        {
            double energy = 0;
            long frames = 0;
            for (var i = Math.Max(0, k - lead); i < Math.Min(values.Length, k - lead + _windowSlices); i++)
            {
                energy += _energies[i];
                frames += _sliceFrames[i];
            }

            var loudness = -0.691 + (10 * Math.Log10(energy / frames));
            values[k] = double.IsFinite(loudness) ? Math.Max(loudness, Tunables.LoudnessFloor) : Tunables.LoudnessFloor;
        }

        return values;
    }

    // Transposed direct form II.
    private static double Filter(in Biquad f, double x, ref double s1, ref double s2)
    {
        var y = (f.B0 * x) + s1;
        s1 = (f.B1 * x) - (f.A1 * y) + s2;
        s2 = (f.B2 * x) - (f.A2 * y);
        return y;
    }

    private void CloseSlice()
    {
        // After audio, silence would leave the filters' memory decaying through denormal numbers,
        // which x86 computes very slowly, for as long as the silence lasts. Below 1e-30 (-600 dB)
        // a value changes nothing measurable: make it exactly zero, where it then stays.
        for (var i = 0; i < _state.Length; i++)
        {
            if (Math.Abs(_state[i]) < 1e-30)
            {
                _state[i] = 0;
            }
        }

        _energies.Add(_energy);
        _sliceFrames.Add(_frames - _sliceStart);
        _energy = 0;
        _sliceStart = _frames;
        _sliceEnd = SliceEnd(_energies.Count);
    }

    // The same boundaries as PeakAccumulator's, so both give the same number of slices.
    private long SliceEnd(int slice) => Math.Max(1, (long)Math.Round((slice + 1) * _framesPerSlice));
}
