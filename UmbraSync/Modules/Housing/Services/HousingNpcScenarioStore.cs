using Dalamud.Plugin;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using UmbraSync.API.Dto.CharaData;

namespace UmbraSync.Modules.Housing.Services;

public sealed class HousingNpcScenarioStore
{
    private const string FileName = "housing_npc_scenarios.json";

    private readonly ILogger<HousingNpcScenarioStore> _logger;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly System.Threading.Lock _lock = new();
    private readonly SceneEdits _edits = new();
    private List<HousingNpcScenario> _scenes = new();

    public HousingNpcScenarioStore(ILogger<HousingNpcScenarioStore> logger, IDalamudPluginInterface pluginInterface)
    {
        _logger = logger;
        _pluginInterface = pluginInterface;
        Load();
    }

    private string FilePath => Path.Combine(_pluginInterface.ConfigDirectory.FullName, FileName);

    private static bool Matches(HousingNpcScenario s, LocationInfo loc)
        => s.ServerId == loc.ServerId && s.TerritoryId == loc.TerritoryId && s.WardId == loc.WardId
           && s.HouseId == loc.HouseId && s.DivisionId == loc.DivisionId && s.RoomId == loc.RoomId;

    public List<HousingNpcScenario> ScenesForLocation(LocationInfo loc)
    {
        lock (_lock) return _scenes.Where(s => Matches(s, loc)).ToList();
    }

    /// <summary>Toutes les scènes, y compris celles d'un autre logement (invisibles via <see cref="ScenesForLocation"/>).</summary>
    public List<HousingNpcScenario> AllScenes()
    {
        lock (_lock) return _scenes.ToList();
    }

    public IReadOnlyList<(HousingNpcScenario Scene, long EditedAt)> EditedScenes()
    {
        lock (_lock) return [.. _scenes.Where(s => s.EditedSincePublish).Select(s => (Scene: s, At: _edits.EditedAt(s.Id))).Where(s => s.At != null).Select(s => (s.Scene, s.At!.Value))];
    }

    public bool IsEdited(Guid shareId)
    {
        string linked = shareId.ToString("N");
        lock (_lock) return _scenes.Exists(s => s.EditedSincePublish && string.Equals(s.LinkedShareId, linked, StringComparison.Ordinal));
    }

    public void MarkPublished(HousingNpcScenario scene, string fingerprint)
    {
        lock (_lock)
        {
            _edits.MarkPublished(scene, fingerprint);
            Save();
        }
    }

    /// <summary>Scènes qui ne correspondent pas au logement courant : candidates à une réattribution.</summary>
    public List<HousingNpcScenario> ScenesNotAtLocation(LocationInfo loc)
    {
        lock (_lock) return _scenes.Where(s => !Matches(s, loc)).ToList();
    }

    /// <summary>
    /// Ré-attribue une scène à un autre logement : seules les 6 clés de localisation changent,
    /// les PNJ et leurs coordonnées (locales au plan intérieur) sont conservés tels quels.
    /// </summary>
    public bool ReassignScene(string sceneId, LocationInfo loc, uint interiorTerritoryId)
    {
        lock (_lock)
        {
            var scene = _scenes.FirstOrDefault(s => string.Equals(s.Id, sceneId, StringComparison.Ordinal));
            if (scene == null) return false;

            if (!Matches(scene, loc)) scene.LeavePlace();
            if (string.IsNullOrEmpty(scene.LinkedShareId)) scene.LinkedShareIsDelegated = false;
            scene.ServerId = loc.ServerId;
            scene.TerritoryId = loc.TerritoryId;
            scene.WardId = loc.WardId;
            scene.HouseId = loc.HouseId;
            scene.DivisionId = loc.DivisionId;
            scene.RoomId = loc.RoomId;
            if (interiorTerritoryId != 0 || loc.HouseId == 0) scene.InteriorTerritoryId = interiorTerritoryId;
            Save();
            return true;
        }
    }

    /// <summary>
    /// Renseigne le plan intérieur des scènes du logement courant qui ne le connaissent pas encore
    /// (créées avant l'introduction du champ). Répare le parc existant au fil des visites.
    /// </summary>
    public void StampInteriorTerritory(LocationInfo loc, uint interiorTerritoryId)
    {
        if (interiorTerritoryId == 0) return;
        lock (_lock)
        {
            bool changed = false;
            foreach (var scene in _scenes.Where(s => Matches(s, loc) && s.InteriorTerritoryId == 0))
            {
                scene.InteriorTerritoryId = interiorTerritoryId;
                changed = true;
            }
            if (changed) Save();
        }
    }

    public HousingNpcScenario? GetScene(string sceneId)
    {
        lock (_lock) return _scenes.FirstOrDefault(s => string.Equals(s.Id, sceneId, StringComparison.Ordinal));
    }

