using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Waveform.Tests;

public sealed class WaveformCleanupTests : IDisposable
{
    private static readonly Guid Removed = Guid.Parse("7a7a7a7a-1111-4222-8333-444455556666");
    private static readonly Guid Kept = Guid.Parse("8b8b8b8b-1111-4222-8333-444455556666");
    private static readonly FileStamp Source = new(new DateTime(2023, 3, 4, 5, 6, 7, DateTimeKind.Utc), 9_876);

    private readonly string _dir = Directory.CreateTempSubdirectory("waveform-cleanup-").FullName;
    private readonly Mock<ILibraryManager> _library = new();
    private readonly WaveformStore _store;
    private readonly WaveformCleanup _cleanup;

    public WaveformCleanupTests()
    {
        _store = new WaveformStore(_dir, 0.5, 1);
        _cleanup = new WaveformCleanup(_library.Object, _store, NullLogger<WaveformCleanup>.Instance);
        _store.Write(Removed, Source, new[] { 0.4 });
        _store.Write(Kept, Source, new[] { 0.6 });
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private void Remove(Guid id) =>
        _library.Raise(l => l.ItemRemoved += null, _library.Object, new ItemChangeEventArgs { Item = new Audio { Id = id } });

    [Fact]
    public async Task DeletesTheWaveformOfARemovedTrackOnly()
    {
        await _cleanup.StartAsync(CancellationToken.None);
        Remove(Removed);

        Assert.False(File.Exists(_store.PathOf(Removed)), "the removed track's waveform is still there");
        Assert.True(File.Exists(_store.PathOf(Kept)), "another track's waveform was deleted");
    }

    [Fact]
    public async Task RemovingATrackNeverAnalysedIsNotAnError()
    {
        await _cleanup.StartAsync(CancellationToken.None);
        Assert.Null(Record.Exception(() => Remove(Guid.NewGuid())));
    }

    [Fact]
    public async Task StopsListeningWhenStopped()
    {
        await _cleanup.StartAsync(CancellationToken.None);
        await _cleanup.StopAsync(CancellationToken.None);
        Remove(Removed);

        Assert.True(File.Exists(_store.PathOf(Removed)), "deleted after the service stopped");
    }
}
