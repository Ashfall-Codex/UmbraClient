using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Stagehand.Api;
using System.Globalization;
using System.Numerics;
using UmbraSync.API.Dto.DecorCatalog;
using UmbraSync.Localization;
using UmbraSync.Modules.Housing.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.UI.Components;

namespace UmbraSync.UI;

public sealed partial class CharaDataHubUi
{
    private const int DecorTabFavorites = 1;
    private const int DecorTabMine = 2;
    private const int DecorTabHere = 3;
    private const int DecorCardTextLines = 4;
    private const int DecorCardMaxColumns = 4;
    private const float DecorCardMinWidth = 260f;
    private const float DecorCardGap = 12f;
    private const float DecorPublishPreviewWidth = 240f;
    private const int DecorNameBufferSize = DecorCatalogManager.MaxNameLength * 4;
    private static readonly PlaceTitleText NoDecorTitle = new(IsTitled: false, string.Empty, string.Empty);

    private readonly Dictionary<Guid, DecorCardText> _decorCardTexts = new();
    private IReadOnlyList<DecorCatalogEntryDto>? _decorCardTextsSource;
    private float _decorCardTextsWidth;
    private ProfileImageCropEditor? _decorCropEditor;
    private bool _decorInitialized;
    private bool _decorPublishOpen;
    private string _decorSearch = string.Empty;
    private int _decorSort;
    private int _decorSubTab;
    private int _decorPage;
    private DecorAddress? _decorAddress;
    private Guid? _decorEditingId;
    private PlaceTitleText _decorEditTitle = NoDecorTitle;
    private string _decorEditDescription = string.Empty;
    private string? _decorEditPreview;
    private bool _decorEditPreviewError;
    private string _decorPublishSelectedFilename = string.Empty;
    private PlaceTitleText _decorPublishTitle = NoDecorTitle;
    private string _decorPublishDescription = string.Empty;
    private byte[]? _decorPublishPreview;
    private Task<IDalamudTextureWrap>? _decorPublishPreviewTask;
    private IDalamudTextureWrap? _decorPublishPreviewTexture;
    private bool _decorPublishPreviewError;
    private bool _decorNpcConsent;
    private string? _decorNpcConsentSource;
    private int _decorNpcConsentCount;
    private bool _decorEditNpcLoss;

    private readonly record struct DecorCardText(string Name, bool NameTruncated, string Description, bool DescriptionTruncated);

    private void DrawDecorCatalogPage()
    {
        var manager = _decorCatalogManager;
        var stages = _stageShareManager;
        if (manager == null || stages == null) return;

        if (!_uiSharedService.ApiController.IsConnected)
        {
            _uiSharedService.DrawEmptyState(FontAwesomeIcon.Unlink,
                Loc.Get("EmptyState.ServerRequired.Title"), Loc.Get("EmptyState.ServerRequired.Hint"));
            return;
        }

        _decorCropEditor ??= new ProfileImageCropEditor(_logger, _uiSharedService);
        _decorCropEditor.Draw();

        if (_decorSubTab == DecorTabHere && _decorAddress != DecorAddressHere())
        {
            _decorPage = 0;
            _decorInitialized = false;
        }
        if (!_decorInitialized && !manager.IsBusy)
        {
            _decorInitialized = true;
            DecorSearch();
        }

        string? missing = MissingPluginFor(PlaceElement.Decor);
        if (DrawHubPageHeader(Loc.Get("DecorCatalog.Intro"), Loc.Get("DecorCatalog.Publish.Open"), FontAwesomeIcon.Upload, null, null, out _, missing))
        {
            _decorPublishOpen = !_decorPublishOpen;
            ResetDecorNpcConsent();
            if (_decorPublishOpen) _decorEditingId = null;
        }
        UpdateHubBanner(FontAwesomeIcon.Store, Loc.Get("DecorCatalog.Title"),
            manager.IsBusy || stages.IsBusy ? stages.ProgressStatus ?? Loc.Get("DecorCatalog.Processing") : null,
            stages.ProgressPercent, manager.LastSuccess);
        if (missing != null)
        {
            using var indent = ImRaii.PushIndent(HubPagePadding * ImGuiHelpers.GlobalScale, false);
            UiSharedService.ColorTextWrapped(Loc.Get("DecorCatalog.StagehandMissing", missing), ImGuiColors.DalamudGrey);
        }
        DrawPublicationStatus(manager.PublishAnyway, manager.ClearError, manager.IsBusy || stages.IsBusy, manager.LastError);

        if (_decorPublishOpen && missing == null)
            DrawDecorPublish(manager, stages);
        else if (_decorEditingId != null)
            DrawDecorEdit(manager, stages, missing);

        DrawCatalogAppliedCard(stages);

        string? count = null;
        if (manager.TotalCount == 1) count = Loc.Get("DecorCatalog.Count.One", manager.TotalCount);
        else if (manager.TotalCount > 1) count = Loc.Get("DecorCatalog.Count.Many", manager.TotalCount);
        UiSharedService.BeginSectionCard(Loc.Get("DecorCatalog.Title"), FontAwesomeIcon.Store, count);
        DrawDecorToolbar(manager);
        ImGuiHelpers.ScaledDummy(4f);
        DrawDecorGrid(manager, stages);
        DrawDecorPagination(manager);
        UiSharedService.EndSectionCard();
        DrawHubBanner();
    }

    private void DecorSearch()
    {
        var manager = _decorCatalogManager;
        if (manager == null) return;
        _decorAddress = _decorSubTab == DecorTabHere ? DecorAddressHere() : null;
        _ = manager.SearchAsync(new DecorCatalogListRequestDto
        {
            SearchText = string.IsNullOrWhiteSpace(_decorSearch) ? null : _decorSearch.Trim(),
            Sort = (DecorCatalogSort)Math.Clamp(_decorSort, 0, 2),
            OnlyFavorites = _decorSubTab == DecorTabFavorites,
            OnlyMine = _decorSubTab == DecorTabMine,
            Page = Math.Max(0, _decorPage),
            Territory = _decorAddress?.Territory ?? 0,
        }, _decorAddress);
    }

