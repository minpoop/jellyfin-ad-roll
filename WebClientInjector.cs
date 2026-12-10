using System.Text.RegularExpressions;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AdRoll;

/// <summary>
/// Adds a script tag for /AdRoll/client.js to the Jellyfin web app's
/// index.html on startup, so the web and desktop apps show the skip button,
/// ad markers and "Ad in 5" warning. Re-applied after every Jellyfin update.
/// </summary>
public sealed partial class WebClientInjector : IHostedService
{
    private const string Marker = "<!-- AdRoll -->";

    private readonly IApplicationPaths _paths;
    private readonly ILogger<WebClientInjector> _logger;

    public WebClientInjector(IApplicationPaths paths, ILogger<WebClientInjector> logger)
    {
        _paths = paths;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var index = Path.Combine(_paths.WebPath, "index.html");

        try
        {
            if (!File.Exists(index))
            {
                _logger.LogWarning("Ad Roll: web client not found at {Path}; skip button and markers won't show", index);
                return Task.CompletedTask;
            }

            var version = typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "1";
            var tag = $"{Marker}<script defer src=\"../AdRoll/client.js?v={version}\"></script>";
            var html = File.ReadAllText(index);

            if (html.Contains(tag, StringComparison.Ordinal))
            {
                return Task.CompletedTask;
            }

            // Drop any older Ad Roll tag, then add the current one.
            html = OldTag().Replace(html, string.Empty);
            html = html.Replace("</body>", tag + "</body>", StringComparison.Ordinal);
            File.WriteAllText(index, html);

            _logger.LogInformation("Ad Roll: added the ad UI script to the web client");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Ad Roll: couldn't edit {Path}. To get the skip button and markers, add this with the JavaScript Injector plugin: " +
                "const s=document.createElement('script');s.src='../AdRoll/client.js';document.head.appendChild(s);",
                index);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [GeneratedRegex("<!-- AdRoll --><script[^>]*AdRoll/client\\.js[^>]*></script>")]
    private static partial Regex OldTag();
}
