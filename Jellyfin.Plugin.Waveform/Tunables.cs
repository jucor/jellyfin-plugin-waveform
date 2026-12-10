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

    /// <summary>
    /// Seconds of audio in each loudness value: EBU R128's momentary loudness uses 0.4 s. Rounded
    /// to a whole number of slices; changing it makes every stored loudness stale.
    /// </summary>
    public const double LoudnessWindowDuration = 0.4;

    /// <summary>Loudness given to silence and anything quieter, in LUFS (BS.1770's absolute gate).</summary>
    public const double LoudnessFloor = -70;

    /// <summary>Decimal places kept in each loudness value (LUFS).</summary>
    public const int LoudnessDecimals = 1;

    /// <summary>How long ffmpeg may take on one track before it is killed and the track skipped.</summary>
    public static readonly TimeSpan FfmpegTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How many times one run decodes a track: once, and again if its file changed since (a
    /// tagger working through the tracks being analysed). A file that changes during every decode
    /// (a download or a copy still writing) is left to the next run once this is reached.
    /// </summary>
    public const int TriesPerRun = 2;

    /// <summary>How often the scheduled task runs, unless changed in the dashboard.</summary>
    public static readonly TimeSpan TaskInterval = TimeSpan.FromHours(24);

    /// <summary>
    /// How long the library must be quiet (no music track added, no track or album saved, no scan
    /// or refresh of a folder that can hold music going) before the tasks for new tracks are
    /// queued. Jellyfin's realtime monitor already waits LibraryMonitorDelay (60 s by default,
    /// 15 s on the author's server) after the last file change before refreshing a folder, and
    /// then adds all its new tracks at once. One minute more lets a copy that the monitor split
    /// into several refreshes finish first, so an album gives one run rather than several.
    /// </summary>
    public static readonly TimeSpan NewTrackQuietPeriod = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long the tasks for new tracks may be held (by a scan, a folder refresh that has not
    /// ended, or Audio Normalization still running) before the log says what holds them, once.
    /// </summary>
    public static readonly TimeSpan HeldRunWarning = TimeSpan.FromMinutes(30);

    /// <summary>
    /// From which cancel in a row (with no completed run between) the log reports cancelling Audio
    /// Normalization as a warning rather than as information: cancelled again and again, it would
    /// never give the new tracks their levels.
    /// </summary>
    public const int CancelsBeforeWarning = 3;
}