    private DecorAddress DecorAddressHere()
    {
        if (CurrentStageLocation() is { } located) return DecorAddress.At(located);
        if (_arrivalOffers?.OutdoorAddress is { } outdoor) return outdoor;
        return _uiSharedService.StagehandRequirement != null ? DecorAddress.At(_housingLocationPoll.Poll(_logger)) : DecorAddress.Unknown;
    }

    private void OpenDecorPublish()
    {
        _decorPublishOpen = true;
        ResetDecorNpcConsent();
        _decorEditingId = null;
        ImGui.SetScrollY(0f);
    }

    private void ResetDecorNpcConsent()
    {
        _decorNpcConsent = false;
        _decorNpcConsentSource = null;
        _decorNpcConsentCount = 0;
        _decorEditNpcLoss = false;
    }

    private bool DrawDecorNpcConsent(string sourcePath, int count)
    {
        if (_decorNpcConsentCount != count || !string.Equals(_decorNpcConsentSource, sourcePath, StringComparison.OrdinalIgnoreCase))
        {
            _decorNpcConsent = false;
            _decorNpcConsentSource = sourcePath;
            _decorNpcConsentCount = count;
        }
        if (count == 0) return true;

        ImGui.Checkbox(Loc.Get("DecorNpc.Consent"), ref _decorNpcConsent);
        UiSharedService.AttachToolTip(Loc.Get("DecorNpc.Consent.Tooltip"));
        return _decorNpcConsent;
    }

