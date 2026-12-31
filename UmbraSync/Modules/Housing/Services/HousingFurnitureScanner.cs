using Microsoft.Extensions.Logging;
using System.Text.Json;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.Interop.Ipc;
using UmbraSync.MareConfiguration;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;

namespace UmbraSync.Modules.Housing.Services;

public sealed class HousingFurnitureScanner : IMediatorSubscriber
{

    private static readonly string[] HousingPathRoots = ["bgcommon/hou/", "bg/ffxiv/"];
    private static readonly string[] GamePathPrefixes = ["bgcommon/", "bg/", "common/", "chara/", "vfx/", "shader/"];
    private const int StabilizationDelayMs = 5000;
    private const int BehindSourcesPriority = -1_000_000;

    private readonly ILogger<HousingFurnitureScanner> _logger;
    private readonly MareMediator _mediator;
    private readonly IpcCallerPenumbra _penumbra;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly UmbraConfigService _configService;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, string> _collectedPaths = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collectedFurnitureKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _sourceHousingModDirs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _indoorModDirs = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _stabilizationCts;
    private bool _isScanning;
    private LocationInfo _scanLocation;

    public HousingFurnitureScanner(ILogger<HousingFurnitureScanner> logger, MareMediator mediator, IpcCallerPenumbra penumbra, DalamudUtilService dalamudUtil,
        UmbraConfigService configService)
    {
        _logger = logger;
        _mediator = mediator;
        _penumbra = penumbra;
        _dalamudUtil = dalamudUtil;
        _configService = configService;

        _mediator.Subscribe<PenumbraResourceLoadMessage>(this, OnResourceLoad);
    }

    public MareMediator Mediator => _mediator;
    public bool IsScanning => _isScanning;
    public bool HasFoundNothing { get; private set; }
    private int _scanNumber;
    public int CollectedFileCount { get { lock (_lock) return _collectedPaths.Count; } }
    public int CollectedFurnitureCount { get { lock (_lock) return _collectedFurnitureKeys.Count; } }
    // Noms des répertoires de mods housing sources détectés (hors UmbraHousing_*).
    public IReadOnlyList<string> GetSourceHousingModDirectories() { lock (_lock) return _sourceHousingModDirs.ToList(); }

    public IReadOnlyList<string> GetIndoorModDirectories() { lock (_lock) return _indoorModDirs.ToList(); }

    public void StartScan(LocationInfo location, IReadOnlySet<Guid> ownShares)
    {
        if (!_dalamudUtil.IsInHousingMode || LocalSharePolicy.PublishAddress(location) is not { } address || !LocalSharePolicy.CanHoldFurniture(address))
        {
            _logger.LogWarning("StartScan rejected: IsInHousingMode={HousingMode}, HouseId={HouseId}, WardId={WardId}",
                _dalamudUtil.IsInHousingMode, location.HouseId, location.WardId);
            return;
        }

        location = address;
        int scanNumber;

        lock (_lock)
        {
            scanNumber = ++_scanNumber;
            HasFoundNothing = false;
            _collectedPaths.Clear();
            _collectedFurnitureKeys.Clear();
            _sourceHousingModDirs.Clear();
            _indoorModDirs.Clear();
            _isScanning = true;
            _scanLocation = location;
            _stabilizationCts?.Cancel();
            _stabilizationCts?.Dispose();
            _stabilizationCts = null;
        }
        _logger.LogInformation("Housing furniture scan started for location {Server}:{Territory}:{Ward}:{House}",
            location.ServerId, location.TerritoryId, location.WardId, location.HouseId);

        // Scan des ressources déjà chargées en mémoire via Penumbra IPC
        _ = ScanLoadedModsAsync(ownShares, scanNumber);
    }

    public void StopScan()
    {
        lock (_lock)
        {
            _isScanning = false;
            _stabilizationCts?.Cancel();
            _stabilizationCts?.Dispose();
            _stabilizationCts = null;
        }
        _logger.LogInformation("Housing furniture scan stopped");
    }

    public Dictionary<string, string> GetCollectedPaths()
    {
        lock (_lock)
        {
            return new Dictionary<string, string>(_collectedPaths, StringComparer.Ordinal);
        }
    }

    private async Task ScanLoadedModsAsync(IReadOnlySet<Guid> ownShares, int scanNumber)
    {
        if (!await ScanExistingResourcesAsync(ownShares).ConfigureAwait(ConfigureAwaitOptions.ForceYielding)) return;
        lock (_lock)
        {
            if (!_isScanning || scanNumber != _scanNumber || _collectedPaths.Count > 0) return;
            _isScanning = false;
            HasFoundNothing = true;
        }
    }

