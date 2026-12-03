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
    /// <param name="path">The file, if any: channel audio can have no path.</param>
    /// <returns>Its stamp, or <c>null</c> if there is no such file.</returns>
    public static FileStamp? Of(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        var info = new FileInfo(path);
        return info.Exists ? new FileStamp(info.LastWriteTimeUtc, info.Length) : null;
    }
}
