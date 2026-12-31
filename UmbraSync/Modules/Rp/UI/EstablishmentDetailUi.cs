using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Microsoft.Extensions.Logging;
using System.Numerics;
using UmbraSync.API.Dto.Establishment;
using UmbraSync.API.Dto.User;
using UmbraSync.MareConfiguration;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.PlayerData.Pairs;
using UmbraSync.Localization;
using UmbraSync.Modules.Rp.Services;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.UI;
using UmbraSync.UI.Components;

namespace UmbraSync.Modules.Rp.UI;

internal partial class EstablishmentDetailUi : WindowMediatorSubscriberBase
{
    private readonly ApiController _apiController;
    private readonly EstablishmentConfigService _configService;
    private readonly UiSharedService _uiSharedService;
    private readonly PairManager _pairManager;
    private readonly FileDialogManager _fileDialogManager;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly UmbraProfileManager _umbraProfileManager;

    private EstablishmentDto? _establishment;
    private Guid _currentId;
    private bool _isLoading;
    private bool _isEditing;
    private int _activeTab;
    private Vector4? _logoTint;

    // Edit fields
    private string _editName = string.Empty;
    private string _editDescription = string.Empty;
    private int _editCategory;
    private string _editSchedule = string.Empty;
    private string _editFactionTag = string.Empty;
    private bool _editIsPublic = true;
    private int? _editManagerRpProfileId;
    private bool _editShowManagerOnProfile = true;
    private int _editHousingType; // 0=Maison, 1=Appartement
    private bool _editLocationDirty;
    private int _editDistrictIndex;
    private int _editWard = 1;
    private int _editPlot = 1;
    private int _editRoomNumber = 1;
    private bool _editIsSubdivision;
    private ulong? _editServerId;

    private static readonly (string NameFr, string NameEn, uint TerritoryId)[] ResidentialDistricts =
    [
        ("Brumée", "Mist", 339),
        ("Lavandière", "The Lavender Beds", 340),
        ("La Coupe", "The Goblet", 341),
        ("Shirogane", "Shirogane", 641),
        ("Empyrée", "Empyreum", 979),
    ];
    private static readonly string[] DistrictNames = ResidentialDistricts.Select(d => d.NameFr).ToArray();
    private static string[] HousingTypeNames => [Loc.Get("Establishment.Location.House"), Loc.Get("Establishment.Location.Apartment")];

    private static int ResolveDistrictIndex(uint territoryId)
    {
        for (int i = 0; i < ResidentialDistricts.Length; i++)
            if (ResidentialDistricts[i].TerritoryId == territoryId) return i;
        return 0;
    }

    // Manager profile cache
    private IDalamudTextureWrap? _managerProfileTexture;
    private int? _lastManagerRpProfileId;

    // Own RP profiles for combo
    private List<RpProfileSummaryDto>? _ownRpProfiles;
    private bool _ownRpProfilesLoading;

    // Event creation
    private string _newEventTitle = string.Empty;
    private string _newEventDescription = string.Empty;
    private int _newEventDay = DateTime.Now.Day;
    private int _newEventMonth = DateTime.Now.Month;
    private int _newEventYear = DateTime.Now.Year;
    private int _newEventHour = 21;
    private int _newEventMinute;
    private bool _newEventHasEndTime;
    private int _newEventEndHour = 23;
    private int _newEventEndMinute;
    private int _newEventRecurrence; // 0=Unique, 1=Quotidien, 2=Hebdomadaire, 3=Mensuel, 4=Bihebdomadaire, 5=Bimestriel, 6=Trimestriel, 7=Annuel

    // SyncSlot binding
    private string _syncSlotGid = string.Empty;

    // Images (view + edit)
    private IDalamudTextureWrap? _logoTexture;
    private IDalamudTextureWrap? _bannerTexture;
    private DateTime _addressCopiedAt = DateTime.MinValue;
    private float? _fitHeight;
    private bool _fitCapped;
    private Vector2 _lastWindowSize;
    private byte[] _editLogoBytes = [];
    private byte[] _editBannerBytes = [];
    private IDalamudTextureWrap? _editLogoTexture;
    private IDalamudTextureWrap? _editBannerTexture;
    private string? _imageMessage;

    // Eligible groups cache (owned + has SyncSlot)
    private List<(string Gid, string Display)> _eligibleGroups = [];
    private bool _eligibleGroupsLoading;
    private bool _eligibleGroupsLoaded;

    private static string[] CategoryNames =>
    [
        Loc.Get("Establishment.Category.Tavern"), Loc.Get("Establishment.Category.Shop"),
        Loc.Get("Establishment.Category.Temple"), Loc.Get("Establishment.Category.Academy"),
        Loc.Get("Establishment.Category.Guild"), Loc.Get("Establishment.Category.Residence"),
        Loc.Get("Establishment.Category.Workshop"), Loc.Get("Establishment.Category.Other")
    ];

    private static readonly FontAwesomeIcon[] CategoryIcons =
    [
        FontAwesomeIcon.Beer, FontAwesomeIcon.ShoppingBag, FontAwesomeIcon.Church, FontAwesomeIcon.GraduationCap,
        FontAwesomeIcon.Shield, FontAwesomeIcon.Home, FontAwesomeIcon.Hammer, FontAwesomeIcon.EllipsisH
    ];

    public EstablishmentDetailUi(ILogger<EstablishmentDetailUi> logger, MareMediator mediator,
        ApiController apiController, EstablishmentConfigService configService,
        UiSharedService uiSharedService, PairManager pairManager,
        FileDialogManager fileDialogManager, DalamudUtilService dalamudUtil, UmbraProfileManager umbraProfileManager,
        PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, Loc.Get("Establishment.Detail.Title") + "###EstablishmentDetail", performanceCollectorService)
    {
        _apiController = apiController;
        _configService = configService;
        _uiSharedService = uiSharedService;
        _pairManager = pairManager;
        _fileDialogManager = fileDialogManager;
        _dalamudUtil = dalamudUtil;
        _umbraProfileManager = umbraProfileManager;

        SizeConstraints = new()
        {
            MinimumSize = new(520, 450),
            MaximumSize = new(800, 2000)
        };

        Mediator.Subscribe<OpenEstablishmentDetailMessage>(this, msg =>
        {
            _currentId = msg.EstablishmentId;
            _isEditing = false;
            _activeTab = 0;
            _eligibleGroupsLoaded = false;
            _eligibleGroups = [];
            _myAffiliations = [];
            _establishmentAffiliations = [];
            _affiliationStatus = null;
            IsOpen = true;
            _ = LoadEstablishment();
        });
        Mediator.Subscribe<EstablishmentAffiliationRequestedMessage>(this, msg => RefreshAffiliationsFor(msg.Affiliation.EstablishmentId));
        Mediator.Subscribe<EstablishmentAffiliationRespondedMessage>(this, msg => RefreshAffiliationsFor(msg.Affiliation.EstablishmentId));
    }

    // La hauteur suit le contenu : mesurée en fin de frame, appliquée au début de la suivante,
    // bornée par l'écran au-delà duquel la barre de défilement reprend le relais.
    // Tant que tout tient, la barre est coupée : sinon son apparition rétrécit le texte, qui
    // s'allonge, agrandit la fenêtre, fait disparaître la barre… et la fenêtre tremble.
    public override void PreDraw()
    {
        base.PreDraw();
        if (_fitHeight is not { } height) return;

        if (_fitCapped)
            Flags &= ~ImGuiWindowFlags.NoScrollbar;
        else
            Flags |= ImGuiWindowFlags.NoScrollbar;

        float delta = height - _lastWindowSize.Y;
        // Agrandir tout de suite, ne réduire qu'au-delà d'un seuil pour absorber les arrondis.
        if (delta > 1f || delta < -6f * ImGuiHelpers.GlobalScale)
            ImGui.SetNextWindowSize(new Vector2(_lastWindowSize.X, height));
    }

    protected override void DrawInternal()
    {
        DrawContent();

        var style = ImGui.GetStyle();
        float needed = ImGui.GetCursorPosY() + style.WindowPadding.Y;
        float minHeight = 450f * ImGuiHelpers.GlobalScale;
        float maxHeight = MathF.Max(minHeight, ImGui.GetMainViewport().WorkSize.Y * 0.85f);
        _lastWindowSize = ImGui.GetWindowSize();
        // Hystérésis : la barre retire de la largeur au texte, qui s'allonge d'autant.
        _fitCapped = _fitCapped
            ? needed > maxHeight - 24f * ImGuiHelpers.GlobalScale
            : needed > maxHeight;
        _fitHeight = Math.Clamp(needed + 2f * ImGuiHelpers.GlobalScale, minHeight, maxHeight);
    }

