using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Waveform;

/// <summary>
/// Registers the plugin's services. The scheduled task and the controller are found by the
/// server itself.
/// </summary>
public class ServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        // Resolved after the server has created the plugin (Jellyfin.Server/Program.cs creates
        // plugins in InitializeServices, then starts the host), so Instance is set by then.
        serviceCollection.AddSingleton(_ => new WaveformStore(
            Plugin.Instance!.DataFolderPath,
            Tunables.SampleDuration,
            Tunables.SampleDecimals));
        // The same store, seen through its one read-only question, for the watcher.
        serviceCollection.AddSingleton<IAnalysedFiles>(services => services.GetRequiredService<WaveformStore>());
        serviceCollection.AddSingleton<PeakExtractor>();
        serviceCollection.AddHostedService<WaveformCleanup>();
        serviceCollection.AddHostedService<NewTrackWatcher>();
    }
}
