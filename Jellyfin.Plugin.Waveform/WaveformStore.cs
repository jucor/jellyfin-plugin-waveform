using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.Waveform;

/// <summary>
/// Every track's waveform and loudness in one SQLite database in the plugin's data folder.
/// </summary>
/// <remarks>
/// Jellyfin's own database takes no tables from plugins, so the plugin keeps its own file, as
/// Jellyfin's Playback Reporting plugin does. It uses the server's own Microsoft.Data.Sqlite.
/// Versions 1.1 and 1.2 kept one JSON file per track: such a file is still served until
/// <see cref="ImportLegacyFiles"/> moves it into the database (and the file into
/// <c>imported-from-1.2/</c>, so going back to 1.2 is moving them back).
/// </remarks>
public sealed class WaveformStore
{
    private const string DatabaseName = "waveforms.db";
    private const string ImportedFolder = "imported-from-1.2";
    private const int ImportBatch = 500;

    private readonly string _directory;
    private readonly int _decimals;
    private readonly int _loudnessDecimals;
    private readonly string _connectionString;

    /// <summary>
    /// Initializes a new instance of the <see cref="WaveformStore"/> class.
    /// </summary>
    /// <param name="directory">Where the database goes; created on the first write.</param>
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
        _connectionString = new SqliteConnectionStringBuilder { DataSource = DatabasePath, DefaultTimeout = 30 }.ToString();
    }

    /// <summary>Gets the seconds of audio each sample summarises.</summary>
    public double SampleDuration { get; }

    /// <summary>Gets the seconds of audio each loudness value is measured over: a whole number of slices.</summary>
    public double LoudnessWindowDuration { get; }

    /// <summary>Gets the database file.</summary>
    public string DatabasePath => Path.Combine(_directory, DatabaseName);

    /// <summary>Gives the file in which versions 1.1 and 1.2 kept an item's waveform.</summary>
    /// <param name="itemId">The item.</param>
    /// <returns>The file's path.</returns>
    public string LegacyPathOf(Guid itemId) => Path.Combine(_directory, itemId.ToString("N") + ".json");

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
            waveform = ReadRow(itemId);
        }
        catch (Exception e) when (e is SqliteException or JsonException)
        {
            // A damaged database: no waveform, as for a damaged file; the task sets it aside.
            waveform = null;
        }

        waveform ??= ReadLegacy(LegacyPathOf(itemId), out _);
        return waveform is not null && IsCurrent(waveform, source) ? waveform : null;
    }

    /// <summary>Tells whether a current waveform also has its loudness, measured as this store expects.</summary>
    /// <param name="waveform">A waveform from <see cref="ReadCurrent"/>.</param>
    /// <returns><c>true</c> if its loudness can be served.</returns>
    public bool HasCurrentLoudness(StoredWaveform waveform)
        => waveform.Loudness is { } loudness
            && waveform.LoudnessWindowDuration == LoudnessWindowDuration
            && loudness.Count == waveform.Samples.Count;

    /// <summary>
    /// Tells whether a track must be decoded: it has no peaks and loudness in the database computed
    /// from its file as it is now. Reads the stamps only, not the samples.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="source">The stamp of its file now.</param>
    /// <returns><c>true</c> unless its peaks and loudness are current.</returns>
    public bool NeedsAnalysis(Guid itemId, FileStamp source)
    {
        if (!File.Exists(DatabasePath))
        {
            return true;
        }

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 1 FROM Waveforms
            WHERE ItemId = $id AND DateModified = $date AND Size = $size AND SampleDuration = $slice
              AND LoudnessWindowDuration = $window AND LoudnessCount = SampleCount
            """;
        command.Parameters.AddWithValue("$id", Key(itemId));
        command.Parameters.AddWithValue("$date", source.DateModified.Ticks);
        command.Parameters.AddWithValue("$size", source.Size);
        command.Parameters.AddWithValue("$slice", SampleDuration);
        command.Parameters.AddWithValue("$window", LoudnessWindowDuration);
        return command.ExecuteScalar() is null;
    }

    /// <summary>
    /// Moves a damaged database aside (renamed <c>waveforms.db.damaged-&lt;time&gt;</c>, with its
    /// write-ahead log), so the next write starts a new one.
    /// </summary>
    public void SetAsideDamagedDatabase()
    {
        // Only this database's pooled connections: the server's own pool is not ours to clear.
        using (var connection = new SqliteConnection(_connectionString))
        {
            SqliteConnection.ClearPool(connection);
        }

        var suffix = ".damaged-" + DateTime.UtcNow.ToString("yyyyMMddTHHmmssZ", System.Globalization.CultureInfo.InvariantCulture);
        foreach (var name in new[] { DatabaseName, DatabaseName + "-wal", DatabaseName + "-shm" })
        {
            var path = Path.Combine(_directory, name);
            if (File.Exists(path))
            {
                File.Move(path, path + suffix, overwrite: true);
            }
        }
    }

    /// <summary>Saves an item's waveform, replacing any earlier one.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="source">The stamp of the file the samples were computed from.</param>
    /// <param name="samples">The peaks, from 0 to 1.</param>
    /// <param name="loudness">The loudness of each slice in LUFS, if measured.</param>
    public void Write(Guid itemId, FileStamp source, IEnumerable<double> samples, IEnumerable<double>? loudness = null)
    {
        using var connection = Open(create: true);
        Insert(connection, null, itemId, new StoredWaveform
        {
            DateModified = source.DateModified,
            Size = source.Size,
            SampleDuration = SampleDuration,
            Samples = samples.Select(s => Math.Round(s, _decimals)).ToArray(),
            LoudnessWindowDuration = loudness is null ? null : LoudnessWindowDuration,
            Loudness = loudness?.Select(l => Math.Round(l, _loudnessDecimals)).ToArray(),
        });
    }

    /// <summary>
    /// Moves the files of versions 1.1 and 1.2 into the database, as they are (a stale one is
    /// redone by the task like any other), then each file into <c>imported-from-1.2/</c>, once
    /// its batch is committed. A damaged file goes there too; a half-written one is deleted; one
    /// that cannot be read now stays for the next run. Other files are left alone.
    /// </summary>
    /// <returns>How many waveforms were imported.</returns>
    public int ImportLegacyFiles()
    {
        if (!Directory.Exists(_directory))
        {
            return 0;
        }

        foreach (var tmp in Directory.EnumerateFiles(_directory, "*.json.tmp"))
        {
            File.Delete(tmp);
        }

        var files = Directory.EnumerateFiles(_directory).Where(f => IsLegacyName(Path.GetFileName(f))).ToList();
        if (files.Count == 0)
        {
            return 0;
        }

        var imported = 0;
        var aside = Path.Combine(_directory, ImportedFolder);
        Directory.CreateDirectory(aside);
        using var connection = Open(create: true);
        foreach (var batch in files.Chunk(ImportBatch))
        {
            var done = new List<string>();
            using (var transaction = connection.BeginTransaction())
            {
                foreach (var file in batch)
                {
                    var waveform = ReadLegacy(file, out var unreadable);
                    if (waveform is not null)
                    {
                        Insert(connection, transaction, Guid.ParseExact(Path.GetFileNameWithoutExtension(file), "N"), waveform);
                        imported++;
                    }

                    if (!unreadable)
                    {
                        done.Add(file);
                    }
                }

                transaction.Commit();
            }

            foreach (var file in done)
            {
                File.Move(file, Path.Combine(aside, Path.GetFileName(file)), overwrite: true);
            }
        }

        return imported;
    }

    /// <summary>Deletes the waveform of every item not listed.</summary>
    /// <param name="itemIds">The items whose waveforms stay.</param>
    public void Prune(IEnumerable<Guid> itemIds)
    {
        var keep = itemIds.Select(Key).ToHashSet(StringComparer.Ordinal);
        if (File.Exists(DatabasePath))
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            var stored = new List<string>();
            using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = "SELECT ItemId FROM Waveforms";
                using var reader = select.ExecuteReader();
                while (reader.Read())
                {
                    stored.Add(reader.GetString(0));
                }
            }

            using var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM Waveforms WHERE ItemId = $id";
            var id = delete.Parameters.Add("$id", SqliteType.Text);
            foreach (var key in stored.Where(k => !keep.Contains(k)))
            {
                id.Value = key;
                delete.ExecuteNonQuery();
            }

            transaction.Commit();
        }

        if (Directory.Exists(_directory))
        {
            foreach (var file in Directory.EnumerateFiles(_directory))
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".json.tmp", StringComparison.Ordinal)
                    || (IsLegacyName(name) && !keep.Contains(Path.GetFileNameWithoutExtension(name))))
                {
                    File.Delete(file);
                }
            }
        }
    }

    /// <summary>Deletes an item's waveform, if there is one.</summary>
    /// <param name="itemId">The item.</param>
    public void Delete(Guid itemId)
    {
        if (File.Exists(DatabasePath))
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM Waveforms WHERE ItemId = $id";
            command.Parameters.AddWithValue("$id", Key(itemId));
            command.ExecuteNonQuery();
        }

        var legacy = LegacyPathOf(itemId);
        if (File.Exists(legacy))
        {
            File.Delete(legacy);
        }
    }

    private static string Key(Guid itemId) => itemId.ToString("N");

    private static bool IsLegacyName(string name)
        => name.EndsWith(".json", StringComparison.Ordinal) && Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out _);

    /// <summary>Reads a file of version 1.1 or 1.2.</summary>
    /// <param name="path">The file.</param>
    /// <param name="unreadable">Set when it exists but could not be read now (not when it is damaged).</param>
    /// <returns>The waveform, or <c>null</c> if there is none or it is damaged.</returns>
    private static StoredWaveform? ReadLegacy(string path, out bool unreadable)
    {
        unreadable = false;
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var waveform = JsonSerializer.Deserialize<StoredWaveform>(File.ReadAllBytes(path));
            return waveform?.Samples is null ? null : waveform;
        }
        catch (JsonException)
        {
            // A damaged file: the task will analyse the track again.
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            unreadable = true;
            return null;
        }
    }

    private static void Insert(SqliteConnection connection, SqliteTransaction? transaction, Guid itemId, StoredWaveform waveform)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR REPLACE INTO Waveforms
              (ItemId, DateModified, Size, SampleDuration, SampleCount, Samples, LoudnessWindowDuration, LoudnessCount, Loudness)
            VALUES ($id, $date, $size, $slice, $count, $samples, $window, $loudnessCount, $loudness)
            """;
        command.Parameters.AddWithValue("$id", Key(itemId));
        command.Parameters.AddWithValue("$date", waveform.DateModified.ToUniversalTime().Ticks);
        command.Parameters.AddWithValue("$size", waveform.Size);
        command.Parameters.AddWithValue("$slice", waveform.SampleDuration);
        command.Parameters.AddWithValue("$count", waveform.Samples.Count);
        command.Parameters.AddWithValue("$samples", JsonSerializer.Serialize(waveform.Samples));
        command.Parameters.AddWithValue("$window", (object?)waveform.LoudnessWindowDuration ?? DBNull.Value);
        command.Parameters.AddWithValue("$loudnessCount", (object?)waveform.Loudness?.Count ?? DBNull.Value);
        command.Parameters.AddWithValue("$loudness", waveform.Loudness is null ? DBNull.Value : JsonSerializer.Serialize(waveform.Loudness));
        command.ExecuteNonQuery();
    }

    private bool IsCurrent(StoredWaveform waveform, FileStamp source)
        => waveform.DateModified == source.DateModified
            && waveform.Size == source.Size
            && waveform.SampleDuration == SampleDuration;

    private StoredWaveform? ReadRow(Guid itemId)
    {
        if (!File.Exists(DatabasePath))
        {
            return null;
        }

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DateModified, Size, SampleDuration, Samples, LoudnessWindowDuration, Loudness
            FROM Waveforms WHERE ItemId = $id
            """;
        command.Parameters.AddWithValue("$id", Key(itemId));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return new StoredWaveform
        {
            DateModified = new DateTime(reader.GetInt64(0), DateTimeKind.Utc),
            Size = reader.GetInt64(1),
            SampleDuration = reader.GetDouble(2),
            Samples = JsonSerializer.Deserialize<double[]>(reader.GetString(3)) ?? Array.Empty<double>(),
            LoudnessWindowDuration = reader.IsDBNull(4) ? null : reader.GetDouble(4),
            Loudness = reader.IsDBNull(5) ? null : JsonSerializer.Deserialize<double[]>(reader.GetString(5)),
        };
    }

    private SqliteConnection Open(bool create = false)
    {
        if (create)
        {
            Directory.CreateDirectory(_directory);
        }

        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            // Every time, cheaply: a database deleted while the server runs is created again.
            // Write-ahead logging: the endpoint reads while the task writes. The stamps and
            // counts come before the samples, so checking them never reads the samples.
            using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode = WAL;
                CREATE TABLE IF NOT EXISTS Waveforms (
                  ItemId TEXT PRIMARY KEY NOT NULL,
                  DateModified INTEGER NOT NULL,
                  Size INTEGER NOT NULL,
                  SampleDuration REAL NOT NULL,
                  SampleCount INTEGER NOT NULL,
                  LoudnessWindowDuration REAL,
                  LoudnessCount INTEGER,
                  Samples TEXT NOT NULL,
                  Loudness TEXT
                ) WITHOUT ROWID;
                """;
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