    private void DrawContent()
    {
        if (_isLoading)
        {
            ImGui.TextDisabled(Loc.Get("Establishment.Detail.Loading"));
            return;
        }

        if (_establishment == null)
        {
            UiSharedService.ColorTextWrapped(Loc.Get("Establishment.Detail.NotFound"), ImGuiColors.DalamudRed);
            return;
        }

        var isOwner = string.Equals(_establishment.OwnerUID, _apiController.UID, StringComparison.Ordinal);

        DrawHeader(isOwner);
        ImGuiHelpers.ScaledDummy(2f);

        var tabs = new List<(string Label, FontAwesomeIcon Icon, Action Draw)>(6)
        {
            (Loc.Get("Establishment.Detail.Tab.Info"), FontAwesomeIcon.InfoCircle, _isEditing && isOwner ? DrawEditMode : DrawViewMode),
            ($"{Loc.Get("Establishment.Detail.Tab.Events")} ({_establishment.Events.Count})", FontAwesomeIcon.CalendarAlt, () => DrawEventsTab(isOwner)),
            (Loc.Get("Establishment.Affiliation.Tab"), FontAwesomeIcon.Handshake, () => DrawAffiliationTab(isOwner)),
        };
        if (isOwner)
        {
            tabs.Add((MembersTabLabel(), FontAwesomeIcon.Users, DrawMembersTab));
            tabs.Add((Loc.Get("Establishment.Detail.Tab.Images"), FontAwesomeIcon.Image, DrawImagesTab));
            tabs.Add((Loc.Get("Establishment.Detail.Tab.Sync"), FontAwesomeIcon.Link, DrawSyncSlotTab));
        }

        _activeTab = Math.Clamp(_activeTab, 0, tabs.Count - 1);
        UnderlineTabs.Draw("detailTabs", tabs.Select(tab => tab.Label).ToArray(), tabs.Select(tab => tab.Icon).ToArray(), ref _activeTab);
        ImGuiHelpers.ScaledDummy(4f);
        using var tabId = ImRaii.PushId(_activeTab);
        tabs[_activeTab].Draw();
    }

