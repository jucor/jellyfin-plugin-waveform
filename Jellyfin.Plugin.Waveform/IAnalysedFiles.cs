using System;

namespace Jellyfin.Plugin.Waveform;

/// <summary>
/// The one question the store answers for <see cref="NewTrackWatcher"/>, which is given nothing it
/// could write with.
/// </summary>
public interface IAnalysedFiles
{
    /// <summary>
    /// Tells whether a track was analysed from another version of its file: the database has its
    /// waveform, under a stamp other than the file's now. A track never analysed, or whose file is
    /// gone, was not.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <param name="source">The stamp of its file now, or <c>null</c> if it is gone.</param>
    /// <returns><c>true</c> if its file was rewritten since its waveform was computed.</returns>
    bool FileChangedSinceAnalysis(Guid itemId, FileStamp? source);
}
