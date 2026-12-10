using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Waveform;

/// <summary>
/// Settings, edited on the plugin's page in the dashboard (Dashboard → Plugins → Waveform). They
/// are read each time they are used, so a change applies without a restart.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether "Compute audio waveforms" is queued once music tracks
    /// have been added, or analysed ones have had their file rewritten, and none has arrived for
    /// <see cref="Tunables.NewTrackQuietPeriod"/>.
    /// </summary>
    public bool QueueWaveformsOnNewTracks { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether Jellyfin's own "Audio Normalization" task is queued
    /// at the same moment, so the new tracks get their volume level in Jellyfin's database.
    /// </summary>
    public bool QueueAudioNormalizationOnNewTracks { get; set; } = true;
}
