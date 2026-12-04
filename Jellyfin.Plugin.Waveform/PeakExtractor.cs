using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Waveform;

/// <summary>
/// Decodes a track with Jellyfin's ffmpeg and returns its peaks and loudness.
/// </summary>
/// <remarks>
/// ffmpeg writes Sun AU: a header giving the sample rate and channel count, so the track is
/// read as it is, with no resampling or downmixing to alter its peaks.
/// </remarks>
public sealed class PeakExtractor
{
    private const int AuHeaderSize = 24;
    private const uint AuMagic = 0x2E736E64; // ".snd"
    private const uint AuFloat32 = 6;
    private const int BufferSize = 1 << 16;
    private const int MaxErrorLength = 1000;

    private readonly IMediaEncoder _mediaEncoder;
    private readonly ILogger<PeakExtractor> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PeakExtractor"/> class.
    /// </summary>
    /// <param name="mediaEncoder">Gives the path of Jellyfin's ffmpeg.</param>
    /// <param name="logger">Where minor problems are reported.</param>
    public PeakExtractor(IMediaEncoder mediaEncoder, ILogger<PeakExtractor> logger)
    {
        _mediaEncoder = mediaEncoder;
        _logger = logger;
    }

    /// <summary>Gets how long ffmpeg may run on one track before it is killed.</summary>
    public TimeSpan Timeout { get; init; } = Tunables.FfmpegTimeout;

    /// <summary>Builds the ffmpeg command that decodes a track's first audio stream.</summary>
    /// <param name="encoderPath">The ffmpeg executable.</param>
    /// <param name="path">The track's file, passed as one argument: nothing to escape.</param>
    /// <returns>The process to start.</returns>
    public static ProcessStartInfo CreateStartInfo(string encoderPath, string path)
    {
        var info = new ProcessStartInfo(encoderPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[]
        {
            "-nostdin", "-hide_banner", "-loglevel", "error",
            "-i", path,
            "-map", "0:a:0", "-map_metadata", "-1",
            "-c:a", "pcm_f32be", "-f", "au", "-",
        })
        {
            info.ArgumentList.Add(argument);
        }

        return info;
    }

    /// <summary>Reads 32-bit float Sun AU audio and reduces it to peaks and loudness.</summary>
    /// <param name="au">The audio, header first.</param>
    /// <param name="sliceDuration">Seconds per value.</param>
    /// <param name="windowDuration">Seconds of audio in each loudness value.</param>
    /// <param name="cancellationToken">Stops the reading.</param>
    /// <returns>The envelopes, or <c>null</c> if the stream ends before its header.</returns>
    public static async Task<Envelopes?> ReadAsync(Stream au, double sliceDuration, double windowDuration, CancellationToken cancellationToken)
    {
        var buffer = new byte[BufferSize];
        if (await au.ReadAtLeastAsync(buffer.AsMemory(0, AuHeaderSize), AuHeaderSize, false, cancellationToken).ConfigureAwait(false) < AuHeaderSize)
        {
            return null;
        }

        var dataOffset = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(4));
        var sampleRate = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(16));
        var channels = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(20));
        if (BinaryPrimitives.ReadUInt32BigEndian(buffer) != AuMagic
            || BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(12)) != AuFloat32
            || dataOffset < AuHeaderSize || sampleRate is 0 or > int.MaxValue || channels is 0 or > int.MaxValue)
        {
            throw new InvalidDataException("ffmpeg did not write 32-bit float Sun AU audio");
        }

        // Skip the annotation between the header and the samples.
        for (long left = dataOffset - AuHeaderSize; left > 0;)
        {
            var skipped = await au.ReadAsync(buffer.AsMemory(0, (int)Math.Min(left, buffer.Length)), cancellationToken).ConfigureAwait(false);
            if (skipped == 0)
            {
                return null;
            }

            left -= skipped;
        }

        var accumulator = new PeakAccumulator((int)sampleRate, (int)channels, sliceDuration);
        var loudness = new LoudnessAccumulator((int)sampleRate, (int)channels, sliceDuration, windowDuration);
        var samples = new float[BufferSize / sizeof(float)];
        int read;
        while ((read = await au.ReadAtLeastAsync(buffer, buffer.Length, false, cancellationToken).ConfigureAwait(false)) > 0)
        {
            var count = read / sizeof(float);
            for (var i = 0; i < count; i++)
            {
                samples[i] = BinaryPrimitives.ReadSingleBigEndian(buffer.AsSpan(i * sizeof(float)));
            }

            accumulator.Add(samples.AsSpan(0, count));
            loudness.Add(samples.AsSpan(0, count));
        }

        return new Envelopes(accumulator.Finish(), loudness.Finish());
    }

    /// <summary>Decodes a track and returns its peaks and loudness.</summary>
    /// <param name="path">The track's file.</param>
    /// <param name="sliceDuration">Seconds per value.</param>
    /// <param name="windowDuration">Seconds of audio in each loudness value.</param>
    /// <param name="cancellationToken">Stops ffmpeg.</param>
    /// <returns>One peak and one loudness value per slice.</returns>
    /// <exception cref="TimeoutException">ffmpeg ran longer than <see cref="Timeout"/>.</exception>
    /// <exception cref="InvalidDataException">ffmpeg failed, or wrote something else than expected.</exception>
    public async Task<Envelopes> ExtractAsync(string path, double sliceDuration, double windowDuration, CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = CreateStartInfo(_mediaEncoder.EncoderPath, path) };
        process.Start();
        try
        {
            try
            {
                process.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                _logger.LogWarning(e, "Could not lower ffmpeg's priority");
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(Timeout);
            // Killing ffmpeg also ends any read still waiting on its output.
            using var kill = deadline.Token.Register(() => Kill(process));
            var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            Envelopes? envelopes;
            try
            {
                envelopes = await ReadAsync(process.StandardOutput.BaseStream, sliceDuration, windowDuration, deadline.Token).ConfigureAwait(false);
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"ffmpeg took more than {Timeout}");
            }

            if (process.ExitCode != 0 || envelopes is null)
            {
                // The end only: a damaged file can make ffmpeg report every frame.
                var message = (await errors.ConfigureAwait(false)).Trim();
                message = message.Length > MaxErrorLength ? "..." + message[^MaxErrorLength..] : message;
                throw new InvalidDataException($"ffmpeg failed (exit code {process.ExitCode}): {message}");
            }

            return envelopes;
        }
        finally
        {
            Kill(process);
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            // It exited in the meantime, or could not be killed: nothing more to do, and this
            // also runs on the timeout's timer thread, where an exception would end the server.
        }
    }
}
