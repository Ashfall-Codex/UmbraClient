using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;
using Pictomancy;

namespace UmbraSync.Services.Rendering;

public sealed class PictomancyService : IDisposable
{
    private static readonly TimeSpan DisposeTimeout = TimeSpan.FromSeconds(2);
    private static readonly PctOptions Options = new()
    {
        EnableVfxRenderer = false,
        MaxFans = 16,
        MaxTriangleVertices = 48,
        MaxStrokeSegments = 256,
        MaxClipZones = 16,
        MaxSpheres = 1,
        MaxImages = 1,
        MaxSprites = 128,
    };

    private readonly ILogger<PictomancyService> _logger;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IFramework _framework;
    private PctContext? _context;
    private bool _attempted;
    private bool _disposed;

    public PictomancyService(ILogger<PictomancyService> logger, IDalamudPluginInterface pluginInterface, IFramework framework)
    {
        _logger = logger;
        _pluginInterface = pluginInterface;
        _framework = framework;
    }

    public bool EnsureInitialized()
    {
        if (_disposed) return false;
        if (_attempted) return _context != null;

        _attempted = true;
        try
        {
            _context = PctService.Initialize(_pluginInterface, Options);
            _logger.LogDebug("Pictomancy initialized");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize Pictomancy");
        }

        return _context != null;
    }

    public void Dispose()
    {
        _disposed = true;
        var context = Interlocked.Exchange(ref _context, null);
        if (context == null) return;
        try
        {
            if (!_framework.RunOnFrameworkThread(context.Dispose).Wait(DisposeTimeout))
                _logger.LogWarning("Pictomancy disposal still pending");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to dispose Pictomancy");
        }
    }
}
