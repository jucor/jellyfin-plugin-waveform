using System;

namespace Jellyfin.Plugin.Waveform;

/// <summary>
/// Every value someone might want to change, in one place.
/// </summary>
public static class Tunables
{
    /// <summary>Seconds of audio summarised by each sample of a waveform.</summary>
    public const double SampleDuration = 0.1;

    /// <summary>Decimal places kept in each sample (0 to 1 of full scale).</summary>
    public const int SampleDecimals = 3;

    /// <summary>How long ffmpeg may take on one track before it is killed and the track skipped.</summary>
    public static readonly TimeSpan FfmpegTimeout = TimeSpan.FromMinutes(5);

    /// <summary>How often the scheduled task runs, unless changed in the dashboard.</summary>
    public static readonly TimeSpan TaskInterval = TimeSpan.FromHours(24);
}
