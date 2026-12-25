using Jellyfin.Plugin.ComskipSegments.AudioTrim;
using Jellyfin.Plugin.ComskipSegments.Comskip;
using Jellyfin.Plugin.ComskipSegments.Detection;
using Jellyfin.Plugin.ComskipSegments.Events;
using Jellyfin.Plugin.ComskipSegments.Providers;
using Jellyfin.Plugin.ComskipSegments.Web;
using MediaBrowser.Controller;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.ComskipSegments;

/// <summary>
/// Registers plugin services into Jellyfin's DI container at startup.
/// </summary>
public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<DetectionStore>();
        serviceCollection.AddSingleton<RecordingChannelCache>();
        serviceCollection.AddHostedService<LiveRecordingChannelPoller>();
        serviceCollection.AddSingleton<ComskipRunner>();
        serviceCollection.AddSingleton<ScaledCopy>();
        serviceCollection.AddSingleton<ComskipInstaller>();
        serviceCollection.AddHostedService<ComskipUpgrade>();
        serviceCollection.AddSingleton<Web.WebOverlayPatcher>();
        serviceCollection.AddSingleton<LiveScanCoordinator>();
        serviceCollection.AddHostedService<LiveScanStarter>();
        serviceCollection.AddHostedService<LiveSegmentPublisher>();

        serviceCollection.AddSingleton<AudioChannelScanner>();
        serviceCollection.AddSingleton<Editing.TrimBackups>();
        serviceCollection.AddSingleton<Editing.KeptOriginals>();
        serviceCollection.AddHostedService<Editing.TrimBackupCleaner>();
        serviceCollection.AddSingleton<RecordingTrimmer>();
        serviceCollection.AddSingleton<AudioTrimStore>();
        serviceCollection.AddSingleton<CutTracker>();
        serviceCollection.AddSingleton<AudioTrimService>();
        serviceCollection.AddSingleton<ProgramStart.ProgramStartStore>();
        serviceCollection.AddSingleton<ProgramStart.ProgramStartService>();
        serviceCollection.AddSingleton<Editing.CommercialCutStore>();
        serviceCollection.AddSingleton<Editing.CommercialCutService>();
        serviceCollection.AddHostedService<Editing.CutFollower>();
        serviceCollection.AddSingleton<Editing.OverviewService>();
        serviceCollection.AddHostedService<Editing.OverviewCleaner>();

        // DetectionManager is both a singleton (so the provider/watcher/task can enqueue
        // into it) AND the hosted service that runs the worker loop. Register the singleton
        // first, then hand the same instance to the hosted-service collection.
        serviceCollection.AddSingleton<RepeatAds.FingerprintStore>();
        serviceCollection.AddSingleton<RepeatAds.LessonStore>();
        serviceCollection.AddSingleton<RepeatAds.RepeatAdService>();
        serviceCollection.AddSingleton<RepeatAds.EndCardService>();
        serviceCollection.AddSingleton<DetectionManager>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<DetectionManager>());

        serviceCollection.AddSingleton<Captions.WhisperInstaller>();
        serviceCollection.AddSingleton<Captions.CaptionService>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<Captions.CaptionService>());

        serviceCollection.AddHostedService<RecordingWatcher>();
        serviceCollection.AddHostedService<OverlayPatchChecker>();

        serviceCollection.AddSingleton<IMediaSegmentProvider, ComskipSegmentProvider>();

        // [ApiController] alone does not make Jellyfin discover a plugin's controllers —
        // the core app builds its MVC ApplicationPartManager once at startup from its own
        // assembly, before any plugin loads, and never re-scans afterwards. A plugin has to
        // add itself explicitly, or its routes are silently absent (confirmed: they never
        // showed up in Jellyfin's own /api-docs/openapi.json route table). Needed for
        // ComskipWebAssetsController.
        serviceCollection.AddControllers().AddApplicationPart(typeof(PluginServiceRegistrator).Assembly);
    }
}
