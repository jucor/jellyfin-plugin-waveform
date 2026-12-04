using System.IO;

namespace Jellyfin.Plugin.Waveform;

/// <summary>What one decode of a track gives: its peaks and its loudness, one value per slice each.</summary>
public sealed record Envelopes
{
    /// <summary>
    /// Initializes a new instance of the <see cref="Envelopes"/> class.
    /// </summary>
    /// <param name="peaks">The peak of each slice, from 0 to 1 of full scale.</param>
    /// <param name="loudness">The loudness around each slice, in LUFS.</param>
    /// <exception cref="InvalidDataException">The two do not have one value per slice each.</exception>
    public Envelopes(double[] peaks, double[] loudness)
    {
        // Stored, a mismatch would make the task decode the track again on every run, silently.
        if (peaks.Length != loudness.Length)
        {
            throw new InvalidDataException($"{peaks.Length} peaks but {loudness.Length} loudness values");
        }

        Peaks = peaks;
        Loudness = loudness;
    }

    /// <summary>Gets the peak of each slice, from 0 to 1 of full scale.</summary>
    public double[] Peaks { get; }

    /// <summary>Gets the loudness around each slice, in LUFS.</summary>
    public double[] Loudness { get; }
}
