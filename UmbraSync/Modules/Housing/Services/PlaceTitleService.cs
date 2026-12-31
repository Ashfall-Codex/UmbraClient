using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using Lumina.Data;
using Lumina.Data.Files;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Numerics;
using System.Runtime.CompilerServices;
using UmbraSync.API.Dto.Place;
using UmbraSync.API.Dto.StageShare;
using UmbraSync.MareConfiguration;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using TerritoryType = Lumina.Excel.Sheets.TerritoryType;

namespace UmbraSync.Modules.Housing.Services;

public sealed record PlaceTitleFrame(IDalamudTextureWrap Texture, PlaceTitleMotion Motion, bool IsPreview);

public sealed class PlaceTitleService : IHostedService, IMediatorSubscriber, IDisposable
{
    private const long SettleMs = 3_000;
    private const long CoverMs = 250;
    private const long FreshMs = 1_000;
    public const string UnreadableProblem = "Places.Ui.Title.Unreadable";
    private const string UnreadableRegionProblem = "Places.Ui.Title.UnreadableRegion";
    private const string FailedProblem = "Places.Ui.Title.Failed";

    private static readonly Dictionary<string, long> GameTitles = new(StringComparer.Ordinal)
    {
        ["_LocationTitle"] = 17_000,
        ["_LocationTitleShort"] = 6_000,
        ["_KTGLocationTitle"] = 17_000,
    };

    private readonly ILogger<PlaceTitleService> _logger;
    private readonly PlaceTitleSource _source;
    private readonly PlaceTitleRenderer _renderer;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly UmbraConfigService _configService;
    private readonly IAddonLifecycle _addonLifecycle;
    private readonly Dictionary<string, long> _gameTitles = new(StringComparer.Ordinal);
    private readonly PlaceTitleVisits _visits = new();
    private readonly PlaceLoadWait _loadWait = new();
    private readonly HousingVisitScope _lifetime = new();
    private readonly SemaphoreSlim _rendering = new(1, 1);
    private readonly Lock _lock = new();
    private Title? _title;
    private Title? _preview;
    private string? _failedPreview;
    private (string Name, string? Problem)? _checkedName;
    private bool _isChecking;
    private long _coveredAt = -CoverMs;
    private long _checkedAt = -FreshMs;
    private bool _isLoading;
    private long _settledAt;
    private bool _stopped;

    private sealed class Title(TitledPlace place, PlaceTitleText text)
    {
        public Title(TitledPlace place) : this(place, PlaceTitleText.Split(place.Title)) { }

        public TitledPlace Place { get; } = place;
        public float Opacity { get; } = text.Opacity;
        public PlaceTitlePlayback Playback { get; } = new(text.DurationMs);
        public IDalamudTextureWrap? Texture { get; set; }
        public bool HasFailed { get; set; }
        public bool IsDue { get; set; }
    }

    public PlaceTitleService(ILogger<PlaceTitleService> logger, MareMediator mediator, PlaceTitleSource source, PlaceTitleRenderer renderer,
        DalamudUtilService dalamudUtil, UmbraConfigService configService, IAddonLifecycle addonLifecycle)
    {
        _logger = logger;
        Mediator = mediator;
        _source = source;
        _renderer = renderer;
        _dalamudUtil = dalamudUtil;
        _configService = configService;
        _addonLifecycle = addonLifecycle;
    }

    public MareMediator Mediator { get; }

    public bool IsShowing
    {
        get
        {
            lock (_lock) return _preview is { Texture: not null } || _title is { IsDue: true };
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ => Update());
        Mediator.Subscribe<LocalSharesListedMessage>(this, _ => TouchLoad());
        Mediator.Subscribe<StageAppliedMessage>(this, _ => TouchLoad());
        Mediator.Subscribe<HousingPlotSettledMessage>(this, _ => OnSettled());
        Mediator.Subscribe<OutdoorAreaSettledMessage>(this, _ => OnSettled());
        Mediator.Subscribe<DalamudLogoutMessage>(this, _ =>
        {
            lock (_lock)
            {
                _visits.Clear();
                Release(ref _title);
            }
        });
        _addonLifecycle.RegisterListener(AddonEvent.PostShow, GameTitles.Keys, OnGameTitleShown);
        _addonLifecycle.RegisterListener(AddonEvent.PostHide, GameTitles.Keys, OnGameTitleHidden);
        _addonLifecycle.RegisterListener(AddonEvent.PreFinalize, GameTitles.Keys, OnGameTitleHidden);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Stop();
        return Task.CompletedTask;
    }