    private void DrawHeader(bool isOwner)
    {
        var establishment = _establishment!;
        int category = establishment.Category;
        bool knownCategory = category >= 0 && category < CategoryIcons.Length;
        var color = _logoTint ?? CompactUi.GetAnnuaireCategoryColor(category);

        float scale = ImGuiHelpers.GlobalScale;
        float pad = 10f * scale;
        float lineGap = 2f * scale;
        float lineHeight = ImGui.GetTextLineHeight();
        float buttonSize = 26f * scale;
        float nameHeight;
        using (_uiSharedService.UidFont.Push())
            nameHeight = ImGui.GetTextLineHeight();
        float textHeight = nameHeight + (lineHeight + lineGap) * 2f;
        float logoSize = MathF.Max(56f * scale, textHeight);
        var min = ImGui.GetCursorScreenPos();
        var size = new Vector2(ImGui.GetContentRegionAvail().X, logoSize + pad * 2f);
        var max = min + size;
        float rounding = UiSharedService.RadiusCard * scale;

        ImGui.Dummy(size);
        ImGui.GetWindowDrawList().AddRectFilled(min, max, ImGui.GetColorU32(UiSharedService.ThemeListCard), rounding);
        if (_uiSharedService.ConfigService.Current.TintCardsWithProfileColor)
            UiSharedService.DrawCardTint(color, min, max, rounding, ImDrawFlags.RoundCornersAll, dimmed: false, hover: 0f);
        _uiSharedService.DrawCardIcon(_logoTexture, color, min + new Vector2(pad), logoSize, knownCategory ? CategoryIcons[category] : FontAwesomeIcon.QuestionCircle);

        int buttons = isOwner ? 3 : 1;
        float buttonsX = max.X - pad - buttons * buttonSize - (buttons - 1) * 4f * scale;
        var position = new Vector2(min.X + pad * 2f + logoSize, min.Y + (size.Y - textHeight) / 2f);
        float nameWidth = MathF.Max(40f * scale, buttonsX - pad - position.X);
        float textWidth = MathF.Max(40f * scale, max.X - pad - position.X);
        var name = UiSharedService.SanitizeOneLine(establishment.Name);
        string shownName;
        using (_uiSharedService.UidFont.Push())
        {
            shownName = UiSharedService.TruncateToWidth(name, nameWidth);
            ImGui.GetWindowDrawList().AddText(position, ImGui.GetColorU32(UiSharedService.ThemeNavTextActive), shownName);
        }
        if (!string.Equals(shownName, name, StringComparison.Ordinal) && ImGui.IsMouseHoveringRect(position, position + new Vector2(nameWidth, nameHeight)))
            UiSharedService.AttachToolTip(name);

        position.Y += nameHeight + lineGap;
        UiSharedService.DrawCardText(position, nameWidth, knownCategory ? CategoryNames[category] : "?", color);
        position.Y += lineHeight + lineGap;
        UiSharedService.DrawCardText(position, textWidth, Loc.Get("Establishment.Detail.Owner", establishment.OwnerAlias ?? establishment.OwnerUID,
            establishment.UpdatedUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm", Loc.CurrentCulture)), ImGuiColors.DalamudGrey);

        var bookmarks = _configService.Current.BookmarkedEstablishments;
        bool isBookmarked = bookmarks.Contains(establishment.Id);
        var buttonPosition = new Vector2(buttonsX, min.Y + pad);
        if (DrawFlatButton(FontAwesomeIcon.Star, buttonPosition, buttonSize,
                isBookmarked ? ImGuiColors.DalamudYellow : UiSharedService.ThemeNavText with { W = 0.35f },
                Loc.Get(isBookmarked ? "Establishment.Directory.RemoveFavorite" : "Establishment.Directory.AddFavorite")))
        {
            if (!bookmarks.Remove(establishment.Id)) bookmarks.Add(establishment.Id);
            _configService.Save();
        }

        if (isOwner)
        {
            buttonPosition.X += buttonSize + 4f * scale;
            if (DrawFlatButton(_isEditing ? FontAwesomeIcon.Times : FontAwesomeIcon.Pen, buttonPosition, buttonSize, UiSharedService.ThemeNavText,
                    Loc.Get(_isEditing ? "Establishment.Detail.CancelEdit" : "Establishment.Detail.Edit")))
            {
                if (!_isEditing) PopulateEditFields();
                _isEditing = !_isEditing;
                _activeTab = 0;
            }

            buttonPosition.X += buttonSize + 4f * scale;
            if (DrawFlatButton(FontAwesomeIcon.Trash, buttonPosition, buttonSize, UiSharedService.ThemeDestructive, Loc.Get("Establishment.Detail.Delete")))
                ImGui.OpenPopup("##confirmDeleteEstablishment");
            DrawDeleteConfirmation("##confirmDeleteEstablishment", name, () => _ = DeleteEstablishment());
        }

        ImGui.SetCursorScreenPos(new Vector2(min.X, max.Y + ImGui.GetStyle().ItemSpacing.Y));
        ImGui.Dummy(Vector2.Zero);
    }

    private bool DrawFlatButton(FontAwesomeIcon icon, Vector2 position, float size, Vector4 color, string tooltip)
    {
        bool clicked;
        ImGui.SetCursorScreenPos(position);
        using (ImRaii.PushColor(ImGuiCol.Button, UiSharedService.ThemeChildBg))
        using (ImRaii.PushColor(ImGuiCol.Text, color))
        using (ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, UiSharedService.RadiusCard * ImGuiHelpers.GlobalScale))
            clicked = _uiSharedService.IconButtonCentered(icon, size, square: true, hoverFill: UiSharedService.ThemeListButtonHovered);
        UiSharedService.AttachToolTip(tooltip);
        return clicked;
    }

    private static void DrawDeleteConfirmation(string popupId, string name, Action delete)
    {
        using var popup = ImRaii.Popup(popupId);
        if (!popup) return;

        using (ImRaii.TextWrapPos(300f * ImGuiHelpers.GlobalScale))
            ImGui.TextUnformatted(Loc.Get("Establishment.Detail.DeleteConfirm", name));
        ImGuiHelpers.ScaledDummy(4f);
        if (CapsuleButton.DrawInline(Loc.Get("Common.Cancel"))) ImGui.CloseCurrentPopup();
        ImGui.SameLine();
        if (!CapsuleButton.DrawInline(Loc.Get("Establishment.Detail.DeleteConfirm.Yes"), FontAwesomeIcon.Trash, CapsuleButtonRole.Destructive)) return;
        delete();
        ImGui.CloseCurrentPopup();
    }

    private void DrawViewMode()
    {
        var establishment = _establishment!;
        var scale = ImGuiHelpers.GlobalScale;
        ImGuiHelpers.ScaledDummy(2f);

        if (_bannerTexture != null)
        {
            float availWidth = ImGui.GetContentRegionAvail().X;
            float bannerHeight = availWidth * (260f / 840f);
            float bannerRounding = UiSharedService.RadiusCard * scale;
            var dl = ImGui.GetWindowDrawList();
            var bannerMin = ImGui.GetCursorScreenPos();
            var bannerMax = bannerMin + new Vector2(availWidth, bannerHeight);
            dl.AddImageRounded(_bannerTexture.Handle, bannerMin, bannerMax,
                Vector2.Zero, Vector2.One, ImGui.GetColorU32(Vector4.One), bannerRounding);
            dl.AddRect(bannerMin, bannerMax, ImGui.GetColorU32(UiSharedService.ThemeCardBorder), bannerRounding, ImDrawFlags.None, scale);
            ImGui.Dummy(new Vector2(availWidth, bannerHeight));
            ImGuiHelpers.ScaledDummy(4f);
        }

        DrawPracticalInfo(establishment);

        if (establishment.Tags.Length > 0)
        {
            ImGuiHelpers.ScaledDummy(2f);
            DrawTagChips(establishment.Tags);
        }

        if (establishment.ManagerRpProfileId.HasValue)
        {
            DrawSectionTitle(FontAwesomeIcon.UserTie, Loc.Get("Establishment.Detail.Manager"));
            DrawManagerSection();
        }

        if (!string.IsNullOrWhiteSpace(establishment.Description))
        {
            DrawSectionTitle(FontAwesomeIcon.BookOpen, Loc.Get("Establishment.Detail.Section.About"));
            float wrapX = ImGui.GetWindowContentRegionMax().X - UiSharedService.PlainCardPadding.X;
            UiSharedService.DrawPlainCard("##description", () =>
            {
                using (ImRaii.TextWrapPos(wrapX))
                    ImGui.TextUnformatted(establishment.Description);
            });
        }
    }

    private void DrawPracticalInfo(EstablishmentDto establishment)
    {
        var facts = new List<(FontAwesomeIcon Icon, string Label, string Value, bool CopyOnClick)>(5);

        var loc = establishment.Location;
        if (loc != null)
        {
            var address = (EstablishmentLocationType)loc.LocationType == EstablishmentLocationType.Housing
                ? EstablishmentLocationText.FormatHousing(loc, _uiSharedService.WorldData)
                : Loc.Get("Establishment.Detail.Fact.Zone", loc.X, loc.Y, loc.Z, loc.Radius);
            if (!string.IsNullOrEmpty(address))
                facts.Add((FontAwesomeIcon.MapMarkerAlt, Loc.Get("Establishment.Detail.Fact.Address"), address, true));
        }

        if (!string.IsNullOrWhiteSpace(establishment.Schedule))
            facts.Add((FontAwesomeIcon.Clock, Loc.Get("Establishment.Field.Schedule"), establishment.Schedule, false));

        var nextEvent = FormatNextEvent(establishment);
        if (nextEvent != null)
            facts.Add((FontAwesomeIcon.CalendarAlt, Loc.Get("Establishment.Detail.Fact.NextEvent"), nextEvent, false));

        if (!string.IsNullOrWhiteSpace(establishment.FactionTag))
            facts.Add((FontAwesomeIcon.Flag, Loc.Get("Establishment.Detail.Fact.Faction"), establishment.FactionTag, false));

        if (establishment.Languages.Length > 0)
            facts.Add((FontAwesomeIcon.Language, Loc.Get("Establishment.Detail.Fact.Languages"), string.Join(" • ", establishment.Languages), false));

        if (facts.Count == 0) return;

        var scale = ImGuiHelpers.GlobalScale;
        float iconColumn = 22f * scale;
        float labelWidth = 0f;
        foreach (var fact in facts)
            labelWidth = MathF.Max(labelWidth, ImGui.CalcTextSize(fact.Label).X);
        float valueX = iconColumn + labelWidth + 14f * scale;
        float wrapX = ImGui.GetWindowContentRegionMax().X - UiSharedService.PlainCardPadding.X;

        UiSharedService.DrawPlainCard("##practicalInfo", () =>
        {
            foreach (var fact in facts)
            {
                using (ImRaii.PushFont(UiBuilder.IconFont))
                    ImGui.TextColored(UiSharedService.AccentColor, fact.Icon.ToIconString());
                ImGui.SameLine(iconColumn);
                ImGui.TextColored(ImGuiColors.DalamudGrey, fact.Label);
                ImGui.SameLine(valueX);
                using (ImRaii.TextWrapPos(wrapX))
                    ImGui.TextUnformatted(fact.Value);

                if (fact.CopyOnClick && ImGui.IsItemHovered())
                {
                    ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                    bool justCopied = (DateTime.UtcNow - _addressCopiedAt).TotalSeconds < 2;
                    UiSharedService.AttachToolTip(Loc.Get(justCopied ? "Establishment.Detail.AddressCopied" : "Establishment.Detail.CopyAddress"));
                    if (ImGui.IsItemClicked())
                    {
                        ImGui.SetClipboardText(fact.Value);
                        _addressCopiedAt = DateTime.UtcNow;
                    }
                }
            }
        });
    }

    private static string? FormatNextEvent(EstablishmentDto establishment)
    {
        var now = DateTime.UtcNow;
        EstablishmentEventDto? nextEvent = null;
        (DateTime Start, DateTime End) next = default;
        foreach (var evt in establishment.Events)
        {
            if (EstablishmentReminderService.ComputeCurrentOrNextOccurrence(evt, now) is not { } occurrence) continue;
            if (nextEvent == null || occurrence.Start < next.Start)
            {
                nextEvent = evt;
                next = occurrence;
            }
        }
        if (nextEvent == null) return null;

        var title = UiSharedService.SanitizeOneLine(nextEvent.Title);
        if (next.Start <= now)
            return $"{Loc.Get("Establishment.Detail.Fact.HappeningNow")} • {title}";

        var culture = Loc.CurrentCulture;
        var local = next.Start.ToLocalTime();
        var when = $"{local.ToString("dddd d MMMM", culture)}, {local.ToString("t", culture)}";
        when = string.Concat(when[..1].ToUpper(culture), when[1..]);
        return $"{when} • {title}";
    }

    private static void DrawSectionTitle(FontAwesomeIcon icon, string title)
    {
        ImGuiHelpers.ScaledDummy(6f);
        UiSharedService.DrawSectionHeading(icon, title);
    }

    private static void DrawTagChips(IEnumerable<string> tags)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var padding = new Vector2(7f, 2f) * scale;
        float rounding = UiSharedService.RadiusControl * scale;
        float maxX = ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X;
        var dl = ImGui.GetWindowDrawList();
        bool first = true;

        foreach (var raw in tags)
        {
            var tag = UiSharedService.SanitizeOneLine(raw);
            if (string.IsNullOrWhiteSpace(tag)) continue;

            var size = ImGui.CalcTextSize(tag) + padding * 2;
            if (!first)
            {
                ImGui.SameLine(0, 4f * scale);
                if (ImGui.GetCursorScreenPos().X + size.X > maxX)
                    ImGui.NewLine();
            }
            first = false;

            var min = ImGui.GetCursorScreenPos();
            dl.AddRectFilled(min, min + size, ImGui.GetColorU32(UiSharedService.AccentColor with { W = 0.18f }), rounding);
            dl.AddRect(min, min + size, ImGui.GetColorU32(UiSharedService.AccentColor with { W = 0.55f }), rounding, ImDrawFlags.None, scale);
            dl.AddText(min + padding, ImGui.GetColorU32(UiSharedService.ThemeNavTextHovered), tag);
            ImGui.Dummy(size);
        }
    }

