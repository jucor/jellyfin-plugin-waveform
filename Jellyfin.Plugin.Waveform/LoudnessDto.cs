using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.Waveform;

/// <summary>
/// A track's loudness over time: one value per slice, each measured over a window around it.
/// </summary>
public class LoudnessDto
{
    /// <summary>Gets the seconds between two values (the waveform's slice length).</summary>
    public double SampleDuration { get; init; }

    /// <summary>Gets the seconds of audio each value is measured over.</summary>
    public double WindowDuration { get; init; }

    /// <summary>Gets the loudness of each slice, in LUFS (ITU-R BS.1770 momentary loudness).</summary>
    public IReadOnlyList<double> Samples { get; init; } = Array.Empty<double>();
}