    private async Task<bool> ScanExistingResourcesAsync(IReadOnlySet<Guid> ownShares)
    {
        try
        {
            // 1. Récupérer les chemins des mods activés dans la collection Default
            var modPaths = await _penumbra.GetEnabledModPathsForDefaultCollectionAsync().ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            if (modPaths.Count == 0)
            {
                _logger.LogInformation("Aucun mod activé dans la collection Default");
                return true;
            }

            _logger.LogInformation("Scan de {Count} mods activés dans la collection Default", modPaths.Count);
            foreach (var mp in modPaths)
                _logger.LogDebug("[HousingScan] Mod activé : {Path}", mp);

            // 2. Scanner les fichiers housing dans chaque répertoire de mod
            var candidatePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var generatedMods = modPaths.Where(p => HousingScanPolicy.IsGenerated(Path.GetFileName(p))).ToList();
            foreach (var modPath in modPaths.Except(generatedMods, StringComparer.Ordinal))
            {
                ScanModDirectoryForHousingFiles(modPath, candidatePaths);
            }

            var enabledMods = modPaths.Select(p => Path.GetFileName(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool hasSource = candidatePaths.Count > 0;
            var complements = generatedMods.Where(p => HousingScanPolicy.CanComplete(Path.GetFileName(p), ownShares,
                _configService.Current.HousingShareDisabledMods, enabledMods, hasSource)).ToList();
            foreach (var modPath in complements)
            {
                ScanModDirectoryForHousingFiles(modPath, candidatePaths);
            }

            if (candidatePaths.Count == 0)
            {
                _logger.LogInformation("Aucun fichier housing trouvé dans les mods activés");
                return true;
            }

            _logger.LogInformation("{Count} chemins housing candidats trouvés dans les mods", candidatePaths.Count);

            // 3. Vérifier les redirections actives via ResolveDefaultPath
            var resolvedPaths = await ResolveSourcesFirstAsync([.. candidatePaths], generatedMods.ConvertAll(p => Path.GetFileName(p))).ConfigureAwait(false);

            // 4. Stocker les redirections confirmées
            lock (_lock)
            {
                if (!_isScanning) return false;

                foreach (var (gamePath, resolvedPath) in resolvedPaths)
                {
                    if (HousingShareManager.IsInsideGeneratedHousingMod(resolvedPath)
                        && !complements.Exists(p => resolvedPath.Contains(Path.GetFileName(p), StringComparison.OrdinalIgnoreCase)))
                        continue;
                    TrackCollectedPath(gamePath, resolvedPath);
                }

                if (_collectedPaths.Count > 0)
                {
                    _logger.LogInformation("Scan actif : {Count} redirections housing confirmées", _collectedPaths.Count);
                    ResetStabilizationTimer();
                }
                else
                {
                    _logger.LogInformation("Scan actif : aucune redirection housing confirmée");
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Échec du scan des ressources housing via les mods Penumbra");
            return false;
        }
    }
    
    private async Task<Dictionary<string, string>> ResolveSourcesFirstAsync(string[] gamePaths, List<string> generatedMods)
    {
        var collection = generatedMods.Count == 0 ? null : await _penumbra.GetDefaultCollectionIdAsync().ConfigureAwait(false);
        if (collection is not { } collectionId || collectionId == Guid.Empty)
            return await _penumbra.ResolveDefaultCollectionPathsAsync(_logger, gamePaths).ConfigureAwait(false);

        try
        {
            foreach (string mod in generatedMods)
                await _penumbra.TrySetModPriorityAsync(_logger, collectionId, mod, BehindSourcesPriority).ConfigureAwait(false);
            return await _penumbra.ResolveDefaultCollectionPathsAsync(_logger, gamePaths).ConfigureAwait(false);
        }
        finally
        {
            foreach (string mod in generatedMods)
                await _penumbra.TrySetModPriorityAsync(_logger, collectionId, mod, HousingShareManager.HousingModPriority).ConfigureAwait(false);
        }
    }

    private void ScanModDirectoryForHousingFiles(string modBasePath, HashSet<string> candidatePaths)
    {
        if (!Directory.Exists(modBasePath))
        {
            _logger.LogDebug("[HousingScan] Répertoire de mod introuvable : {Path}", modBasePath);
            return;
        }

        _logger.LogDebug("[HousingScan] Scan du répertoire de mod : {Path}", modBasePath);

        var jsonHousingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ParseModJsonForHousingPaths(modBasePath, jsonHousingPaths);
        
        var allFiles = new List<string>();
        bool isHousingMod = jsonHousingPaths.Count > 0;

        try
        {
            foreach (var filePath in Directory.EnumerateFiles(modBasePath, "*.*", SearchOption.AllDirectories))
            {
                if (!HasValidExtension(filePath)) continue;
                allFiles.Add(filePath);

                // Vérifier si au moins un fichier a un chemin housing
                if (!isHousingMod)
                {
                    var rel = Path.GetRelativePath(modBasePath, filePath).Replace('\\', '/');
                    if (ExtractHousingGamePath(rel) != null)
                        isHousingMod = true;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[HousingScan] Erreur lors du scan de {Path}", modBasePath);
        }

        if (!isHousingMod)
        {
            _logger.LogDebug("[HousingScan] Mod {Path} : {Scanned} fichiers scannés, pas un mod housing",
                Path.GetFileName(modBasePath), allFiles.Count);
            return;
        }

        candidatePaths.UnionWith(jsonHousingPaths);
        if (jsonHousingPaths.Count > 0)
        {
            _logger.LogInformation("[HousingScan] {Count} chemins housing extraits des JSON du mod {Mod}",
                jsonHousingPaths.Count, Path.GetFileName(modBasePath));
        }

        // Tracker le répertoire source (hors mods générés par UmbraSync)
        var modDirName = Path.GetFileName(modBasePath);
        if (!HousingScanPolicy.IsGenerated(modDirName))
        {
            lock (_lock) _sourceHousingModDirs.Add(modDirName);
        }

        // Passe 2 : extraire TOUS les chemins de jeu du mod housing (y compris textures/matériaux partagés)
        int housingFound = 0;
        int sharedFound = 0;
        bool hasIndoorFiles = jsonHousingPaths.Any(HousingSharePathPolicy.ServesIndoors);

        foreach (var filePath in allFiles)
        {
            var relativePath = Path.GetRelativePath(modBasePath, filePath).Replace('\\', '/');

            // Essayer d'abord les préfixes housing
            var gamePath = ExtractHousingGamePath(relativePath);
            if (gamePath != null)
            {
                candidatePaths.Add(gamePath);
                hasIndoorFiles |= HousingSharePathPolicy.ServesIndoors(gamePath);
                housingFound++;
                continue;
            }

            // Sinon, essayer les préfixes génériques (textures/matériaux partagés du mod)
            gamePath = ExtractGenericGamePath(relativePath);
            if (gamePath != null)
            {
                candidatePaths.Add(gamePath);
                hasIndoorFiles |= HousingSharePathPolicy.ServesIndoors(gamePath);
                sharedFound++;
                _logger.LogDebug("[HousingScan] Chemin partagé extrait : {RelPath} → {GamePath}", relativePath, gamePath);
            }
        }

        if (hasIndoorFiles)
        {
            lock (_lock) _indoorModDirs.Add(modDirName);
        }

        _logger.LogDebug("[HousingScan] Mod {Path} : {Scanned} fichiers scannés, {Housing} housing + {Shared} partagés",
            Path.GetFileName(modBasePath), allFiles.Count, housingFound, sharedFound);
    }
    
    private static string? ExtractHousingGamePath(string relativePath)
    {
        foreach (var root in HousingPathRoots)
        {
            var index = relativePath.IndexOf(root, StringComparison.OrdinalIgnoreCase);
            if (index < 0) continue;

            var candidate = relativePath[index..].ToLowerInvariant();
            if (IsHousingPath(candidate)) return candidate;
        }
        return null;
    }

    private static string? ExtractGenericGamePath(string relativePath)
    {
        foreach (var prefix in GamePathPrefixes)
        {
            var index = relativePath.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            if (index >= 0)
            {
                return relativePath[index..].ToLowerInvariant();
            }
        }
        return null;
    }

    // Parse les fichiers JSON de configuration du mod Penumbra pour extraire les game paths housing.
    private void ParseModJsonForHousingPaths(string modBasePath, HashSet<string> candidatePaths)
    {
        // Depuis Penumbra 1.7 (format 4), options et fichiers vivent dans meta.json : default_mod.json
        // et group_*.json n'existent plus. Sans cette lecture, un mod dont les fichiers ne sont pas
        // rangés selon leur chemin de jeu (tableaux, textures renommées…) échappait au scan.
        ExtractHousingPathsFromJson(Path.Combine(modBasePath, "meta.json"), candidatePaths);

        // Format 3, encore présent sur les Penumbra antérieurs.
        ExtractHousingPathsFromJson(Path.Combine(modBasePath, "default_mod.json"), candidatePaths);
        try
        {
            foreach (var groupFile in Directory.EnumerateFiles(modBasePath, "group_*.json"))
            {
                ExtractHousingPathsFromJson(groupFile, candidatePaths);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[HousingScan] Erreur lors de l'énumération des fichiers group JSON dans {Path}", modBasePath);
        }
    }

    // Extrait les game paths housing depuis un fichier JSON de mod Penumbra, quel que soit son format.
    private void ExtractHousingPathsFromJson(string jsonFilePath, HashSet<string> candidatePaths)
    {
        if (!File.Exists(jsonFilePath)) return;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(jsonFilePath));
            CollectHousingPaths(doc.RootElement, candidatePaths, depth: 0);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[HousingScan] Erreur lors du parsing de {File}", Path.GetFileName(jsonFilePath));
        }
    }

    // Tout objet « Files » est un dictionnaire gamePath → fichier du mod, où qu'il se trouve :
    // données par défaut, option d'un groupe, conteneur d'un groupe combiné.
    private static void CollectHousingPaths(JsonElement element, HashSet<string> candidatePaths, int depth)
    {
        if (depth > 16) return;

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                CollectHousingPaths(item, candidatePaths, depth + 1);
            return;
        }

        if (element.ValueKind != JsonValueKind.Object) return;

        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Object
                && string.Equals(property.Name, "Files", StringComparison.Ordinal))
            {
                AddHousingPathsFromFilesElement(property.Value, candidatePaths);
                continue;
            }

            CollectHousingPaths(property.Value, candidatePaths, depth + 1);
        }
    }

    /// Ajoute les game paths housing depuis un élément JSON Files (dictionnaire gamePath → modPath).
    private static void AddHousingPathsFromFilesElement(JsonElement filesElement, HashSet<string> candidatePaths)
    {
        foreach (var prop in filesElement.EnumerateObject())
        {
            var gamePath = prop.Name;
            if (IsHousingPath(gamePath) && HasValidExtension(gamePath))
            {
                candidatePaths.Add(gamePath.ToLowerInvariant());
            }
        }
    }

    private void OnResourceLoad(PenumbraResourceLoadMessage msg)
    {
        if (!_isScanning) return;

        var gamePath = msg.GamePath;
        var filePath = msg.FilePath;

        if (string.IsNullOrEmpty(gamePath) || string.IsNullOrEmpty(filePath)) return;
        if (string.Equals(gamePath, filePath, StringComparison.Ordinal)) return;
        if (!IsHousingPath(gamePath)) return;
        if (!HasValidExtension(gamePath)) return;
        if (HousingShareManager.IsInsideGeneratedHousingMod(filePath)) return;

        lock (_lock)
        {
            if (!_isScanning) return;
            TrackCollectedPath(gamePath, filePath);
            ResetStabilizationTimer();
        }
    }

    private void ResetStabilizationTimer()
    {
        _stabilizationCts?.Cancel();
        _stabilizationCts?.Dispose();
        _stabilizationCts = new CancellationTokenSource();
        var token = _stabilizationCts.Token;
        var location = _scanLocation;
        var count = _collectedPaths.Count;

        _ = Task.Delay(StabilizationDelayMs, token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            _logger.LogInformation("Housing furniture scan stabilized with {Count} files", count);
            _mediator.Publish(new HousingScanCompleteMessage(location, count));
        }, TaskScheduler.Default);
    }
    
    // Ajoute un chemin collecté et met à jour le compteur de meubles distincts.
    private void TrackCollectedPath(string gamePath, string resolvedPath)
    {
        if (!HousingSharePathPolicy.BelongsTo(gamePath, OutdoorAreas.IsOutdoor(_scanLocation))) return;
        _collectedPaths[gamePath] = resolvedPath;
        var key = ExtractFurnitureKey(gamePath);
        if (key != null)
            _collectedFurnitureKeys.Add(key);
    }
    
    // Extrait l'identification du meuble depuis un chemin de jeu.
    // Sert aussi de clé de regroupement pour garantir la cohérence d'un meuble à l'application
    // (un .mtrl appliqué sans sa .tex donne une surface noire).
    public static string? ExtractFurnitureKey(string gamePath) => HousingSharePathPolicy.ExtractFurnitureKey(gamePath);

    private static bool IsHousingPath(string gamePath)
        => HousingSharePathPolicy.IsHousingPath(gamePath);
    private static bool HasValidExtension(string gamePath)
        => HousingSharePathPolicy.HasAllowedExtension(gamePath);
    public static bool IsHousingShareSafePath(string gamePath)
        => HousingSharePathPolicy.IsSafeGamePath(gamePath);
}