    private void DrawManagerSection()
    {
        var establishment = _establishment!;
        var profileId = establishment.ManagerRpProfileId;
        if (profileId != _lastManagerRpProfileId)
        {
            _lastManagerRpProfileId = profileId;
            _managerProfileTexture?.Dispose();
            _managerProfileTexture = null;
            if (establishment.ManagerRpProfilePictureBase64 is { Length: > 0 } picB64)
            {
                try { _managerProfileTexture = _uiSharedService.LoadImage(Convert.FromBase64String(picB64)); }
                catch { /* image invalide : on garde le pictogramme */ }
            }
        }

        var rpName = $"{establishment.ManagerRpFirstName} {establishment.ManagerRpLastName}".Trim();
        var characterName = establishment.ManagerCharacterName;
        if (string.IsNullOrEmpty(rpName))
            rpName = characterName ?? establishment.OwnerAlias ?? establishment.OwnerUID;
        bool showCharacterName = !string.IsNullOrEmpty(characterName)
            && !string.Equals(characterName, rpName, StringComparison.Ordinal);

        // Le profil RP du gérant appartient au propriétaire : la fiche n'est consultable que s'il est en paire.
        var ownerPair = _pairManager.GetPairByUID(establishment.OwnerUID);
        UiSharedService.DrawPlainCard("##manager", () =>
        {
            float scale = ImGuiHelpers.GlobalScale;
            float pictureSize = 44f * scale;
            float rowWidth = UiSharedService.PlainCardRowWidth();
            var origin = ImGui.GetCursorScreenPos();
            ImGui.Dummy(new Vector2(rowWidth, pictureSize));
            _uiSharedService.DrawCardIcon(_managerProfileTexture, UiSharedService.AccentColor, origin, pictureSize, initials: UiSharedService.GetInitials(rpName));

            var label = Loc.Get("Establishment.Detail.ViewRpProfile");
            float buttonWidth = ownerPair == null ? 0f : CapsuleButton.MeasureWidth(label, FontAwesomeIcon.IdCard);
            float lineHeight = ImGui.GetTextLineHeight();
            float lineGap = 2f * scale;
            float textX = origin.X + pictureSize + 10f * scale;
            float textWidth = MathF.Max(40f * scale, origin.X + rowWidth - buttonWidth - 10f * scale - textX);
            float textHeight = showCharacterName ? lineHeight * 2f + lineGap : lineHeight;
            var position = new Vector2(textX, origin.Y + (pictureSize - textHeight) / 2f);
            UiSharedService.DrawCardText(position, textWidth, rpName, UiSharedService.ThemeNavTextActive);
            if (showCharacterName)
                UiSharedService.DrawCardText(position + new Vector2(0f, lineHeight + lineGap), textWidth, characterName!, ImGuiColors.DalamudGrey);

            if (ownerPair == null) return;
            ImGui.SetCursorScreenPos(new Vector2(origin.X + rowWidth - buttonWidth, origin.Y + (pictureSize - ImGui.GetFrameHeight()) / 2f));
            if (CapsuleButton.DrawInline(label, FontAwesomeIcon.IdCard))
            {
                // Le monde n'est connu que si le gérant est le personnage actuellement joué par la paire.
                uint? worldId = string.Equals(ownerPair.PlayerName, characterName, StringComparison.Ordinal) && ownerPair.WorldId != 0
                    ? ownerPair.WorldId : null;
                Mediator.Publish(new ProfileOpenStandaloneMessage(ownerPair, characterName, worldId));
            }
        });
    }

    private async Task LoadOwnRpProfiles()
    {
        if (_ownRpProfilesLoading) return;
        _ownRpProfilesLoading = true;
        try
        {
            _ownRpProfiles = await _apiController.EstablishmentGetOwnRpProfiles().ConfigureAwait(false);
            _logger.LogDebug("Loaded {count} own RP profiles", _ownRpProfiles.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error loading own RP profiles");
            _ownRpProfiles = [];
        }
        finally
        {
            _ownRpProfilesLoading = false;
        }
    }

    private static void DrawFieldLabel(string key) => ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get(key));

    private void DrawEditMode()
    {
        UiSharedService.DrawPlainCard("edit-general", () =>
        {
            float rowWidth = UiSharedService.PlainCardRowWidth();
            float halfWidth = (rowWidth - ImGui.GetStyle().ItemSpacing.X) / 2f;
            UiSharedService.DrawSectionHeading(FontAwesomeIcon.InfoCircle, Loc.Get("Establishment.Section.GeneralInfo"));

            DrawFieldLabel("Establishment.Field.Name");
            ImGui.SetNextItemWidth(rowWidth);
            ImGui.InputText("##editName", ref _editName, 100);

            DrawFieldLabel("Establishment.Field.Description");
            ResizableTextArea.Draw("##editDesc", ref _editDescription, 2000, defaultHeight: 180f, rightInset: UiSharedService.PlainCardPadding.X);

            using (ImRaii.Group())
            {
                DrawFieldLabel("Establishment.Field.Category");
                ImGui.SetNextItemWidth(halfWidth);
                UiSharedService.Combo("##editCategory", ref _editCategory, CategoryNames, CategoryNames.Length);
            }
            ImGui.SameLine();
            using (ImRaii.Group())
            {
                DrawFieldLabel("Establishment.Field.Schedule");
                ImGui.SetNextItemWidth(halfWidth);
                ImGui.InputTextWithHint("##editSchedule", Loc.Get("Establishment.Field.ScheduleHint"), ref _editSchedule, 200);
            }

            DrawFieldLabel("Establishment.Field.Faction");
            ImGui.SetNextItemWidth(halfWidth);
            ImGui.InputTextWithHint("##editFaction", Loc.Get("Establishment.Field.Optional"), ref _editFactionTag, 50);
            ImGuiHelpers.ScaledDummy(2f);
            ToggleSwitch.Draw($"{Loc.Get("Establishment.Field.PublicDirectory")}##edit", ref _editIsPublic);
        });
        ImGuiHelpers.ScaledDummy(4f);

        UiSharedService.DrawPlainCard("edit-location", DrawEditLocation);
        ImGuiHelpers.ScaledDummy(4f);

        UiSharedService.DrawPlainCard("edit-manager", DrawEditManager);
        ImGuiHelpers.ScaledDummy(6f);

        if (DrawTrailingButton(FontAwesomeIcon.Check, Loc.Get("Establishment.Detail.Save"), CapsuleButtonRole.Confirm))
            _ = SaveChanges();
    }

    private void DrawEditLocation()
    {
        float halfWidth = (UiSharedService.PlainCardRowWidth() - ImGui.GetStyle().ItemSpacing.X) / 2f;
        UiSharedService.DrawSectionHeading(FontAwesomeIcon.MapMarkerAlt, Loc.Get("Establishment.Section.Location"));
        if (GroupPanel.DrawSegmented("editHousingType", HousingTypeNames, ref _editHousingType))
            _editLocationDirty = true;

        using (ImRaii.Group())
        {
            DrawFieldLabel("Establishment.Location.District");
            ImGui.SetNextItemWidth(halfWidth);
            if (UiSharedService.Combo("##editDistrict", ref _editDistrictIndex, DistrictNames, DistrictNames.Length))
                _editLocationDirty = true;
        }
        ImGui.SameLine();
        using (ImRaii.Group())
        {
            DrawFieldLabel("Establishment.Location.Ward");
            ImGui.SetNextItemWidth(halfWidth);
            if (ImGui.InputInt("##editWard", ref _editWard, 1, 1))
                _editLocationDirty = true;
            _editWard = Math.Clamp(_editWard, 1, 30);
        }

        if (_editHousingType == 0)
        {
            using (ImRaii.Group())
            {
                DrawFieldLabel("Establishment.Location.Plot");
                ImGui.SetNextItemWidth(halfWidth);
                if (ImGui.InputInt("##editPlot", ref _editPlot, 1, 1))
                    _editLocationDirty = true;
                _editPlot = Math.Clamp(_editPlot, 1, 60);
                if (_editPlot > 30) _editIsSubdivision = true;
            }
            ImGui.SameLine();
            using (ImRaii.Group())
            {
                DrawFieldLabel("Establishment.Location.Annex");
                if (ToggleSwitch.Draw("##editAnnexe", ref _editIsSubdivision))
                    _editLocationDirty = true;
                UiSharedService.AttachToolTip(Loc.Get("Establishment.Location.AnnexTooltip"));
            }
        }
        else
        {
            DrawFieldLabel("Establishment.Location.RoomNumber");
            ImGui.SetNextItemWidth(halfWidth);
            if (ImGui.InputInt("##editRoom", ref _editRoomNumber, 1, 1))
                _editLocationDirty = true;
            _editRoomNumber = Math.Max(_editRoomNumber, 1);
        }
    }

    private void DrawEditManager()
    {
        UiSharedService.DrawSectionHeading(FontAwesomeIcon.UserTie, Loc.Get("Establishment.Detail.Manager.Choose"));

        if (_ownRpProfiles == null && !_ownRpProfilesLoading)
            _ = LoadOwnRpProfiles();

        if (_ownRpProfiles == null)
        {
            ImGui.TextDisabled(Loc.Get("Establishment.Directory.Loading"));
        }
        else
        {
            var currentProfile = _ownRpProfiles.FirstOrDefault(p => p.Id == _editManagerRpProfileId);
            var managerPreview = currentProfile != null
                ? $"{currentProfile.RpFirstName} {currentProfile.RpLastName}".Trim()
                : Loc.Get("Establishment.Syncshell.None");
            if (string.IsNullOrEmpty(managerPreview))
                managerPreview = currentProfile?.CharacterName ?? Loc.Get("Establishment.Syncshell.None");

            ImGui.SetNextItemWidth(UiSharedService.PlainCardRowWidth());
            using var combo = UiSharedService.Combo("##editManager", managerPreview);
            if (combo)
            {
                if (ImGui.Selectable(Loc.Get("Establishment.Syncshell.None"), _editManagerRpProfileId == null))
                    _editManagerRpProfileId = null;

                foreach (var profile in _ownRpProfiles)
                {
                    var rpName = $"{profile.RpFirstName} {profile.RpLastName}".Trim();
                    var display = string.IsNullOrEmpty(rpName)
                        ? profile.CharacterName
                        : $"{rpName} ({profile.CharacterName})";
                    if (ImGui.Selectable($"{display}##{profile.Id}", _editManagerRpProfileId == profile.Id))
                        _editManagerRpProfileId = profile.Id;
                }
            }
        }

        ImGuiHelpers.ScaledDummy(2f);
        ToggleSwitch.Draw(Loc.Get("Establishment.Detail.ShowOnProfile"), ref _editShowManagerOnProfile);
    }

