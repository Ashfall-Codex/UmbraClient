using System.Text.Json.Serialization;
using UmbraSync.API.Data;

namespace UmbraSync.Modules.Housing.Services;

public sealed class HousingNpcEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string DisplayName { get; set; } = string.Empty;
    public NpcAppearance Appearance { get; set; } = new();
    public CharacterData? LiveData { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public float Rotation { get; set; }
    public bool FacePlayer { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsOff { get; set; }

    /// <summary>
    /// Clé ActionTimeline de la variante de posture tenue au repos (voir <see cref="NpcPoseCatalog"/>).
    /// Vide = la pose par défaut du jeu. On stocke la clé plutôt que la ligne : elle survit aux
    /// renumérotations de la feuille d'un patch à l'autre.
    /// </summary>
    public string PoseKey { get; set; } = string.Empty;

    public List<NpcAction> Actions { get; set; } = new();
    public bool Looping { get; set; } = true;
    public float LoopDelay { get; set; }
    public ushort Emote { get; set; }
    public bool EmoteLoop { get; set; }
    public List<NpcWaypoint> Waypoints { get; set; } = new();
    public bool Run { get; set; }
    public void MigrateLegacyToActions()
    {
        if (Actions.Count > 0) return;
        if (Emote == 0 && Waypoints.Count == 0) return;

        var actions = new List<NpcAction>();
        if (Emote != 0)
            actions.Add(new NpcEmoteAction { Emote = Emote, Loop = EmoteLoop, StayInPose = true });

        var speed = Run ? NpcMoveSpeed.Run : NpcMoveSpeed.Walk;
        foreach (var wp in Waypoints)
        {
            actions.Add(new NpcMovementAction { X = wp.X, Y = wp.Y, Z = wp.Z, Speed = speed });
            if (wp.Emote != 0)
                actions.Add(new NpcEmoteAction { Emote = wp.Emote });
            if (wp.PauseSeconds > 0f)
                actions.Add(new NpcWaitAction { Duration = wp.PauseSeconds });
        }
        Actions = actions;
    }
}

public sealed class NpcWaypoint
{
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public ushort Emote { get; set; }
    public float PauseSeconds { get; set; }
}

public sealed class HousingNpcScenario
{
    public const string DefaultTitle = "Scène";

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = DefaultTitle;
    public bool Enabled { get; set; } = true;

    public uint ServerId { get; set; }
    public uint TerritoryId { get; set; }
    public uint WardId { get; set; }
    public uint HouseId { get; set; }
    public uint DivisionId { get; set; }
    public uint RoomId { get; set; }

    /// <summary>
    /// Territory de l'intérieur où la scène a été créée : il encode le plan (S/M/L, appartement, chambre)
    /// alors que <see cref="TerritoryId"/> ne porte que le quartier. Sert à valider une réattribution
    /// vers un autre logement. 0 = inconnu (scènes antérieures à ce champ).
    /// </summary>
    public uint InteriorTerritoryId { get; set; }
    
    public string LinkedShareId { get; set; } = string.Empty;
    public int? LinkedShareRevision { get; set; }
    public bool LinkedShareIsDelegated { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LinkedShareScope { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool EditedSincePublish { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid? PlaceId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HiddenByPlace { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? LightTextures { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OnlineFingerprint { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SentFingerprint { get; set; }

    public List<HousingNpcEntry> Entries { get; set; } = new();

    [JsonIgnore]
    public IEnumerable<HousingNpcEntry> ShownEntries => Entries.Where(e => !e.IsOff);

    public HousingNpcEntry[] SnapshotEntries() => Entries.ToArray();

    public void LeavePlace()
    {
        PlaceId = null;
        HiddenByPlace = false;
    }

    public bool AllowsSingleNpcRefresh(bool shownWhileOff)
        => (Enabled || shownWhileOff)
            && (Entries.Count < 2 || !Entries.Exists(e => !e.IsOff && e.Actions.Exists(a => a is NpcSyncAction { Enabled: true })));
}