    public void Dispose() => Stop();

    public string? ProblemOf(string name)
    {
        string? last;
        lock (_lock)
        {
            if (string.Equals(_failedPreview, name, StringComparison.Ordinal)) return FailedProblem;
            last = _checkedName?.Problem;
            if (_stopped || _isChecking || string.Equals(_checkedName?.Name, name, StringComparison.Ordinal)) return last;
            _isChecking = true;
        }
        _ = CheckAsync(name);
        return last;
    }

    public void Preview(string title, uint territoryId)
    {
        var preview = new Title(new TitledPlace(Guid.Empty, title, [])) { IsDue = true };
        lock (_lock)
        {
            if (_stopped) return;
            _failedPreview = null;
            Release(ref _preview);
            _preview = preview;
        }
        _ = RenderAsync(preview, territoryId);
    }

    public void MarkCovered(long nowMs) => Interlocked.Exchange(ref _coveredAt, nowMs);

    public PlaceTitleFrame? NextFrame(long nowMs, bool isStill)
    {
        lock (_lock)
        {
            if (_preview is { Texture: { } previewed } preview)
                return preview.Playback.Advance(nowMs, isInterrupted: false, isStill) is { } motion ? FrameOf(preview, previewed, motion, isPreview: true) : null;
            if (_title is not { IsDue: true, Texture: { } texture } title) return null;
            bool isStarting = !title.Playback.IsRunning;
            if (isStarting && (nowMs - _checkedAt > FreshMs || !IsFree(nowMs))) return null;
            if (title.Playback.Advance(nowMs, IsInterrupted(nowMs), isStill) is not { } shown) return null;
            if (isStarting) _logger.LogInformation("Titre du lieu {PlaceId} affiché", title.Place.Id);
            return FrameOf(title, texture, shown, isPreview: false);
        }
    }

    private static PlaceTitleFrame FrameOf(Title title, IDalamudTextureWrap texture, PlaceTitleMotion motion, bool isPreview)
        => new(texture, motion with { Opacity = motion.Opacity * title.Opacity }, isPreview);

    private void TouchLoad()
    {
        lock (_lock) _loadWait.Touch(Environment.TickCount64);
    }

    private void OnSettled()
    {
        Interlocked.Exchange(ref _settledAt, Environment.TickCount64);
        TouchLoad();
    }

    private void Update()
    {
        long now = Environment.TickCount64;
        bool isWanted = _configService.Current.ShowPlaceTitles;
        var location = isWanted ? _dalamudUtil.GetMapData() : default;
        var area = PlaceKey.From(location)?.Area;
        var places = area is { } here ? _source.At(here) : null;
        var near = area is { } zone && places != null ? NearestFirst(places, zone) : [];
        bool isPending = area is { } arrived && near.Count > 0
            && (Interlocked.Read(ref _settledAt) < _dalamudUtil.LastAwayTick || _source.IsLoadPending(arrived, near.ConvertAll(p => p.Id)));
        Title? started;
        lock (_lock)
        {
            if (_stopped) return;
            _checkedAt = now;
            if (_preview is { } preview && (preview.HasFailed || preview.Playback.IsOver(now))) Release(ref _preview);

            _visits.Follow(area, near.ConvertAll(p => p.Id), now);
            bool isActive = _source.IsLoading;
            _loadWait.Touch(_source.LoadEndedAt);
            _isLoading = _loadWait.IsWaiting(isActive, isPending, now);
            if (isActive) _visits.Postpone(now);
            if (_title is { Playback.IsRunning: true } running)
            {
                bool isListed = isWanted && (places == null || places.Any(running.Place.HasSameTitle));
                if (!HasEnded(running, isListed, now)) return;
            }
            started = Prepare(near, now);
        }
        if (started != null) _ = RenderAsync(started, location.TerritoryId);
    }

    private bool HasEnded(Title title, bool isListed, long now)
    {
        if (!isListed) title.Playback.Cut();
        if (title.Playback.HasBeenSeen) _visits.MarkSeen(title.Place.Id);
        if (!title.Playback.IsOver(now)) return false;

        title.Playback.Rewind();
        title.IsDue = false;
        return true;
    }