    private static string FormatEventTime(EstablishmentEventDto evt)
    {
        var startUtc = evt.StartsAtUtc;
        var endUtc = evt.EndsAtUtc;
        if (evt.Recurrence > 0 && EstablishmentReminderService.ComputeCurrentOrNextOccurrence(evt, DateTime.UtcNow) is { } next)
        {
            startUtc = next.Start;
            endUtc = evt.EndsAtUtc.HasValue ? next.End : null;
        }

        var local = startUtc.ToLocalTime();
        var date = $"{local.ToString("ddd d MMM", Loc.CurrentCulture)} · {local:HH}h{local:mm}";
        if (endUtc.HasValue)
        {
            var endLocal = endUtc.Value.ToLocalTime();
            date += $" – {endLocal:HH}h{endLocal:mm}";
        }
        return date;
    }

    private static string GetRecurrenceLabel(int recurrence) => recurrence switch
    {
        1 => Loc.Get("Establishment.Event.Recurrence.Daily"),
        2 => Loc.Get("Establishment.Event.Recurrence.Weekly"),
        3 => Loc.Get("Establishment.Event.Recurrence.Monthly"),
        4 => Loc.Get("Establishment.Event.Recurrence.Biweekly"),
        5 => Loc.Get("Establishment.Event.Recurrence.Bimonthly"),
        6 => Loc.Get("Establishment.Event.Recurrence.Quarterly"),
        7 => Loc.Get("Establishment.Event.Recurrence.Yearly"),
        _ => Loc.Get("Establishment.Event.Recurrence.Unique")
    };

    private static FontAwesomeIcon GetRecurrenceIcon(int recurrence) => recurrence switch
    {
        1 => FontAwesomeIcon.Redo,
        2 => FontAwesomeIcon.CalendarWeek,
        3 => FontAwesomeIcon.CalendarAlt,
        4 => FontAwesomeIcon.CalendarWeek,
        5 => FontAwesomeIcon.CalendarAlt,
        6 => FontAwesomeIcon.CalendarAlt,
        7 => FontAwesomeIcon.CalendarCheck,
        _ => FontAwesomeIcon.Calendar
    };

    private void DrawEventsTab(bool isOwner)
    {
        if (_establishment!.Events.Count == 0)
        {
            UiSharedService.DrawPlainCard("no-events", () => UiSharedService.ColorText(Loc.Get("Establishment.Event.NoEvents"), ImGuiColors.DalamudGrey));
        }
        else
        {
            var now = DateTime.UtcNow;
            var futureEvents = _establishment.Events
                .Where(e => e.StartsAtUtc >= now || (e.EndsAtUtc.HasValue && e.EndsAtUtc.Value >= now) || e.Recurrence > 0)
                .OrderBy(e => e.Recurrence > 0
                    ? EstablishmentReminderService.ComputeCurrentOrNextOccurrence(e, now)?.Start ?? e.StartsAtUtc
                    : e.StartsAtUtc)
                .ToList();
            var pastEvents = _establishment.Events
                .Where(e => e.StartsAtUtc < now && (!e.EndsAtUtc.HasValue || e.EndsAtUtc.Value < now) && e.Recurrence == 0)
                .OrderByDescending(e => e.StartsAtUtc)
                .ToList();

            foreach (var evt in futureEvents)
                DrawEventCard(evt, isOwner, false);

            if (pastEvents.Count > 0)
            {
                DrawSectionTitle(FontAwesomeIcon.History, $"{Loc.Get("Establishment.Event.Past")} ({pastEvents.Count})");
                foreach (var evt in pastEvents)
                    DrawEventCard(evt, isOwner, true);
            }
        }

        if (isOwner)
        {
            ImGuiHelpers.ScaledDummy(6f);
            UiSharedService.DrawPlainCard("event-form", DrawEventCreationForm);
        }
    }

    private void DrawEventCard(EstablishmentEventDto evt, bool isOwner, bool isPast)
    {
        using var id = ImRaii.PushId(evt.Id.ToString());
        float contentRight = ImGui.GetWindowContentRegionMax().X - UiSharedService.PlainCardPadding.X;

        UiSharedService.DrawPlainCard("event", () =>
        {
            float scale = ImGuiHelpers.GlobalScale;
            float rowWidth = UiSharedService.PlainCardRowWidth();
            float iconSize = 36f * scale;
            float buttonSize = 26f * scale;
            float lineHeight = ImGui.GetTextLineHeight();
            float lineGap = 2f * scale;
            float rowHeight = MathF.Max(iconSize, lineHeight * 2f + lineGap);
            var origin = ImGui.GetCursorScreenPos();
            ImGui.Dummy(new Vector2(rowWidth, rowHeight));
            var color = isPast ? ImGuiColors.DalamudGrey : UiSharedService.AccentColor;
            _uiSharedService.DrawCardIcon(null, color, origin + new Vector2(0f, (rowHeight - iconSize) / 2f), iconSize, GetRecurrenceIcon(evt.Recurrence));

            var title = UiSharedService.SanitizeOneLine(evt.Title);
            var position = new Vector2(origin.X + iconSize + 10f * scale, origin.Y + (rowHeight - lineHeight * 2f - lineGap) / 2f);
            float textWidth = MathF.Max(40f * scale, origin.X + rowWidth - (isOwner ? buttonSize + 6f * scale : 0f) - position.X);
            UiSharedService.DrawCardText(position, textWidth, title, isPast ? ImGuiColors.DalamudGrey : UiSharedService.ThemeNavTextActive);
            UiSharedService.DrawCardTextRuns(position + new Vector2(0f, lineHeight + lineGap), textWidth,
            [
                (FormatEventTime(evt), ImGuiColors.DalamudGrey),
                (evt.Recurrence > 0 ? $" · {GetRecurrenceLabel(evt.Recurrence)}" : string.Empty, UiSharedService.ThemeTextAccent),
            ], tooltipWhenCut: true);

            if (isOwner)
            {
                if (DrawFlatButton(FontAwesomeIcon.Trash, new Vector2(origin.X + rowWidth - buttonSize, origin.Y + (rowHeight - buttonSize) / 2f), buttonSize,
                        UiSharedService.ThemeDestructive, Loc.Get("Establishment.Event.Delete")))
                    ImGui.OpenPopup("##confirmDeleteEvent");
                DrawDeleteConfirmation("##confirmDeleteEvent", title, () => _ = DeleteEvent(evt.Id));
                ImGui.SetCursorScreenPos(new Vector2(origin.X, origin.Y + rowHeight + ImGui.GetStyle().ItemSpacing.Y));
                ImGui.Dummy(Vector2.Zero);
            }

            if (string.IsNullOrWhiteSpace(evt.Description)) return;
            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
            using (ImRaii.TextWrapPos(contentRight))
                ImGui.TextUnformatted(evt.Description);
        });
        ImGuiHelpers.ScaledDummy(2f);
    }

    private void DrawEventCreationForm()
    {
        float scale = ImGuiHelpers.GlobalScale;
        float rowWidth = UiSharedService.PlainCardRowWidth();
        UiSharedService.DrawSectionHeading(FontAwesomeIcon.CalendarPlus, Loc.Get("Establishment.Event.New"));

        // Title + Description
        ImGui.SetNextItemWidth(rowWidth);
        ImGui.InputTextWithHint("##evtTitle", Loc.Get("Establishment.Event.TitleHint"), ref _newEventTitle, 100);

        ImGui.SetNextItemWidth(rowWidth);
        ImGui.InputTextWithHint("##evtDesc", Loc.Get("Establishment.Event.DescriptionHint"), ref _newEventDescription, 500);

        ImGui.Spacing();

        // Date row
        ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("Establishment.Event.DateTimeLabel"));

        ImGui.SetNextItemWidth(60f * scale);
        ImGui.InputInt("##evtDay", ref _newEventDay, 0, 0);
        var maxDay = DateTime.DaysInMonth(Math.Max(_newEventYear, 1), Math.Clamp(_newEventMonth, 1, 12));
        _newEventDay = Math.Clamp(_newEventDay, 1, maxDay);

        ImGui.SameLine();
        ImGui.SetNextItemWidth(120f * scale);
        var monthNames = Loc.CurrentCulture.DateTimeFormat.MonthNames.Take(12).Select(Loc.CurrentCulture.TextInfo.ToTitleCase).ToArray();
        var monthIdx = _newEventMonth - 1;
        if (UiSharedService.Combo("##evtMonth", ref monthIdx, monthNames, monthNames.Length))
            _newEventMonth = monthIdx + 1;
        _newEventMonth = Math.Clamp(_newEventMonth, 1, 12);

