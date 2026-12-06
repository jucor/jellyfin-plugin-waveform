using System;
using System.IO;
using System.Xml;
using System.Xml.Serialization;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Waveform.Tests;

public sealed class PluginConfigurationTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("waveform-settings-");
    private readonly XmlFiles _xml = new();
    private readonly Plugin _plugin;

    public PluginConfigurationTests()
    {
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.PluginsPath).Returns(_dir.FullName);
        paths.SetupGet(p => p.PluginConfigurationsPath).Returns(_dir.FullName);
        _plugin = new Plugin(paths.Object, _xml);
    }

    public void Dispose() => _dir.Delete(true);

    [Fact]
    public void TheSettingsFileOfAnOlderVersionGivesBothOptionsOn()
    {
        // Before 1.4 the plugin's settings were Jellyfin's empty BasePluginConfiguration.
        _xml.SerializeToFile(new BasePluginConfiguration(), _plugin.ConfigurationFilePath);
        Assert.Contains("<BasePluginConfiguration", File.ReadAllText(_plugin.ConfigurationFilePath), StringComparison.Ordinal);

        Assert.True(_plugin.Configuration.QueueWaveformsOnNewTracks);
        Assert.True(_plugin.Configuration.QueueAudioNormalizationOnNewTracks);
        // Replaced by a file of the new kind, which the settings page then saves to.
        Assert.Contains("<PluginConfiguration", File.ReadAllText(_plugin.ConfigurationFilePath), StringComparison.Ordinal);
    }

    [Fact]
    public void AnOptionTurnedOffStaysOff()
    {
        _xml.SerializeToFile(new PluginConfiguration { QueueAudioNormalizationOnNewTracks = false }, _plugin.ConfigurationFilePath);

        Assert.True(_plugin.Configuration.QueueWaveformsOnNewTracks);
        Assert.False(_plugin.Configuration.QueueAudioNormalizationOnNewTracks);
    }

    /// <summary>Reads and writes settings files as Jellyfin's own MyXmlSerializer does.</summary>
    private sealed class XmlFiles : IXmlSerializer
    {
        public object? DeserializeFromStream(Type type, Stream stream)
        {
            using var reader = XmlReader.Create(stream);
            return new XmlSerializer(type).Deserialize(reader);
        }

        public void SerializeToStream(object obj, Stream stream)
        {
            using var writer = new StreamWriter(stream, null, -1, true);
            using var xml = new XmlTextWriter(writer) { Formatting = Formatting.Indented };
            new XmlSerializer(obj.GetType()).Serialize(xml, obj);
        }

        public void SerializeToFile(object obj, string file)
        {
            using var stream = new FileStream(file, FileMode.Create, FileAccess.Write);
            SerializeToStream(obj, stream);
        }

        public object? DeserializeFromFile(Type type, string file)
        {
            using var stream = File.OpenRead(file);
            return DeserializeFromStream(type, stream);
        }

        public object? DeserializeFromBytes(Type type, byte[] buffer)
        {
            using var stream = new MemoryStream(buffer);
            return DeserializeFromStream(type, stream);
        }
    }
}