    private Title? Prepare(List<TitledPlace> near, long now)
    {
        if (_title is { HasFailed: true } failed) _visits.MarkSeen(failed.Place.Id);
        var expected = near.FindAll(p => _visits.IsExpected(p.Id, now));
        var next = expected.Find(p => _title?.Place.HasSameTitle(p) == true) ?? expected.FirstOrDefault();
        if (next == null)
        {
            Release(ref _title);
            return null;
        }

        Title? started = null;
        if (_title?.Place.HasSameTitle(next) != true)
        {
            Release(ref _title);
            _title = started = new Title(next);
        }
        _title.IsDue = _title.Texture != null && IsFree(now);
        return started;
    }

    private List<TitledPlace> NearestFirst(IReadOnlyList<TitledPlace> places, PlaceKey here)
    {
        if (places.Count == 0 || _dalamudUtil.GetPlayerCharacter()?.Position is not { } position) return [];

        var reach = here.IsResidential ? ArrivalReach.Residential : ArrivalReach.Area;
        var ground = here is { IsResidential: true, Kind: PlaceKind.Outdoor } ? HousingGroundService.GroundOf(_dalamudUtil, here.District) : null;
        return [.. places
            .Select(p => (Place: p, Distance: p.Spots.Count == 0 ? 0f : p.Spots.Min(spot => Vector3.Distance(spot, position))))
            .Where(p => here.Kind == PlaceKind.Indoor
                || (ground?.HomeOf(p.Place.Spots) is { } home ? ground.IsFreeFor(home, position, reach.Leave - reach.Enter) : p.Distance <= reach.Leave))
            .OrderBy(p => p.Distance)
            .Select(p => p.Place)];
    }

    private bool IsFree(long now)
        => !_isLoading && !_source.IsLoadShown(now) && !_dalamudUtil.IsInCombatOrPerforming && !_dalamudUtil.IsInDuty && now - _dalamudUtil.LastAwayTick >= SettleMs
            && now - Interlocked.Read(ref _coveredAt) >= CoverMs && _preview == null && !IsInterrupted(now);

    private bool IsInterrupted(long now)
        => _dalamudUtil.IsAway || _dalamudUtil.IsInCutscene || _dalamudUtil.IsInGpose || _gameTitles.Values.Any(until => now < until);

    private void OnGameTitleShown(AddonEvent type, AddonArgs args)
    {
        lock (_lock) _gameTitles[args.AddonName] = Environment.TickCount64 + GameTitles.GetValueOrDefault(args.AddonName);
        _logger.LogDebug("Titre du jeu affiché : {Name}", args.AddonName);
    }

    private void OnGameTitleHidden(AddonEvent type, AddonArgs args)
    {
        bool wasShown;
        lock (_lock) wasShown = _gameTitles.Remove(args.AddonName);
        if (wasShown) _logger.LogDebug("Titre du jeu masqué : {Name}", args.AddonName);
    }

    private async Task CheckAsync(string name)
    {
        string? problem = null;
        try
        {
            var readable = await Task.Run(() => _renderer.CanRead(name), _lifetime.Token).ConfigureAwait(false);
            if (!readable.Name) problem = UnreadableProblem;
            else if (!readable.Region) problem = UnreadableRegionProblem;
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException) _logger.LogWarning(ex, "Lettres d'un nom de lieu impossibles à vérifier");
        }

