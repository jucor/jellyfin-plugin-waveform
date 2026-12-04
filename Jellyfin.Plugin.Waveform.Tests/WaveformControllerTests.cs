using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Jellyfin.Extensions.Json;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Waveform.Tests;

public sealed class WaveformControllerTests : IDisposable
{
    private const double Slice = 0.25;

    private static readonly Guid TrackId = Guid.Parse("5d3c1a2b-7e8f-4a9b-8c0d-1e2f3a4b5c6d");
    private static readonly Guid Alice = Guid.Parse("a11ce000-0000-4000-8000-000000000001");
    private static readonly Guid Bob = Guid.Parse("b0b00000-0000-4000-8000-000000000002");

    private readonly string _dir = Directory.CreateTempSubdirectory("waveform-controller-").FullName;
    private readonly Mock<ILibraryManager> _library = new();
    private readonly WaveformStore _store;
    private readonly string _file;

    public WaveformControllerTests()
    {
        _store = new WaveformStore(Path.Combine(_dir, "waveforms"), Slice, 2);
        _file = Path.Combine(_dir, "track.flac");
        File.WriteAllBytes(_file, new byte[321]);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    /// <summary>The item exists and only Alice may see it, as the library manager decides.</summary>
    private void Library(BaseItem item)
    {
        item.Id = TrackId;
        item.Path = _file;
        _library.Setup(l => l.GetItemById<BaseItem>(TrackId, Alice)).Returns(item);
    }

    private void Analysed() => _store.Write(TrackId, FileStamp.Of(_file)!, new[] { 0.5, 0.25 });

    private ActionResult<WaveformDto> Get(Guid itemId, Guid user) => Get(itemId, user.ToString("N"));

    private ActionResult<WaveformDto> Get(Guid itemId, string user) => Controller(user).GetWaveform(itemId);

    private WaveformController Controller(string user) => new(_library.Object, _store)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("Jellyfin-UserId", user) }, "Test")),
            },
        },
    };

    [Fact]
    public void ServesTheWaveformOfAnAnalysedTrack()
    {
        Library(new Audio());
        Analysed();

        var dto = Get(TrackId, Alice).Value;

        Assert.NotNull(dto);
        Assert.Equal("{\"SampleDuration\":0.25,\"Samples\":[0.5,0.25]}", JsonSerializer.Serialize(dto, JsonDefaults.PascalCaseOptions));
        Assert.Equal("{\"sampleDuration\":0.25,\"samples\":[0.5,0.25]}", JsonSerializer.Serialize(dto, JsonDefaults.CamelCaseOptions));
    }

    [Fact]
    public void NotFoundForAnItemNotInTheLibrary()
    {
        // A waveform left on disk for an id the library no longer knows.
        var gone = Guid.Parse("deadbeef-0000-4000-8000-000000000000");
        Library(new Audio());
        _store.Write(gone, FileStamp.Of(_file)!, new[] { 0.5 });
        Assert.IsType<NotFoundResult>(Get(gone, Alice).Result);
    }

    [Fact]
    public void NotFoundForAUserWhoMayNotSeeTheTrack()
    {
        Library(new Audio());
        Analysed();
        Assert.IsType<NotFoundResult>(Get(TrackId, Bob).Result);
    }

    [Fact]
    public void NotFoundForAnItemThatIsNotAudio()
    {
        // Same id, same file, a waveform on disk: only the item's type differs.
        Library(new Video());
        Analysed();
        Assert.IsType<NotFoundResult>(Get(TrackId, Alice).Result);
    }

    [Fact]
    public void NotFoundBeforeTheTrackIsAnalysed()
    {
        Library(new Audio());
        var result = Get(TrackId, Alice);
        Assert.IsType<NotFoundResult>(result.Result);
        Assert.Null(result.Value);
    }

    [Fact]
    public void NotFoundWhenTheFileChangedSinceItWasAnalysed()
    {
        Library(new Audio());
        Analysed();
        File.SetLastWriteTimeUtc(_file, File.GetLastWriteTimeUtc(_file).AddMinutes(3));
        Assert.IsType<NotFoundResult>(Get(TrackId, Alice).Result);
    }

    [Fact]
    public void NotFoundForATrackWithNoFile()
    {
        var track = new Audio();
        Library(track);
        Analysed();
        track.Path = null;

        ActionResult<WaveformDto>? result = null;
        Assert.Null(Record.Exception(() => result = Get(TrackId, Alice)));
        Assert.IsType<NotFoundResult>(result!.Result);
    }

    [Fact]
    public void AMalformedUserClaimIsAnErrorNotAnAnonymousRequest()
    {
        // With no user, Jellyfin's library manager lets any item through (an API key's view),
        // so a claim that cannot be read must fail, as Jellyfin's own GetUserId does.
        _library.Setup(l => l.GetItemById<BaseItem>(TrackId, Guid.Empty)).Returns(new Audio { Id = TrackId, Path = _file });
        Analysed();
        Assert.Throws<FormatException>(() => Get(TrackId, "not-a-guid"));
    }

    [Fact]
    public void IsGetWaveformItemIdForSignedInUsersOnly()
    {
        var controller = typeof(WaveformController);
        var action = controller.GetMethod(nameof(WaveformController.GetWaveform))!;
        Assert.NotNull(controller.GetCustomAttribute<AuthorizeAttribute>());
        Assert.Equal("Waveform", controller.GetCustomAttribute<RouteAttribute>()!.Template);
        Assert.Equal("{itemId}", action.GetCustomAttribute<HttpGetAttribute>()!.Template);
        Assert.Contains(JsonDefaults.CamelCaseMediaType, controller.GetCustomAttribute<ProducesAttribute>()!.ContentTypes.ToArray());
    }

    [Fact]
    public void InfoAnswersWithTheSliceLengthOfTheWaveforms()
    {
        // Before any track is analysed, and for a user who sees no track: a client asks this
        // once to learn whether the server has the plugin at all.
        var result = Controller(Bob.ToString("N")).GetInfo();

        Assert.Null(result.Result);
        Assert.NotNull(result.Value);
        Assert.Equal("{\"SampleDuration\":0.25}", JsonSerializer.Serialize(result.Value, JsonDefaults.PascalCaseOptions));
        Assert.Equal("{\"sampleDuration\":0.25}", JsonSerializer.Serialize(result.Value, JsonDefaults.CamelCaseOptions));
    }

    [Fact]
    public void IsGetWaveformInfoForSignedInUsersOnly()
    {
        var controller = typeof(WaveformController);
        var action = controller.GetMethod(nameof(WaveformController.GetInfo))!;
        Assert.NotNull(controller.GetCustomAttribute<AuthorizeAttribute>());
        Assert.Null(action.GetCustomAttribute<AllowAnonymousAttribute>());
        Assert.Equal("Info", action.GetCustomAttribute<HttpGetAttribute>()?.Template);
    }
}