        ImGui.SameLine();
        ImGui.SetNextItemWidth(70f * scale);
        ImGui.InputInt("##evtYear", ref _newEventYear, 0, 0);
        _newEventYear = Math.Clamp(_newEventYear, DateTime.Now.Year, DateTime.Now.Year + 2);

        // Time row
        ImGui.SetNextItemWidth(50f * scale);
        ImGui.InputInt("##evtHour", ref _newEventHour, 0, 0);
        _newEventHour = Math.Clamp(_newEventHour, 0, 23);
        ImGui.SameLine();
        ImGui.Text(":");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(50f * scale);
        ImGui.InputInt("##evtMin", ref _newEventMinute, 0, 0);
        _newEventMinute = Math.Clamp(_newEventMinute, 0, 59);

        // End time
        ImGui.SameLine();
        ImGuiHelpers.ScaledDummy(10f, 0);
        ImGui.SameLine();
        ToggleSwitch.Draw(Loc.Get("Establishment.Event.EndTime"), ref _newEventHasEndTime);
        if (_newEventHasEndTime)
        {
            ImGui.SameLine();
            ImGui.SetNextItemWidth(50f * scale);
            ImGui.InputInt("##evtEndHour", ref _newEventEndHour, 0, 0);
            _newEventEndHour = Math.Clamp(_newEventEndHour, 0, 23);
            ImGui.SameLine();
            ImGui.Text(":");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(50f * scale);
            ImGui.InputInt("##evtEndMin", ref _newEventEndMinute, 0, 0);
            _newEventEndMinute = Math.Clamp(_newEventEndMinute, 0, 59);
        }

