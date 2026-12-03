using System;
using System.Buffers.Binary;
using System.IO;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Jellyfin.Plugin.Waveform.Tests;

internal static class TestAudio
{
    /// <summary>Sun AU as ffmpeg writes it: 24-byte header, an annotation, big-endian floats.</summary>
    public static byte[] Au(int rate, int channels, float[] samples, int annotation = 8, uint encoding = 6, uint magic = 0x2E736E64)
    {
        var bytes = new byte[24 + annotation + (samples.Length * 4)];
        var span = bytes.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(span, magic);
        BinaryPrimitives.WriteUInt32BigEndian(span[4..], (uint)(24 + annotation));
        BinaryPrimitives.WriteUInt32BigEndian(span[8..], uint.MaxValue);
        BinaryPrimitives.WriteUInt32BigEndian(span[12..], encoding);
        BinaryPrimitives.WriteUInt32BigEndian(span[16..], (uint)rate);
        BinaryPrimitives.WriteUInt32BigEndian(span[20..], (uint)channels);
        for (var i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteSingleBigEndian(span[(24 + annotation + (i * 4))..], samples[i]);
        }

        return bytes;
    }

    /// <summary>An extractor whose "ffmpeg" is a shell script.</summary>
    public static PeakExtractor FakeFfmpeg(string dir, string script, TimeSpan timeout)
    {
        var path = Path.Combine(dir, "ffmpeg");
        File.WriteAllText(path, "#!/bin/sh\n" + script + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var encoder = new Mock<IMediaEncoder>();
        encoder.Setup(e => e.EncoderPath).Returns(path);
        return new PeakExtractor(encoder.Object, NullLogger<PeakExtractor>.Instance) { Timeout = timeout };
    }
}