    public HousingNpcScenario CreateScene(LocationInfo loc, string title, uint interiorTerritoryId = 0)
    {
        lock (_lock)
        {
            var scene = new HousingNpcScenario
            {
                Title = string.IsNullOrWhiteSpace(title) ? HousingNpcScenario.DefaultTitle : title,
                ServerId = loc.ServerId,
                TerritoryId = loc.TerritoryId,
                WardId = loc.WardId,
                HouseId = loc.HouseId,
                DivisionId = loc.DivisionId,
                RoomId = loc.RoomId,
                InteriorTerritoryId = interiorTerritoryId,
            };
            _scenes.Add(scene);
            Save();
            return scene;
        }
    }

    /// <summary>
    /// Installe une scène reçue d'un partage comme copie de travail locale, rattachée au logement
    /// courant. Une copie existante du même partage est remplacée : on veut une seule copie de
    /// travail par partage, sinon on republierait à partir d'une version périmée.
    /// </summary>
    public HousingNpcScenario AdoptSharedScene(HousingNpcScenario scene, Guid shareId, LocationInfo loc, uint interiorTerritoryId,
        string title, int sourceRevision)
    {
        lock (_lock)
        {
            var linked = shareId.ToString("N");
            _scenes.RemoveAll(s => string.Equals(s.LinkedShareId, linked, StringComparison.Ordinal));

            scene.Id = Guid.NewGuid().ToString("N");
            scene.LinkedShareId = linked;
            scene.LinkedShareRevision = sourceRevision;
            scene.LinkedShareIsDelegated = true;
            scene.LeavePlace();
            scene.Title = string.IsNullOrWhiteSpace(title) ? scene.Title : title;
            scene.ServerId = loc.ServerId;
            scene.TerritoryId = loc.TerritoryId;
            scene.WardId = loc.WardId;
            scene.HouseId = loc.HouseId;
            scene.DivisionId = loc.DivisionId;
            scene.RoomId = loc.RoomId;
            scene.InteriorTerritoryId = interiorTerritoryId;
            scene.Enabled = false;
            scene.EditedSincePublish = false;

            _scenes.Add(scene);
            Save();
            return scene;
        }
    }

    public bool ReplaceContent(string sceneId, HousingNpcScenario online, int revision)
    {
        lock (_lock)
        {
            if (_scenes.FirstOrDefault(s => string.Equals(s.Id, sceneId, StringComparison.Ordinal)) is not { } scene) return false;
            scene.Entries = online.Entries;
            scene.LightTextures = online.LightTextures;
            scene.LinkedShareRevision = revision;
            _edits.MarkPublished(scene, SceneEdits.FingerprintOf(scene));
            Save();
            return true;
        }
    }

    public void RemoveScene(string sceneId)
    {
        lock (_lock)
        {
            if (_scenes.RemoveAll(s => string.Equals(s.Id, sceneId, StringComparison.Ordinal)) > 0) Save();
        }
    }

    public void AddEntryToScene(string sceneId, HousingNpcEntry entry)
    {
        lock (_lock)
        {
            var scene = _scenes.FirstOrDefault(s => string.Equals(s.Id, sceneId, StringComparison.Ordinal));
            if (scene == null) return;
            scene.Entries = [.. scene.Entries, entry];
            Save();
        }
    }

    public void RemoveEntry(string sceneId, string entryId)
    {
        lock (_lock)
        {
            var scene = _scenes.FirstOrDefault(s => string.Equals(s.Id, sceneId, StringComparison.Ordinal));
            if (scene == null) return;
            var kept = scene.Entries.Where(e => !string.Equals(e.Id, entryId, StringComparison.Ordinal)).ToList();
            if (kept.Count == scene.Entries.Count) return;
            scene.Entries = kept;
            Save();
        }
    }

    public int ClearForLocation(LocationInfo loc)
    {
        lock (_lock)
        {
            int removed = _scenes.RemoveAll(s => Matches(s, loc));
            if (removed > 0) Save();
            return removed;
        }
    }

    public void SaveChanges()
    {
        lock (_lock) Save();
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            var loaded = JsonSerializer.Deserialize<List<HousingNpcScenario>>(File.ReadAllText(FilePath));
            if (loaded != null)
            {
                _scenes = loaded;
                foreach (var scene in _scenes)
                    foreach (var entry in scene.Entries)
                        entry.MigrateLegacyToActions();
                CheckEdits();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Chargement des scènes PNJ housing échoué");
        }
    }

    private void CheckEdits()
    {
        long now = StageShareManager.EditTimestamp;
        foreach (var scene in _scenes) _edits.Check(scene, now);
    }

    private void Save()
    {
        try
        {
            CheckEdits();
            File.WriteAllText(FilePath, JsonSerializer.Serialize(_scenes, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Sauvegarde des scènes PNJ housing échouée");
        }
    }
}
