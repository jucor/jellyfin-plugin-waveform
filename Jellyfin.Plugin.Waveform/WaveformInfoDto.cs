namespace Jellyfin.Plugin.Waveform;

/// <summary>
/// What a client learns from GET /Waveform/Info: that the server has the plugin, and the
/// slice length of its waveforms.
/// </summary>
public class WaveformInfoDto
{
    /// <summary>Gets the seconds of audio summarised by each sample of a waveform.</summary>
    public double SampleDuration { get; init; }
}
