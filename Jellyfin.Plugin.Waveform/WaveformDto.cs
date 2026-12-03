using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.Waveform;

/// <summary>
/// A track's waveform: the peak of each slice of time, in order.
/// </summary>
public class WaveformDto
{
    /// <summary>Gets the seconds of audio summarised by each sample.</summary>
    public double SampleDuration { get; init; }

    /// <summary>Gets the largest absolute sample value in each slice, from 0 to 1 of full scale.</summary>
    public IReadOnlyList<double> Samples { get; init; } = Array.Empty<double>();
}