        lock (_lock)
        {
            _checkedName = (name, problem);
            _isChecking = false;
        }
    }

    private async Task RenderAsync(Title title, uint territoryId)
    {
        IDalamudTextureWrap? texture = null;
        bool isBroken = false;
        try
        {
            var token = _lifetime.Token;
            await _rendering.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (!IsWanted(title)) return;
                texture = await Task.Run(() => _renderer.RenderAsync(title.Place.Title, territoryId, token), token).ConfigureAwait(false);
            }
            finally
            {
                _rendering.Release();
            }
            if (texture == null) _logger.LogDebug("Titre de lieu ignoré : lettres absentes des polices du jeu");
        }
        catch (Exception ex)
        {
            isBroken = true;
            if (ex is not OperationCanceledException) _logger.LogWarning(ex, "Titre de lieu impossible à fabriquer");
        }

        lock (_lock)
        {
            if (IsWanted(title))
            {
                if (isBroken && ReferenceEquals(title, _preview)) _failedPreview = PlaceTitleText.WithoutMark(title.Place.Title);
                title.Texture = texture;
                title.HasFailed = texture == null;
                return;
            }
        }
        DisposeQuietly(texture);
    }

    private bool IsWanted(Title title)
    {
        lock (_lock) return ReferenceEquals(title, _preview) || ReferenceEquals(title, _title);
    }

    private void Stop()
    {
        lock (_lock)
        {
            if (_stopped) return;
            _stopped = true;
            Release(ref _title);
            Release(ref _preview);
        }
        _lifetime.Stop();
        Mediator.UnsubscribeAll(this);
        try
        {
            _addonLifecycle.UnregisterListener(OnGameTitleShown, OnGameTitleHidden);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Écoute des titres du jeu impossible à retirer");
        }
    }

    private void Release(ref Title? title)
    {
        var texture = title?.Texture;
        title = null;
        DisposeQuietly(texture);
    }

    private void DisposeQuietly(IDalamudTextureWrap? texture)
    {
        try
        {
            texture?.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Libération d'un titre de lieu impossible");
        }
    }
}

public sealed record TitledPlace(Guid Id, string Title, IReadOnlyList<Vector3> Spots)
{
    public bool HasSameTitle(TitledPlace other) => Id == other.Id && string.Equals(Title, other.Title, StringComparison.Ordinal);
}

