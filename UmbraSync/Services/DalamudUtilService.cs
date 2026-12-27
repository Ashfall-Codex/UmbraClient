using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.Interop;
using UmbraSync.PlayerData.Handlers;
using UmbraSync.Services.Mediator;
using UmbraSync.Utils;
using DalamudGameObject = Dalamud.Game.ClientState.Objects.Types.IGameObject;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
#pragma warning disable CS8500 // required pointer interop with Dalamud/FFXIV structs

namespace UmbraSync.Services;

public class DalamudUtilService : IHostedService, IMediatorSubscriber
{
    public struct PlayerCharacter
    {
        public uint ObjectId { get; set; }
        public string Name { get; set; }
        public uint HomeWorldId { get; set; }
        public nint Address { get; set; }
    };

    private sealed class PlayerInfo
    {
        public PlayerCharacter Character { get; set; }
        public string Hash { get; set; } = string.Empty;
    }

    private readonly List<uint> _classJobIdsIgnoredForPets = [30];
    private readonly IClientState _clientState;
    private readonly ICondition _condition;
    private readonly IDataManager _gameData;
    private readonly BlockedCharacterHandler _blockedCharacterHandler;
    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly ILogger<DalamudUtilService> _logger;
    private readonly IObjectTable _objectTable;
    private readonly PerformanceCollectorService _performanceCollector;
    private readonly Dictionary<string, ConditionFlag> _conditionLookup = new(StringComparer.OrdinalIgnoreCase);
    private uint? _classJobId;
    private DateTime _delayedFrameworkUpdateCheck = DateTime.UtcNow;
    private string _lastGlobalBlockPlayer = string.Empty;
    private string _lastGlobalBlockReason = string.Empty;
    private uint _lastZone;
    private long _lastAwayTick;
    private long _awaySinceTick;
    private bool _wasAway;
    private long _lastFrameTick;
    private readonly Dictionary<string, PlayerCharacter> _playerCharas = new(StringComparer.Ordinal);
    private readonly List<string> _notUpdatedCharas = [];
    private bool _sentBetweenAreas;
    private static readonly Dictionary<uint, PlayerInfo> _playerInfoCache = new();

    private IPlayerCharacter? LocalPlayer => _objectTable.LocalPlayer;


    public DalamudUtilService(ILogger<DalamudUtilService> logger, IClientState clientState, IObjectTable objectTable, IFramework framework,
        IGameGui gameGui, IToastGui toastGui, ICondition condition, IDataManager gameData, ITargetManager targetManager,
        BlockedCharacterHandler blockedCharacterHandler, MareMediator mediator, PerformanceCollectorService performanceCollector)
    {
        _logger = logger;
        _clientState = clientState;
        _objectTable = objectTable;
        _framework = framework;
        _gameGui = gameGui;
        _condition = condition;
        _gameData = gameData;
        _blockedCharacterHandler = blockedCharacterHandler;
        Mediator = mediator;
        _performanceCollector = performanceCollector;
        WorldData = new(() =>
        {
            return gameData.GetExcelSheet<Lumina.Excel.Sheets.World>(Dalamud.Game.ClientLanguage.English)
                .Where(w => w.Name.ByteLength > 0 && w.DataCenter.RowId != 0 && (w.IsPublic || char.IsUpper((char)w.Name.Data.Span[0])))
                .ToDictionary(w => (ushort)w.RowId, w => w.Name.ToString());
        });
        UiColors = new(() =>
        {
            return gameData.GetExcelSheet<Lumina.Excel.Sheets.UIColor>(Dalamud.Game.ClientLanguage.English)
                .Where(x => x.RowId != 0 && !(x.RowId >= 500 && (x.Dark & 0xFFFFFF00) == 0))
                .ToDictionary(x => (int)x.RowId);
        });
        TerritoryData = new(() =>
        {
            return gameData.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>(Dalamud.Game.ClientLanguage.English)
            .Where(w => w.RowId != 0)
            .ToDictionary(w => w.RowId, w =>
            {
                StringBuilder sb = new();
                sb.Append(w.PlaceNameRegion.Value.Name);
                if (w.PlaceName.ValueNullable != null)
                {
                    sb.Append(" - ");
                    sb.Append(w.PlaceName.Value.Name);
                }
                return sb.ToString();
            });
        });
        MapData = new(() =>
        {
            return gameData.GetExcelSheet<Lumina.Excel.Sheets.Map>(Dalamud.Game.ClientLanguage.English)
            .Where(w => w.RowId != 0)
            .ToDictionary(w => w.RowId, w =>
            {
                StringBuilder sb = new();
                sb.Append(w.PlaceNameRegion.Value.Name);
                if (w.PlaceName.ValueNullable != null)
                {
                    sb.Append(" - ");
                    sb.Append(w.PlaceName.Value.Name);
                }
                if (w.PlaceNameSub.ValueNullable != null && !string.IsNullOrEmpty(w.PlaceNameSub.Value.Name.ToString()))
                {
                    sb.Append(" - ");
                    sb.Append(w.PlaceNameSub.Value.Name);
                }
                return (w, sb.ToString());
            });
        });
        mediator.Subscribe<TargetPairMessage>(this, (msg) =>
        {
            if (clientState.IsPvP) return;
            var ident = msg.Pair.GetPlayerNameHash();
            _ = RunOnFrameworkThread(() =>
            {
                var addr = GetPlayerCharacterFromCachedTableByIdent(ident);
                var pc = LocalPlayer!;
                var gobj = CreateGameObject(addr);
                // Any further than roughly 55y is out of range for targetting
                if (gobj != null && Vector3.Distance(pc.Position, gobj.Position) < 55.0f)
                    targetManager.Target = gobj;
                else
                    toastGui.ShowError("Player out of range.");
            }).ConfigureAwait(false);
        });
        IsWine = Util.IsWine();
    }

