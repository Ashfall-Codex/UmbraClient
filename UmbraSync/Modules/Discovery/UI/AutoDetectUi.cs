using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Microsoft.Extensions.Logging;
using Dalamud.Interface.Textures.TextureWraps;
using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Text;
using UmbraSync.API.Data;
using UmbraSync.API.Dto.Group;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration;
using UmbraSync.MareConfiguration.Configurations;
using UmbraSync.Modules.Discovery.Services;
using UmbraSync.PlayerData.Pairs;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.Services.Notification;
using UmbraSync.UI;
using NotificationType = UmbraSync.MareConfiguration.Models.NotificationType;
using UmbraSync.UI.Components;
using UmbraSync.Utils;
using UmbraSync.WebAPI;

namespace UmbraSync.Modules.Discovery.UI;

public class AutoDetectUi : WindowMediatorSubscriberBase
{
    private readonly UmbraConfigService _configService;
    private readonly AutoDetectRequestService _requestService;
    private readonly NearbyDiscoveryService _discoveryService;
    private readonly NearbyPendingService _pendingService;
    private readonly PairManager _pairManager;
    private readonly UmbraProfileManager _profileManager;
    private readonly UiSharedService _uiSharedService;
    private List<UmbraSync.Services.Mediator.NearbyEntry> _entries;
    private readonly SettledList _receivedInvites = new();
    private readonly SyncshellDiscoveryService _syncshellDiscoveryService;
    private readonly NotificationTracker _notificationTracker;
    private List<SyncshellDiscoveryEntryDto> _syncshellEntries = [];
    private bool _syncshellInitialized;
    private readonly HashSet<string> _syncshellJoinInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _expandedSyncshellDescriptions = new(StringComparer.OrdinalIgnoreCase);
    private string? _syncshellLastError;
    private bool _showNsfwSyncshells;
    private string _syncshellSearch = string.Empty;
    private int _activeTab;
    private readonly ApiController _apiController;
    private readonly ConcurrentDictionary<string, GroupProfileDto?> _discoveryProfiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _discoveryProfileRequests = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Source, Task<IDalamudTextureWrap?> Task)> _syncshellIconTasks = new(StringComparer.Ordinal);
    private Task? _discoveryProfileFetch;
    private DateTime _lastDiscoveryProfileFetchUtc = DateTime.MinValue;
    private const int MaxNearbyProfileCards = 15;

    public AutoDetectUi(ILogger<AutoDetectUi> logger, MareMediator mediator,
        UmbraConfigService configService,
        AutoDetectRequestService requestService, NearbyPendingService pendingService, PairManager pairManager,
        NearbyDiscoveryService discoveryService, SyncshellDiscoveryService syncshellDiscoveryService,
        PerformanceCollectorService performanceCollectorService, NotificationTracker notificationTracker,
        UmbraProfileManager profileManager, UiSharedService uiSharedService, ApiController apiController)
        : base(logger, mediator, "AutoDetect", performanceCollectorService)
    {
        _profileManager = profileManager;
        _apiController = apiController;
        _uiSharedService = uiSharedService;
        _configService = configService;
        _requestService = requestService;
        _pendingService = pendingService;
        _pairManager = pairManager;
        _discoveryService = discoveryService;
        _syncshellDiscoveryService = syncshellDiscoveryService;
        _notificationTracker = notificationTracker;
        Mediator.Subscribe<UmbraSync.Services.Mediator.DiscoveryListUpdated>(this, OnDiscoveryUpdated);
        Mediator.Subscribe<SyncshellDiscoveryUpdated>(this, OnSyncshellDiscoveryUpdated);
        _entries = _discoveryService.SnapshotEntries();

        Flags |= ImGuiWindowFlags.NoScrollbar;
        SizeConstraints = new WindowSizeConstraints()
        {
            MinimumSize = new Vector2(350, 220),
            MaximumSize = new Vector2(600, 600),
        };
    }

    public override bool DrawConditions()
    {
        return true;
    }

    protected override void DrawInternal()
    {
        using var idScope = ImRaii.PushId("autodetect-ui");

        var incomingInvites = _pendingService.Pending.ToList();
        var outgoingInvites = _requestService.GetPendingRequestsSnapshot();

        Vector4 accent = UiSharedService.AccentColor;
        if (accent.W <= 0f) accent = ImGuiColors.ParsedPurple;

        var incomingCount = incomingInvites.Count;
        var inviteLabel = string.Format(CultureInfo.CurrentCulture, Loc.Get("AutoDetectUi.Tab.Invitations"), incomingCount);
        var nearbyLabel = Loc.Get("AutoDetectUi.Tab.Nearby");
        var syncCount = _syncshellEntries.Count > 0 ? _syncshellEntries.Count : _syncshellDiscoveryService.Entries.Count;
        var syncLabel = string.Create(CultureInfo.CurrentCulture, $"{Loc.Get("AutoDetectUi.Tab.SyncFinder")} ({syncCount})");

        var labels = new[] { inviteLabel, nearbyLabel, syncLabel };
        var icons = new[] { FontAwesomeIcon.Envelope, FontAwesomeIcon.MapMarkerAlt, FontAwesomeIcon.Search };
        UmbraSync.UI.Components.AccentTabBar.Draw("ad", labels, icons, accent, ref _activeTab);

        switch (_activeTab)
        {
            case 0:
                DrawInvitationsTab(incomingInvites, outgoingInvites);
                break;
            case 1:
                DrawNearbyTab();
                break;
            case 2:
                DrawSyncshellTab();
                break;
        }
    }

    public void DrawInline()
    {
        DrawInternal();
    }

    public int PendingInvitationCount => _pendingService.Pending.Count;

    public int SyncFinderEntryCount => _syncshellEntries.Count > 0 ? _syncshellEntries.Count : _syncshellDiscoveryService.Entries.Count;

    public void DrawInvitationsPage()
    {
        using var idScope = ImRaii.PushId("autodetect-invitations");
        DrawInvitationsTab(_pendingService.Pending.ToList(), _requestService.GetPendingRequestsSnapshot());
    }

    public void DrawNearbyPage()
    {
        using var idScope = ImRaii.PushId("autodetect-nearby");
        DrawNearbyTab();
    }

    public void DrawSyncFinderPage()
    {
        using var idScope = ImRaii.PushId("autodetect-syncfinder");
        DrawSyncshellTab();
    }

    private void DrawInvitationsTab(List<KeyValuePair<string, PendingEntry>> incomingInvites, IReadOnlyCollection<AutoDetectRequestService.PendingRequestInfo> outgoingInvites)
    {
        _pendingService.MarkListShown(ImGui.GetFrameCount());
        var received = incomingInvites.OrderByDescending(invite => invite.Value.ReceivedAtUtc).ToList();
        bool isSettled = _receivedInvites.IsSettled(received.ConvertAll(invite => invite.Key), Environment.TickCount64);
        ImGuiHelpers.ScaledDummy(4);

        if (incomingInvites.Count == 0 && outgoingInvites.Count == 0)
        {
            _uiSharedService.DrawEmptyState(FontAwesomeIcon.Envelope,
                Loc.Get("EmptyState.Invitations.Title"), Loc.Get("EmptyState.Invitations.Hint"));
            return;
        }

        DrawListHeading(FontAwesomeIcon.Inbox,
            string.Format(CultureInfo.CurrentCulture, Loc.Get("AutoDetectUi.Invitations.ReceivedHeader"), incomingInvites.Count));

        if (incomingInvites.Count == 0)
        {
            UiSharedService.ColorTextWrapped(Loc.Get("AutoDetectUi.Invitations.ReceivedEmpty"), ImGuiColors.DalamudGrey3);
        }

        foreach (var (uid, entry) in received)
        {
            bool processing = _pendingService.IsAccepting(uid);
            string ago = string.Format(CultureInfo.CurrentCulture, Loc.Get("AutoDetectUi.Invitations.ReceivedAgo"), FormatDuration(DateTime.UtcNow - entry.ReceivedAtUtc));

            UiSharedService.DrawCard("incoming-" + uid, () =>
            {
                DrawInvitationIdentity(_pendingService.LabelOf(uid), ago);

                if (processing)
                {
                    UiSharedService.ColorText(Loc.Get("AutoDetectUi.Invitations.Processing"), ImGuiColors.DalamudGrey);
                    return;
                }

                float available = InvitationRightEdge() - ImGui.GetCursorPosX();
                var buttons = PromptButtons.ForRequest();
                AlignInvitationRight(PromptButtons.Measure(buttons, available));
                var answer = PromptButtons.Draw(buttons, available);
                switch (isSettled ? answer : PromptAnswer.None)
                {
                    case PromptAnswer.Accept:
                        TriggerAccept(uid);
                        break;
                    case PromptAnswer.Decline:
                        _pendingService.Decline(uid);
                        break;
                    case PromptAnswer.Block:
                        _pendingService.Block(uid);
                        break;
                }
            }, stretchWidth: true);
            ImGuiHelpers.ScaledDummy(4);
        }

        ImGuiHelpers.ScaledDummy(6);
        DrawListHeading(FontAwesomeIcon.PaperPlane,
            string.Format(CultureInfo.CurrentCulture, Loc.Get("AutoDetectUi.Invitations.SentHeader"), outgoingInvites.Count));

        if (outgoingInvites.Count == 0)
        {
            UiSharedService.ColorTextWrapped(Loc.Get("AutoDetectUi.Invitations.SentEmpty"), ImGuiColors.DalamudGrey3);
            return;
        }

        foreach (var info in outgoingInvites.OrderByDescending(i => i.SentAt))
        {
            string ago = string.Format(CultureInfo.CurrentCulture, Loc.Get("AutoDetectUi.Invitations.SentAgo"), FormatDuration(DateTime.UtcNow - info.SentAt));

            UiSharedService.DrawCard("outgoing-" + info.Key, () =>
            {
                DrawInvitationIdentity(string.IsNullOrEmpty(info.Uid) ? info.TargetDisplayName : PlayerLabel.Of(info.TargetDisplayName, info.Uid), ago);

                string remove = Loc.Get("AutoDetectUi.Invitations.Remove");
                AlignInvitationRight(CapsuleButton.MeasureWidth(remove));
                if (CapsuleButton.DrawInline(remove)) _requestService.RemovePendingRequestByKey(info.Key);
                UiSharedService.AttachToolTip(Loc.Get("AutoDetectUi.Invitations.RemoveTooltip"));
            }, stretchWidth: true);
            ImGuiHelpers.ScaledDummy(4);
        }
    }

    private static void DrawListHeading(FontAwesomeIcon icon, string text)
    {
        using (ImRaii.PushFont(UiBuilder.IconFont))
            ImGui.TextColored(UiSharedService.ThemeTextAccent, icon.ToIconString());
        ImGui.SameLine();
        UiSharedService.ColorText(text, UiSharedService.ThemeTextAccent);
        ImGuiHelpers.ScaledDummy(2);
    }

    private static void DrawInvitationIdentity(string label, string ago)
    {
        UiSharedService.ColorText(label, UiSharedService.ThemeNavTextActive);
        ImGui.SameLine();
        float dateWidth = ImGui.CalcTextSize(ago).X;
        if (InvitationRightEdge() - dateWidth < ImGui.GetCursorPosX()) ImGui.NewLine();
        else AlignInvitationRight(dateWidth);
        UiSharedService.ColorText(ago, ImGuiColors.DalamudGrey3);
    }

    private static float InvitationRightEdge() => ImGui.GetWindowContentRegionMax().X - UiSharedService.GetCardContentPaddingX();

    private static void AlignInvitationRight(float width) => ImGui.SetCursorPosX(MathF.Max(ImGui.GetCursorPosX(), InvitationRightEdge() - width));

    private void DrawNearbyTab()
    {
        if (!_configService.Current.EnableAutoDetectDiscovery)
        {
            // Activer la détection fait plus que basculer un réglage (notifications, suppression, demandes
            // d'appairage) : le bouton mène donc à la page de réglages plutôt que de dupliquer cette logique.
            if (_uiSharedService.DrawEmptyState(FontAwesomeIcon.BroadcastTower,
                    Loc.Get("EmptyState.Nearby.Disabled.Title"), Loc.Get("EmptyState.Nearby.Disabled.Hint"),
                    Loc.Get("EmptyState.Nearby.Disabled.Button"), FontAwesomeIcon.Cog))
                Mediator.Publish(new OpenAutoDetectSettingsMessage());
            return;
        }

        // Réciprocité : masqué (AFK ou hors JDR selon les réglages), on ne voit personne non plus.
        if (_discoveryService.IsHidden)
        {
            bool hiddenByAfk = _discoveryService.Visibility == NearbyVisibility.HiddenAfk;
            string hiddenTitle = hiddenByAfk ? Loc.Get("EmptyState.Nearby.HiddenAfk.Title") : Loc.Get("EmptyState.Nearby.HiddenNotRoleplaying.Title");
            string hiddenHint = hiddenByAfk ? Loc.Get("EmptyState.Nearby.HiddenAfk.Hint") : Loc.Get("EmptyState.Nearby.HiddenNotRoleplaying.Hint");
            if (_uiSharedService.DrawEmptyState(FontAwesomeIcon.EyeSlash, hiddenTitle, hiddenHint,
                    Loc.Get("EmptyState.Nearby.Disabled.Button"), FontAwesomeIcon.Cog))
                Mediator.Publish(new OpenAutoDetectSettingsMessage());
            return;
        }

        var sourceEntries = _entries.Count > 0 ? _entries : _discoveryService.SnapshotEntries();
        // Build snapshot of pending invites to gray-out buttons
        var pendingInvites = _requestService.GetPendingRequestsSnapshot();
        var pendingUids = new HashSet<string>(pendingInvites.Select(p => p.Uid!).Where(s => !string.IsNullOrEmpty(s)), StringComparer.Ordinal);
        var pendingTokens = new HashSet<string>(pendingInvites.Select(p => p.Token!).Where(s => !string.IsNullOrEmpty(s)), StringComparer.Ordinal);
        var orderedEntries = sourceEntries
            .Where(e => e.IsMatch)
            // Ordre alphabétique plutôt que par distance : la liste est stable et ne laisse pas deviner qui est le plus proche.
            .OrderBy(e => e.DisplayName ?? e.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        if (orderedEntries.Count == 0)
        {
            _uiSharedService.DrawEmptyState(FontAwesomeIcon.MapMarkerAlt,
                Loc.Get("EmptyState.Nearby.Empty.Title"), Loc.Get("EmptyState.Nearby.Empty.Hint"));
            return;
        }

        ImGuiHelpers.ScaledDummy(4);

        var cards = orderedEntries.Select((entry, index) => (Entry: entry, Index: index)).ToList();
        UiSharedService.DrawCardGrid(cards, (card, min, size, zoom) =>
        {
            bool alreadyInvited = (!string.IsNullOrEmpty(card.Entry.Uid) && pendingUids.Contains(card.Entry.Uid))
                                  || (!string.IsNullOrEmpty(card.Entry.Token) && pendingTokens.Contains(card.Entry.Token));
            DrawNearbyCard(card.Entry, card.Index, alreadyInvited, min, size, zoom);
        }, minCardWidth: 320f);
    }

    private static (string Text, string Reason, Vector4 Color)? GetNearbyStatus(NearbyEntry entry, bool alreadyPaired, bool alreadyInvited)
    {
        int maxDist = UmbraConfig.AutoDetectFixedMaxDistanceMeters;
        if (alreadyPaired)
            return (Loc.Get("AutoDetectUi.Nearby.Status.Paired"), Loc.Get("AutoDetectUi.Nearby.Reason.Paired"), UiSharedService.ThemeOnline);
        if (alreadyInvited)
            return (Loc.Get("AutoDetectUi.Nearby.Status.Invited"), Loc.Get("AutoDetectUi.Nearby.Reason.AlreadyInvited"), UiSharedService.ThemeTextAccent);
        if (!float.IsNaN(entry.Distance) && entry.Distance > maxDist)
            return (string.Format(CultureInfo.CurrentCulture, Loc.Get("AutoDetectUi.Nearby.Status.OutOfRange"), maxDist),
                string.Format(CultureInfo.CurrentCulture, Loc.Get("AutoDetectUi.Nearby.Reason.OutOfRange"), maxDist), ImGuiColors.DalamudGrey);
        if (!entry.AcceptPairRequests)
            return (Loc.Get("AutoDetectUi.Nearby.Status.InvitesDisabled"), Loc.Get("AutoDetectUi.Nearby.Reason.InvitesDisabled"), ImGuiColors.DalamudGrey);
        if (string.IsNullOrEmpty(entry.Token))
            return (Loc.Get("AutoDetectUi.Nearby.Status.Unavailable"), Loc.Get("AutoDetectUi.Nearby.Reason.Unavailable"), ImGuiColors.DalamudGrey);
        return null;
    }

    private void DrawNearbyCard(NearbyEntry entry, int index, bool alreadyInvited, Vector2 min, Vector2 size, float zoom)
    {
        // Plafond de requêtes de fiches : en zone dense, ne pas déclencher des dizaines de requêtes d'un coup.
        var profile = index < MaxNearbyProfileCards ? GetNearbyProfile(entry) : null;
        var max = min + size;
        if (!ImGui.IsRectVisible(min, max)) return;

        using var id = ImRaii.PushId($"nearby-{index}");
        using var fontZoom = UiSharedService.PushListZoom(zoom);
        float scale = ImGuiHelpers.GlobalScale;
        float pad = 8f * zoom * scale;
        var status = GetNearbyStatus(entry, IsAlreadyPairedByUidOrAlias(entry), alreadyInvited);

        string displayName = entry.DisplayName ?? entry.Name;
        var rpName = profile == null ? string.Empty : $"{profile.RpFirstName} {profile.RpLastName}".Trim();
        bool hasRp = rpName.Length > 0;
        string name = UiSharedService.SanitizeOneLine(hasRp ? rpName : displayName);
        Vector4? nameColor = hasRp && _configService.Current.UseRpNameColors && UiSharedService.TryHexToVector4(profile!.RpNameColor, out var chosen) ? chosen : null;

        Vector4? tint = null;
        if (profile != null && UiSharedService.TryHexToVector4(profile.CardStyle.Value.AccentColor, out var accent)) tint = accent;
        tint ??= nameColor;

        ImGui.SetCursorScreenPos(min);
        ImGui.Dummy(size);
        UiSharedService.DrawListCardBackground("hover", min, max, _configService.Current.TintCardsWithProfileColor ? tint : null);

        float portraitSize = size.Y - pad * 2f;
        var portrait = profile == null ? null : _uiSharedService.ProfileTextures.GetTexture(profile.RpImageData);
        _uiSharedService.DrawCardIcon(portrait, tint ?? UiSharedService.AccentColor, min + new Vector2(pad), portraitSize, initials: UiSharedService.GetInitials(name));

        // Sous le nom RP : le titre, ou à défaut le pseudo, pour toujours savoir qui est la personne.
        string subtitle = string.Empty;
        string details = string.Empty;
        if (hasRp)
        {
            subtitle = UiSharedService.SanitizeOneLine(string.IsNullOrWhiteSpace(profile!.RpTitle) ? displayName : profile.RpTitle);
            var pronouns = profile.RpCustomFields?.FirstOrDefault(f =>
                f.Name.Contains("pronom", StringComparison.OrdinalIgnoreCase)
                || f.Name.Contains("pronoun", StringComparison.OrdinalIgnoreCase))?.Value;
            details = UiSharedService.SanitizeOneLine(string.Join(" · ", new[]
            {
                profile.RpRace, profile.RpEthnicity, profile.RpAge, pronouns, profile.RpOccupation,
                string.IsNullOrWhiteSpace(profile.RpAffiliation) ? null : $"<{profile.RpAffiliation}>",
            }.Where(v => !string.IsNullOrWhiteSpace(v))));
        }

        var inviteLabel = Loc.Get("AutoDetectUi.Nearby.InviteButton");
        float actionWidth = status == null ? CapsuleButton.MeasureWidth(inviteLabel) + pad : 0f;
        float textX = min.X + pad * 2f + portraitSize;
        float textWidth = MathF.Max(40f * scale, max.X - pad - actionWidth - textX);
        float lineHeight = ImGui.GetTextLineHeight();
        float lineGap = 2f * zoom * scale;
        int lines = 1 + (subtitle.Length > 0 || status != null ? 1 : 0) + (details.Length > 0 ? 1 : 0);
        var position = new Vector2(textX, min.Y + (size.Y - lineHeight * lines - lineGap * (lines - 1)) / 2f);

        UiSharedService.DrawCardText(position, textWidth, name, nameColor ?? UiSharedService.ThemeNavTextActive);
        position.Y += lineHeight + lineGap;
        if (status is { } state)
        {
            UiSharedService.DrawCardTextRuns(position, textWidth,
                [(state.Text, state.Color), (subtitle.Length > 0 ? $" · {subtitle}" : string.Empty, ImGuiColors.DalamudGrey)]);
            if (ImGui.IsMouseHoveringRect(position, position + new Vector2(textWidth, lineHeight)))
                UiSharedService.AttachToolTip(subtitle.Length > 0 ? $"{state.Reason}\n{subtitle}" : state.Reason);
        }
        else if (subtitle.Length > 0)
        {
            UiSharedService.DrawCardText(position, textWidth, subtitle, ImGuiColors.DalamudGrey);
        }

        if (details.Length > 0)
            UiSharedService.DrawCardText(position + new Vector2(0f, lineHeight + lineGap), textWidth, details, ImGuiColors.DalamudGrey3);

        if (status != null) return;
        ImGui.SetCursorScreenPos(new Vector2(max.X - actionWidth, min.Y + (size.Y - ImGui.GetFrameHeight()) / 2f));
        if (CapsuleButton.DrawInline(inviteLabel))
            _ = _requestService.SendRequestAsync(entry.Token!, entry.Uid, entry.DisplayName);
        UiSharedService.AttachToolTip(Loc.Get("AutoDetectUi.Nearby.InviteTooltip"));
    }

    private UmbraProfileData? GetNearbyProfile(UmbraSync.Services.Mediator.NearbyEntry entry)
    {
        if (string.IsNullOrEmpty(entry.Uid) || string.IsNullOrEmpty(entry.Name)) return null;
        return _profileManager.GetUmbraProfile(new API.Data.UserData(entry.Uid), entry.Name, entry.WorldId);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var pending in _syncshellIconTasks.Values)
                pending.Task.DisposeResultWhenCompleted();
            _syncshellIconTasks.Clear();
        }

        base.Dispose(disposing);
    }

    private async Task JoinSyncshellAsync(SyncshellDiscoveryEntryDto entry)
    {
        if (!_syncshellJoinInFlight.Add(entry.GID))
        {
            return;
        }

        try
        {
            var joined = await _syncshellDiscoveryService.JoinAsync(entry.GID, CancellationToken.None).ConfigureAwait(false);
            if (joined)
            {
                Mediator.Publish(new NotificationMessage(Loc.Get("AutoDetectUi.Syncshell.NotificationTitle"), string.Format(CultureInfo.CurrentCulture, Loc.Get("AutoDetectUi.Syncshell.Joined"), entry.Alias ?? entry.GID), NotificationType.Success, TimeSpan.FromSeconds(5)));
                await _syncshellDiscoveryService.RefreshAsync(CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                _syncshellLastError = string.Format(CultureInfo.CurrentCulture, Loc.Get("AutoDetectUi.Syncshell.JoinFailed"), entry.Alias ?? entry.GID);
                Mediator.Publish(new NotificationMessage(Loc.Get("AutoDetectUi.Syncshell.NotificationTitle"), _syncshellLastError, NotificationType.Warning, TimeSpan.FromSeconds(5)));
                _notificationTracker.Upsert(NotificationEntry.SyncshellJoinFailed(entry.Alias ?? entry.GID));
            }
        }
        catch (Exception ex)
        {
            _syncshellLastError = string.Format(CultureInfo.CurrentCulture, Loc.Get("AutoDetectUi.Syncshell.JoinError"), ex.Message);
            Mediator.Publish(new NotificationMessage(Loc.Get("AutoDetectUi.Syncshell.NotificationTitle"), _syncshellLastError, NotificationType.Error, TimeSpan.FromSeconds(5)));
            _notificationTracker.Upsert(NotificationEntry.SyncshellJoinFailed(entry.Alias ?? entry.GID));
        }
        finally
        {
            _syncshellJoinInFlight.Remove(entry.GID);
        }
    }

    private void DrawSyncshellTab()
    {
        if (!_syncshellInitialized)
        {
            _syncshellInitialized = true;
            _ = _syncshellDiscoveryService.RefreshAsync(CancellationToken.None);
        }

        bool isRefreshing = _syncshellDiscoveryService.IsRefreshing;
        var serviceError = _syncshellDiscoveryService.LastError;

        // Barre unique : actualiser, recherche sur toute la largeur restante, filtre NSFW calé à droite.
        var style = ImGui.GetStyle();
        if (_uiSharedService.IconButton(isRefreshing ? FontAwesomeIcon.Spinner : FontAwesomeIcon.SyncAlt) && !isRefreshing)
        {
            _ = _syncshellDiscoveryService.RefreshAsync(CancellationToken.None);
        }
        UiSharedService.AttachToolTip(Loc.Get(isRefreshing ? "AutoDetectUi.Syncshell.Refreshing" : "AutoDetectUi.Syncshell.RefreshTooltip"));

        string nsfwLabel = Loc.Get("AutoDetectUi.ShowNSFW");
        float toggleWidth = ToggleSwitch.MeasureWidth(nsfwLabel);
        ImGui.SameLine();
        float searchAvail = ImGui.GetContentRegionAvail().X;
        float searchInline = searchAvail - toggleWidth - style.ItemSpacing.X * 2f;
        bool toggleInline = searchInline >= 160f * ImGuiHelpers.GlobalScale;
        ImGui.SetNextItemWidth(toggleInline ? searchInline : searchAvail);
        ImGui.InputTextWithHint("##syncshellSearch", Loc.Get("AutoDetectUi.Syncshell.Search"), ref _syncshellSearch, 64);
        if (toggleInline)
        {
            ImGui.SameLine(0, style.ItemSpacing.X * 2f);
        }
        ToggleSwitch.Draw(nsfwLabel, ref _showNsfwSyncshells);

        ImGuiHelpers.ScaledDummy(4);
        UiSharedService.DrawNotice(Loc.Get("AutoDetectUi.Syncshell.Description"), ImGuiColors.DalamudYellow, FontAwesomeIcon.ShieldAlt);

        if (!string.IsNullOrEmpty(serviceError))
        {
            UiSharedService.ColorTextWrapped(serviceError, ImGuiColors.DalamudRed);
        }
        else if (!string.IsNullOrEmpty(_syncshellLastError))
        {
            UiSharedService.ColorTextWrapped(_syncshellLastError!, ImGuiColors.DalamudOrange);
        }

        var entries = _syncshellEntries.Count > 0 ? _syncshellEntries : _syncshellDiscoveryService.Entries.ToList();

        var filteredEntries = entries
            .Where(e => _showNsfwSyncshells || !e.IsNsfw)
            .Where(e => MatchesSyncshellSearch(e, _syncshellSearch))
            .OrderBy(e => e.Alias ?? e.GID, StringComparer.OrdinalIgnoreCase)
            .ToList();

        ImGuiHelpers.ScaledDummy(4);

        if (filteredEntries.Count == 0)
        {
            _uiSharedService.DrawEmptyState(FontAwesomeIcon.Search,
                Loc.Get("EmptyState.SyncFinder.Title"), Loc.Get("AutoDetectUi.Syncshell.Empty"));
            return;
        }

        UiSharedService.DrawCardGrid(filteredEntries, DrawSyncshellCard, minCardWidth: 340f, SyncshellCardExtraHeight);
    }

    private static string SyncshellOwner(SyncshellDiscoveryEntryDto entry)
        => string.IsNullOrEmpty(entry.OwnerAlias) ? entry.OwnerUID : entry.OwnerAlias;

    private static bool MatchesSyncshellSearch(SyncshellDiscoveryEntryDto entry, string search)
    {
        if (string.IsNullOrWhiteSpace(search)) return true;

        return (entry.Alias?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
            || entry.GID.Contains(search, StringComparison.OrdinalIgnoreCase)
            || (entry.OwnerAlias?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
            || (entry.Description?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
            || (entry.Tags?.Any(t => t.Contains(search, StringComparison.OrdinalIgnoreCase)) ?? false);
    }

    private float SyncshellCardExtraHeight(SyncshellDiscoveryEntryDto entry, float cardWidth)
    {
        if (string.IsNullOrWhiteSpace(entry.Description) || !_expandedSyncshellDescriptions.Contains(entry.GID)) return 0f;
        using var fontZoom = UiSharedService.PushListZoom(UiSharedService.GetListZoom());
        float pad = 8f * UiSharedService.GetListZoom() * ImGuiHelpers.GlobalScale;
        return ImGui.CalcTextSize(entry.Description.Trim(), hideTextAfterDoubleHash: false, cardWidth - pad * 2f).Y + pad;
    }

    private void DrawSyncshellCard(SyncshellDiscoveryEntryDto entry, Vector2 min, Vector2 size, float zoom)
    {
        bool alreadyMember = _pairManager.Groups.Keys.Any(g => string.Equals(g.GID, entry.GID, StringComparison.OrdinalIgnoreCase));
        var profile = GetDiscoveryProfile(entry.GID, alreadyMember);
        var max = min + size;
        if (!ImGui.IsRectVisible(min, max)) return;

        using var id = ImRaii.PushId($"syncshell-{entry.GID}");
        using var fontZoom = UiSharedService.PushListZoom(zoom);
        float scale = ImGuiHelpers.GlobalScale;
        float pad = 8f * zoom * scale;
        float headerHeight = UiSharedService.ListCardHeight * zoom * scale;
        bool joining = _syncshellJoinInFlight.Contains(entry.GID);
        string name = UiSharedService.SanitizeOneLine(string.IsNullOrEmpty(entry.Alias) ? entry.GID : entry.Alias);
        string description = entry.Description?.Trim() ?? string.Empty;
        bool expanded = description.Length > 0 && _expandedSyncshellDescriptions.Contains(entry.GID);

        ImGui.SetCursorScreenPos(min);
        if (description.Length > 0)
        {
            if (ImGui.InvisibleButton("##toggleDescription", size) && !_expandedSyncshellDescriptions.Remove(entry.GID))
                _expandedSyncshellDescriptions.Add(entry.GID);
            ImGui.SetItemAllowOverlap();
            UiSharedService.ShowHandOnHover();
        }
        else
        {
            ImGui.Dummy(size);
        }

        // Même couleur que la carte de l'onglet Syncshells : celle du profil, sinon dérivée du GID.
        var tint = GroupPanel.GetSyncshellColor(entry.GID, profile);
        UiSharedService.DrawListCardBackground("hover", min, max, _configService.Current.TintCardsWithProfileColor ? tint : null);
        float iconSize = headerHeight - pad * 2f;
        _uiSharedService.DrawCardIcon(GetSyncshellIcon(entry.GID, profile, entry.IsNsfw), tint, min + new Vector2(pad), iconSize,
            initials: GroupPanel.GetSyncshellInitials(name));

        var joinLabel = Loc.Get("AutoDetectUi.Syncshell.JoinButton");
        bool canJoin = !alreadyMember && !joining;
        float actionWidth = canJoin ? CapsuleButton.MeasureWidth(joinLabel) + pad : 0f;
        float textX = min.X + pad * 2f + iconSize;
        float textWidth = MathF.Max(40f * scale, max.X - pad - actionWidth - textX);
        float lineHeight = ImGui.GetTextLineHeight();
        float lineGap = 2f * zoom * scale;
        var tags = entry.Tags is { Length: > 0 } ? UiSharedService.SanitizeOneLine(string.Join(", ", entry.Tags)) : string.Empty;
        int lines = tags.Length > 0 || description.Length > 0 ? 3 : 2;
        var position = new Vector2(textX, min.Y + (headerHeight - lineHeight * lines - lineGap * (lines - 1)) / 2f);

        float nsfwWidth = 0f;
        if (entry.IsNsfw)
        {
            const string nsfwLabel = "NSFW";
            nsfwWidth = ImGui.CalcTextSize(nsfwLabel).X + 6f * scale;
            ImGui.GetWindowDrawList().AddText(position, ImGui.GetColorU32(ImGuiColors.DalamudRed), nsfwLabel);
        }
        UiSharedService.DrawCardText(position + new Vector2(nsfwWidth, 0f), textWidth - nsfwWidth, name, UiSharedService.ThemeNavTextActive);

        position.Y += lineHeight + lineGap;
        DrawSyncshellCardDetails(entry, position, textWidth, alreadyMember, joining);

        if (lines == 3)
        {
            position.Y += lineHeight + lineGap;
            float chevronWidth = description.Length > 0 ? lineHeight : 0f;
            var preview = expanded ? string.Empty : UiSharedService.SanitizeOneLine(description);
            float x = UiSharedService.DrawCardTextRuns(position, textWidth - chevronWidth,
            [
                (tags, UiSharedService.ThemeTextAccent),
                (tags.Length > 0 && preview.Length > 0 ? $" · {preview}" : preview, ImGuiColors.DalamudGrey3),
            ]);
            if (tags.Length > 0 && ImGui.IsMouseHoveringRect(position, position + new Vector2(textWidth - chevronWidth, lineHeight)))
                UiSharedService.AttachToolTip(tags);
            if (chevronWidth > 0f)
            {
                using var iconFont = ImRaii.PushFont(UiBuilder.IconFont);
                var chevron = (expanded ? FontAwesomeIcon.ChevronUp : FontAwesomeIcon.ChevronDown).ToIconString();
                float fontSize = ImGui.GetFontSize() * 0.7f;
                ImGui.GetWindowDrawList().AddText(ImGui.GetFont(), fontSize,
                    position + new Vector2(x + (x > 0f ? 6f * scale : 0f), (lineHeight - fontSize) / 2f), ImGui.GetColorU32(UiSharedService.ThemeNavText), chevron);
            }
        }

        if (expanded)
            ImGui.GetWindowDrawList().AddText(ImGui.GetFont(), ImGui.GetFontSize(), min + new Vector2(pad, headerHeight),
                ImGui.GetColorU32(ImGuiColors.DalamudGrey), description, size.X - pad * 2f);

        if (!canJoin) return;
        ImGui.SetCursorScreenPos(new Vector2(max.X - actionWidth, min.Y + (headerHeight - ImGui.GetFrameHeight()) / 2f));
        if (CapsuleButton.DrawInline(joinLabel))
        {
            _syncshellLastError = null;
            _ = JoinSyncshellAsync(entry);
        }
    }

    private static void DrawSyncshellCardDetails(SyncshellDiscoveryEntryDto entry, Vector2 position, float maxWidth, bool alreadyMember, bool joining)
    {
        var grey = ImGuiColors.DalamudGrey;
        var parts = new List<(string Text, Vector4 Color)>(4);
        if (alreadyMember) parts.Add((Loc.Get("AutoDetectUi.Syncshell.Status.Member"), UiSharedService.ThemeOnline));
        else if (joining) parts.Add((Loc.Get("AutoDetectUi.Syncshell.Status.Joining"), UiSharedService.ThemeTextAccent));
        if (parts.Count > 0) parts.Add((" · ", grey));

        var members = entry.MaxUserCount > 0
            ? string.Format(CultureInfo.CurrentCulture, Loc.Get("Syncshell.Cards.DetailsMembers"), entry.MemberCount, entry.MaxUserCount)
            : entry.MemberCount.ToString(CultureInfo.CurrentCulture);
        parts.Add((members, entry.MaxUserCount > 0 && entry.MemberCount >= entry.MaxUserCount * 0.9f ? ImGuiColors.DalamudOrange : grey));
        parts.Add(($" · {string.Format(CultureInfo.CurrentCulture, Loc.Get("Establishment.Directory.ByOwner"), SyncshellOwner(entry))}", grey));
        UiSharedService.DrawCardTextRuns(position, maxWidth, parts);
        if (ImGui.IsMouseHoveringRect(position, position + new Vector2(maxWidth, ImGui.GetTextLineHeight())))
            UiSharedService.AttachToolTip($"{Loc.Get("AutoDetectUi.Syncshell.Table.Members")} : {members}\n{Loc.Get("AutoDetectUi.Syncshell.Table.Owner")} : {SyncshellOwner(entry)}");
    }

    private GroupProfileDto? GetDiscoveryProfile(string gid, bool alreadyMember)
    {
        var live = _profileManager.GetGroupProfile(gid);
        if (live != null) return live;
        if (_discoveryProfiles.TryGetValue(gid, out var fetched) && fetched != null) return fetched;

        if ((_discoveryProfileFetch?.IsCompleted ?? true)
            && DateTime.UtcNow - _lastDiscoveryProfileFetchUtc >= TimeSpan.FromMilliseconds(400)
            && _discoveryProfileRequests.TryAdd(gid, 0))
        {
            _lastDiscoveryProfileFetchUtc = DateTime.UtcNow;
            _discoveryProfileFetch = FetchDiscoveryProfileAsync(gid, alreadyMember);
        }

        return alreadyMember ? _profileManager.GetCachedGroupProfile(gid) : null;
    }

    private async Task FetchDiscoveryProfileAsync(string gid, bool alreadyMember)
    {
        try
        {
            var profile = await _apiController.GroupGetProfile(new GroupDto(new GroupData(gid))).ConfigureAwait(false);
            if (profile != null && alreadyMember)
                _profileManager.SetGroupProfile(gid, profile);
            else
                _discoveryProfiles[gid] = profile;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Profil de syncshell indisponible pour {gid}", gid);
        }
    }

    private IDalamudTextureWrap? GetSyncshellIcon(string gid, GroupProfileDto? profile, bool listedNsfw)
    {
        // Une syncshell NSFW n'affiche pas son image tant que l'utilisateur n'a pas choisi de les voir.
        bool hideNsfw = (listedNsfw || profile?.IsNsfw == true) && !_configService.Current.ProfilesAllowNsfw;
        string? source = profile is { IsDisabled: false } && !hideNsfw ? profile.ProfileImageBase64 : null;

        if (string.IsNullOrEmpty(source))
        {
            if (_syncshellIconTasks.Remove(gid, out var stale))
                stale.Task.DisposeResultWhenCompleted();
            return null;
        }

        if (_syncshellIconTasks.TryGetValue(gid, out var entry) && string.Equals(entry.Source, source, StringComparison.Ordinal))
            return entry.Task.IsCompletedSuccessfully ? entry.Task.Result : null;

        if (entry.Task != null)
            entry.Task.DisposeResultWhenCompleted();
        _syncshellIconTasks[gid] = (source, LoadSyncshellIconAsync(source));
        return null;
    }

    private async Task<IDalamudTextureWrap?> LoadSyncshellIconAsync(string imageBase64)
    {
        try
        {
            return await _uiSharedService.LoadImageAsync(Convert.FromBase64String(imageBase64)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Image de syncshell illisible");
            return null;
        }
    }

    private void OnDiscoveryUpdated(UmbraSync.Services.Mediator.DiscoveryListUpdated msg)
    {
        _entries = msg.Entries;
    }

    private void OnSyncshellDiscoveryUpdated(SyncshellDiscoveryUpdated msg)
    {
        _syncshellEntries = msg.Entries;
    }

    private bool IsAlreadyPairedByUidOrAlias(UmbraSync.Services.Mediator.NearbyEntry e)
    {
        try
        {
            // 1) Match by UID when available (authoritative)
            if (!string.IsNullOrEmpty(e.Uid))
            {
                foreach (var p in _pairManager.DirectPairs)
                {
                    if (string.Equals(p.UserData.UID, e.Uid, StringComparison.Ordinal))
                        return true;
                }
            }
            var key = NormalizeKey(e.DisplayName ?? e.Name);
            if (string.IsNullOrEmpty(key)) return false;
            foreach (var p in _pairManager.DirectPairs)
            {
                if (string.Equals(NormalizeKey(p.UserData.AliasOrUID), key, StringComparison.Ordinal))
                    return true;
                if (!string.IsNullOrEmpty(p.UserData.Alias) &&
                    string.Equals(NormalizeKey(p.UserData.Alias), key, StringComparison.Ordinal))
                    return true;
            }
        }
        catch
        {
            // ignore matching errors and treat as not paired
        }
        return false;
    }

    private static string NormalizeKey(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var formD = input.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(formD.Length);
        foreach (var ch in formD)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat != UnicodeCategory.NonSpacingMark)
                sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    private void TriggerAccept(string uid)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await _pendingService.AcceptOrReportAsync(uid).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to accept a pair request");
            }
        });
    }

    private static string FormatDuration(TimeSpan span)
    {
        if (span.TotalMinutes >= 1)
        {
            var minutes = Math.Max(1, (int)Math.Round(span.TotalMinutes));
            return minutes == 1 ? Loc.Get("AutoDetectUi.Duration.Minute.Single") : string.Format(CultureInfo.CurrentCulture, Loc.Get("AutoDetectUi.Duration.Minute.Plural"), minutes);
        }

        var seconds = Math.Max(1, (int)Math.Round(span.TotalSeconds));
        return seconds == 1 ? Loc.Get("AutoDetectUi.Duration.Second.Single") : string.Format(CultureInfo.CurrentCulture, Loc.Get("AutoDetectUi.Duration.Second.Plural"), seconds);
    }
}