public sealed class PlaceTitleSource(PlaceManager places, HousingShareManager furniture, StageShareManager stages, HousingScenarioManager scenarios,
    HousingLoads loads, VisitShareSource visits, DecorNpcService decorNpcs, ArrivalOfferService offers)
{
    private readonly ConditionalWeakTable<StageShareEntryDto, Task<IReadOnlyList<Vector3>?>> _decorReadings = new();
    private readonly Dictionary<Guid, IReadOnlyList<Vector3>> _decorSpots = [];

    private readonly HousingLoadTracker[] _trackers = [furniture.Load, loads.Npc, loads.Decor, loads.Stage];

    public bool IsLoading => furniture.IsBusy || stages.IsBusy || scenarios.IsOperating || Array.Exists(_trackers, t => t.IsActive);
    public long LoadEndedAt => _trackers.Max(t => t.EndedAt);

    public bool IsLoadPending(PlaceKey here, IReadOnlyCollection<Guid> places)
    {
        try
        {
            return stages.IsOwnPending || furniture.IsApplyDeferred || decorNpcs.IsLoading || offers.IsLoadPending(here, places);
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    public bool IsLoadShown(long nowMs) => loads.IsLoadShown(nowMs);

    public IReadOnlyList<TitledPlace>? At(PlaceKey here)
    {
        try
        {
            return [.. OwnPlacesAt(here), .. VisitedPlacesAt(here), .. CatalogDecors()];
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private IEnumerable<TitledPlace> OwnPlacesAt(PlaceKey here)
    {
        foreach (var place in places.Places.Where(p => p.IsActive && PlaceTitleText.IsMarked(p.Name) && PlaceKey.From(p)?.Area == here.Area))
        {
            var shown = ShownSpotsOf(place).ToList();
            if (shown.Count > 0) yield return new TitledPlace(place.Id, place.Name, [.. shown.SelectMany(s => s)]);
        }
    }

    private IEnumerable<IReadOnlyList<Vector3>> ShownSpotsOf(PlaceEntryDto place)
    {
        if (place.NpcEnabled)
        {
            foreach (var scene in places.ScenesOf(place.Id).Where(s => s is { Enabled: true, HiddenByPlace: false } && s.ShownEntries.Any()))
                yield return [.. scene.ShownEntries.SelectMany(StageNpcTransform.Positions)];
            foreach (var scene in scenarios.OwnShares.Where(s => s.PlaceId == place.Id))
            {
                if (scenarios.ShownSpotsOf(scene.Id) is { Count: > 0 } spots) yield return spots;
            }
        }
        if (place.FurnitureEnabled && furniture.Shown is { } applied && PlaceOf(applied) == place.Id) yield return applied.Spots;
        if (!place.DecorEnabled) yield break;
        foreach (var decor in stages.OwnStagesHere.Where(s => s.PlaceId == place.Id))
        {
            if (LocateOnce(decor) is { Count: > 0 } spots) yield return spots;
        }
    }

    private Guid? PlaceOf(HousingShareManager.ShownFurniture applied)
        => furniture.OwnShares.FirstOrDefault(s => s.Id == applied.ShareId)?.PlaceId ?? applied.PlaceId;

    private IReadOnlyList<Vector3>? LocateOnce(StageShareEntryDto decor)
    {
        var reading = _decorReadings.GetValue(decor, d => Task.Run(() => stages.LocateAsync(d.Id, CancellationToken.None)));
        if (reading is { IsCompletedSuccessfully: true, Result: { } spots }) _decorSpots[decor.Id] = spots;
        return _decorSpots.GetValueOrDefault(decor.Id);
    }

    private IEnumerable<TitledPlace> VisitedPlacesAt(PlaceKey here)
        => visits.At(here)
            .Where(s => s is { Title: not null, PlaceId: not null })
            .Select(s => (Share: s, Spots: visits.ShownSpotsOf(s) ?? visits.CopySpotsOf(s)))
            .Where(s => s.Spots is { Count: > 0 } || (s.Spots != null && s.Share.Element != PlaceElement.Npc))
            .GroupBy(s => s.Share.PlaceId!.Value)
            .Select(g => new TitledPlace(g.Key, g.First().Share.Title!, [.. g.SelectMany(s => s.Spots!)]));

    private IEnumerable<TitledPlace> CatalogDecors()
        => stages.GetShownStages().Where(d => d.Title != null).Select(d => new TitledPlace(d.ShareId, d.Title!, d.Spots));
}

public sealed class PlaceTitleRenderer(IDataManager gameData, ITextureProvider textureProvider)
{
    private const string FontFolder = "common/font/";
    private static readonly GameFont[] GameFonts = [new("Jupiter_46", "~^@¬ª¤¼½¾", 0f), new("AXIS_36", "\u2070\u2071\u2123\u2219", 6.7f)];

    private sealed record GameFont(string Name, string Misdrawn, float WordGap);

    public (bool Name, bool Region) CanRead(string fullName)
    {
        var text = PlaceTitleText.Split(PlaceTitleText.Clean(fullName));
        var fonts = LoadFonts();
        return (Compose(text.Name, fonts) != null, text.Region.Length == 0 || Compose(text.Region, fonts) != null);
    }

    public async Task<IDalamudTextureWrap?> RenderAsync(string fullName, uint territoryId, CancellationToken token)
    {
        var text = PlaceTitleText.Split(PlaceTitleText.Clean(fullName));
        var fonts = LoadFonts();
        if (Compose(text.Name, fonts) is not { } name) return null;

        var region = Compose(text.Region, fonts) ?? Compose(RegionOf(territoryId), fonts);
        if (region != null && string.Equals(region.Text, name.Text, StringComparison.CurrentCultureIgnoreCase)) region = null;

        byte[] pixels = PlaceTitleImage.Render(region, name, token);
        return await textureProvider.CreateFromRawAsync(RawImageSpecification.Rgba32(PlaceTitleImage.Width, PlaceTitleImage.Height),
            pixels, "UmbraSync place title", token).ConfigureAwait(false);
    }

    private static PlaceTitleImage.Line? Compose(string text, IEnumerable<Lazy<PlaceTitleFont>> fonts)
    {
        if (text.Length == 0) return null;
        foreach (var font in fonts)
        {
            if (font.Value.Adapt(text) is { } readable) return new PlaceTitleImage.Line(font.Value, readable);
        }
        return null;
    }

    private string RegionOf(uint territoryId)
        => PlaceTitleText.Clean(gameData.GetExcelSheet<TerritoryType>().GetRowOrDefault(territoryId)?.PlaceNameRegion.ValueNullable?.Name.ExtractText());

    private List<Lazy<PlaceTitleFont>> LoadFonts() => [.. GameFonts.Select(font => new Lazy<PlaceTitleFont>(() => LoadFont(font)))];

    private PlaceTitleFont LoadFont(GameFont font)
        => new(ReadFile<FileResource>(font.Name + ".fdt").Data, index => ReadFile<TexFile>($"font{index + 1}.tex").ImageData, font.Misdrawn, font.WordGap);

    private T ReadFile<T>(string name) where T : FileResource
        => gameData.GetFile<T>(FontFolder + name) ?? throw new FileNotFoundException("Police du jeu introuvable", FontFolder + name);
}