    public bool IsWine { get; init; }
    [SuppressMessage("Major Code Smell", "S2325:Use static", Justification = "Exposed via service instance for easier mocking and DI")]
    public unsafe GameObject* GposeTarget
    {
        get => TargetSystem.Instance()->GPoseTarget;
        set => TargetSystem.Instance()->GPoseTarget = value;
    }

    private unsafe bool HasGposeTarget => GposeTarget != null;
    private unsafe int GPoseTargetIdx => !HasGposeTarget ? -1 : GposeTarget->ObjectIndex;

    public async Task<IGameObject?> GetGposeTargetGameObjectAsync()
    {
        if (!HasGposeTarget)
            return null;

        return await _framework.RunOnFrameworkThread(() => _objectTable[GPoseTargetIdx]).ConfigureAwait(true);
    }
    public bool IsAnythingDrawing { get; private set; }
    public bool IsInCutscene { get; private set; }
    public bool IsInDuty { get; private set; }
    public bool IsInGpose { get; private set; }
    public bool IsUiHidden => _gameGui.GameUiHidden || IsInCutscene;
    public bool IsLoggedIn { get; private set; }
    public bool IsOnFrameworkThread => _framework.IsInFrameworkUpdateThread;

    /// <summary>Attend <paramref name="frameCount"/> ticks framework (settle avant un soft-reapply différé).</summary>
    public Task WaitForFrameworkFramesAsync(int frameCount, CancellationToken token = default)
        => frameCount <= 0 ? Task.CompletedTask : _framework.DelayTicks(frameCount, token);

