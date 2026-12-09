using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Library;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Waveform.Tests;

/// <summary>
/// One DLL for every supported server: built for the lowest one's runtime and against its
/// assemblies, since a server fails to load a plugin that references newer ones than its own.
/// </summary>
public class CompatibilityTests
{
    private static readonly Assembly Dll = typeof(Plugin).Assembly;

    private static string TargetAbi()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "meta.json")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        using var meta = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir.FullName, "meta.json")));
        return meta.RootElement.GetProperty("targetAbi").GetString()!;
    }

    private static Version Referenced(string name) =>
        Assert.Single(Dll.GetReferencedAssemblies(), a => a.Name == name).Version!;

    [Fact]
    public void TheDllIsBuiltForJellyfin1011AndLater()
    {
        Assert.Equal("10.11.0.0", TargetAbi());
        // Jellyfin 10.11 runs on .NET 9; 12.x on .NET 10 loads a .NET 9 DLL as well.
        Assert.Equal(".NETCoreApp,Version=v9.0", Dll.GetCustomAttribute<TargetFrameworkAttribute>()!.FrameworkName);
        Assert.Equal(new Version(10, 11, 0, 0), Referenced("MediaBrowser.Controller"));
        Assert.Equal(new Version(10, 11, 0, 0), Referenced("MediaBrowser.Common"));
        // No newer than Jellyfin 10.11.0's own (9.0.10, Directory.Packages.props at v10.11.0).
        Assert.True(Referenced("Microsoft.Data.Sqlite") <= new Version(9, 0, 10, 0), $"Microsoft.Data.Sqlite {Referenced("Microsoft.Data.Sqlite")}");
    }

    [Fact]
    public void UsersAreListedThroughWhicheverMemberTheServerHas()
    {
        // GetUsers() from 10.11.9 on; the Users property before it is reached the same way.
        var users = new[] { new User("first", "Default", "Default"), new User("second", "Default", "Default") };
        var manager = new Mock<IUserManager>();
        manager.Setup(m => m.GetUsers()).Returns(users);
        Assert.Equal(users, JellyfinCompat.Users(manager.Object));
    }
}
