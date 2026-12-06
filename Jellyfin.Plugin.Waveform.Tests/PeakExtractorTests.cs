using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Jellyfin.Plugin.Waveform.Tests;

public sealed class PeakExtractorTests : IDisposable
{
    // Spaces, both quotes and a colon: none of it may need escaping.
    private const string AwkwardPath = "/music/The \"Quoted\" Band/It's: a track.flac";

    // 20 frames per second and 0.2 s slices: 4 frames per slice, unlike the plugin's defaults.
    private const int Rate = 20;
    private const double Slice = 0.2;
    private const double Window = 0.4;

    private readonly string _dir = Directory.CreateTempSubdirectory("waveform-tests-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private static readonly string[] ExpectedArguments =
    {
        "-nostdin", "-hide_banner", "-loglevel", "error",
        "-i", AwkwardPath,
        "-map", "0:a:0", "-map_metadata", "-1",
        "-c:a", "pcm_f32be", "-f", "au", "-",
    };

    // Stereo, 3 slices: right channel loudest in the first, left in the second, a partial third.
    private static readonly float[] Stereo =
    {
        0.1f, 0.3f, 0.0f, -0.2f, 0.1f, 0.1f, 0.0f, 0.0f,
        -0.6f, 0.2f, 0.1f, 0.1f, 0.0f, 0.0f, 0.1f, 0.1f,
        0.05f, -0.04f,
    };

    private static readonly double[] StereoPeaks = { 0.3, 0.6, 0.05 };

    // Unweighted at 20 Hz, two slices per window: -0.691 + 10 log10(sum of squares / frames)
    // over slices 0-1, 1-2 and 2.
    private static readonly double[] StereoLoudness = { -11.940387, -11.205892, -24.563161 };

    private static void AssertPeaks(double[] expected, double[]? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.Length, actual!.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i], actual[i], 6);
        }
    }

    /// <summary>Writes a stand-in for ffmpeg: a shell script.</summary>
    private PeakExtractor FakeFfmpeg(string script, TimeSpan? timeout = null)
        => TestAudio.FakeFfmpeg(_dir, script, timeout ?? TimeSpan.FromSeconds(30));

    private static bool IsGone(int pid) => IsGone($"/proc/{pid}/status");

    private static bool IsGone(string status)
    {
        try
        {
            return File.ReadLines(status).Any(l => l.StartsWith("State:", StringComparison.Ordinal) && l.Contains('Z', StringComparison.Ordinal));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            // Already reaped, before or during the read.
            return true;
        }
    }

    [Fact]
    public void AProcessReapedWhileItsStatusIsReadIsGone()
    {
        // The process can be reaped between the check that its status file exists and the read:
        // a link to a missing file stands in for that moment.
        var status = Path.Combine(_dir, "status");
        File.CreateSymbolicLink(status, Path.Combine(_dir, "reaped"));

        Assert.True(IsGone(status));
    }

    [Fact]
    public void PassesThePathAsOneArgumentWithoutEscaping()
    {
        var info = PeakExtractor.CreateStartInfo("/usr/lib/jellyfin-ffmpeg/ffmpeg", AwkwardPath);
        Assert.Equal("/usr/lib/jellyfin-ffmpeg/ffmpeg", info.FileName);
        Assert.Empty(info.Arguments);
        Assert.Equal(ExpectedArguments, info.ArgumentList);
        Assert.True(info.RedirectStandardOutput);
        Assert.True(info.RedirectStandardError);
        Assert.False(info.UseShellExecute);
    }

    [Fact]
    public async Task ReadsPeaksFromAuWhateverTheAnnotationLength()
    {
        foreach (var annotation in new[] { 8, 40 })
        {
            using var stream = new MemoryStream(TestAudio.Au(Rate, 2, Stereo, annotation));
            AssertPeaks(StereoPeaks, (await PeakExtractor.ReadAsync(stream, Slice, Window, CancellationToken.None))?.Peaks);
        }
    }

    [Fact]
    public async Task ReadsTheLoudnessOfEachSliceFromTheSameAudio()
    {
        using var stream = new MemoryStream(TestAudio.Au(Rate, 2, Stereo));
        AssertPeaks(StereoLoudness, (await PeakExtractor.ReadAsync(stream, Slice, Window, CancellationToken.None))?.Loudness);
    }

    [Fact]
    public void PeaksAndLoudnessOfDifferentLengthsAreRefused()
    {
        // Stored, they would make the task decode that track again on every run.
        Assert.Throws<InvalidDataException>(() => new Envelopes(new[] { 0.5 }, Array.Empty<double>()));
    }

    [Fact]
    public async Task GivesNullWhenTheStreamEndsBeforeTheHeader()
    {
        using var stream = new MemoryStream(new byte[] { 0x2E, 0x73, 0x6E });
        Assert.Null(await PeakExtractor.ReadAsync(stream, Slice, Window, CancellationToken.None));
    }

    [Theory]
    [InlineData(0x2E736E64u, 3u)] // 16-bit integers, not floats
    [InlineData(0x52494646u, 6u)] // "RIFF": a WAV file, not AU
    public async Task RejectsAnythingButFloatAu(uint magic, uint encoding)
    {
        using var stream = new MemoryStream(TestAudio.Au(Rate, 2, Stereo, encoding: encoding, magic: magic));
        await Assert.ThrowsAsync<InvalidDataException>(() => PeakExtractor.ReadAsync(stream, Slice, Window, CancellationToken.None));
    }

    [Fact]
    public async Task RunsFfmpegWithThePathAsOneArgumentAndReadsItsOutput()
    {
        var audio = Path.Combine(_dir, "out.au");
        File.WriteAllBytes(audio, TestAudio.Au(Rate, 2, Stereo));
        var args = Path.Combine(_dir, "args.txt");
        var extractor = FakeFfmpeg($"printf '%s\\n' \"$@\" > '{args}'\ncat '{audio}'");

        var envelopes = await extractor.ExtractAsync(AwkwardPath, Slice, Window, CancellationToken.None);

        AssertPeaks(StereoPeaks, envelopes.Peaks);
        AssertPeaks(StereoLoudness, envelopes.Loudness);
        Assert.Equal(ExpectedArguments, File.ReadAllLines(args));
    }

    [Fact]
    public async Task RunsFfmpegBelowNormalPriority()
    {
        var audio = Path.Combine(_dir, "out.au");
        File.WriteAllBytes(audio, TestAudio.Au(Rate, 2, Stereo));
        var nice = Path.Combine(_dir, "nice.txt");
        // The priority is lowered just after the start: give it a moment.
        var extractor = FakeFfmpeg($"sleep 1\ncut -d ' ' -f 19 /proc/$$/stat > '{nice}'\ncat '{audio}'");

        await extractor.ExtractAsync(AwkwardPath, Slice, Window, CancellationToken.None);

        Assert.True(File.Exists(nice), "ffmpeg was not run");
        // Relative to the tests' own nice value: a niced test runner would pass on it alone.
        var own = int.Parse(File.ReadAllText("/proc/self/stat").Split(')')[1].Split(' ')[17], System.Globalization.CultureInfo.InvariantCulture);
        var ffmpeg = int.Parse(File.ReadAllText(nice).Trim(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(ffmpeg > own, $"ffmpeg ran at nice {ffmpeg}, the tests at {own}");
    }

    [Fact]
    public async Task ReportsOnlyTheEndOfALongErrorOutput()
    {
        // A damaged file can make ffmpeg print an error per frame.
        var extractor = FakeFfmpeg("""
            i=0; while [ $i -lt 20000 ]; do echo "Header missing in frame $i" >&2; i=$((i+1)); done
            echo 'Error while decoding stream #0:0: Invalid data found' >&2
            exit 1
            """);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => extractor.ExtractAsync(AwkwardPath, Slice, Window, CancellationToken.None));

        Assert.Contains("Invalid data found", error.Message, StringComparison.Ordinal);
        Assert.True(error.Message.Length < 2000, $"a {error.Message.Length}-character message");
    }

    [Fact]
    public async Task KeepsReadingWhileFfmpegWritesALotOfErrors()
    {
        var audio = Path.Combine(_dir, "out.au");
        File.WriteAllBytes(audio, TestAudio.Au(Rate, 2, Stereo));
        // More than a pipe buffer on stderr before any audio: reading one stream after the other would hang.
        var extractor = FakeFfmpeg($"head -c 1048576 /dev/zero | tr '\\0' x >&2\ncat '{audio}'", TimeSpan.FromSeconds(10));

        AssertPeaks(StereoPeaks, (await extractor.ExtractAsync(AwkwardPath, Slice, Window, CancellationToken.None)).Peaks);
    }

    [Fact]
    public async Task KillsFfmpegWhenItsOutputIsNotAu()
    {
        var wav = Path.Combine(_dir, "out.wav");
        File.WriteAllBytes(wav, TestAudio.Au(Rate, 2, Stereo, magic: 0x52494646));
        var pidFile = Path.Combine(_dir, "pid");
        var extractor = FakeFfmpeg($"echo $$ > '{pidFile}'\ncat '{wav}'\nexec sleep 60");
        var clock = Stopwatch.StartNew();

        await Assert.ThrowsAsync<InvalidDataException>(() => extractor.ExtractAsync(AwkwardPath, Slice, Window, CancellationToken.None));

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
        var pid = int.Parse(File.ReadAllText(pidFile).Trim(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(SpinWait.SpinUntil(() => IsGone(pid), TimeSpan.FromSeconds(5)), "ffmpeg is still running");
    }

    [Fact]
    public async Task ATimeoutPartWayThroughIsStillATimeout()
    {
        var audio = Path.Combine(_dir, "out.au");
        File.WriteAllBytes(audio, TestAudio.Au(Rate, 2, Stereo));
        var extractor = FakeFfmpeg($"cat '{audio}'\nexec sleep 60", TimeSpan.FromMilliseconds(500));

        await Assert.ThrowsAsync<TimeoutException>(() => extractor.ExtractAsync(AwkwardPath, Slice, Window, CancellationToken.None));
    }

    [Fact]
    public async Task ACancellationPartWayThroughIsStillACancellation()
    {
        var audio = Path.Combine(_dir, "out.au");
        File.WriteAllBytes(audio, TestAudio.Au(Rate, 2, Stereo));
        var extractor = FakeFfmpeg($"cat '{audio}'\nexec sleep 60");
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => extractor.ExtractAsync(AwkwardPath, Slice, Window, cancel.Token));
    }

    [Fact]
    public async Task ReportsFfmpegsErrorWhenItFails()
    {
        var extractor = FakeFfmpeg("echo 'Error opening input file' >&2\nexit 1");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => extractor.ExtractAsync(AwkwardPath, Slice, Window, CancellationToken.None));
        Assert.Contains("Error opening input file", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KillsFfmpegWhenItTakesTooLong()
    {
        var pidFile = Path.Combine(_dir, "pid");
        var extractor = FakeFfmpeg($"echo $$ > '{pidFile}'\nexec sleep 60", TimeSpan.FromMilliseconds(500));
        var clock = Stopwatch.StartNew();

        await Assert.ThrowsAsync<TimeoutException>(() => extractor.ExtractAsync(AwkwardPath, Slice, Window, CancellationToken.None));

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
        var pid = int.Parse(File.ReadAllText(pidFile).Trim(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(SpinWait.SpinUntil(() => IsGone(pid), TimeSpan.FromSeconds(5)), "ffmpeg is still running");
    }

    [Fact]
    public async Task StopsFfmpegWhenTheTaskIsCancelled()
    {
        var pidFile = Path.Combine(_dir, "pid");
        var extractor = FakeFfmpeg($"echo $$ > '{pidFile}'\nexec sleep 60");
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => extractor.ExtractAsync(AwkwardPath, Slice, Window, cancel.Token));

        var pid = int.Parse(File.ReadAllText(pidFile).Trim(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(SpinWait.SpinUntil(() => IsGone(pid), TimeSpan.FromSeconds(5)), "ffmpeg is still running");
    }
}
