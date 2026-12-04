using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Jellyfin.Plugin.Waveform;

/// <summary>
/// One JSON file per track, named after its item id, in the plugin's data folder.
/// </summary>
public sealed class WaveformStore
{
    private readonly string _directory;
    private readonly int _decimals;
    private readonly int _loudnessDecimals;

    /// <summary>
    /// Initializes a new instance of the <see cref="WaveformStore"/> class.
    /// </summary>
    /// <param name="directory">Where the files go; created on the first write.</param>
    /// <param name="sampleDuration">Seconds per sample: a waveform computed with another value is stale.</param>
    /// <param name="decimals">Decimal places kept in each sample.</param>
    /// <param name="loudnessWindowDuration">Seconds per loudness value: a loudness measured with another value is stale.</param>
    /// <param name="loudnessDecimals">Decimal places kept in each loudness value.</param>
    public WaveformStore(
        string directory,
        double sampleDuration,
        int decimals,
        double loudnessWindowDuration = Tunables.LoudnessWindowDuration,
        int loudnessDecimals = Tunables.LoudnessDecimals)
    {
        _directory = directory;
        SampleDuration = sampleDuration;
        _decimals = decimals;
        // The window actually measured: a whole number of slices.
        LoudnessWindowDuration = Math.Round(LoudnessAccumulator.WindowSlices(loudnessWindowDuration, sampleDuration) * sampleDuration, 9);
        _loudnessDecimals = loudnessDecimals;
    }

    /// <summary>Gets the seconds of audio each sample summarises.</summary>
    public double SampleDuration { get; }

    /// <summary>Gets the seconds of audio each loudness value is measured over: a whole number of slices.</summary>
    public double LoudnessWindowDuration { get; }

    /// <summary>Tells whether a current waveform also has its loudness, measured as this store expects.</summary>
    /// <param name="waveform">A waveform from <see cref="ReadCurrent"/>.</param>
    /// <returns><c>true</c> if its loudness can be served.</returns>
    public bool HasCurrentLoudness(StoredWaveform waveform)
        => waveform.Loudness is { } loudness
            && waveform.LoudnessWindowDuration == LoudnessWindowDuration
            && loudness.Count == waveform.Samples.Count;

    /// <summary>Gives the file holding an item's waveform.</summary>
    /// <param name="itemId">The item.</param>
    /// <returns>The file's path.</returns>
    public string PathOf(Guid itemId) => Path.Combine(_directory, itemId.ToString("N") + ".json");

    /// <summary>Reads an item's waveform, if it was computed from the file as it is now.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="source">The stamp of the item's file now, or <c>null</c> if it is gone.</param>
    /// <returns>The waveform, or <c>null</c> if there is none or it is stale.</returns>
    public StoredWaveform? ReadCurrent(Guid itemId, FileStamp? source)
    {
        if (source is null)
        {
            return null;
        }

        StoredWaveform? waveform;
        try
        {
            waveform = JsonSerializer.Deserialize<StoredWaveform>(File.ReadAllBytes(PathOf(itemId)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // Not analysed yet, or a damaged file the next run will replace.
            return null;
        }

        return waveform is not null
            && waveform.Samples is not null
            && waveform.DateModified == source.DateModified
            && waveform.Size == source.Size
            && waveform.SampleDuration == SampleDuration
            ? waveform
            : null;
    }

    /// <summary>Saves an item's waveform.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="source">The stamp of the file the samples were computed from.</param>
    /// <param name="samples">The peaks, from 0 to 1.</param>
    /// <param name="loudness">The loudness of each slice in LUFS, if measured.</param>
    public void Write(Guid itemId, FileStamp source, IEnumerable<double> samples, IEnumerable<double>? loudness = null)
    {
        var waveform = new StoredWaveform
        {
            DateModified = source.DateModified,
            Size = source.Size,
            SampleDuration = SampleDuration,
            Samples = samples.Select(s => Math.Round(s, _decimals)).ToArray(),
            LoudnessWindowDuration = loudness is null ? null : LoudnessWindowDuration,
            Loudness = loudness?.Select(l => Math.Round(l, _loudnessDecimals)).ToArray(),
        };
        Directory.CreateDirectory(_directory);
        // Written aside then moved over, so a reader never sees half a file.
        var path = PathOf(itemId);
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(waveform));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Deletes the waveform of every item not listed, and any half-written file.</summary>
    /// <param name="itemIds">The items whose waveforms stay.</param>
    public void Prune(IEnumerable<Guid> itemIds)
    {
        if (!Directory.Exists(_directory))
        {
            return;
        }

        var keep = itemIds.Select(id => Path.GetFileName(PathOf(id))).ToHashSet(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(_directory))
        {
            var name = Path.GetFileName(file);
            if (name.EndsWith(".tmp", StringComparison.Ordinal)
                || (name.EndsWith(".json", StringComparison.Ordinal) && !keep.Contains(name)))
            {
                File.Delete(file);
            }
        }
    }

    /// <summary>Deletes an item's waveform, if there is one.</summary>
    /// <param name="itemId">The item.</param>
    public void Delete(Guid itemId)
    {
        var path = PathOf(itemId);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
