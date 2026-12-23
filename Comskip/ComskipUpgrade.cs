using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ComskipSegments.Comskip;

/// <summary>On start-up, replaces a crashing Comskip build the plugin installed earlier.</summary>
public sealed class ComskipUpgrade : IHostedService
{
    private readonly ComskipInstaller _installer;
    private readonly ILogger<ComskipUpgrade> _logger;

    public ComskipUpgrade(ComskipInstaller installer, ILogger<ComskipUpgrade> logger)
    {
        _installer = installer;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30)).ConfigureAwait(false); // the network may not be up yet
                if (Plugin.Instance?.Configuration is { } cfg)
                {
                    await _installer.UpgradeCrashingBuildAsync(cfg, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Checking the installed Comskip build failed");
            }
        });
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
