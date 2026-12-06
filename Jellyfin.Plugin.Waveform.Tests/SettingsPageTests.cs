using System.IO;
using System.Text.RegularExpressions;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Serialization;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Waveform.Tests;

public class SettingsPageTests
{
    private static readonly string[] Settings =
    [
        nameof(PluginConfiguration.QueueWaveformsOnNewTracks),
        nameof(PluginConfiguration.QueueAudioNormalizationOnNewTracks),
    ];

    private static string Page()
    {
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.PluginsPath).Returns(Path.GetTempPath());
        var plugin = new Plugin(paths.Object, Mock.Of<IXmlSerializer>());

        var page = Assert.Single(plugin.GetPages());
        Assert.Equal("Waveform", page.Name);
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(page.EmbeddedResourcePath);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [Fact]
    public void EachSettingIsACheckboxWithItsLabelAndItsExplanationInView()
    {
        var html = Page();
        foreach (var setting in Settings)
        {
            // Jellyfin's own markup for a checkbox with a description (as in its web client).
            var box = Regex.Match(
                html,
                $"<label>\\s*<input [^>]*id=\"{setting}\"[^>]*/>\\s*<span>([^<]+)</span>\\s*</label>\\s*"
                + "<div class=\"fieldDescription checkboxFieldDescription\">([^<]+)</div>");
            Assert.True(box.Success, $"no labelled checkbox with an explanation for {setting}");
            Assert.True(box.Groups[1].Value.Trim().Length > 10, $"label of {setting}: '{box.Groups[1].Value}'");
            Assert.True(box.Groups[2].Value.Trim().Length > 40, $"explanation of {setting}: '{box.Groups[2].Value}'");

            // Shown from the saved settings, and saved back.
            Assert.Contains($"#{setting}').checked = config.{setting}", html);
            Assert.Contains($"config.{setting} = page.querySelector('#{setting}').checked", html);
        }

        Assert.Contains("<span>Save</span>", html);
        Assert.Contains("'6460bde7-334e-47fa-b25d-f5c662e0333a'", html);
    }
}
