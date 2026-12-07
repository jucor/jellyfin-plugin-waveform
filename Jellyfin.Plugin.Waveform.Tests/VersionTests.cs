using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using Xunit;

namespace Jellyfin.Plugin.Waveform.Tests;

public class VersionTests
{
    private static string MetaVersion()
    {
        // meta.json sits at the repository's root, above the tests' output folder.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "meta.json")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        using var meta = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir.FullName, "meta.json")));
        return meta.RootElement.GetProperty("version").GetString()!;
    }

    [Fact]
    public void TheDllSaysTheVersionMetaJsonSays()
    {
        var assembly = typeof(Plugin).Assembly;
        var version = MetaVersion();
        Assert.Equal(version, assembly.GetName().Version!.ToString());
        Assert.Equal(version, assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()!.Version);
        // The informational version adds the commit it was built at, after a '+'.
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        Assert.Equal(version, informational.Split('+')[0]);
    }
}