    public bool IsZoning => _condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51];
    public bool IsAway => IsZoning || !_clientState.IsLoggedIn;
    public long LastAwayTick => Volatile.Read(ref _lastAwayTick);
    public (long Start, long End) LastLoading => (Volatile.Read(ref _awaySinceTick), LastAwayTick);
    public long LastFrameTick => Volatile.Read(ref _lastFrameTick);
    public bool IsInCombat => _condition[ConditionFlag.InCombat];
    public bool IsInCombatOrPerforming { get; private set; }
    public bool IsInHousingMode => _condition[ConditionFlag.UsingHousingFunctions];
    public unsafe bool OwnsCurrentHouse()
    {
        EnsureIsOnFramework();
        var houseMan = HousingManager.Instance();
        if (houseMan == null) return false;
        
        if (houseMan->HasHousePermissions()) return true;

        // Repli : comparaison au bien possédé, si HasHousePermissions ne répond pas dans ce contexte.
        var current = houseMan->GetCurrentHouseId();
        if (current.Id == 0) current = houseMan->GetCurrentIndoorHouseId();
        if (current.Id == 0) return false;

        if (OwnsEstate(EstateType.PersonalEstate, current)) return true;
        if (OwnsEstate(EstateType.FreeCompanyEstate, current)) return true;
        if (OwnsEstate(EstateType.PersonalChambers, current)) return true;
        if (OwnsEstate(EstateType.ApartmentBuilding, current)) return true;
        if (OwnsEstate(EstateType.ApartmentRoom, current)) return true;
        for (int i = 0; i < 3; i++)
            if (OwnsEstate(EstateType.SharedEstate, current, i)) return true;
        return false;
    }

    public Vector3? GetPlayerPosition()
    {
        EnsureIsOnFramework();
        return LocalPlayer?.Position;
    }

    public unsafe int GetCurrentPlotIndex()
    {
        EnsureIsOnFramework();
        var houseMan = HousingManager.Instance();
        return houseMan == null ? -1 : Math.Max(-1, (int)houseMan->GetCurrentPlot());
    }

    public IReadOnlyList<HouseSize> GetHouseSizes(uint territoryId)
        => HousingDistricts.LandSetOf(HousingDistricts.OutdoorTerritoryOf(territoryId)) is { } row
            && _gameData.GetExcelSheet<Lumina.Excel.Sheets.HousingLandSet>().GetRowOrDefault(row) is { } ward
            ? [.. ward.LandSet.Select(land => (HouseSize)land.PlotSize)]
            : [];

    public HouseSize? GetHouseSize(uint territoryId, uint houseId)
        => GetHouseSizes(territoryId) is var sizes && houseId >= 1 && houseId <= sizes.Count ? sizes[(int)houseId - 1] : null;

    public Vector3? GetPlotCenter(uint territoryId, uint houseId)
        => GetPlotCenters(territoryId) is var centers && houseId >= 1 && houseId <= centers.Count ? centers[(int)houseId - 1] : null;

    public IReadOnlyList<Vector3> GetPlotCenters(uint territoryId)
        => _gameData.GetSubrowExcelSheet<Lumina.Excel.Sheets.HousingMapMarkerInfo>().GetRowOrDefault(HousingDistricts.OutdoorTerritoryOf(territoryId)) is { } plots
            ? [.. plots.Take(GetHouseSizes(territoryId).Count).Select(p => new Vector3(p.X, p.Y, p.Z))]
            : [];

    public unsafe IReadOnlySet<int> GetOwnedPlotsHere(uint district, uint world)
    {
        EnsureIsOnFramework();
        HashSet<int> plots = [];
        var houseMan = HousingManager.Instance();
        if (houseMan == null) return plots;

        int current = GetCurrentPlotIndex();
        if (current >= 0 && OwnsCurrentHouse()) plots.Add(current);

        int ward = houseMan->GetCurrentWard();
        AddOwned(EstateType.PersonalEstate);
        AddOwned(EstateType.FreeCompanyEstate);
        for (int i = 0; i < 3; i++) AddOwned(EstateType.SharedEstate, i);
        return plots;

        void AddOwned(EstateType type, int sharedEstateIndex = -1)
        {
            var owned = HousingManager.GetOwnedHouseId(type, sharedEstateIndex);
            if (owned.Id == 0 || owned.IsApartment || owned.WardIndex != ward) return;
            if (HousingDistricts.OutdoorTerritoryOf(owned.TerritoryTypeId) != district || (owned.WorldId != 0 && owned.WorldId != world)) return;
            plots.Add(owned.PlotIndex);
        }
    }

    private static unsafe bool OwnsEstate(EstateType type, HouseId current, int sharedEstateIndex = -1)
    {
        var owned = HousingManager.GetOwnedHouseId(type, sharedEstateIndex);
        if (owned.Id == 0) return false;
        if (owned.TerritoryTypeId != current.TerritoryTypeId) return false;
        // WorldId comparé seulement s'il est renseigné des deux côtés (défensif : ne pas verrouiller
        // le propriétaire si le champ n'est pas peuplé pour la maison courante).
        if (owned.WorldId != 0 && current.WorldId != 0 && owned.WorldId != current.WorldId) return false;
        if (owned.WardIndex != current.WardIndex) return false;

        if (owned.IsApartment || current.IsApartment)
        {
            // Appartement : chaque logement est possédé individuellement → même division ET même numéro.
            return owned.IsApartment == current.IsApartment
                && owned.ApartmentDivision == current.ApartmentDivision
                && owned.RoomNumber == current.RoomNumber;
        }

        // Maison (perso / CL / partagée) : la parcelle entière appartient au proprio → on ignore le
        // numéro de chambre, ce qui autorise l'édition de toutes les chambres de sa maison CL.
        return owned.PlotIndex == current.PlotIndex;
    }
    public bool HasModifiedGameFiles => _gameData.HasModifiedGameDataFiles;

    private unsafe bool IsInActiveDuty()
    {
        if (!_condition[ConditionFlag.BoundByDuty] && !_condition[ConditionFlag.BoundByDuty56] && !_clientState.IsPvP)
            return false;

        var eventFramework = EventFramework.Instance();
        if (eventFramework == null)
            return true;

        var instanceDirector = eventFramework->GetInstanceContentDirector();
        if (instanceDirector == null)
            return !_condition[ConditionFlag.BoundByDuty95];

        // ContentFlags == 1 soit Tourism / Explorer Mode
        return instanceDirector->ContentFlags != 1;
    }

    public bool IsConditionActive(string flagName)
    {
        if (_conditionLookup.TryGetValue(flagName, out var cachedFlag))
            return _condition[cachedFlag];

        if (Enum.TryParse<ConditionFlag>(flagName, true, out var flag))
        {
            _conditionLookup[flagName] = flag;
            return _condition[flag];
        }

        return false;
    }

    public Lazy<Dictionary<ushort, string>> WorldData { get; private set; }
    public Lazy<Dictionary<int, Lumina.Excel.Sheets.UIColor>> UiColors { get; private set; }
    public Lazy<Dictionary<uint, string>> TerritoryData { get; private set; }
    public Lazy<Dictionary<uint, (Lumina.Excel.Sheets.Map Map, string MapName)>> MapData { get; private set; }

    public MareMediator Mediator { get; }

    public Dalamud.Game.ClientState.Objects.Types.IGameObject? CreateGameObject(IntPtr reference)
    {
        EnsureIsOnFramework();
        return _objectTable.CreateObjectReference(reference);
    }

    public async Task<Dalamud.Game.ClientState.Objects.Types.IGameObject?> CreateGameObjectAsync(IntPtr reference)
    {
        return await RunOnFrameworkThread(() => _objectTable.CreateObjectReference(reference)).ConfigureAwait(false);
    }

    public void EnsureIsOnFramework()
    {
        if (!_framework.IsInFrameworkUpdateThread) throw new InvalidOperationException("Can only be run on Framework");
    }
    
    public bool IsFrameworkUnloading => _framework.IsFrameworkUnloading;

    public Dalamud.Game.ClientState.Objects.Types.ICharacter? GetCharacterFromObjectTableByIndex(int index)
    {
        EnsureIsOnFramework();
        var objTableObj = _objectTable[index];
        if (objTableObj!.ObjectKind != Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc) return null;
        return (Dalamud.Game.ClientState.Objects.Types.ICharacter)objTableObj;
    }

    public unsafe IntPtr GetCompanion(IntPtr? playerPointer = null)
    {
        EnsureIsOnFramework();
        var mgr = CharacterManager.Instance();
        playerPointer ??= GetPlayerPointer();
        if (playerPointer == IntPtr.Zero || (IntPtr)mgr == IntPtr.Zero) return IntPtr.Zero;
        return (IntPtr)mgr->LookupBuddyByOwnerObject((BattleChara*)playerPointer);
    }

    public async Task<IntPtr> GetCompanionAsync(IntPtr? playerPointer = null)
    {
        return await RunOnFrameworkThread(() => GetCompanion(playerPointer)).ConfigureAwait(false);
    }

    public async Task<ICharacter?> GetGposeCharacterFromObjectTableByNameAsync(string name, bool onlyGposeCharacters = false)
    {
        return await RunOnFrameworkThread(() => GetGposeCharacterFromObjectTableByName(name, onlyGposeCharacters)).ConfigureAwait(false);
    }

    public ICharacter? GetGposeCharacterFromObjectTableByName(string name, bool onlyGposeCharacters = false)
    {
        EnsureIsOnFramework();
        return (ICharacter?)_objectTable
            .FirstOrDefault(i => (!onlyGposeCharacters || i.ObjectIndex >= 200) && string.Equals(i.Name.ToString(), name, StringComparison.Ordinal));
    }

    public unsafe float? SetGposeActorHeight(nint address, float height)
    {
        EnsureIsOnFramework();
        var actor = _objectTable.FirstOrDefault(o => o.ObjectIndex >= 200 && o.Address == address);
        if (!IsInGpose || actor == null) return null;

        var gameObject = (GameObject*)actor.Address;
        var previous = gameObject->DrawOffset;
        gameObject->SetDrawOffset(previous.X, height, previous.Z);
        var applied = gameObject->DrawOffset;
        if (MathF.Abs(applied.Y - height) > 0.0001f)
            gameObject->SetDrawOffset(2f * previous.X - applied.X, 2f * height - applied.Y, 2f * previous.Z - applied.Z);
        return previous.Y;
    }

    public IEnumerable<ICharacter?> GetGposeCharactersFromObjectTable()
    {
        return _objectTable.Where(o => o.ObjectIndex > 200 && o.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc).Cast<ICharacter>();
    }

    public bool GetIsPlayerPresent()
    {
        EnsureIsOnFramework();
        return LocalPlayer != null && LocalPlayer.IsValid();
    }

    public async Task<bool> GetIsPlayerPresentAsync()
    {
        return await RunOnFrameworkThread(GetIsPlayerPresent).ConfigureAwait(false);
    }

    public unsafe IntPtr GetMinionOrMount(IntPtr? playerPointer = null)
    {
        EnsureIsOnFramework();
        playerPointer ??= GetPlayerPointer();
        if (playerPointer == IntPtr.Zero) return IntPtr.Zero;
        return _objectTable.GetObjectAddress(((GameObject*)playerPointer)->ObjectIndex + 1);
    }

    public async Task<IntPtr> GetMinionOrMountAsync(IntPtr? playerPointer = null)
    {
        return await RunOnFrameworkThread(() => GetMinionOrMount(playerPointer)).ConfigureAwait(false);
    }

    public unsafe IntPtr GetPet(IntPtr? playerPointer = null)
    {
        EnsureIsOnFramework();
        if (_classJobIdsIgnoredForPets.Contains(_classJobId ?? 0)) return IntPtr.Zero;
        var mgr = CharacterManager.Instance();
        playerPointer ??= GetPlayerPointer();
        if (playerPointer == IntPtr.Zero || (IntPtr)mgr == IntPtr.Zero) return IntPtr.Zero;
        return (IntPtr)mgr->LookupPetByOwnerObject((BattleChara*)playerPointer);
    }

    public async Task<IntPtr> GetPetAsync(IntPtr? playerPointer = null)
    {
        return await RunOnFrameworkThread(() => GetPet(playerPointer)).ConfigureAwait(false);
    }

    public async Task<IPlayerCharacter?> GetPlayerCharacterAsync()
    {
        return await RunOnFrameworkThread(GetPlayerCharacter).ConfigureAwait(false);
    }

    public async Task<(Vector3 Position, float Rotation)?> GetPlayerTransformAsync()
    {
        return await RunOnFrameworkThread(() => LocalPlayer is { } player
            ? ((Vector3 Position, float Rotation)?)(player.Position, player.Rotation)
            : null).ConfigureAwait(false);
    }

    public IPlayerCharacter? GetPlayerCharacter()
    {
        EnsureIsOnFramework();
        return LocalPlayer;
    }

    public IntPtr GetPlayerCharacterFromCachedTableByName(string characterName)
    {
        foreach (var c in _playerCharas.Values)
        {
            if (c.Name.Equals(characterName, StringComparison.Ordinal))
                return c.Address;
        }
        return 0;
    }

    public IntPtr GetPlayerCharacterFromCachedTableByIdent(string characterName)
    {
        if (_playerCharas.TryGetValue(characterName, out var pchar)) return pchar.Address;
        return IntPtr.Zero;
    }

    public bool TryGetWorldIdByIdent(string ident, out ushort worldId)
    {
        if (_playerCharas.TryGetValue(ident, out var pchar))
        {
            worldId = (ushort)pchar.HomeWorldId;
            return true;
        }
        worldId = 0;
        return false;
    }

    public bool TryGetPlayerCharacterByObjectId(uint objectId, out PlayerCharacter playerCharacter)
    {
        foreach (var entry in _playerCharas.Values)
        {
            if (entry.ObjectId == objectId)
            {
                playerCharacter = entry;
                return true;
            }
        }

        playerCharacter = default;
        return false;
    }

    public string GetPlayerName()
    {
        EnsureIsOnFramework();
        return LocalPlayer?.Name.ToString() ?? "--";
    }

    public async Task<string> GetPlayerNameAsync()
    {
        return await RunOnFrameworkThread(GetPlayerName).ConfigureAwait(false);
    }

    public async Task<string> GetPlayerNameHashedAsync()
    {
        return await RunOnFrameworkThread(() => (GetPlayerName() + GetHomeWorldId()).GetHash256()).ConfigureAwait(false);
    }

    public IntPtr GetPlayerPointer()
    {
        EnsureIsOnFramework();
        return LocalPlayer?.Address ?? IntPtr.Zero;
    }

    public async Task<IntPtr> GetPlayerPointerAsync()
    {
        return await RunOnFrameworkThread(GetPlayerPointer).ConfigureAwait(false);
    }

    public uint GetHomeWorldId()
    {
        EnsureIsOnFramework();
        return LocalPlayer?.HomeWorld.RowId ?? 0;
    }

    public uint GetWorldId()
    {
        EnsureIsOnFramework();
        return LocalPlayer?.CurrentWorld.RowId ?? 0;
    }

    public unsafe LocationInfo GetMapData()
    {
        EnsureIsOnFramework();
        var agentMap = AgentMap.Instance();
        var houseMan = HousingManager.Instance();
        var player = LocalPlayer;
        var serverId = player?.CurrentWorld.RowId ?? 0;
        uint mapId = agentMap == null ? 0 : agentMap->CurrentMapId;
        uint territoryId = agentMap == null ? 0 : agentMap->CurrentTerritoryId;
        uint divisionId = houseMan == null ? 0 : (uint)(houseMan->GetCurrentDivision());
        uint wardId = houseMan == null ? 0 : (uint)(houseMan->GetCurrentWard() + 1);
        uint houseId;
        var tempHouseId = houseMan == null ? 0 : (houseMan->GetCurrentPlot() + 1);
        if (houseMan != null && !houseMan->IsInside()) tempHouseId = 0;
        if (tempHouseId < 0) // Should not happen with +1 but keep logic
        {
            divisionId = tempHouseId == -126 ? 2 : (uint)1;
            tempHouseId = 101;
        }
        if (tempHouseId == 0) tempHouseId = 0;
        houseId = (uint)tempHouseId;
        if (houseId != 0)
        {
            territoryId = HousingManager.GetOriginalHouseTerritoryTypeId();
        }
        uint roomId = houseMan == null ? 0 : (uint)(houseMan->GetCurrentRoom());

        return new LocationInfo()
        {
            ServerId = serverId,
            MapId = mapId,
            TerritoryId = territoryId,
            DivisionId = divisionId,
            WardId = wardId,
            HouseId = houseId,
            RoomId = roomId
        };
    }

    /// <summary>
    /// Territory réel de l'intérieur courant (celui qui encode le plan S/M/L, l'appartement, la chambre),
    /// avant l'écrasement par <see cref="HousingManager.GetOriginalHouseTerritoryTypeId"/> que fait
    /// <see cref="GetMapData"/>. Renvoie 0 si on n'est pas dans un intérieur.
    /// Sert de garde-fou à la réattribution d'une scène PNJ : deux intérieurs de même territory
    /// partagent la même géométrie, donc les coordonnées locales restent valides.
    /// </summary>
    public unsafe uint GetInteriorTerritoryId()
    {
        EnsureIsOnFramework();
        var houseMan = HousingManager.Instance();
        if (houseMan == null || !houseMan->IsInside()) return 0;
        var agentMap = AgentMap.Instance();
        return agentMap == null ? 0 : agentMap->CurrentTerritoryId;
    }

    public async Task<uint> GetInteriorTerritoryIdAsync()
    {
        return await RunOnFrameworkThread(GetInteriorTerritoryId).ConfigureAwait(false);
    }

    public unsafe void SetMarkerAndOpenMap(Vector3 position, Map map)
    {
        EnsureIsOnFramework();
        var agentMap = AgentMap.Instance();
        if (agentMap == null) return;
        agentMap->OpenMapByMapId(map.RowId);
        agentMap->SetFlagMapMarker(map.TerritoryType.RowId, map.RowId, position);
    }

    public async Task<LocationInfo> GetMapDataAsync()
    {
        return await RunOnFrameworkThread(GetMapData).ConfigureAwait(false);
    }

    public async Task<uint> GetWorldIdAsync()
    {
        return await RunOnFrameworkThread(GetWorldId).ConfigureAwait(false);
    }

    public async Task<uint> GetHomeWorldIdAsync()
    {
        return await RunOnFrameworkThread(GetHomeWorldId).ConfigureAwait(false);
    }

    public bool IsGameObjectPresent(IntPtr key)
    {
        return _objectTable.Any(f => f.Address == key);
    }

    public bool IsObjectPresent(Dalamud.Game.ClientState.Objects.Types.IGameObject? obj)
    {
        EnsureIsOnFramework();
        return obj != null && obj.IsValid();
    }

    public async Task<bool> IsObjectPresentAsync(Dalamud.Game.ClientState.Objects.Types.IGameObject? obj)
    {
        return await RunOnFrameworkThread(() => IsObjectPresent(obj)).ConfigureAwait(false);
    }

    public async Task RunOnFrameworkThread(System.Action act, [CallerMemberName] string callerMember = "", [CallerFilePath] string callerFilePath = "", [CallerLineNumber] int callerLineNumber = 0)
    {
        var fileName = Path.GetFileNameWithoutExtension(callerFilePath);
        await _performanceCollector.LogPerformanceAsync(this, $"RunOnFramework:Act/{fileName}>{callerMember}:{callerLineNumber}", async () =>
        {
            if (!_framework.IsInFrameworkUpdateThread)
            {
                await _framework.RunOnFrameworkThread(act).ContinueWith((_) => Task.CompletedTask).ConfigureAwait(false);
                while (_framework.IsInFrameworkUpdateThread) // yield the thread again, should technically never be triggered
                {
                    _logger.LogTrace("Still on framework");
                    await Task.Delay(1).ConfigureAwait(false);
                }
            }
            else
                act();
        }).ConfigureAwait(false);
    }

    public async Task<T> RunOnFrameworkThread<T>(Func<T> func, [CallerMemberName] string callerMember = "", [CallerFilePath] string callerFilePath = "", [CallerLineNumber] int callerLineNumber = 0)
    {
        var fileName = Path.GetFileNameWithoutExtension(callerFilePath);
        return await _performanceCollector.LogPerformanceAsync(this, $"RunOnFramework:Func<{typeof(T)}>/{fileName}>{callerMember}:{callerLineNumber}", async () =>
        {
            if (!_framework.IsInFrameworkUpdateThread)
            {
                var result = await _framework.RunOnFrameworkThread(func).ContinueWith((task) => task.Result).ConfigureAwait(false);
                while (_framework.IsInFrameworkUpdateThread) // yield the thread again, should technically never be triggered
                {
                    _logger.LogTrace("Still on framework");
                    await Task.Delay(1).ConfigureAwait(false);
                }
                return result;
            }

            return func.Invoke();
        }).ConfigureAwait(false);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting DalamudUtilService");
#pragma warning disable S2696 // Instance members should not write to "static" fields
        Plugin.Instance!.RealOnFrameworkUpdate = this.FrameworkOnUpdate;
#pragma warning restore S2696
        _framework.Update += Plugin.Instance.OnFrameworkUpdate;
        if (IsLoggedIn)
        {
            _classJobId = LocalPlayer!.ClassJob.RowId;
        }

        _logger.LogInformation("Started DalamudUtilService");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogTrace("Stopping {type}", GetType());

        Mediator.UnsubscribeAll(this);
        _framework.Update -= Plugin.Instance!.OnFrameworkUpdate;
        return Task.CompletedTask;
    }

    public async Task WaitWhileCharacterIsDrawing(ILogger logger, GameObjectHandler handler, Guid redrawId, int timeOut = 5000, CancellationToken? ct = null)
    {
        if (!_clientState.IsLoggedIn) return;

        const int tick = 250;
        int curWaitTime = 0;
        bool EnsureHandlerValid(string reason)
        {
            if (handler.Address != IntPtr.Zero) return true;
            logger.LogWarning("[{redrawId}] Stopping wait for {handler}: {reason}", redrawId, handler, reason);
            return false;
        }

        if (!EnsureHandlerValid("object reference is null")) return;

        try
        {
            logger.LogTrace("[{redrawId}] Starting wait for {handler} to draw", redrawId, handler);
            await Task.Delay(tick).ConfigureAwait(true);
            curWaitTime += tick;

            while ((!ct?.IsCancellationRequested ?? true) && curWaitTime < timeOut)
            {
                if (!EnsureHandlerValid("object address became zero")) return;

                var isDrawing = await handler.IsBeingDrawnRunOnFrameworkAsync().ConfigureAwait(false);
                if (!isDrawing) break;

                logger.LogTrace("[{redrawId}] Waiting for {handler} to finish drawing", redrawId, handler);
                curWaitTime += tick;
                await Task.Delay(tick).ConfigureAwait(true);
            }

            logger.LogTrace("[{redrawId}] Finished drawing after {curWaitTime}ms", redrawId, curWaitTime);
        }
        catch (AccessViolationException ex)
        {
            logger.LogWarning(ex, "Error accessing {handler}, object does not exist anymore?", handler);
        }
    }

    public enum ActorLoadWaitResult
    {
        Loaded,
        AddressLost,
        NotDrawn,
        TimedOut,
    }

    /// <summary>
    /// Attend que l'acteur ait un draw object et que ses modèles soient chargés, sans dépasser
    /// <paramref name="timeout"/>. Si l'acteur est recréé (nouvelle adresse), l'attente suit la nouvelle
    /// adresse ; si l'adresse tombe à zéro, on sort tout de suite.
    /// </summary>
    public async Task<ActorLoadWaitResult> WaitForFullyLoadedAsync(GameObjectHandler handler, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!_clientState.IsLoggedIn) return ActorLoadWaitResult.Loaded;

        const int pollMs = 250;
        var deadline = DateTime.UtcNow + timeout;
        bool hasDrawObject = false;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var state = await RunOnFrameworkThread(() =>
            {
                var address = handler.Address;
                if (address == nint.Zero) return (Present: false, Drawn: false, Loaded: false);
                return (Present: true, Drawn: HasDrawObject(address), Loaded: IsObjectFullyLoaded(address));
            }).ConfigureAwait(false);

            if (!state.Present)
                return ActorLoadWaitResult.AddressLost;

            hasDrawObject = state.Drawn;
            if (!IsZoning && state.Loaded)
                return ActorLoadWaitResult.Loaded;

            if (DateTime.UtcNow >= deadline)
                return hasDrawObject ? ActorLoadWaitResult.TimedOut : ActorLoadWaitResult.NotDrawn;

            await Task.Delay(pollMs, cancellationToken).ConfigureAwait(false);
        }
    }

    private static unsafe bool HasDrawObject(nint address)
        => address != nint.Zero && ((GameObject*)address)->DrawObject != null;

    private static unsafe bool IsObjectFullyLoaded(nint address)
    {
        if (address == nint.Zero)
            return false;

        var gameObject = (GameObject*)address;
        if (gameObject == null)
            return false;

        var drawObject = gameObject->DrawObject;
        if (drawObject == null)
            return false;

        if (NativeGameObjectUtils.IsLoadingRenderFlags(gameObject->RenderFlags))
            return false;

        var characterBase = (CharacterBase*)drawObject;
        if (characterBase->HasModelInSlotLoaded != 0)
            return false;

        if (characterBase->HasModelFilesInSlotLoaded != 0)
            return false;

        return true;
    }

    public Vector2 WorldToScreen(Dalamud.Game.ClientState.Objects.Types.IGameObject? obj)
    {
        if (obj == null) return Vector2.Zero;
        return _gameGui.WorldToScreen(obj.Position, out var screenPos) ? screenPos : Vector2.Zero;
    }

    public PlayerCharacter FindPlayerByNameHash(string ident)
    {
        _playerCharas.TryGetValue(ident, out var result);
        return result;
    }

    private unsafe PlayerInfo GetPlayerInfo(DalamudGameObject chara)
    {
        uint id = chara.EntityId;
        var currentName = chara.Name.TextValue;

        if (_playerInfoCache.TryGetValue(id, out var info)
            && string.Equals(info.Character.Name, currentName, StringComparison.Ordinal))
        {
            var character = info.Character;
            character.Address = chara.Address;
            info.Character = character;
            return info;
        }

        var homeWorldId = ((BattleChara*)chara.Address)->Character.HomeWorld;
        info = new PlayerInfo
        {
            Character = new PlayerCharacter
            {
                ObjectId = id,
                Name = currentName,
                HomeWorldId = homeWorldId,
                Address = chara.Address
            },
            Hash = Crypto.GetHash256(currentName + homeWorldId.ToString())
        };
        _playerInfoCache[id] = info;

        return info;
    }

    private unsafe void CheckCharacterForDrawing(PlayerCharacter p)
    {
        var gameObj = (GameObject*)p.Address;
        var drawObj = gameObj->DrawObject;
        var characterName = p.Name;
        bool isDrawing = false;
        bool isDrawingChanged = false;
        if ((nint)drawObj != IntPtr.Zero)
        {
            isDrawing = NativeGameObjectUtils.IsLoadingRenderFlags(gameObj->RenderFlags);
            if (!isDrawing)
            {
                isDrawing = ((CharacterBase*)drawObj)->HasModelInSlotLoaded != 0;
                if (!isDrawing)
                {
                    isDrawing = ((CharacterBase*)drawObj)->HasModelFilesInSlotLoaded != 0;
                    if (isDrawing && !string.Equals(_lastGlobalBlockPlayer, characterName, StringComparison.Ordinal)
                        && !string.Equals(_lastGlobalBlockReason, "HasModelFilesInSlotLoaded", StringComparison.Ordinal))
                    {
                        _lastGlobalBlockPlayer = characterName;
                        _lastGlobalBlockReason = "HasModelFilesInSlotLoaded";
                        isDrawingChanged = true;
                    }
                }
                else
                {
                    if (!string.Equals(_lastGlobalBlockPlayer, characterName, StringComparison.Ordinal)
                        && !string.Equals(_lastGlobalBlockReason, "HasModelInSlotLoaded", StringComparison.Ordinal))
                    {
                        _lastGlobalBlockPlayer = characterName;
                        _lastGlobalBlockReason = "HasModelInSlotLoaded";
                        isDrawingChanged = true;
                    }
                }
            }
            else
            {
                if (!string.Equals(_lastGlobalBlockPlayer, characterName, StringComparison.Ordinal)
                    && !string.Equals(_lastGlobalBlockReason, "RenderFlags", StringComparison.Ordinal))
                {
                    _lastGlobalBlockPlayer = characterName;
                    _lastGlobalBlockReason = "RenderFlags";
                    isDrawingChanged = true;
                }
            }
        }

        if (isDrawingChanged)
        {
            _logger.LogTrace("Global draw block: START => {name} ({reason})", characterName, _lastGlobalBlockReason);
        }

        IsAnythingDrawing |= isDrawing;
    }

    private void FrameworkOnUpdate(IFramework framework)
    {
        bool isAway = IsAway;
        if (isAway)
        {
            long now = Environment.TickCount64;
            if (!_wasAway) Volatile.Write(ref _awaySinceTick, now);
            Volatile.Write(ref _lastAwayTick, now);
        }
        _wasAway = isAway;
        _performanceCollector.LogPerformance(this, $"FrameworkOnUpdate", FrameworkOnUpdateInternal);
    }

    private void PublishFrameworkUpdate()
    {
        Mediator.Publish(new FrameworkUpdateMessage());
        Volatile.Write(ref _lastFrameTick, Environment.TickCount64);
    }

    private void FrameworkOnUpdateInternal()
    {
        if (LocalPlayer?.IsDead ?? false)
        {
            return;
        }

        bool isNormalFrameworkUpdate = DateTime.UtcNow < _delayedFrameworkUpdateCheck.AddMilliseconds(200);

        _performanceCollector.LogPerformance(this, $"FrameworkOnUpdateInternal+{(isNormalFrameworkUpdate ? "Regular" : "Delayed")}", () =>
        {
            IsAnythingDrawing = false;
            _performanceCollector.LogPerformance(this, $"ObjTableToCharas",
                () =>
                {
                    if (_sentBetweenAreas)
                        return;

                    _notUpdatedCharas.AddRange(_playerCharas.Keys);

                    for (int i = 0; i < _objectTable.Length; i += 2)
                    {
                        var chara = _objectTable[i];
                        if (chara == null || chara.ObjectKind != Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc)
                            continue;

                        if (_blockedCharacterHandler.IsCharacterBlocked(chara.Address, out bool firstTime) && firstTime)
                        {
                            _logger.LogTrace("Skipping character {addr}, blocked/muted", chara.Address.ToString("X", CultureInfo.InvariantCulture));
                            continue;
                        }

                        var info = GetPlayerInfo(chara);

                        if (!IsAnythingDrawing)
                            CheckCharacterForDrawing(info.Character);
                        _notUpdatedCharas.Remove(info.Hash);
                        _playerCharas[info.Hash] = info.Character;
                    }

                    foreach (var notUpdatedChara in _notUpdatedCharas)
                    {
                        _playerCharas.Remove(notUpdatedChara);
                    }

                    _notUpdatedCharas.Clear();
                });

            if (!IsAnythingDrawing && !string.IsNullOrEmpty(_lastGlobalBlockPlayer))
            {
                _logger.LogTrace("Global draw block: END => {name}", _lastGlobalBlockPlayer);
                _lastGlobalBlockPlayer = string.Empty;
                _lastGlobalBlockReason = string.Empty;
            }

            if (_clientState.IsGPosing && !IsInGpose)
            {
                _logger.LogDebug("Gpose start");
                IsInGpose = true;
                Mediator.Publish(new GposeStartMessage());
            }
            else if (!_clientState.IsGPosing && IsInGpose)
            {
                _logger.LogDebug("Gpose end");
                IsInGpose = false;
                Mediator.Publish(new GposeEndMessage());
            }

            if ((_condition[ConditionFlag.Performing] || _condition[ConditionFlag.InCombat]) && !IsInCombatOrPerforming)
            {
                _logger.LogDebug("Combat/Performance start");
                IsInCombatOrPerforming = true;
                Mediator.Publish(new CombatOrPerformanceStartMessage());
                Mediator.Publish(new HaltScanMessage(nameof(IsInCombatOrPerforming)));
            }
            else if ((!_condition[ConditionFlag.Performing] && !_condition[ConditionFlag.InCombat]) && IsInCombatOrPerforming)
            {
                _logger.LogDebug("Combat/Performance end");
                IsInCombatOrPerforming = false;
                Mediator.Publish(new CombatOrPerformanceEndMessage());
                Mediator.Publish(new ResumeScanMessage(nameof(IsInCombatOrPerforming)));
            }

            if (_condition[ConditionFlag.WatchingCutscene] && !IsInCutscene)
            {
                _logger.LogDebug("Cutscene start");
                IsInCutscene = true;
                Mediator.Publish(new CutsceneStartMessage());
                Mediator.Publish(new HaltScanMessage(nameof(IsInCutscene)));
            }
            else if (!_condition[ConditionFlag.WatchingCutscene] && IsInCutscene)
            {
                _logger.LogDebug("Cutscene end");
                IsInCutscene = false;
                Mediator.Publish(new CutsceneEndMessage());
                Mediator.Publish(new ResumeScanMessage(nameof(IsInCutscene)));
            }

            if (IsInCutscene)
            {
                Mediator.Publish(new CutsceneFrameworkUpdateMessage());
                return;
            }

            var inActiveDuty = IsInActiveDuty();

            if (inActiveDuty && !IsInDuty)
            {
                _logger.LogDebug("Duty start");
                IsInDuty = true;
                Mediator.Publish(new InstanceOrDutyStartMessage());
            }
            else if (!inActiveDuty && IsInDuty)
            {
                _logger.LogDebug("Duty end");
                IsInDuty = false;
                Mediator.Publish(new InstanceOrDutyEndMessage());
            }

            if (_condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51])
            {
                var zone = _clientState.TerritoryType;
                if (_lastZone != zone)
                {
                    _lastZone = zone;
                    if (!_sentBetweenAreas)
                    {
                        _logger.LogDebug("Zone switch/Gpose start");
                        _sentBetweenAreas = true;
                        _playerInfoCache.Clear();
                        Mediator.Publish(new ZoneSwitchStartMessage());
                        Mediator.Publish(new HaltScanMessage(nameof(ConditionFlag.BetweenAreas)));
                    }
                }

                return;
            }

            if (_sentBetweenAreas)
            {
                _logger.LogDebug("Zone switch/Gpose end");
                _sentBetweenAreas = false;
                Mediator.Publish(new ZoneSwitchEndMessage());
                Mediator.Publish(new ResumeScanMessage(nameof(ConditionFlag.BetweenAreas)));
            }

            var localPlayer = LocalPlayer;
            if (localPlayer != null)
            {
                _classJobId = localPlayer.ClassJob.RowId;
            }

            Mediator.Publish(new PriorityFrameworkUpdateMessage());

            if (!IsInCombatOrPerforming)
                PublishFrameworkUpdate();

            if (isNormalFrameworkUpdate)
                return;

            if (localPlayer != null && !IsLoggedIn)
            {
                _logger.LogDebug("Logged in");
                IsLoggedIn = true;
                _lastZone = _clientState.TerritoryType;
                Mediator.Publish(new DalamudLoginMessage());
            }
            else if (localPlayer == null && IsLoggedIn)
            {
                _logger.LogDebug("Logged out");
                IsLoggedIn = false;
                Mediator.Publish(new DalamudLogoutMessage());
            }

            if (IsInCombatOrPerforming)
                PublishFrameworkUpdate();

            Mediator.Publish(new DelayedFrameworkUpdateMessage());

            _delayedFrameworkUpdateCheck = DateTime.UtcNow;
        });
    }
}
#pragma warning restore CS8500
