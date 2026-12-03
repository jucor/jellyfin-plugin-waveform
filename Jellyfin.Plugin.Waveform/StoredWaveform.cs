using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.Waveform;

/// <summary>
/// A track's waveform as kept on disk, with the stamp of the file it was computed from.
/// </summary>
public sealed class StoredWaveform
{
    /// <summary>Gets the source file's last write time, in UTC.</summary>
    public DateTime DateModified { get; init; }

    /// <summary>Gets the source file's length in bytes.</summary>
    public long Size { get; init; }

    /// <summary>Gets the seconds of audio summarised by each sample.</summary>
    public double SampleDuration { get; init; }

    /// <summary>Gets the peak of each slice, from 0 to 1 of full scale.</summary>
    public IReadOnlyList<double> Samples { get; init; } = Array.Empty<double>();
}
