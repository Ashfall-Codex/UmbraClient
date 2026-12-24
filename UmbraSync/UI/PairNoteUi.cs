using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using UmbraSync.API.Data;
using UmbraSync.API.Data.Enum;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration;
using UmbraSync.Modules;
using UmbraSync.PlayerData.Pairs;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.Services.ServerConfiguration;
using UmbraSync.UI.Components;
using UmbraSync.UI.Handlers;
using UmbraSync.Utils;

namespace UmbraSync.UI;

public sealed class PairNoteUi : PromptBannerUi<PairNotePrompt>
{
    private const float LifetimeSeconds = 60f;
    private const float SuggestionSpacing = 6f;

    private readonly PairNoteQueue _queue = new();
    private readonly ConcurrentQueue<string> _added = new();
    private readonly ConcurrentDictionary<string, PairedCharacterMessage> _met = new(StringComparer.Ordinal);
    private readonly PairManager _pairManager;
    private readonly ServerConfigurationManager _serverManager;
    private readonly UmbraProfileManager _profileManager;
    private readonly IModuleRegistry _modules;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly UmbraConfigService _configService;
    private PairNotePrompt? _prepared;
    private string _title = string.Empty;
    private string _text = string.Empty;
    private bool _isTyping;
    private bool _isMutual;
    private volatile bool _isDisconnected;

    public PairNoteUi(ILogger<PairNoteUi> logger, MareMediator mediator, PairManager pairManager, ServerConfigurationManager serverManager,
        UmbraProfileManager profileManager, IModuleRegistry modules, DalamudUtilService dalamudUtil, UmbraConfigService configService,
        BannerSlots bannerSlots, PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "###UmbraSyncPairNote", bannerSlots, BannerLane.PairNotes, LifetimeSeconds, performanceCollectorService)
    {
        _pairManager = pairManager;
        _serverManager = serverManager;
        _profileManager = profileManager;
        _modules = modules;
        _dalamudUtil = dalamudUtil;
        _configService = configService;

        Mediator.Subscribe<DirectPairAddedMessage>(this, msg => _added.Enqueue(msg.User.UID));
        Mediator.Subscribe<PairedCharacterMessage>(this, msg => _met[msg.Uid] = msg);
        Mediator.Subscribe<DisconnectedMessage>(this, _ => _isDisconnected = true);
        Mediator.Subscribe<ConnectedMessage>(this, _ => _isDisconnected = false);
    }

    protected override bool IsBlocked => _isDisconnected || _profileManager.CurrentUid is null || IsPlayerBusy(_dalamudUtil);

    protected override bool IsBeingEdited => _isTyping || _prepared != null && !string.Equals(_text, _prepared.Proposed, StringComparison.Ordinal);

    protected override PairNotePrompt? FindCurrent()
    {
        long now = Environment.TickCount64;
        while (_added.TryDequeue(out var uid)) _queue.Add(uid, now);
        if (!_configService.Current.OpenPopupOnAdd) _queue.Clear(now);

        var current = _queue.FindCurrent(_pairManager.IsAlreadyDirectPaired, NamesOf, IsBlocked, IsBeingEdited, now);
        if (current == null || _pairManager.GetPairByUID(current.Uid) is not { } pair) return current;

        if (!ReferenceEquals(current, _prepared))
        {
            _prepared = current;
            _text = current.Proposed;
            _isTyping = false;
        }
        _title = PlayerLabel.Of(current.Character ?? pair.UserData.Alias, current.Uid);
        _isMutual = pair.UserPair?.IndividualPairStatus is IndividualPairStatus.Bidirectional;
        return current;
    }

    protected override bool HasSameContent(PairNotePrompt shown, PairNotePrompt current) => ReferenceEquals(shown, current);

    protected override PromptBannerContent Describe(PairNotePrompt prompt)
        => new(_isMutual ? FontAwesomeIcon.UserCheck : FontAwesomeIcon.UserClock, _title, Loc.Get(_isMutual ? "PairNote.Added" : "PairNote.Requested"),
            Loc.Get("PairNote.Private"));

    protected override float MeasureBody(PairNotePrompt prompt)
        => prompt.Names.Count > 1 ? ImGui.GetFrameHeight() * 2f + SuggestionSpacing * ImGuiHelpers.GlobalScale : ImGui.GetFrameHeight();

