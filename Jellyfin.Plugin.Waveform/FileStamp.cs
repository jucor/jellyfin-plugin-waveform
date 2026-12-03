using System;
using System.IO;

namespace Jellyfin.Plugin.Waveform;

/// <summary>
/// What identifies a version of a file: its modification time and size.
/// </summary>
/// <param name="DateModified">Last write time, in UTC.</param>
/// <param name="Size">Length in bytes.</param>
public sealed record FileStamp(DateTime DateModified, long Size)
{
    /// <summary>Reads the stamp of a file.</summary>
    /// <param name="path">The file.</param>
    /// <returns>Its stamp, or <c>null</c> if it does not exist.</returns>
    public static FileStamp? Of(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? new FileStamp(info.LastWriteTimeUtc, info.Length) : null;
    }
}