    private void DrawDecorToolbar(DecorCatalogManager manager)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        float avail = ImGui.GetContentRegionAvail().X;
        float buttonsWidth = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Search).X + _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Sync).X;
        float sortWidth = 210f * scale;
        float searchWidth = 240f * scale;
        float controlsWidth = searchWidth + sortWidth + buttonsWidth + spacing * 3f;

        if (avail >= controlsWidth + 150f * scale)
        {
            float startX = ImGui.GetCursorPosX();
            float rowY = ImGui.GetCursorPosY();
            DrawDecorTabs(controlsWidth + spacing * 2f);
            ImGui.SameLine();
            ImGui.SetCursorPos(new Vector2(startX + avail - controlsWidth, rowY));
            DrawDecorSearchControls(manager, searchWidth, sortWidth);
            return;
        }

        DrawDecorSearchControls(manager, MathF.Max(100f * scale, avail - sortWidth - buttonsWidth - spacing * 3f), sortWidth);
        DrawDecorTabs(0f);
    }

    private void DrawDecorTabs(float reservedWidth)
    {
        using var id = ImRaii.PushId("decorTabs");
        int previousTab = _decorSubTab;
        DrawSubTabButtons(
            [Loc.Get("DecorCatalog.Tab.All"), Loc.Get("DecorCatalog.Tab.Favorites"), Loc.Get("DecorCatalog.Tab.Mine"), Loc.Get("DecorCatalog.Tab.Here")],
            [FontAwesomeIcon.LayerGroup, FontAwesomeIcon.Star, FontAwesomeIcon.User, FontAwesomeIcon.MapMarkerAlt],
            ref _decorSubTab, UiSharedService.AccentColor, reservedWidth);
        if (previousTab != _decorSubTab)
        {
            _decorPage = 0;
            DecorSearch();
        }
    }

    private void DrawDecorSearchControls(DecorCatalogManager manager, float searchWidth, float sortWidth)
    {
        ImGui.SetNextItemWidth(searchWidth);
        if (ImGui.InputTextWithHint("##decorSearch", Loc.Get("DecorCatalog.Search.Hint"), ref _decorSearch, 100, ImGuiInputTextFlags.EnterReturnsTrue))
        {
            _decorPage = 0;
            DecorSearch();
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(manager.IsBusy))
        {
            if (_uiSharedService.IconButton(FontAwesomeIcon.Search))
            {
                _decorPage = 0;
                DecorSearch();
            }
        }
        UiSharedService.AttachToolTip(Loc.Get("DecorCatalog.Search"));

        string[] sortLabels = [Loc.Get("DecorCatalog.Sort.Recent"), Loc.Get("DecorCatalog.Sort.Popular"), Loc.Get("DecorCatalog.Sort.MostFavorited")];
        ImGui.SameLine();
        ImGui.SetNextItemWidth(sortWidth);
        using (var combo = UiSharedService.Combo("##decorSort", Loc.Get("DecorCatalog.Sort.Label", sortLabels[Math.Clamp(_decorSort, 0, 2)])))
        {
            if (combo)
            {
                for (int i = 0; i < sortLabels.Length; i++)
                {
                    using var id = ImRaii.PushId(i);
                    if (ImGui.Selectable(sortLabels[i], i == _decorSort) && i != _decorSort)
                    {
                        _decorSort = i;
                        _decorPage = 0;
                        DecorSearch();
                    }
                }
            }
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(manager.IsBusy))
        {
            if (_uiSharedService.IconButton(FontAwesomeIcon.Sync))
                DecorSearch();
        }
        UiSharedService.AttachToolTip(Loc.Get("DecorCatalog.Refresh"));
    }

    private void DrawDecorGrid(DecorCatalogManager manager, StageShareManager stages)
    {
        var entries = manager.Entries;
        if (entries.Count == 0)
        {
            DrawDecorGridEmpty(manager);
            return;
        }

        float scale = ImGuiHelpers.GlobalScale;
        float gap = DecorCardGap * scale;
        float avail = ImGui.GetContentRegionAvail().X;
        int columns = Math.Clamp((int)((avail + gap) / (DecorCardMinWidth * scale + gap)), 1, DecorCardMaxColumns);
        float cardWidth = MathF.Floor((avail - (columns - 1) * gap) / columns);
        float inner = cardWidth - UiSharedService.GetCardContentPaddingX() * 2f;

        if (!ReferenceEquals(_decorCardTextsSource, entries) || MathF.Abs(_decorCardTextsWidth - inner) > 0.5f)
        {
            _decorCardTexts.Clear();
            _decorCardTextsSource = entries;
            _decorCardTextsWidth = inner;
        }

        var applied = stages.AppliedStages;
        float startX = ImGui.GetCursorPosX();
        float rowTop = ImGui.GetCursorPosY();
        float rowBottom = rowTop;
        int column = 0;
        foreach (var entry in entries)
        {
            string cardId = entry.Id.ToString("N");
            using var id = ImRaii.PushId(cardId);
            if (column == 0 && rowBottom > rowTop)
                rowTop = rowBottom + gap;
            ImGui.SetCursorPos(new Vector2(startX + column * (cardWidth + gap), rowTop));

            bool displayed = false;
            foreach (var stage in applied)
            {
                if (stage.Source != StageShareManager.AppliedStageSource.Catalog || stage.ShareId != entry.Id || !stage.Visible) continue;
                displayed = true;
                break;
            }

            UiSharedService.DrawCard("decor_" + cardId, () => DrawDecorCard(manager, stages, entry, inner, displayed),
                border: displayed ? UiSharedService.AccentColor : null);
            rowBottom = MathF.Max(rowBottom, ImGui.GetCursorPosY());
            column = (column + 1) % columns;
        }

        ImGui.SetCursorPos(new Vector2(startX, rowBottom));
        ImGuiHelpers.ScaledDummy(2f);
    }

    private void DrawDecorGridEmpty(DecorCatalogManager manager)
    {
        float pad = 12f * ImGuiHelpers.GlobalScale;
        if (manager.IsBusy)
        {
            _uiSharedService.DrawEmptyState(FontAwesomeIcon.CloudDownloadAlt,
                Loc.Get("EmptyState.DecorCatalog.Loading.Title"), Loc.Get("EmptyState.DecorCatalog.Loading.Hint"), topPadding: pad);
        }
        else if (!string.IsNullOrWhiteSpace(_decorSearch))
        {
            if (_uiSharedService.DrawEmptyState(FontAwesomeIcon.Search,
                    Loc.Get("EmptyState.DecorCatalog.NoResult.Title"), Loc.Get("EmptyState.DecorCatalog.NoResult.Hint"),
                    Loc.Get("EmptyState.DecorCatalog.NoResult.Button"), FontAwesomeIcon.Times, topPadding: pad))
            {
                _decorSearch = string.Empty;
                _decorPage = 0;
                DecorSearch();
            }
        }
        else if (_decorSubTab == DecorTabMine)
        {
            string? missing = MissingPluginFor(PlaceElement.Decor);
            if (_uiSharedService.DrawEmptyState(FontAwesomeIcon.User,
                    Loc.Get("EmptyState.DecorCatalog.Mine.Title"), missing ?? Loc.Get("EmptyState.DecorCatalog.Mine.Hint"),
                    missing == null ? Loc.Get("DecorCatalog.Publish.Open") : null, FontAwesomeIcon.Upload, topPadding: pad))
            {
                OpenDecorPublish();
            }
        }
        else if (_decorSubTab == DecorTabHere)
        {
            _uiSharedService.DrawEmptyState(FontAwesomeIcon.MapMarkerAlt,
                Loc.Get("EmptyState.DecorCatalog.Here.Title"),
                Loc.Get(_decorAddress is { IsResidential: true } ? "EmptyState.DecorCatalog.Here.Ward.Hint" : "EmptyState.DecorCatalog.Here.Hint"), topPadding: pad);
        }
        else if (_decorSubTab == DecorTabFavorites)
        {
            _uiSharedService.DrawEmptyState(FontAwesomeIcon.Star,
                Loc.Get("EmptyState.DecorCatalog.Favorites.Title"), Loc.Get("EmptyState.DecorCatalog.Favorites.Hint"), topPadding: pad);
        }
        else
        {
            _uiSharedService.DrawEmptyState(FontAwesomeIcon.Store,
                Loc.Get("EmptyState.DecorCatalog.All.Title"), Loc.Get("EmptyState.DecorCatalog.All.Hint"), topPadding: pad);
        }
        ImGuiHelpers.ScaledDummy(8f);
    }

    private void DrawDecorPreviewPlaceholder(Vector2 size)
    {
        float scale = ImGuiHelpers.GlobalScale;
        var pos = ImGui.GetCursorScreenPos();
        var fill = UiSharedService.AccentColor with { W = 0.16f };
        ImGui.GetWindowDrawList().AddRectFilled(pos, pos + size, UiSharedService.Color(fill), UiSharedService.RadiusControl * scale);
        ImGui.Dummy(size);
        var after = ImGui.GetCursorPos();
        ImGui.SetCursorScreenPos(pos + size / 2f - new Vector2(10f, 10f) * scale);
        _uiSharedService.IconText(FontAwesomeIcon.Images, UiSharedService.AccentColor with { W = 0.6f });
        ImGui.SetCursorPos(after);
    }

    private static void DrawDecorFieldLabel(string label)
    {
        ImGui.TextColored(ImGuiColors.DalamudGrey, label);
    }

    private static void DrawDecorDisplayedBadge(Vector2 previewPos)
    {
        float scale = ImGuiHelpers.GlobalScale;
        string label = Loc.Get("Stages.Row.Displayed");
        var padding = new Vector2(6f, 2f) * scale;
        var min = previewPos + new Vector2(6f, 6f) * scale;
        var max = min + ImGui.CalcTextSize(label) + padding * 2f;
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(min, max, ImGui.GetColorU32(UiSharedService.AccentColor), UiSharedService.RadiusControl * scale);
        drawList.AddText(min + padding, ImGui.GetColorU32(UiSharedService.ThemeNavTextActive), label);
    }

    private DecorCardText GetDecorCardText(DecorCatalogEntryDto entry, float inner)
    {
        if (_decorCardTexts.TryGetValue(entry.Id, out var cached)) return cached;

        string fullName = PlaceTitleText.WithoutMark(entry.Name);
        string name = UiSharedService.TruncateToWidth(fullName, inner);
        string description = UiSharedService.SanitizeOneLine(entry.Description);
        if (string.Equals(description, fullName, StringComparison.OrdinalIgnoreCase))
            description = string.Empty;
        string shownDescription = UiSharedService.TruncateToWidth(description, inner);
        var text = new DecorCardText(name, name.Length != fullName.Length, shownDescription, shownDescription.Length != description.Length);
        _decorCardTexts[entry.Id] = text;
        return text;
    }

    private void DrawDecorCard(DecorCatalogManager manager, StageShareManager stages, DecorCatalogEntryDto entry, float inner, bool displayed)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float spacing = ImGui.GetStyle().ItemSpacing.X;

        var previewSize = new Vector2(inner, MathF.Floor(inner * 9f / 16f));
        var previewPos = ImGui.GetCursorScreenPos();
        var image = manager.TryGetPreview(entry);
        var texture = image.HasImage ? _uiSharedService.ProfileTextures.GetTexture(image) : null;
        if (texture != null && texture.Handle != IntPtr.Zero)
        {
            ImGui.GetWindowDrawList().AddImageRounded(texture.Handle, previewPos, previewPos + previewSize,
                Vector2.Zero, Vector2.One, ImGui.GetColorU32(Vector4.One), UiSharedService.RadiusControl * scale);
            ImGui.Dummy(previewSize);
        }
        else
        {
            DrawDecorPreviewPlaceholder(previewSize);
        }
        if (displayed)
            DrawDecorDisplayedBadge(previewPos);

        ImGuiHelpers.ScaledDummy(2f);
        float textTop = ImGui.GetCursorPosY();
        var text = GetDecorCardText(entry, inner);

        ImGui.TextUnformatted(text.Name);
        if (text.NameTruncated)
            UiSharedService.AttachToolTip(PlaceTitleText.WithoutMark(entry.Name));

        string byLine;
        if (entry.IsOwner)
        {
            byLine = Loc.Get("DecorCatalog.ByYou");
        }
        else
        {
            string author = FormatPairLabel(entry.OwnerUid);
            if (string.Equals(author, entry.OwnerUid, StringComparison.Ordinal) && !string.IsNullOrEmpty(entry.OwnerAlias))
                author = entry.OwnerAlias;
            byLine = Loc.Get("DecorCatalog.By", author);
        }
        UiSharedService.ColorText(UiSharedService.TruncateToWidth(byLine, inner), ImGuiColors.DalamudGrey);

        if (text.Description.Length > 0)
        {
            UiSharedService.ColorText(text.Description, ImGuiColors.DalamudGrey);
            if (text.DescriptionTruncated)
                UiSharedService.AttachToolTip(entry.Description);
        }

        if (entry.DisplayCount > 0 || entry.FileCount > 0 || entry.NpcCount > 0)
        {
            string size = UiSharedService.ByteToString(entry.TotalBytes);
            string meta = size;
            if (entry.DisplayCount == 1) meta = Loc.Get("DecorCatalog.Displays.One", entry.DisplayCount) + " · " + size;
            else if (entry.DisplayCount > 1) meta = Loc.Get("DecorCatalog.Displays.Many", entry.DisplayCount) + " · " + size;
            if (entry.NpcCount > 0) meta = FormatNpcCount(entry.NpcCount) + " · " + meta;
            using (UiSharedService.PushFontScale(UiSharedService.ContentFontScale))
            {
                UiSharedService.ColorText(UiSharedService.TruncateToWidth(meta, inner), ImGuiColors.DalamudGrey3);
            }
            string files = entry.FileCount == 1
                ? Loc.Get("DecorCatalog.Files.One", entry.FileCount, size)
                : Loc.Get("DecorCatalog.Files.Many", entry.FileCount, size);
            UiSharedService.AttachToolTip(entry.NpcCount > 0 ? FormatNpcCount(entry.NpcCount) + "\n" + files : files);
        }

        ImGui.SetCursorPosY(textTop + DecorCardTextLines * ImGui.GetTextLineHeightWithSpacing());
        float rowX = ImGui.GetCursorPosX();
        float rowY = ImGui.GetCursorPosY();
        bool busy = manager.IsBusy || stages.IsBusy;
        if (displayed)
        {
            using (ImRaii.Disabled(busy))
            {
                if (CapsuleButton.Draw(Loc.Get("DecorCatalog.Hide")))
                    _ = stages.HideStageAsync(entry.Id);
            }
            UiSharedService.AttachToolTip(Loc.Get("Stages.Hide"));
        }
        else
        {
            string? missing = MissingPluginFor(PlaceElement.Decor);
            using (ImRaii.Disabled(busy || missing != null))
            {
                if (CapsuleButton.Draw(Loc.Get("DecorCatalog.DisplayHere")))
                {
                    if (_arrivalOffers != null) _arrivalOffers.ShowDecor(entry);
                    else _ = manager.DisplayHereAsync(entry);
                }
            }
            UiSharedService.AttachToolTip(missing ?? Loc.Get("DecorCatalog.DisplayHere.Tooltip"));
        }

        string favoriteCount = entry.FavoriteCount > 0 ? entry.FavoriteCount.ToString(CultureInfo.CurrentCulture) : string.Empty;
        float countGap = 4f * scale;
        float clusterWidth = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Star).X;
        if (favoriteCount.Length > 0)
            clusterWidth += countGap + ImGui.CalcTextSize(favoriteCount).X;
        if (entry.IsOwner)
            clusterWidth += spacing * 2f + _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Edit).X + _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Trash).X;
        else if (_decorReportPopup != null)
            clusterWidth += spacing + _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Flag).X;

        float iconY = rowY + (CapsuleButton.HitRegionHeight - ImGui.GetFrameHeight()) / 2f;
        ImGui.SameLine();
        ImGui.SetCursorPos(new Vector2(rowX + inner - clusterWidth, iconY));
        using (ImRaii.PushColor(ImGuiCol.Text, UiSharedService.AccentColor, entry.IsFavorite))
        using (ImRaii.Disabled(busy))
        {
            if (_uiSharedService.IconButton(FontAwesomeIcon.Star))
                _ = manager.SetFavoriteAsync(entry.Id, !entry.IsFavorite);
        }
        UiSharedService.AttachToolTip(entry.IsFavorite ? Loc.Get("DecorCatalog.Favorite.Remove") : Loc.Get("DecorCatalog.Favorite.Add"));
        if (favoriteCount.Length > 0)
        {
            ImGui.SameLine(0, countGap);
            ImGui.SetCursorPosY(iconY + ImGui.GetStyle().FramePadding.Y);
            ImGui.TextUnformatted(favoriteCount);
        }

        if (entry.IsOwner)
        {
            ImGui.SameLine();
            ImGui.SetCursorPosY(iconY);
            bool edited = stages.IsRepublishPending(entry.Id);
            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudYellow, edited))
            {
                if (_uiSharedService.IconButton(FontAwesomeIcon.Edit))
                    ToggleDecorEdit(entry);
            }
            UiSharedService.AttachToolTip(edited
                ? Loc.Get("DecorCatalog.Edit") + "\n" + Loc.Get("DecorCatalog.EditedLocally")
                : Loc.Get("DecorCatalog.Edit"));
            ImGui.SameLine();
            ImGui.SetCursorPosY(iconY);
            using (ImRaii.Disabled(!UiSharedService.CtrlPressed() || busy))
            {
                if (_uiSharedService.IconButton(FontAwesomeIcon.Trash))
                {
                    _ = manager.DeleteAsync(entry.Id);
                    if (_decorEditingId == entry.Id) _decorEditingId = null;
                }
            }
            UiSharedService.AttachToolTip(Loc.Get("DecorCatalog.Delete.Tooltip"));
        }
        else if (_decorReportPopup != null)
        {
            ImGui.SameLine();
            ImGui.SetCursorPosY(iconY);
            if (_uiSharedService.IconButton(FontAwesomeIcon.Flag))
            {
                _decorReportPopup.Open(entry);
                Mediator.Publish(new OpenPopupHandlerMessage(_decorReportPopup));
            }
            UiSharedService.AttachToolTip(Loc.Get("DecorCatalog.Report"));
        }
    }

    private void ToggleDecorEdit(DecorCatalogEntryDto entry)
    {
        if (_decorEditingId == entry.Id)
        {
            _decorEditingId = null;
            return;
        }

        _decorEditingId = entry.Id;
        _decorEditTitle = ReadDecorName(entry.Name);
        _decorEditDescription = entry.Description;
        _decorEditPreview = null;
        _decorEditPreviewError = false;
        _decorPublishOpen = false;
        ResetDecorNpcConsent();
        ImGui.SetScrollY(0f);
    }

    private void DrawDecorPagination(DecorCatalogManager manager)
    {
        if (manager.TotalCount <= 0) return;
        int totalPages = Math.Max(1, (manager.TotalCount + DecorCatalogManager.PageSize - 1) / DecorCatalogManager.PageSize);
        if (totalPages <= 1 && _decorPage <= 0) return;

        ImGuiHelpers.ScaledDummy(6f);
        string text = Loc.Get("DecorCatalog.Page", manager.Page + 1, totalPages);
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        float width = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.ChevronLeft).X + _uiSharedService.GetIconButtonSize(FontAwesomeIcon.ChevronRight).X
            + ImGui.CalcTextSize(text).X + spacing * 2f;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, (ImGui.GetContentRegionAvail().X - width) / 2f));

        using (ImRaii.Disabled(manager.IsBusy || _decorPage <= 0))
        {
            if (_uiSharedService.IconButton(FontAwesomeIcon.ChevronLeft))
            {
                _decorPage--;
                DecorSearch();
                ImGui.SetScrollY(0f);
            }
        }
        UiSharedService.AttachToolTip(Loc.Get("DecorCatalog.Previous"));
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(text);
        ImGui.SameLine();
        using (ImRaii.Disabled(manager.IsBusy || _decorPage >= totalPages - 1))
        {
            if (_uiSharedService.IconButton(FontAwesomeIcon.ChevronRight))
            {
                _decorPage++;
                DecorSearch();
                ImGui.SetScrollY(0f);
            }
        }
        UiSharedService.AttachToolTip(Loc.Get("DecorCatalog.Next"));
    }

    private void DrawDecorEdit(DecorCatalogManager manager, StageShareManager stages, string? missing)
    {
        var entry = manager.Entries.FirstOrDefault(e => e.Id == _decorEditingId);
        if (entry == null)
        {
            _decorEditingId = null;
            return;
        }

        float scale = ImGuiHelpers.GlobalScale;
        UiSharedService.BeginSectionCard(Loc.Get("DecorCatalog.Edit.Title", PlaceTitleText.WithoutMark(entry.Name)), FontAwesomeIcon.Edit);
        using var pushId = ImRaii.PushId("decorEdit");
        float fieldWidth = MathF.Min(StageFieldWidth * scale, ImGui.GetContentRegionAvail().X);
        DrawDecorNameFields(ref _decorEditTitle, (uint)Math.Max(0, entry.Territory), fieldWidth);
        DrawDecorFieldLabel(Loc.Get("DecorCatalog.Description"));
        ImGui.InputTextMultiline("##decorEditDescription", ref _decorEditDescription, DecorCatalogManager.MaxDescriptionLength, new Vector2(fieldWidth, 80f * scale));
        ImGuiHelpers.ScaledDummy(4f);

        string previewState = _decorEditPreview switch
        {
            null => entry.PreviewHash != null ? Loc.Get("DecorCatalog.Preview.Kept") : Loc.Get("DecorCatalog.Preview.None"),
            "" => Loc.Get("DecorCatalog.Preview.Removed"),
            _ => Loc.Get("DecorCatalog.Preview.New"),
        };
        DrawDecorFieldLabel(Loc.Get("DecorCatalog.Preview"));
        ImGui.TextUnformatted(previewState);
        if (_decorEditPreviewError)
            UiSharedService.ColorTextWrapped(Loc.Get("DecorCatalog.Preview.Error"), ImGuiColors.DalamudRed);
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Image, Loc.Get("DecorCatalog.Preview.Change")))
        {
            _decorEditPreviewError = false;
            _uiSharedService.FileDialogManager.OpenFileDialog(Loc.Get("DecorCatalog.Preview.Dialog"), "Image files{.png,.jpg,.jpeg}", (success, path) =>
            {
                if (!success) return;
                _decorCropEditor?.Open(path, ProfileImageKind.DecorPreview,
                    bytes => _decorEditPreview = Convert.ToBase64String(bytes),
                    () => _decorEditPreviewError = true);
            });
        }
        if (entry.PreviewHash != null || !string.IsNullOrEmpty(_decorEditPreview))
        {
            ImGui.SameLine();
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Times, Loc.Get("DecorCatalog.Preview.Remove")))
                _decorEditPreview = string.Empty;
        }

        string? sourcePath = manager.GetSourceFile(entry.Id);
        LocalStageDefinition? source = FindLocalStage(stages, sourcePath);
        bool npcConsent = true;
        bool losesNpcs = false;
        if (source != null && sourcePath != null)
        {
            int npcCount = DrawDecorNpcCount(sourcePath, fieldWidth);
            npcConsent = DrawDecorNpcConsent(sourcePath, npcCount);
            losesNpcs = npcCount == 0 && entry.NpcCount > 0;
            if (!losesNpcs) _decorEditNpcLoss = false;
            if (_decorEditNpcLoss)
            {
                if (DrawNpcLossPrompt(PlaceTitleText.WithoutMark(entry.Name), !manager.IsBusy && !stages.IsBusy, out bool lossCancelled))
                {
                    _ = manager.PublishAsync(source.Value, entry.Name, entry.Description, null, entry.Id, allowNpcLoss: true);
                    _decorEditingId = null;
                }
                if (lossCancelled) _decorEditNpcLoss = false;
            }
        }

        ImGuiHelpers.ScaledDummy(6f);
        string cancelLabel = Loc.Get("DecorCatalog.Edit.Cancel");
        string saveLabel = Loc.Get("DecorCatalog.Edit.Save");
        float trailing = CapsuleButton.MeasureWidth(cancelLabel) + ImGui.GetStyle().ItemSpacing.X + CapsuleButton.MeasureWidth(saveLabel, FontAwesomeIcon.Save);
        var pos = BeginTrailingRow(ImGui.GetContentRegionAvail().X, trailing, out _);

        if (missing != null)
        {
            ImGui.SetCursorPosY(pos.Y);
            using (ImRaii.Disabled())
                CapsuleButton.Draw(Loc.Get("DecorCatalog.UpdateContent"), FontAwesomeIcon.Upload);
            UiSharedService.AttachToolTip(missing);
            ImGui.SameLine();
        }
        else if (source != null)
        {
            bool edited = stages.IsRepublishPending(entry.Id);
            ImGui.SetCursorPosY(pos.Y);
            using (ImRaii.Disabled(manager.IsBusy || stages.IsBusy || !npcConsent || _decorEditNpcLoss))
            {
                if (CapsuleButton.Draw(Loc.Get("DecorCatalog.UpdateContent"), FontAwesomeIcon.Upload,
                        role: edited ? CapsuleButtonRole.Warning : CapsuleButtonRole.Normal))
                {
                    if (losesNpcs)
                    {
                        _decorEditNpcLoss = true;
                    }
                    else
                    {
                        _ = manager.PublishAsync(source.Value, entry.Name, entry.Description, null, entry.Id, npcConsent: _decorNpcConsent);
                        _decorEditingId = null;
                    }
                }
            }
            string updateTooltip = Loc.Get(edited ? "DecorCatalog.EditedLocally" : "DecorCatalog.UpdateContent.Tooltip");
            UiSharedService.AttachToolTip(npcConsent ? updateTooltip : Loc.Get("DecorNpc.Consent.Required"));
            ImGui.SameLine();
        }

        ImGui.SetCursorPos(pos);
        if (CapsuleButton.Draw(cancelLabel))
            _decorEditingId = null;
        ImGui.SameLine();
        ImGui.SetCursorPosY(pos.Y);
        string? nameProblem = DecorNameProblem(_decorEditTitle);
        using (ImRaii.Disabled(manager.IsBusy || nameProblem != null))
        {
            if (CapsuleButton.Draw(saveLabel, FontAwesomeIcon.Save))
            {
                _ = manager.UpdateAsync(entry.Id, DecorFullName(_decorEditTitle), _decorEditDescription, _decorEditPreview);
                _decorEditingId = null;
            }
        }
        if (nameProblem != null) UiSharedService.AttachToolTip(nameProblem);
    }

    private void DrawDecorNameFields(ref PlaceTitleText title, uint territoryId, float fieldWidth)
    {
        DrawDecorFieldLabel(Loc.Get("DecorCatalog.Name"));
        ImGui.SetNextItemWidth(fieldWidth);
        string name = title.Name;
        ImGui.InputTextWithHint("##decorName", Loc.Get("DecorCatalog.Name.Hint"), ref name, DecorNameBufferSize);
        title = title with { Name = name };
        bool isTitled = title.IsTitled;
        if (ToggleSwitch.Draw(Loc.Get("Places.Ui.Title"), ref isTitled)) title = title.Toggle(isTitled);
        UiSharedService.AttachToolTip(Loc.Get("DecorCatalog.Name.Title"));
        if (_placeTitles != null && title.IsTitled) DrawDecorTitleFields(_placeTitles, ref title, territoryId, fieldWidth);
        ImGuiHelpers.ScaledDummy(4f);
    }

    private static void DrawDecorTitleFields(PlaceTitleService titles, ref PlaceTitleText title, uint territoryId, float fieldWidth)
    {
        string fullName = title.Join();
        string? problem = fullName.Length == 0 ? null : titles.ProblemOf(PlaceTitleText.WithoutMark(fullName));
        ImGui.SameLine();
        using (ImRaii.Disabled(fullName.Length == 0 || IsTitleUnreadable(problem)))
        {
            if (CapsuleButton.DrawInline(Loc.Get("Places.Ui.Title.Preview"))) titles.Preview(fullName, territoryId);
        }
        DrawTitleLook(ref title, fieldWidth, DecorNameBufferSize);
        if (problem != null) UiSharedService.ColorTextWrapped(Loc.Get(problem), ImGuiColors.DalamudYellow, ImGui.GetCursorPosX() + fieldWidth);
    }

    private static PlaceTitleText ReadDecorName(string fullName)
        => PlaceTitleText.Split(fullName) is { IsTitled: true } title ? title : NoDecorTitle with { Name = fullName };

    private static string DecorFullName(PlaceTitleText title) => title.IsTitled ? title.Join() : PlaceTitleText.Typed(title.Name);

    private static string? DecorNameProblem(PlaceTitleText title)
        => title.IsTitled
            ? NameProblem(PlaceTitleText.WithoutMark(title.Join()), DecorCatalogManager.MaxNameLength - PlaceTitleText.MaxMarkLength, hasRegionField: true)
            : NameProblem(DecorFullName(title), DecorCatalogManager.MaxNameLength);

    private LocalStageDefinition? FindLocalStage(StageShareManager stages, string? sourcePath)
    {
        if (sourcePath == null) return null;
        foreach (var local in PollLocalStages(stages))
        {
            if (string.Equals(LocalStagePathOf(local).Path, sourcePath, StringComparison.OrdinalIgnoreCase))
                return local;
        }
        return null;
    }

    private void DrawDecorPublish(DecorCatalogManager manager, StageShareManager stages)
    {
        UiSharedService.BeginSectionCard(Loc.Get("DecorCatalog.Publish.Title"), FontAwesomeIcon.Upload);
        using var pushId = ImRaii.PushId("decorPublish");
        float scale = ImGuiHelpers.GlobalScale;

        LocalStageDefinition[] localStages = PollLocalStages(stages);
        if (localStages.Length == 0)
        {
            _uiSharedService.DrawEmptyState(FontAwesomeIcon.Cubes,
                Loc.Get("EmptyState.DecorCatalog.NoLocalStage.Title"), Loc.Get("EmptyState.DecorCatalog.NoLocalStage.Hint"),
                topPadding: 12f * scale);
            ImGuiHelpers.ScaledDummy(8f);
            return;
        }

        float avail = ImGui.GetContentRegionAvail().X;
        float columnGap = 20f * scale;
        float previewWidth = DecorPublishPreviewWidth * scale;
        bool sideBySide = avail >= 620f * scale;
        float fieldWidth = MathF.Min(StageFieldWidth * scale, sideBySide ? avail - previewWidth - columnGap : avail);
        int selectedIndex = Array.FindIndex(localStages, s => string.Equals(s.Filename, _decorPublishSelectedFilename, StringComparison.Ordinal));
        bool selectedMissing = false;
        bool npcConsent = true;

        using (ImRaii.Group())
        {
            string preview = selectedIndex >= 0 ? StageLabel(localStages[selectedIndex]) : Loc.Get("Stages.SelectStage");
            DrawDecorFieldLabel(Loc.Get("Stages.LocalStage"));
            ImGui.SetNextItemWidth(fieldWidth);
            using (var combo = UiSharedService.Combo("##decorPublishSelect", preview))
            {
                if (combo)
                {
                    for (int i = 0; i < localStages.Length; i++)
                    {
                        using var id = ImRaii.PushId(i);
                        if (ImGui.Selectable(StageLabel(localStages[i]), i == selectedIndex))
                        {
                            _decorPublishSelectedFilename = localStages[i].Filename;
                            ResetDecorNpcConsent();
                            if (string.IsNullOrWhiteSpace(_decorPublishTitle.Name))
                                _decorPublishTitle = _decorPublishTitle with { Name = StageLabel(localStages[i]) };
                        }
                    }
                }
            }

            if (selectedIndex >= 0)
            {
                var (path, exists) = LocalStagePathOf(localStages[selectedIndex]);
                selectedMissing = !exists;
                if (selectedMissing)
                    UiSharedService.ColorTextWrapped(Loc.Get("Stages.Error.FileNotFound"), ImGuiColors.DalamudRed, ImGui.GetCursorPosX() + fieldWidth);
                else if (path != null)
                    npcConsent = DrawDecorNpcConsent(path, DrawDecorNpcCount(path, fieldWidth));
            }

            ImGuiHelpers.ScaledDummy(4f);
            DrawDecorNameFields(ref _decorPublishTitle, CurrentStageLocation()?.TerritoryId ?? 0u, fieldWidth);
            DrawDecorFieldLabel(Loc.Get("DecorCatalog.Description"));
            ImGui.InputTextMultiline("##decorPublishDescription", ref _decorPublishDescription, DecorCatalogManager.MaxDescriptionLength, new Vector2(fieldWidth, 80f * scale));
        }

        if (sideBySide)
            ImGui.SameLine(0, columnGap);
        else
            ImGuiHelpers.ScaledDummy(4f);

        if (UiSharedService.TryConsumeUiTask(ref _decorPublishPreviewTask, _logger, out IDalamudTextureWrap? loaded) && loaded != null)
        {
            _decorPublishPreviewTexture?.Dispose();
            _decorPublishPreviewTexture = loaded;
        }

        using (ImRaii.Group())
        {
            DrawDecorFieldLabel(Loc.Get("DecorCatalog.Preview"));
            var previewSize = new Vector2(previewWidth, MathF.Floor(previewWidth * 9f / 16f));
            if (_decorPublishPreviewTexture != null && _decorPublishPreview != null)
            {
                var previewPos = ImGui.GetCursorScreenPos();
                ImGui.GetWindowDrawList().AddImageRounded(_decorPublishPreviewTexture.Handle, previewPos, previewPos + previewSize,
                    Vector2.Zero, Vector2.One, ImGui.GetColorU32(Vector4.One), UiSharedService.RadiusControl * scale);
                ImGui.Dummy(previewSize);
            }
            else
            {
                DrawDecorPreviewPlaceholder(previewSize);
            }
            if (_decorPublishPreviewError)
                UiSharedService.ColorTextWrapped(Loc.Get("DecorCatalog.Preview.Error"), ImGuiColors.DalamudRed, ImGui.GetCursorPosX() + previewWidth);
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Image, _decorPublishPreview == null ? Loc.Get("DecorCatalog.Preview.Select") : Loc.Get("DecorCatalog.Preview.Change")))
            {
                _decorPublishPreviewError = false;
                _uiSharedService.FileDialogManager.OpenFileDialog(Loc.Get("DecorCatalog.Preview.Dialog"), "Image files{.png,.jpg,.jpeg}", (success, path) =>
                {
                    if (!success) return;
                    _decorCropEditor?.Open(path, ProfileImageKind.DecorPreview, bytes =>
                    {
                        _decorPublishPreview = bytes;
                        _decorPublishPreviewTask = _uiSharedService.LoadImageAsync(bytes);
                    }, () => _decorPublishPreviewError = true);
                });
            }
            if (_decorPublishPreview != null)
            {
                ImGui.SameLine();
                if (_uiSharedService.IconButton(FontAwesomeIcon.Times))
                    ClearDecorPublishPreview();
                UiSharedService.AttachToolTip(Loc.Get("DecorCatalog.Preview.Remove"));
            }
        }

        ImGuiHelpers.ScaledDummy(6f);
        bool busy = manager.IsBusy || stages.IsBusy;
        string? blockedHint = null;
        string? nameProblem = DecorNameProblem(_decorPublishTitle);
        if (selectedIndex < 0) blockedHint = Loc.Get("DecorCatalog.Publish.Blocked.SelectStage");
        else if (selectedMissing) blockedHint = Loc.Get("DecorCatalog.Publish.Blocked.FileMissing");
        else if (string.IsNullOrWhiteSpace(_decorPublishTitle.Name)) blockedHint = Loc.Get("DecorCatalog.Publish.Blocked.Name");
        else if (nameProblem != null) blockedHint = nameProblem;
        else if (!npcConsent) blockedHint = Loc.Get("DecorNpc.Consent.Required");
        bool canPublish = blockedHint == null && !busy;

        if (DrawHubFormFooter(blockedHint, Loc.Get("DecorCatalog.Edit.Cancel"), Loc.Get("DecorCatalog.Publish"), FontAwesomeIcon.Upload,
                canPublish, Loc.Get("DecorCatalog.Publish.Tooltip"), out bool cancelled))
        {
            _ = manager.PublishAsync(localStages[selectedIndex], DecorFullName(_decorPublishTitle), _decorPublishDescription, _decorPublishPreview,
                npcConsent: _decorNpcConsent);
            ResetDecorNpcConsent();
            _decorPublishTitle = NoDecorTitle;
            _decorPublishDescription = string.Empty;
            ClearDecorPublishPreview();
            _decorPublishOpen = false;
        }
        if (cancelled)
            _decorPublishOpen = false;
    }

    private void ClearDecorPublishPreview()
    {
        _decorPublishPreview = null;
        _decorPublishPreviewTask = null;
        _decorPublishPreviewTexture?.Dispose();
        _decorPublishPreviewTexture = null;
    }

    private void DrawCatalogAppliedCard(StageShareManager stages)
    {
        if (stages.AppliedStages.Count == 0) return;

        if (BeginSectionCardWithAction(Loc.Get("Stages.AppliedHere"), FontAwesomeIcon.Eye,
                Loc.Get("Stages.HideAll"), Loc.Get("Stages.HideAll.Tooltip"), stages.IsBusy))
            _ = stages.HideAllAsync();
        DrawAppliedStageRows(stages, catalogOnly: false);
    }
}