    protected override PromptAnswer DrawBody(PairNotePrompt prompt)
    {
        var topLeft = PromptBanner.BodyTopLeft();
        ImGui.SetCursorScreenPos(topLeft);
        ImGui.SetNextItemWidth(PromptBanner.ContentWidth);
        bool isSubmitted = ImGui.InputTextWithHint("##pairNote", Loc.Get("PairNote.Hint"), ref _text, UidDisplayHandler.MaxNoteLength,
            ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll);
        _isTyping = ImGui.IsItemActive();

        if (prompt.Names.Count > 1)
        {
            ImGui.SetCursorScreenPos(topLeft with { Y = topLeft.Y + ImGui.GetFrameHeight() + SuggestionSpacing * ImGuiHelpers.GlobalScale });
            DrawSuggestions(prompt);
        }
        return isSubmitted && CanSave(prompt) ? PromptAnswer.Accept : PromptAnswer.None;
    }

    protected override PromptButton[] ButtonsOf(PairNotePrompt prompt)
        => PromptButtons.ForOffer(Loc.Get("Common.Save"), FontAwesomeIcon.Check, CanSave(prompt));

    protected override void Answer(PairNotePrompt prompt, PromptAnswer answer)
    {
        if (answer is PromptAnswer.Accept) _serverManager.SetNoteForUid(prompt.Uid, _text.Trim());
        Expire(prompt);
    }

    protected override void Expire(PairNotePrompt prompt)
    {
        _met.TryRemove(prompt.Uid, out _);
        _queue.Leave(Environment.TickCount64);
    }

    private bool CanSave(PairNotePrompt prompt) => !string.IsNullOrWhiteSpace(_text) || prompt.Names.Any(name => name.Kind is PairNameKind.Note);

    private void DrawSuggestions(PairNotePrompt prompt)
    {
        var others = prompt.Names.Where(name => !string.Equals(name.Text, _text.Trim(), StringComparison.Ordinal)).ToList();
        float spacing = SuggestionSpacing * ImGuiHelpers.GlobalScale;
        float room = (PromptBanner.ContentWidth - spacing * (others.Count - 1)) / Math.Max(1, others.Count);
        for (int i = 0; i < others.Count; i++)
        {
            var (kind, text) = others[i];
            var (icon, key) = kind switch
            {
                PairNameKind.Note => (FontAwesomeIcon.StickyNote, "PairNote.Suggestion.Note"),
                PairNameKind.Roleplay => (FontAwesomeIcon.TheaterMasks, "PairNote.Suggestion.Roleplay"),
                _ => (FontAwesomeIcon.User, "PairNote.Suggestion.Character"),
            };
            if (i > 0) ImGui.SameLine(0f, spacing);
            if (CapsuleButton.DrawInline(CapsuleButton.Truncate(text, icon, room) + "##" + kind, icon, CapsuleButtonRole.Suggestion)) _text = text;
            UiSharedService.AttachToolTip(Loc.Get(key, text));
        }
    }

    private PairNames NamesOf(string uid)
    {
        if (_pairManager.GetPairByUID(uid) is not { } pair) return default;

        var (name, worldId) = CharacterOf(pair);
        bool hasSheet = !string.IsNullOrEmpty(name) && worldId > 0 && _modules.IsEnabled(ModuleId.Rp);
        var profile = hasSheet ? _profileManager.GetUmbraProfile(pair.UserData, name, worldId) : null;
        bool mayImprove = string.IsNullOrEmpty(name) || profile != null && _profileManager.IsProfileLoading(profile);
        return new PairNames(_serverManager.GetNoteForUid(uid), profile == null ? null : $"{profile.RpFirstName} {profile.RpLastName}", name, mayImprove);
    }

    private (string? Name, uint WorldId) CharacterOf(Pair pair)
    {
        var user = pair.UserData;
        var (known, knownWorldId) = _profileManager.ResolveCharacter(user);
        if (pair.IsVisible && !string.IsNullOrEmpty(known)) return (known, knownWorldId ?? 0);

        var nearby = _dalamudUtil.FindPlayerByNameHash(pair.Ident);
        if (nearby.ObjectId != 0) return (nearby.Name, nearby.HomeWorldId);

        if (_met.TryGetValue(user.UID, out var met) && IsCharacterName(met.Name, user))
        {
            bool isKnown = met.WorldId == 0 && string.Equals(met.Name, known, StringComparison.Ordinal);
            return (met.Name, isKnown ? knownWorldId ?? 0 : met.WorldId);
        }
        return IsCharacterName(known, user) ? (known, knownWorldId ?? 0) : (null, 0);
    }

    private static bool IsCharacterName(string? name, UserData user)
        => !string.IsNullOrWhiteSpace(name) && !string.Equals(name, user.UID, StringComparison.OrdinalIgnoreCase)
           && !string.Equals(name, user.Alias, StringComparison.OrdinalIgnoreCase);
}
