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

    private static bool IsGone(int pid)
    {
        var status = $"/proc/{pid}/status";
        return !File.Exists(status) || File.ReadLines(status).Any(l => l.StartsWith("State:", StringComparison.Ordinal) && l.Contains('Z', StringComparison.Ordinal));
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
            AssertPeaks(StereoPeaks, await PeakExtractor.ReadPeaksAsync(stream, Slice, CancellationToken.None));
        }
    }

    [Fact]
    public async Task GivesNullWhenTheStreamEndsBeforeTheHeader()
    {
        using var stream = new MemoryStream(new byte[] { 0x2E, 0x73, 0x6E });
        Assert.Null(await PeakExtractor.ReadPeaksAsync(stream, Slice, CancellationToken.None));
    }

    [Theory]
    [InlineData(0x2E736E64u, 3u)] // 16-bit integers, not floats
    [InlineData(0x52494646u, 6u)] // "RIFF": a WAV file, not AU
    public async Task RejectsAnythingButFloatAu(uint magic, uint encoding)
    {
        using var stream = new MemoryStream(TestAudio.Au(Rate, 2, Stereo, encoding: encoding, magic: magic));
        await Assert.ThrowsAsync<InvalidDataException>(() => PeakExtractor.ReadPeaksAsync(stream, Slice, CancellationToken.None));
    }

    [Fact]
    public async Task RunsFfmpegWithThePathAsOneArgumentAndReadsItsOutput()
    {
        var audio = Path.Combine(_dir, "out.au");
        File.WriteAllBytes(audio, TestAudio.Au(Rate, 2, Stereo));
        var args = Path.Combine(_dir, "args.txt");
        var extractor = FakeFfmpeg($"printf '%s\\n' \"$@\" > '{args}'\ncat '{audio}'");

        var peaks = await extractor.ExtractAsync(AwkwardPath, Slice, CancellationToken.None);

        AssertPeaks(StereoPeaks, peaks);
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

        await extractor.ExtractAsync(AwkwardPath, Slice, CancellationToken.None);

        Assert.True(File.Exists(nice), "ffmpeg was not run");
        Assert.True(int.Parse(File.ReadAllText(nice).Trim(), System.Globalization.CultureInfo.InvariantCulture) > 0, "ffmpeg ran at nice 0");
    }

    [Fact]
    public async Task ReportsFfmpegsErrorWhenItFails()
    {
        var extractor = FakeFfmpeg("echo 'Error opening input file' >&2\nexit 1");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => extractor.ExtractAsync(AwkwardPath, Slice, CancellationToken.None));
        Assert.Contains("Error opening input file", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KillsFfmpegWhenItTakesTooLong()
    {
        var pidFile = Path.Combine(_dir, "pid");
        var extractor = FakeFfmpeg($"echo $$ > '{pidFile}'\nexec sleep 60", TimeSpan.FromMilliseconds(500));
        var clock = Stopwatch.StartNew();

        await Assert.ThrowsAsync<TimeoutException>(() => extractor.ExtractAsync(AwkwardPath, Slice, CancellationToken.None));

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

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => extractor.ExtractAsync(AwkwardPath, Slice, cancel.Token));

        var pid = int.Parse(File.ReadAllText(pidFile).Trim(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(SpinWait.SpinUntil(() => IsGone(pid), TimeSpan.FromSeconds(5)), "ffmpeg is still running");
    }
}
