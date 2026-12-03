using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.Waveform;

/// <summary>
/// Reduces interleaved PCM to the peak absolute sample value of each slice of time, over all
/// channels, clamped to full scale (1).
/// </summary>
public sealed class PeakAccumulator
{
    private readonly int _channels;
    private readonly double _framesPerSlice;
    private readonly List<double> _peaks = new();
    private long _frames;
    private long _sliceEnd;
    private int _channel;
    private float _peak;
    private bool _pending;

    /// <summary>
    /// Initializes a new instance of the <see cref="PeakAccumulator"/> class.
    /// </summary>
    /// <param name="sampleRate">Frames per second.</param>
    /// <param name="channels">Samples per frame.</param>
    /// <param name="sliceDuration">Seconds per slice.</param>
    public PeakAccumulator(int sampleRate, int channels, double sliceDuration)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sliceDuration);
        _channels = channels;
        _framesPerSlice = sampleRate * sliceDuration;
        _sliceEnd = SliceEnd(0);
    }

    /// <summary>Feeds the next samples, interleaved by channel.</summary>
    /// <param name="samples">Samples, full scale being 1.</param>
    public void Add(ReadOnlySpan<float> samples)
    {
        foreach (var sample in samples)
        {
            // NaN compares false, so it never becomes a peak.
            var magnitude = Math.Abs(sample);
            if (magnitude > _peak)
            {
                _peak = magnitude;
            }

            _pending = true;
            if (++_channel < _channels)
            {
                continue;
            }

            _channel = 0;
            if (++_frames >= _sliceEnd)
            {
                CloseSlice();
            }
        }
    }

    /// <summary>Returns one peak per slice, including a last, partial one.</summary>
    /// <returns>The peaks, from 0 to 1.</returns>
    public double[] Finish()
    {
        if (_pending)
        {
            CloseSlice();
        }

        return _peaks.ToArray();
    }

    private void CloseSlice()
    {
        _peaks.Add(Math.Min(_peak, 1.0));
        _peak = 0;
        _pending = false;
        _sliceEnd = SliceEnd(_peaks.Count);
    }

    // Boundaries are rounded from the exact time, so slices of a fractional number of frames
    // do not drift from the clock.
    private long SliceEnd(int slice) => Math.Max(1, (long)Math.Round((slice + 1) * _framesPerSlice));
}
