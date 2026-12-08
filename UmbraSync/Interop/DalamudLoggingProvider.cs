using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using UmbraSync.MareConfiguration;

namespace UmbraSync.Interop;

[ProviderAlias("Dalamud")]
public sealed class DalamudLoggingProvider : ILoggerProvider
{
    private readonly ConcurrentDictionary<string, DalamudLogger> _loggers =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly UmbraConfigService _mareConfigService;
    private readonly IPluginLog _pluginLog;

    public DalamudLoggingProvider(UmbraConfigService mareConfigService, IPluginLog pluginLog)
    {
        _mareConfigService = mareConfigService;
        _pluginLog = pluginLog;
    }

    public ILogger CreateLogger(string categoryName)
    {
        var segments = categoryName.Split(".", StringSplitOptions.RemoveEmptyEntries);
        var catName = segments.Length > 0 ? segments[^1] : categoryName;
        if (catName.Length > 15)
        {
            catName = string.Join("", catName.Take(6)) + "..." + string.Join("", catName.TakeLast(6));
        }
        else
        {
            catName = string.Join("", Enumerable.Range(0, 15 - catName.Length).Select(_ => " ")) + catName;
        }

        return _loggers.GetOrAdd(catName, name => new DalamudLogger(name, _mareConfigService, _pluginLog));
    }

    public void Dispose()
    {
        _loggers.Clear();
    }
}