        // Recurrence
        ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("Establishment.Event.Recurrence"));
        var recLabels = new[]
        {
            Loc.Get("Establishment.Event.Recurrence.Unique"),
            Loc.Get("Establishment.Event.Recurrence.Daily"),
            Loc.Get("Establishment.Event.Recurrence.Weekly"),
            Loc.Get("Establishment.Event.Recurrence.Monthly"),
            Loc.Get("Establishment.Event.Recurrence.Biweekly"),
            Loc.Get("Establishment.Event.Recurrence.Bimonthly"),
            Loc.Get("Establishment.Event.Recurrence.Quarterly"),
            Loc.Get("Establishment.Event.Recurrence.Yearly")
        };
        ImGui.SetNextItemWidth(200f * scale);
        UiSharedService.Combo("##evtRecurrence", ref _newEventRecurrence, recLabels, recLabels.Length);

        // Validation
        var canCreate = !string.IsNullOrWhiteSpace(_newEventTitle);
        try
        {
            var localStart = new DateTime(_newEventYear, _newEventMonth, _newEventDay,
                _newEventHour, _newEventMinute, 0, DateTimeKind.Local);
            if (localStart < DateTime.Now.AddMinutes(-5))
            {
                canCreate = false;
                ImGui.TextColored(ImGuiColors.DalamudOrange, Loc.Get("Establishment.Event.FutureRequired"));
            }
        }
        catch
        {
            canCreate = false;
            ImGui.TextColored(ImGuiColors.DalamudOrange, Loc.Get("Establishment.Event.InvalidDate"));
        }

        ImGuiHelpers.ScaledDummy(2f);
        using (ImRaii.Disabled(!canCreate))
        {
            if (CapsuleButton.DrawInline(Loc.Get("Establishment.Event.Add"), FontAwesomeIcon.Plus))
                _ = CreateEvent();
        }
    }

    private void DrawSyncSlotTab() => UiSharedService.DrawPlainCard("syncslot", DrawSyncSlotBinding);

    private void DrawSyncSlotBinding()
    {
        UiSharedService.DrawSectionHeading(FontAwesomeIcon.Link, Loc.Get("Establishment.Section.SyncshellLink"));
        using (ImRaii.TextWrapPos(ImGui.GetWindowContentRegionMax().X - UiSharedService.PlainCardPadding.X))
        {
            ImGui.TextUnformatted(Loc.Get("Establishment.Syncshell.AutoJoin"));
            UiSharedService.ColorText(Loc.Get("Establishment.Syncshell.Description"), ImGuiColors.DalamudGrey);
        }
        ImGuiHelpers.ScaledDummy(2f);

        if (!_eligibleGroupsLoaded && !_eligibleGroupsLoading)
            _ = LoadEligibleGroups();

        if (_eligibleGroupsLoading)
        {
            ImGui.TextDisabled(Loc.Get("Establishment.Syncshell.Loading"));
            return;
        }

        var bindings = _configService.Current.EstablishmentSyncSlotBindings;
        bindings.TryGetValue(_establishment!.Id, out var currentGid);
        _syncSlotGid = currentGid ?? string.Empty;

        // Resolve display name for current binding
        var currentDisplay = Loc.Get("Establishment.Syncshell.None");
        if (!string.IsNullOrEmpty(_syncSlotGid))
        {
            var match = _eligibleGroups.FirstOrDefault(g => string.Equals(g.Gid, _syncSlotGid, StringComparison.Ordinal));
            currentDisplay = match.Display ?? _syncSlotGid;
        }

        ImGui.SetNextItemWidth(280f * ImGuiHelpers.GlobalScale);
        using (var combo = UiSharedService.Combo("##syncslotBinding", currentDisplay))
        {
            if (combo)
            {
                if (ImGui.Selectable(Loc.Get("Establishment.Syncshell.None"), string.IsNullOrEmpty(_syncSlotGid)))
                {
                    bindings.Remove(_establishment.Id);
                    _syncSlotGid = string.Empty;
                    _configService.Save();
                }
                foreach (var (gid, display) in _eligibleGroups)
                {
                    if (ImGui.Selectable(display, string.Equals(_syncSlotGid, gid, StringComparison.Ordinal)))
                    {
                        bindings[_establishment.Id] = gid;
                        _syncSlotGid = gid;
                        _configService.Save();
                    }
                }
            }
        }

        if (!string.IsNullOrEmpty(_syncSlotGid))
        {
            ImGui.SameLine();
            if (_uiSharedService.IconButton(FontAwesomeIcon.Unlink))
            {
                bindings.Remove(_establishment.Id);
                _syncSlotGid = string.Empty;
                _configService.Save();
            }
            UiSharedService.AttachToolTip(Loc.Get("Establishment.Syncshell.Unlink"));
        }

        ImGui.SameLine();
        if (_uiSharedService.IconButton(FontAwesomeIcon.Sync))
            _ = LoadEligibleGroups();
        UiSharedService.AttachToolTip(Loc.Get("Establishment.Syncshell.Refresh"));

        if (_eligibleGroups.Count > 0) return;
        ImGui.TextDisabled(Loc.Get("Establishment.Syncshell.NoEligible"));
        UiSharedService.AttachToolTip(Loc.Get("Establishment.Syncshell.NoEligibleTooltip"));
    }

    private async Task LoadEligibleGroups()
    {
        _eligibleGroupsLoading = true;
        try
        {
            var result = new List<(string Gid, string Display)>();
            var ownedGroups = _pairManager.GroupPairs
                .Where(g => string.Equals(g.Key.OwnerUID, _apiController.UID, StringComparison.Ordinal))
                .OrderBy(g => g.Key.Group.AliasOrGID, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var (info, _) in ownedGroups)
            {
                var slots = await _apiController.SlotGetInfoForGroup(new API.Dto.Group.GroupDto(info.Group)).ConfigureAwait(false);
                if (slots.Count > 0)
                    result.Add((info.GID, info.Group.AliasOrGID));
            }

            _eligibleGroups = result;
            _eligibleGroupsLoaded = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error loading eligible groups for establishment sync slot");
        }
        finally
        {
            _eligibleGroupsLoading = false;
        }
    }

    private void DrawImagesTab()
    {
        if (!string.IsNullOrEmpty(_imageMessage))
        {
            ImGui.TextColored(ImGuiColors.DalamudOrange, _imageMessage);
            ImGui.Spacing();
        }

        UiSharedService.DrawPlainCard("banner", DrawBannerEditor);
        ImGuiHelpers.ScaledDummy(4f);
        UiSharedService.DrawPlainCard("logo", DrawLogoEditor);
    }

    private void DrawBannerEditor()
    {
        UiSharedService.DrawSectionHeading(FontAwesomeIcon.Image, Loc.Get("Establishment.Image.Banner"));
        ImGui.TextDisabled(Loc.Get("Establishment.Image.BannerHint"));

        var bannerTex = _editBannerTexture ?? _bannerTexture;
        var hasBanner = bannerTex != null || _editBannerBytes.Length > 0;

        if (bannerTex == null && _editBannerBytes.Length > 0)
        {
            _editBannerTexture = _uiSharedService.LoadImage(_editBannerBytes);
            bannerTex = _editBannerTexture;
            hasBanner = bannerTex != null;
        }

        if (hasBanner && bannerTex != null)
        {
            float availWidth = UiSharedService.PlainCardRowWidth();
            float bannerHeight = availWidth * (260f / 840f);
            float bannerRounding = UiSharedService.RadiusCard * ImGuiHelpers.GlobalScale;
            var bannerDrawList = ImGui.GetWindowDrawList();
            var bannerMin = ImGui.GetCursorScreenPos();
            var bannerMax = new Vector2(bannerMin.X + availWidth, bannerMin.Y + bannerHeight);
            bannerDrawList.AddImageRounded(
                bannerTex.Handle, bannerMin, bannerMax,
                Vector2.Zero, Vector2.One,
                ImGui.ColorConvertFloat4ToU32(Vector4.One), bannerRounding);
            ImGui.Dummy(new Vector2(availWidth, bannerHeight));
        }
        else
        {
            ImGui.TextDisabled(Loc.Get("Establishment.Image.NoBanner"));
        }

        using var _bannerUploadId = ImRaii.PushId("uploadBanner");
        if (CapsuleButton.DrawInline(Loc.Get("Establishment.Image.Upload"), FontAwesomeIcon.Upload))
        {
            _logger.LogInformation("Opening file dialog for banner upload");
            _fileDialogManager.OpenFileDialog(
                Loc.Get("Establishment.Image.ChooseBanner"),
                "Image files{.png,.jpg,.jpeg}",
                (success, name) =>
                {
                    _logger.LogInformation("Banner file dialog callback: success={success}, path={path}", success, name);
                    if (!success) return;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var bytes = await File.ReadAllBytesAsync(name).ConfigureAwait(false);
                            _logger.LogInformation("Banner file read: {size} bytes", bytes.Length);
                            if (bytes.Length > 2 * 1024 * 1024)
                            {
                                _imageMessage = Loc.Get("Establishment.Image.TooLarge");
                                return;
                            }
                            _imageMessage = null;
                            _editBannerBytes = bytes;
                            _editBannerTexture?.Dispose();
                            _editBannerTexture = _uiSharedService.LoadImage(bytes);
                            _logger.LogInformation("Banner texture loaded: {ok}, bytes={len}", _editBannerTexture != null, bytes.Length);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Error loading banner image");
                            _imageMessage = Loc.Get("Establishment.Image.LoadError");
                        }
                    });
                });
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(_editBannerBytes.Length == 0 && _establishment!.BannerImageBase64 is not { Length: > 0 }))
        {
            using (ImRaii.PushId("clearBanner"))
            {
                if (CapsuleButton.DrawInline(Loc.Get("Establishment.Image.Remove"), FontAwesomeIcon.Trash, CapsuleButtonRole.Destructive))
                {
                    _editBannerBytes = [];
                    _editBannerTexture?.Dispose();
                    _editBannerTexture = null;
                    _bannerTexture?.Dispose();
                    _bannerTexture = null;
                    _ = SaveImages(clearBanner: true);
                }
            }
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(_editBannerBytes.Length == 0))
        {
            using (ImRaii.PushId("saveBanner"))
            {
                if (CapsuleButton.DrawInline(Loc.Get("Establishment.Detail.Save"), FontAwesomeIcon.Check, CapsuleButtonRole.Confirm))
                    _ = SaveImages();
            }
        }
    }

    private void DrawLogoEditor()
    {
        UiSharedService.DrawSectionHeading(FontAwesomeIcon.Portrait, Loc.Get("Establishment.Image.Logo"));
        ImGui.TextDisabled(Loc.Get("Establishment.Image.LogoHint"));

        // Use edit texture if available, otherwise server texture
        var logoTex = _editLogoTexture ?? _logoTexture;
        var hasLogo = logoTex != null || _editLogoBytes.Length > 0;

        // Lazy-create texture on main thread if bytes exist but texture doesn't
        if (logoTex == null && _editLogoBytes.Length > 0)
        {
            _editLogoTexture = _uiSharedService.LoadImage(_editLogoBytes);
            logoTex = _editLogoTexture;
            hasLogo = logoTex != null;
        }

        if (hasLogo && logoTex != null)
        {
            float imgSize = 120f * ImGuiHelpers.GlobalScale;
            float imgRounding = UiSharedService.RadiusCard * ImGuiHelpers.GlobalScale;
            var drawList = ImGui.GetWindowDrawList();
            var imgMin = ImGui.GetCursorScreenPos();
            var imgMax = new Vector2(imgMin.X + imgSize, imgMin.Y + imgSize);
            drawList.AddImageRounded(
                logoTex.Handle, imgMin, imgMax,
                Vector2.Zero, Vector2.One,
                ImGui.ColorConvertFloat4ToU32(Vector4.One), imgRounding);
            ImGui.Dummy(new Vector2(imgSize, imgSize));
        }
        else
        {
            ImGui.TextDisabled(Loc.Get("Establishment.Image.NoLogo"));
        }

        using var _logoUploadId = ImRaii.PushId("uploadLogo");
        if (CapsuleButton.DrawInline(Loc.Get("Establishment.Image.Upload"), FontAwesomeIcon.Upload))
        {
            _logger.LogInformation("Opening file dialog for logo upload");
            _fileDialogManager.OpenFileDialog(
                Loc.Get("Establishment.Image.ChooseLogo"),
                "Image files{.png,.jpg,.jpeg}",
                (success, name) =>
                {
                    _logger.LogInformation("Logo file dialog callback: success={success}, path={path}", success, name);
                    if (!success) return;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var bytes = await File.ReadAllBytesAsync(name).ConfigureAwait(false);
                            _logger.LogInformation("Logo file read: {size} bytes", bytes.Length);
                            if (bytes.Length > 2 * 1024 * 1024)
                            {
                                _imageMessage = Loc.Get("Establishment.Image.TooLarge");
                                return;
                            }
                            _imageMessage = null;
                            _editLogoBytes = bytes;
                            _editLogoTexture?.Dispose();
                            _editLogoTexture = _uiSharedService.LoadImage(bytes);
                            _logger.LogInformation("Logo texture loaded: {ok}, bytes={len}", _editLogoTexture != null, bytes.Length);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Error loading logo image");
                            _imageMessage = Loc.Get("Establishment.Image.LoadError");
                        }
                    });
                });
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(_editLogoBytes.Length == 0 && _establishment!.LogoImageBase64 is not { Length: > 0 }))
        {
            using (ImRaii.PushId("clearLogo"))
            {
                if (CapsuleButton.DrawInline(Loc.Get("Establishment.Image.Remove"), FontAwesomeIcon.Trash, CapsuleButtonRole.Destructive))
                {
                    _editLogoBytes = [];
                    _editLogoTexture?.Dispose();
                    _editLogoTexture = null;
                    _logoTexture?.Dispose();
                    _logoTexture = null;
                    _ = SaveImages(clearLogo: true);
                }
            }
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(_editLogoBytes.Length == 0))
        {
            using (ImRaii.PushId("saveLogo"))
            {
                if (CapsuleButton.DrawInline(Loc.Get("Establishment.Detail.Save"), FontAwesomeIcon.Check, CapsuleButtonRole.Confirm))
                    _ = SaveImages();
            }
        }
    }

    private static string? EditedImageOrCurrent(byte[] editedBytes, string? current)
        => editedBytes.Length > 0 ? Convert.ToBase64String(editedBytes) : current;

    private async Task SaveImages(bool clearLogo = false, bool clearBanner = false)
    {
        var request = new EstablishmentUpdateRequestDto
        {
            Id = _establishment!.Id,
            Name = _establishment.Name,
            Description = _establishment.Description,
            Category = _establishment.Category,
            Schedule = _establishment.Schedule,
            FactionTag = _establishment.FactionTag,
            IsPublic = _establishment.IsPublic,
            LogoImageBase64 = clearLogo ? null : EditedImageOrCurrent(_editLogoBytes, _establishment.LogoImageBase64),
            BannerImageBase64 = clearBanner ? null : EditedImageOrCurrent(_editBannerBytes, _establishment.BannerImageBase64),
            ManagerRpProfileId = _establishment.ManagerRpProfileId,
            ShowManagerOnProfile = _establishment.ShowManagerOnProfile,
            Location = _establishment.Location
        };

        var success = await _apiController.EstablishmentUpdate(request).ConfigureAwait(false);
        if (success)
        {
            Mediator.Publish(new NotificationMessage(Loc.Get("Establishment.Detail.Title"), Loc.Get("Establishment.Detail.ImagesSaved"), NotificationType.Info));
            _editLogoBytes = [];
            _editBannerBytes = [];
            await LoadEstablishment().ConfigureAwait(false);
        }
    }

    private void PopulateEditFields()
    {
        _editName = _establishment!.Name;
        _editDescription = _establishment.Description ?? string.Empty;
        _editCategory = _establishment.Category;
        _editSchedule = _establishment.Schedule ?? string.Empty;
        _editFactionTag = _establishment.FactionTag ?? string.Empty;
        _editIsPublic = _establishment.IsPublic;
        _editManagerRpProfileId = _establishment.ManagerRpProfileId;
        _editShowManagerOnProfile = _establishment.ShowManagerOnProfile;

        var loc = _establishment.Location;
        _editLocationDirty = false;
        _editServerId = loc?.ServerId;
        _editDistrictIndex = loc != null ? ResolveDistrictIndex(loc.TerritoryId) : 0;
        _editHousingType = (loc?.IsApartment ?? false) ? 1 : 0;
        _editWard = (int)Math.Clamp(loc?.WardId ?? 1u, 1u, 30u);
        _editPlot = (int)Math.Clamp(loc?.PlotId ?? 1u, 1u, 60u);
        _editRoomNumber = (int)Math.Max(loc?.RoomId ?? 1u, 1u);
        _editIsSubdivision = (loc?.DivisionId ?? 1u) > 1u;

        _ownRpProfiles = null;
        _ownRpProfilesLoading = false;
    }

    private EstablishmentLocationDto BuildEditedLocation()
    {
        bool isApt = _editHousingType == 1;
        return new EstablishmentLocationDto
        {
            LocationType = 0,
            TerritoryId = ResidentialDistricts[_editDistrictIndex].TerritoryId,
            ServerId = _editServerId,
            WardId = (uint)_editWard,
            PlotId = isApt ? null : (uint)_editPlot,
            DivisionId = _editIsSubdivision ? 2u : 1u,
            IsApartment = isApt ? true : null,
            RoomId = isApt && _editRoomNumber > 0 ? (uint)_editRoomNumber : null,
        };
    }

    private async Task SaveChanges()
    {
        _logger.LogInformation("Saving establishment changes for {id}", _establishment!.Id);
        try
        {
            var request = new EstablishmentUpdateRequestDto
            {
                Id = _establishment.Id,
                Name = _editName,
                Description = string.IsNullOrWhiteSpace(_editDescription) ? null : _editDescription,
                Category = _editCategory,
                Schedule = string.IsNullOrWhiteSpace(_editSchedule) ? null : _editSchedule,
                FactionTag = string.IsNullOrWhiteSpace(_editFactionTag) ? null : _editFactionTag,
                IsPublic = _editIsPublic,
                LogoImageBase64 = _establishment.LogoImageBase64,
                BannerImageBase64 = _establishment.BannerImageBase64,
                ManagerRpProfileId = _editManagerRpProfileId,
                ShowManagerOnProfile = _editShowManagerOnProfile,
                Location = _editLocationDirty ? BuildEditedLocation() : _establishment.Location
            };

            var success = await _apiController.EstablishmentUpdate(request).ConfigureAwait(false);
            if (success)
            {
                _logger.LogInformation("Establishment {id} updated successfully", _establishment.Id);
                _isEditing = false;
                Mediator.Publish(new NotificationMessage(Loc.Get("Establishment.Detail.Title"), Loc.Get("Establishment.Detail.ChangesSaved"), NotificationType.Info));
                Mediator.Publish(new EstablishmentChangedMessage());
                await LoadEstablishment().ConfigureAwait(false);
            }
            else
            {
                _logger.LogWarning("Failed to update establishment {id}", _establishment.Id);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error saving establishment changes for {id}", _establishment.Id);
        }
    }

    private async Task DeleteEstablishment()
    {
        _logger.LogInformation("Deleting establishment {id}", _establishment!.Id);
        try
        {
            var success = await _apiController.EstablishmentDelete(_establishment.Id).ConfigureAwait(false);
            if (success)
            {
                _logger.LogInformation("Establishment {id} deleted", _establishment.Id);
                Mediator.Publish(new NotificationMessage(Loc.Get("Establishment.Detail.Title"), Loc.Get("Establishment.Detail.Deleted"), NotificationType.Info));
                Mediator.Publish(new EstablishmentChangedMessage());
                _establishment = null;
                IsOpen = false;
            }
            else
            {
                _logger.LogWarning("Failed to delete establishment {id}", _establishment.Id);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting establishment {id}", _establishment?.Id);
        }
    }

    private async Task CreateEvent()
    {
        _logger.LogInformation("Creating event for establishment {id}", _establishment!.Id);
        try
        {
            var localStart = new DateTime(_newEventYear, _newEventMonth, _newEventDay,
                _newEventHour, _newEventMinute, 0, DateTimeKind.Local);

            DateTime? localEnd = null;
            if (_newEventHasEndTime)
            {
                localEnd = new DateTime(_newEventYear, _newEventMonth, _newEventDay,
                    _newEventEndHour, _newEventEndMinute, 0, DateTimeKind.Local);
                if (localEnd <= localStart)
                    localEnd = localStart.AddHours(1);
            }

            var request = new EstablishmentEventUpsertRequestDto
            {
                EstablishmentId = _establishment.Id,
                Title = _newEventTitle.Trim(),
                Description = string.IsNullOrWhiteSpace(_newEventDescription) ? null : _newEventDescription,
                StartsAtUtc = localStart.ToUniversalTime(),
                EndsAtUtc = localEnd?.ToUniversalTime(),
                Recurrence = _newEventRecurrence
            };

            _logger.LogDebug("Event: {title}, starts {start}, ends {end}", request.Title, request.StartsAtUtc, request.EndsAtUtc);
            var result = await _apiController.EstablishmentEventUpsert(request).ConfigureAwait(false);
            if (result != null)
            {
                _logger.LogInformation("Event '{title}' created for establishment {id}", result.Title, _establishment.Id);
                _newEventTitle = string.Empty;
                _newEventDescription = string.Empty;
                ResetEventDateFields();
                Mediator.Publish(new EstablishmentChangedMessage());
                await LoadEstablishment().ConfigureAwait(false);
            }
            else
            {
                _logger.LogWarning("Failed to create event for establishment {id}", _establishment.Id);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error creating event for establishment {id}", _establishment.Id);
        }
    }

    private void ResetEventDateFields()
    {
        var now = DateTime.Now;
        _newEventDay = now.Day;
        _newEventMonth = now.Month;
        _newEventYear = now.Year;
        _newEventHour = 21;
        _newEventMinute = 0;
        _newEventHasEndTime = false;
        _newEventEndHour = 23;
        _newEventEndMinute = 0;
        _newEventRecurrence = 0;
    }

    private async Task DeleteEvent(Guid eventId)
    {
        _logger.LogInformation("Deleting event {eventId}", eventId);
        try
        {
            var success = await _apiController.EstablishmentEventDelete(eventId).ConfigureAwait(false);
            if (success)
            {
                _logger.LogInformation("Event {eventId} deleted", eventId);
                Mediator.Publish(new EstablishmentChangedMessage());
                await LoadEstablishment().ConfigureAwait(false);
            }
            else
            {
                _logger.LogWarning("Failed to delete event {eventId}", eventId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting event {eventId}", eventId);
        }
    }

    private async Task LoadEstablishment()
    {
        _isLoading = true;
        try
        {
            _establishment = await _apiController.EstablishmentGetById(_currentId).ConfigureAwait(false);

            // Load textures from DTO
            _logoTexture?.Dispose();
            _logoTexture = null;
            _logoTint = null;
            _bannerTexture?.Dispose();
            _bannerTexture = null;
            _editLogoTexture?.Dispose();
            _editLogoTexture = null;
            _editBannerTexture?.Dispose();
            _editBannerTexture = null;
            _editLogoBytes = [];
            _editBannerBytes = [];
            _imageMessage = null;

            var hasLogoB64 = _establishment?.LogoImageBase64 is { Length: > 0 };
            var hasBannerB64 = _establishment?.BannerImageBase64 is { Length: > 0 };
            _logger.LogInformation("LoadEstablishment: hasLogo={hasLogo}, hasBanner={hasBanner}", hasLogoB64, hasBannerB64);

            if (_establishment?.LogoImageBase64 is { Length: > 0 } logoB64)
            {
                try
                {
                    var logoBytes = Convert.FromBase64String(logoB64);
                    _logoTint = ProfileImage.FindMainColor(logoBytes);
                    _logoTexture = await _uiSharedService.LoadImageOrEmptyAsync(logoBytes).ConfigureAwait(false);
                    _logger.LogInformation("Server logo texture: {ok}, b64Len={len}", _logoTexture != null, logoB64.Length);
                }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed to load logo texture for establishment {id}", _currentId); }
            }
            if (_establishment?.BannerImageBase64 is { Length: > 0 } bannerB64)
            {
                try
                {
                    var bannerBytes = Convert.FromBase64String(bannerB64);
                    _bannerTexture = await _uiSharedService.LoadImageOrEmptyAsync(bannerBytes).ConfigureAwait(false);
                    _logger.LogInformation("Server banner texture: {ok}, b64Len={len}", _bannerTexture != null, bannerB64.Length);
                }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed to load banner texture for establishment {id}", _currentId); }
            }

            if (_establishment != null)
                await LoadAffiliationsAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error loading establishment {id}", _currentId);
        }
        finally
        {
            _isLoading = false;
        }
    }
}
