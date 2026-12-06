using System;
using System.Collections.Generic;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.Waveform;

/// <summary>
/// Serves the waveform of each music track, for apps that draw it as a seek bar.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">Server paths.</param>
    /// <param name="xmlSerializer">Serializer for the settings file.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    /// <summary>Gets the running instance, once the server has loaded it.</summary>
    public static Plugin? Instance { get; private set; }

    /// <inheritdoc />
    public override string Name => "Waveform";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse("6460bde7-334e-47fa-b25d-f5c662e0333a");

    /// <inheritdoc />
    public override string Description =>
        "Alpha: computes the peaks and the loudness of every music track in a scheduled task, and serves them at "
        + "GET /Waveform/{itemId} and GET /Waveform/{itemId}/Loudness. GET /Waveform/Info tells an app the plugin is there. "
        + "The task runs after each library scan and, unless turned off on this page, a minute after new tracks arrive, "
        + "when Jellyfin's own Audio Normalization is also started for them.";

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = Name,
                EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html",
            },
        };
    }
}
