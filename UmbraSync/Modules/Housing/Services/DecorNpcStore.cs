using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Text.Json;

namespace UmbraSync.Modules.Housing.Services;

public sealed class DecorNpcScene
{
    public string SourceFile { get; set; } = string.Empty;
    public HousingNpcScenario Scene { get; set; } = new();
}

public sealed class DecorNpcStore
{
    public const string FileName = "decor_npc_scenes.json";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly ILogger<DecorNpcStore> _logger;
    private readonly string _filePath;
    private readonly Lock _lock = new();
    private readonly Lock _writeLock = new();
    private List<DecorNpcScene> _scenes = [];
    private long _version;
    private long _writtenVersion;
    private bool _backupPending;

    public DecorNpcStore(ILogger<DecorNpcStore> logger, string directory)
    {
        _logger = logger;
        _filePath = Path.Combine(directory, FileName);
        Load();
    }

    public DecorNpcScene? FindBySource(string sourceFile)
    {
        lock (_lock) return FindBySourceInternal(sourceFile);
    }

    public DecorNpcScene? FindByScene(string sceneId)
    {
        lock (_lock) return FindBySceneInternal(sceneId);
    }

    public HousingNpcScenario? GetScene(string sceneId) => FindByScene(sceneId)?.Scene;

    public IReadOnlyList<DecorNpcScene> All()
    {
        lock (_lock) return _scenes.ToList();
    }

    public DecorNpcScene GetOrCreate(string sourceFile, uint territoryId, string title)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFile);
        DecorNpcScene? decor;
        lock (_lock)
        {
            decor = FindBySourceInternal(sourceFile);
            if (decor == null)
            {
                decor = new DecorNpcScene
                {
                    SourceFile = sourceFile,
                    Scene = new HousingNpcScenario
                    {
                        Title = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(sourceFile) : title,
                        TerritoryId = territoryId,
                    },
                };
                _scenes.Add(decor);
            }
            else if (decor.Scene.TerritoryId == 0 && territoryId != 0)
            {
                decor.Scene.TerritoryId = territoryId;
            }
            else
            {
                return decor;
            }
            _version++;
        }
        Write();
        return decor;
    }

    public void CopyScene(string sourceFile, string targetFile)
    {
        lock (_lock)
        {
            if (FindBySourceInternal(sourceFile) is not { } source || FindBySourceInternal(targetFile) != null) return;
            var scene = JsonSerializer.Deserialize<HousingNpcScenario>(JsonSerializer.Serialize(source.Scene, JsonOptions));
            if (scene == null) return;
            scene.Id = Guid.NewGuid().ToString("N");
            _scenes.Add(new DecorNpcScene { SourceFile = targetFile, Scene = scene });
            _version++;
        }
        Write();
    }

    public void AddEntry(string sceneId, HousingNpcEntry e)
    {
        lock (_lock)
        {
            var scene = FindBySceneInternal(sceneId);
            if (scene == null) return;
            scene.Scene.Entries = [.. scene.Scene.Entries, e];
            _version++;
        }
        Write();
    }

    public void RemoveEntry(string sceneId, string entryId)
    {
        lock (_lock)
        {
            var scene = FindBySceneInternal(sceneId);
            if (scene == null) return;
            var kept = scene.Scene.Entries.Where(e => !string.Equals(e.Id, entryId, StringComparison.Ordinal)).ToList();
            if (kept.Count == scene.Scene.Entries.Count) return;
            scene.Scene.Entries = kept;
            _version++;
        }
        Write();
    }

    public void Remove(string sceneId)
    {
        lock (_lock)
        {
            if (_scenes.RemoveAll(s => string.Equals(s.Scene.Id, sceneId, StringComparison.Ordinal)) == 0) return;
            _version++;
        }
        Write();
    }

    public void SaveChanges()
    {
        lock (_lock) _version++;
        Write();
    }

    private DecorNpcScene? FindBySourceInternal(string sourceFile)
        => _scenes.Find(s => string.Equals(s.SourceFile, sourceFile, StringComparison.OrdinalIgnoreCase));

    private DecorNpcScene? FindBySceneInternal(string sceneId)
        => _scenes.Find(s => string.Equals(s.Scene.Id, sceneId, StringComparison.Ordinal));

    private void Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return;
            var loaded = JsonSerializer.Deserialize<List<DecorNpcScene>>(File.ReadAllText(_filePath))
                ?? throw new JsonException();
            if (loaded.Exists(s => s?.Scene?.Entries == null || s.Scene.Entries.Exists(e => e?.Actions == null || e.Waypoints == null)))
                throw new JsonException();

            foreach (var entry in loaded.SelectMany(s => s.Scene.Entries))
                entry.MigrateLegacyToActions();
            _scenes = loaded;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Chargement des PNJ de décor échoué, le fichier est mis de côté");
            _backupPending = !TryBackup();
        }
    }

    private bool TryBackup()
    {
        try
        {
            SceneFile.KeepAside(_filePath);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Copie de sauvegarde des PNJ de décor impossible");
            return false;
        }
    }

    private void Write()
    {
        lock (_writeLock)
        {
            List<DecorNpcScene> scenes;
            long version;
            lock (_lock)
            {
                if (_version == _writtenVersion) return;
                scenes = _scenes.ToList();
                version = _version;
            }
            if (TryWrite(scenes)) _writtenVersion = version;
        }
    }

    private bool TryWrite(List<DecorNpcScene> scenes)
    {
        if (_backupPending && !TryBackup())
        {
            _logger.LogWarning("Sauvegarde des PNJ de décor suspendue : le fichier illisible n'a pas pu être copié");
            return false;
        }
        _backupPending = false;

        try
        {
            SceneFile.Replace(_filePath, JsonSerializer.Serialize(scenes, JsonOptions));
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Sauvegarde des PNJ de décor échouée");
            return false;
        }
    }
}

public static class SceneFile
{
    public static void KeepAside(string path)
    {
        if (!File.Exists(path)) return;
        string stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
        File.Copy(path, $"{path}.{stamp}.bak", overwrite: false);
    }

    public static void Replace(string path, string content)
    {
        string temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temp, content);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
    }
}
