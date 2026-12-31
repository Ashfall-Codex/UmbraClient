using Microsoft.Extensions.Logging;
using System.Text.Json;
using UmbraSync.API.Dto.CharaData;

namespace UmbraSync.Modules.Housing.Services;

public sealed class HousingNpcScenarioStore
{
    private const string FileName = "housing_npc_scenarios.json";

    private readonly ILogger<HousingNpcScenarioStore> _logger;
    private readonly string _filePath;
    private readonly System.Threading.Lock _lock = new();
    private readonly SceneEdits _edits = new();
    private List<HousingNpcScenario> _scenes = new();
    private bool _backupPending;

    public HousingNpcScenarioStore(ILogger<HousingNpcScenarioStore> logger, string directory)
    {
        _logger = logger;
        _filePath = Path.Combine(directory, FileName);
        Load();
    }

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

    public void MarkPublished(HousingNpcScenario scene, string fingerprint, string? sentFingerprint, string? onlineFingerprint)
    {
        lock (_lock)
        {
            scene.SentFingerprint = sentFingerprint;
            scene.OnlineFingerprint = onlineFingerprint;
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
            foreach (var former in _scenes.Where(s => LocalSharePolicy.IsEditingCopy(s, shareId, scene.LinkedShareScope ?? string.Empty)))
            {
                former.LinkedShareId = string.Empty;
                former.LinkedShareRevision = null;
                former.LinkedShareScope = null;
                former.Enabled = false;
            }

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

    public HousingNpcScenario? RelinkOwnScene(HousingNpcScenario online, Guid shareId, LocationInfo loc, int revision, Guid? placeId, (Guid ShareId, int Revision)? former = null)
    {
        lock (_lock)
        {
            string formerLink = former?.ShareId.ToString("N") ?? string.Empty;
            if (_scenes.Find(s => !s.LinkedShareIsDelegated && (string.IsNullOrEmpty(s.LinkedShareId) || string.Equals(s.LinkedShareId, formerLink, StringComparison.Ordinal))
                    && string.Equals(s.Id, online.Id, StringComparison.Ordinal) && Matches(s, loc)) is not { } original) return null;

            foreach (var entry in online.Entries) entry.MigrateLegacyToActions();
            string received = SceneEdits.ContentOf(online.Entries);
            bool hasMoved = former != null && !string.IsNullOrEmpty(original.LinkedShareId);
            string current = SceneEdits.ContentOf(original.Entries);
            bool isCurrent = (hasMoved && original.LinkedShareRevision == former!.Value.Revision)
                || string.Equals(received, original.OnlineFingerprint, StringComparison.Ordinal)
                || string.Equals(received, current, StringComparison.Ordinal);
            bool isUnedited = (hasMoved && !original.EditedSincePublish) || (isCurrent && string.Equals(current, original.SentFingerprint, StringComparison.Ordinal));
            if (isCurrent) original.OnlineFingerprint = received;
            original.LinkedShareId = shareId.ToString("N");
            original.LinkedShareRevision = isCurrent ? revision : revision - 1;
            original.PlaceId = placeId;
            _edits.MarkPublished(original, SceneEdits.FingerprintOf(isUnedited ? original : online));
            Save();
            return original;
        }
    }

    public HousingNpcScenario? AdoptOwnScene(HousingNpcScenario scene, Guid shareId, LocationInfo loc, string title, int revision, Guid? placeId, bool isHidden)
    {
        lock (_lock)
        {
            var linked = shareId.ToString("N");
            if (_scenes.Exists(s => !s.LinkedShareIsDelegated && string.Equals(s.LinkedShareId, linked, StringComparison.Ordinal))) return null;

            if (RelinkOwnScene(scene, shareId, loc, revision, placeId) is { } original)
            {
                original.HiddenByPlace = isHidden;
                Save();
                return original;
            }

            if (string.IsNullOrEmpty(scene.Id) || _scenes.Exists(s => string.Equals(s.Id, scene.Id, StringComparison.Ordinal)))
            {
                scene.Id = Guid.NewGuid().ToString("N");
                foreach (var entry in scene.Entries) entry.Id = Guid.NewGuid().ToString("N");
            }
            if (string.IsNullOrWhiteSpace(scene.Title)) scene.Title = string.IsNullOrWhiteSpace(title) ? HousingNpcScenario.DefaultTitle : title;
            scene.LinkedShareId = linked;
            scene.LinkedShareRevision = revision;
            scene.LinkedShareIsDelegated = false;
            scene.LinkedShareScope = null;
            scene.PlaceId = placeId;
            scene.HiddenByPlace = isHidden;
            scene.ServerId = loc.ServerId;
            scene.TerritoryId = loc.TerritoryId;
            scene.WardId = loc.WardId;
            scene.HouseId = loc.HouseId;
            scene.DivisionId = loc.DivisionId;
            scene.RoomId = loc.RoomId;
            scene.InteriorTerritoryId = 0;
            scene.Enabled = !isHidden || LocalSharePolicy.OwnTurnedOn(ScenesForLocation(loc), exceptSceneId: null, includeHidden: true).Count == 0;
            scene.EditedSincePublish = false;
            foreach (var entry in scene.Entries) entry.MigrateLegacyToActions();
            scene.OnlineFingerprint = scene.SentFingerprint = SceneEdits.ContentOf(scene.Entries);

            _edits.Forget(scene.Id);
            _scenes.Add(scene);
            Save();
            return scene;
        }
    }

    public bool KeepBackup(string sceneId, HousingNpcScenario online, Func<string, string> titleOf, bool losesOriginals = false)
    {
        lock (_lock)
        {
            foreach (var entry in online.Entries) entry.MigrateLegacyToActions();
            int index = _scenes.FindIndex(s => string.Equals(s.Id, sceneId, StringComparison.Ordinal));
            if (index < 0 || _scenes[index].Entries.Count == 0) return false;
            if (!losesOriginals && !LocalSharePolicy.NeedsBackup(_scenes[index], online.Entries)) return false;

            var scene = _scenes[index];
            var entries = scene.Entries.Select(StageNpcTransform.Clone).ToList();
            foreach (var entry in entries) entry.Id = Guid.NewGuid().ToString("N");
            _scenes.Insert(index + 1, new HousingNpcScenario
            {
                Title = titleOf(scene.Title),
                Enabled = false,
                ServerId = scene.ServerId,
                TerritoryId = scene.TerritoryId,
                WardId = scene.WardId,
                HouseId = scene.HouseId,
                DivisionId = scene.DivisionId,
                RoomId = scene.RoomId,
                InteriorTerritoryId = scene.InteriorTerritoryId,
                PlaceId = scene.PlaceId,
                HiddenByPlace = scene.HiddenByPlace,
                LightTextures = scene.LightTextures == null ? null : [.. scene.LightTextures],
                Entries = entries,
            });
            Save();
            return true;
        }
    }

    public bool ReplaceContent(string sceneId, HousingNpcScenario online, int revision)
    {
        lock (_lock)
        {
            if (_scenes.FirstOrDefault(s => string.Equals(s.Id, sceneId, StringComparison.Ordinal)) is not { } scene) return false;
            foreach (var entry in online.Entries) entry.MigrateLegacyToActions();
            scene.OnlineFingerprint = scene.SentFingerprint = SceneEdits.ContentOf(online.Entries);
            var taken = _scenes.Where(s => !ReferenceEquals(s, scene)).SelectMany(s => s.Entries).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var entry in online.Entries.Where(e => taken.Contains(e.Id))) entry.Id = Guid.NewGuid().ToString("N");
            scene.Entries = online.Entries;
            scene.LightTextures = online.LightTextures;
            scene.LinkedShareRevision = revision;
            _edits.MarkPublished(scene, SceneEdits.FingerprintOf(scene));
            Save();
            return true;
        }
    }

    public (List<HousingNpcEntry> Entries, bool IsChanged)? StartSession(string sceneId, IReadOnlyList<HousingNpcEntry> online, (HousingNpcScenario Scene, int Revision, string Title)? replacement = null)
    {
        lock (_lock)
        {
            if (_scenes.Find(s => string.Equals(s.Id, sceneId, StringComparison.Ordinal)) is not { } scene) return null;
            if (replacement is { } newer)
            {
                if (newer.Title.Length > 0) scene.Title = newer.Title;
                ReplaceContent(sceneId, new HousingNpcScenario { Entries = newer.Scene.Entries.ConvertAll(StageNpcTransform.Clone), LightTextures = newer.Scene.LightTextures }, newer.Revision);
            }
            var before = scene.Entries.ConvertAll(e => e.Id);
            NpcSceneMerge.MakeIdsUnique(scene.Entries);
            var matches = NpcSceneMerge.MatchIds(scene.Entries, online);
            foreach (var entry in scene.Entries.Where(e => matches.ContainsKey(e.Id))) entry.Id = matches[entry.Id];
            FreeIds(scene);
            Save();
            return (scene.Entries.ConvertAll(StageNpcTransform.Clone), replacement != null || !before.SequenceEqual(scene.Entries.Select(e => e.Id), StringComparer.Ordinal));
        }
    }

    public (List<HousingNpcEntry> LocalBase, NpcSceneChanges Changes)? ApplySession(string sceneId, Guid shareId, NpcExchange exchange, HousingNpcScenario online, int revision,
        IReadOnlyList<HousingNpcEntry> localBase, IReadOnlyList<HousingNpcEntry> known)
    {
        lock (_lock)
        {
            if (_scenes.Find(s => string.Equals(s.Id, sceneId, StringComparison.Ordinal)) is not { } scene || PlaceImportPolicy.LinkedShareOf(scene) != shareId) return null;

            var (synced, _) = NpcSceneMerge.Apply(exchange.Snapshot.Select(StageNpcTransform.Clone).ToList(), exchange.Snapshot, exchange.Mine, exchange.Merged);
            var (entries, changes) = NpcSceneMerge.Apply(scene.Entries, exchange.Snapshot, exchange.Mine, exchange.Merged);
            if (!NpcSceneMerge.IsSame(exchange.Merged, online.Entries)) synced = NpcSceneMerge.WithoutPending(synced, localBase, known, exchange.Merged, online.Entries);
            scene.Entries = entries;
            FreeIds(scene);
            var light = (scene.LightTextures ?? []).Concat(online.LightTextures ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
            scene.LightTextures = NpcTextureRules.Marks(NpcTextureRules.Files(entries, playerOnly: false), light.Contains);
            scene.LinkedShareRevision = revision;
            scene.SentFingerprint = SceneEdits.ContentOf(synced);
            scene.OnlineFingerprint = SceneEdits.ContentOf(online.Entries);
            _edits.MarkPublished(scene, SceneEdits.FingerprintOf(exchange.Title, synced));
            Save();
            return (synced, changes);
        }
    }

    private void FreeIds(HousingNpcScenario scene)
    {
        var used = scene.Entries.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in _scenes.Where(s => !ReferenceEquals(s, scene) && string.IsNullOrEmpty(s.LinkedShareId)).SelectMany(s => s.Entries).Where(e => used.Contains(e.Id)))
            entry.Id = Guid.NewGuid().ToString("N");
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

    public int SaveCount { get; private set; }

    public void SaveChanges()
    {
        lock (_lock) Save();
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return;
            var loaded = JsonSerializer.Deserialize<List<HousingNpcScenario>>(File.ReadAllText(_filePath));
            loaded ??= [];
            loaded.RemoveAll(s => s == null);
            foreach (var scene in loaded)
            {
                scene.Entries ??= [];
                scene.Entries.RemoveAll(e => e == null);
                foreach (var entry in scene.Entries) entry.MigrateLegacyToActions();
            }
            _scenes = loaded;
            CheckEdits();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Chargement des scènes PNJ housing échoué, le fichier est mis de côté");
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
            _logger.LogWarning(ex, "Copie de sauvegarde des scènes PNJ housing impossible");
            return false;
        }
    }

    private void CheckEdits()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (var scene in _scenes) _edits.Check(scene, now);
    }

    private void Save()
    {
        try
        {
            SaveCount++;
            CheckEdits();
            if (_backupPending && !TryBackup()) return;
            _backupPending = false;
            SceneFile.Replace(_filePath, JsonSerializer.Serialize(_scenes, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Sauvegarde des scènes PNJ housing échouée");
        }
    }
}
