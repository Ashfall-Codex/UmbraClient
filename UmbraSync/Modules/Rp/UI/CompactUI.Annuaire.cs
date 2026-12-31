using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Numerics;
using UmbraSync.API.Dto.Establishment;
using UmbraSync.API.Dto.WildRp;
using UmbraSync.Localization;
using UmbraSync.Modules.Rp.Services;
using UmbraSync.Modules.Rp.UI;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.UI.Components;

namespace UmbraSync.UI;

public partial class CompactUi
{
    private EstablishmentListResponseDto? _annuaireResults;
    private List<EstablishmentDto>? _annuaireOwned;
    private bool _annuaireLoading;
    private string _annuaireSearch = string.Empty;
    private int _annuaireCategory = -1;
    private readonly string[] _annuaireLocalSearch = new string[5] { "", "", "", "", "" };
    private readonly int[] _annuaireLocalCategory = new int[5] { -1, -1, -1, -1, -1 };
    private int _annuairePage;
    private int _annuaireTab;
    private bool _annuaireNeedsRefresh = true;
    private sealed record UpcomingOccurrence(EstablishmentDto Establishment, EstablishmentEventDto Event, DateTime StartUtc, DateTime EndUtc);

    private List<UpcomingOccurrence>? _annuaireUpcoming;
    private bool _annuaireUpcomingLoading;
    private sealed record AnnuaireLogo(IDalamudTextureWrap Texture, Vector4? Tint) : IDisposable
    {
        public void Dispose() => Texture.Dispose();
    }

    private readonly Dictionary<Guid, AnnuaireLogo?> _annuaireLogoCache = new();
    private readonly Dictionary<Guid, Task<AnnuaireLogo>> _annuaireLogoTasks = new();
    private List<EstablishmentDto>? _annuaireBookmarkResults;
    private bool _annuaireBookmarksLoading;
    private WildRpAnnouncementDto? _annuaireWildRpOwn;
    private WildRpListResponseDto _annuaireWildRpResults = new();
    private bool _annuaireWildRpLoading;
    private string _annuaireWildRpMessage = string.Empty;
    private bool _annuaireWildRpFilterWorld;
    private int _annuaireWildRpPage;
    private List<RpProfileSummaryDto>? _annuaireWildRpProfiles;
    private readonly HashSet<int> _wildRpExpiryNotified = [];
    private Guid? _wildRpExpiryTrackingId;

    private static string[] AnnuaireCategoryNames =>
    [
        Loc.Get("Establishment.Category.Tavern"), Loc.Get("Establishment.Category.Shop"),
        Loc.Get("Establishment.Category.Temple"), Loc.Get("Establishment.Category.Academy"),
        Loc.Get("Establishment.Category.Guild"), Loc.Get("Establishment.Category.Residence"),
        Loc.Get("Establishment.Category.Workshop"), Loc.Get("Establishment.Category.Other")
    ];

    private static readonly FontAwesomeIcon[] AnnuaireCategoryIcons =
    [
        FontAwesomeIcon.Beer, FontAwesomeIcon.ShoppingBag, FontAwesomeIcon.Church, FontAwesomeIcon.GraduationCap,
        FontAwesomeIcon.Shield, FontAwesomeIcon.Home, FontAwesomeIcon.Hammer, FontAwesomeIcon.EllipsisH
    ];

    private void DrawAnnuaireSection(int tab, bool entering)
    {
        _annuaireTab = tab;
        if (entering) RefreshAnnuaireTab(tab);

        // Auto-refresh on first display
        if (_annuaireNeedsRefresh)
        {
            _annuaireNeedsRefresh = false;
            _ = AnnuaireRefreshOwned();
        }

        if (tab is 1 or 2 or 3)
            DrawAnnuaireToolbar(tab);
        else if (tab == 0 && _annuaireOwned is not { Count: 0 })
            DrawAnnuaireRegisterButton();

        ImGuiHelpers.ScaledDummy(4f);

        switch (_annuaireTab)
        {
            case 0:
                DrawAnnuaireOwned();
                break;
            case 1:
                DrawAnnuaireBookmarks();
                break;
            case 2:
                DrawAnnuaireBrowse();
                break;
            case 3:
                DrawAnnuaireUpcoming();
                break;
            case 4:
                DrawAnnuaireWildRp();
                break;
        }
    }

    private void DrawAnnuaireToolbar(int tab)
    {
        bool serverSide = tab == 2;
        var scale = ImGuiHelpers.GlobalScale;
        var itemSpacing = ImGui.GetStyle().ItemSpacing.X;
        var iconButtonWidth = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Search).X;
        int buttons = serverSide ? 2 : 1;
        // Les boutons ne doivent jamais sortir de la fenêtre : on répartit ce qui reste entre la
        // catégorie (au plus 130 px) et la recherche, qui prend le surplus.
        var remaining = MathF.Max(60f * scale, ImGui.GetContentRegionAvail().X - iconButtonWidth * buttons - itemSpacing * (buttons + 1));
        var categoryWidth = Math.Clamp(remaining * 0.38f, 56f * scale, 130f * scale);
        var searchWidth = MathF.Max(36f * scale, remaining - categoryWidth);

        ref string search = ref (serverSide ? ref _annuaireSearch : ref _annuaireLocalSearch[tab]);
        ref int category = ref (serverSide ? ref _annuaireCategory : ref _annuaireLocalCategory[tab]);

        ImGui.SetNextItemWidth(searchWidth);
        if (ImGui.InputTextWithHint($"##annSearch{tab}", Loc.Get("Establishment.Directory.SearchHint"), ref search, 100, ImGuiInputTextFlags.EnterReturnsTrue) && serverSide)
        {
            _annuairePage = 0;
            _ = AnnuaireRefreshList();
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(categoryWidth);
        var catPreview = category >= 0 && category < AnnuaireCategoryNames.Length
            ? AnnuaireCategoryNames[category] : Loc.Get("Establishment.Directory.AllCategories");
        using (var combo = UiSharedService.Combo($"##annCat{tab}", catPreview))
        {
            if (combo)
            {
                if (ImGui.Selectable(Loc.Get("Establishment.Directory.AllCategories"), category == -1))
                {
                    category = -1;
                    if (serverSide) { _annuairePage = 0; _ = AnnuaireRefreshList(); }
                }
                for (int i = 0; i < AnnuaireCategoryNames.Length; i++)
                {
                    if (ImGui.Selectable(AnnuaireCategoryNames[i], category == i))
                    {
                        category = i;
                        if (serverSide) { _annuairePage = 0; _ = AnnuaireRefreshList(); }
                    }
                }
            }
        }

        if (serverSide)
        {
            ImGui.SameLine();
            if (_uiSharedService.IconButton(FontAwesomeIcon.Search))
            {
                _annuairePage = 0;
                _ = AnnuaireRefreshList();
            }
            UiSharedService.AttachToolTip(Loc.Get("Establishment.Directory.Search"));
        }

        ImGui.SameLine();
        if (_uiSharedService.IconButton(FontAwesomeIcon.Sync))
        {
            if (serverSide) AnnuaireRefreshAll();
            else RefreshAnnuaireTab(tab);
        }
        UiSharedService.AttachToolTip(Loc.Get("Establishment.Directory.Refresh"));
    }

    private static bool MatchesAnnuaireFilter(EstablishmentDto establishment, string? eventTitle, string search, int category)
    {
        if (category >= 0 && establishment.Category != category) return false;
        if (string.IsNullOrWhiteSpace(search)) return true;
        return establishment.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
               || (eventTitle != null && eventTitle.Contains(search, StringComparison.OrdinalIgnoreCase));
    }

    // L'enregistrement d'un établissement n'a de sens que dans « Mes lieux ».
    private void DrawAnnuaireRegisterButton()
    {
        if (CapsuleButton.Draw(Loc.Get("Establishment.Directory.Register"), FontAwesomeIcon.Plus))
            Mediator.Publish(new UiToggleMessage(typeof(EstablishmentRegistrationUi)));
    }

    private void RefreshAnnuaireTab(int tab)
    {
        switch (tab)
        {
            case 0: _ = AnnuaireRefreshOwned(); break;
            case 1: _ = AnnuaireRefreshBookmarks(); break;
            case 2: _ = AnnuaireRefreshList(); break;
            case 3: _ = AnnuaireRefreshUpcoming(); break;
            case 4: _ = AnnuaireRefreshWildRp(); break;
        }
    }

    private void DrawAnnuaireBrowse()
    {
        if (_annuaireLoading)
        {
            ImGui.TextDisabled(Loc.Get("Establishment.Directory.Loading"));
            return;
        }

        var results = _annuaireResults;
        if (results == null)
        {
            ImGui.TextDisabled(Loc.Get("Establishment.Directory.PressSearch"));
            return;
        }

        if (results.Establishments.Count == 0)
        {
            DrawAnnuaireNoResults();
            return;
        }

        using (var scroll = ImRaii.Child("##annBrowseScroll", new Vector2(0, -ImGui.GetFrameHeightWithSpacing() - 4f * ImGuiHelpers.GlobalScale)))
        {
            if (scroll)
            {
                // Server-side ordering is applied in EstablishmentList (alphabetical by Name)
                UiSharedService.DrawCardGrid(results.Establishments, DrawAnnuaireCard);
            }
        }

        if (DrawAnnuairePagination("browse", ref _annuairePage, results.TotalCount, results.PageSize))
            _ = AnnuaireRefreshList();
    }

    private void DrawAnnuaireNoResults()
        => _uiSharedService.DrawEmptyState(FontAwesomeIcon.Search, Loc.Get("Establishment.Directory.NoResults"), Loc.Get("EmptyState.Directory.NoResult.Hint"));

    private void DrawAnnuaireBookmarks()
    {
        var bookmarks = _establishmentConfigService.Current.BookmarkedEstablishments;
        if (bookmarks.Count == 0)
        {
            if (_uiSharedService.DrawEmptyState(FontAwesomeIcon.Star,
                    Loc.Get("EmptyState.Favorites.Title"), Loc.Get("EmptyState.Favorites.Hint"),
                    Loc.Get("EmptyState.Favorites.Button"), FontAwesomeIcon.Compass))
                _socialSubSection = SocialSubSection.DirectoryBrowse;
            return;
        }

        if (!_annuaireBookmarksLoading && _annuaireBookmarkResults == null)
            _ = AnnuaireRefreshBookmarks();

        if (_annuaireBookmarksLoading)
        {
            ImGui.TextDisabled(Loc.Get("Establishment.Directory.Loading"));
            return;
        }

        if (_annuaireBookmarkResults != null)
        {
            var shown = _annuaireBookmarkResults
                .Where(x => MatchesAnnuaireFilter(x, null, _annuaireLocalSearch[1], _annuaireLocalCategory[1]))
                .OrderBy(x => x.Name, StringComparer.InvariantCultureIgnoreCase)
                .ToList();
            if (shown.Count == 0)
            {
                DrawAnnuaireNoResults();
                return;
            }

            using var scroll = ImRaii.Child("##annBookmarksScroll", new Vector2(0, 0));
            if (scroll) UiSharedService.DrawCardGrid(shown, DrawAnnuaireCard);
        }
    }

    private async Task AnnuaireRefreshBookmarks()
    {
        if (_annuaireBookmarksLoading) return;
        _annuaireBookmarksLoading = true;
        try
        {
            var bookmarks = _establishmentConfigService.Current.BookmarkedEstablishments;
            var results = new List<EstablishmentDto>();
            foreach (var id in bookmarks.ToList())
            {
                var estab = await _apiController.EstablishmentGetById(id).ConfigureAwait(false);
                if (estab != null)
                    results.Add(estab);
                else
                {
                    bookmarks.Remove(id);
                    _establishmentConfigService.Save();
                }
            }
            _annuaireBookmarkResults = results;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error loading bookmarked establishments");
        }
        finally
        {
            _annuaireBookmarksLoading = false;
        }
    }

    private void DrawAnnuaireOwned()
    {
        if (_annuaireOwned == null)
        {
            ImGui.TextDisabled(Loc.Get("Establishment.Directory.Loading"));
            return;
        }

        if (_annuaireOwned.Count == 0)
        {
            // Sans lieu, l'enregistrement est l'action attendue : le bouton passe sous le message.
            if (_uiSharedService.DrawEmptyState(FontAwesomeIcon.Home,
                Loc.Get("EmptyState.Owned.Title"), Loc.Get("EmptyState.Owned.Hint"),
                Loc.Get("Establishment.Directory.Register"), FontAwesomeIcon.Plus))
                Mediator.Publish(new UiToggleMessage(typeof(EstablishmentRegistrationUi)));
            return;
        }

        using var scroll = ImRaii.Child("##annOwnedScroll", new Vector2(0, 0));
        if (scroll) UiSharedService.DrawCardGrid(_annuaireOwned.OrderBy(x => x.Name, StringComparer.InvariantCultureIgnoreCase).ToList(), DrawAnnuaireCard);
    }

    private void DrawAnnuaireCard(EstablishmentDto establishment, Vector2 min, Vector2 size, float zoom)
    {
        var max = min + size;
        if (!ImGui.IsRectVisible(min, max)) return;

        using var id = ImRaii.PushId(establishment.Id.ToString());
        using var fontZoom = UiSharedService.PushListZoom(zoom);
        float scale = ImGuiHelpers.GlobalScale;
        float pad = 8f * zoom * scale;
        int category = establishment.Category;
        bool knownCategory = category >= 0 && category < AnnuaireCategoryNames.Length;

        ImGui.SetCursorScreenPos(min);
        if (ImGui.InvisibleButton("##openCard", size))
            Mediator.Publish(new OpenEstablishmentDetailMessage(establishment.Id));
        ImGui.SetItemAllowOverlap();
        bool cardHovered = ImGui.IsItemHovered();
        if (cardHovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

        var logo = GetAnnuaireLogo(establishment.Id, establishment.LogoImageBase64);
        var color = logo?.Tint ?? GetAnnuaireCategoryColor(category);
        UiSharedService.DrawListCardBackground("hover", min, max, _configService.Current.TintCardsWithProfileColor ? color : null);

        float logoSize = size.Y - pad * 2f;
        _uiSharedService.DrawCardIcon(logo?.Texture, color, min + new Vector2(pad), logoSize,
            knownCategory ? AnnuaireCategoryIcons[category] : FontAwesomeIcon.QuestionCircle);

        float buttonSize = 24f * zoom * scale;
        float starX = max.X - pad - buttonSize;
        float textX = min.X + pad * 2f + logoSize;
        float textWidth = MathF.Max(40f * scale, starX - 6f * scale - textX);
        float lineGap = 2f * zoom * scale;
        float lineHeight = ImGui.GetTextLineHeight();
        float textY = min.Y + (size.Y - lineHeight * 3f - lineGap * 2f) / 2f;

        UiSharedService.DrawCardText(new Vector2(textX, textY), textWidth, UiSharedService.SanitizeOneLine(establishment.Name), UiSharedService.ThemeNavTextActive);

        textY += lineHeight + lineGap;
        var address = GetAnnuaireAddress(establishment);
        UiSharedService.DrawCardTextRuns(new Vector2(textX, textY), textWidth,
            [(knownCategory ? AnnuaireCategoryNames[category] : "?", color), (string.IsNullOrEmpty(address) ? string.Empty : $" · {address}", ImGuiColors.DalamudGrey)], tooltipWhenCut: true);

        textY += lineHeight + lineGap;
        var description = UiSharedService.SanitizeOneLine(establishment.Description);
        if (description.Length == 0)
            description = string.Format(CultureInfo.CurrentCulture, Loc.Get("Establishment.Directory.ByOwner"), establishment.OwnerAlias ?? establishment.OwnerUID);
        UiSharedService.DrawCardTextRuns(new Vector2(textX, textY), textWidth, [(description, ImGuiColors.DalamudGrey3)]);

        DrawAnnuaireStar(establishment.Id, new Vector2(starX, min.Y + (size.Y - buttonSize) / 2f), buttonSize);
    }

    private void DrawAnnuaireStar(Guid id, Vector2 position, float size)
    {
        var bookmarks = _establishmentConfigService.Current.BookmarkedEstablishments;
        bool isBookmarked = bookmarks.Contains(id);
        ImGui.SetCursorScreenPos(position);
        using (ImRaii.PushColor(ImGuiCol.Button, UiSharedService.ThemeChildBg))
        using (ImRaii.PushColor(ImGuiCol.Text, isBookmarked ? ImGuiColors.DalamudYellow : UiSharedService.ThemeNavText with { W = 0.35f }))
        using (ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, UiSharedService.RadiusCard * ImGuiHelpers.GlobalScale))
        {
            if (_uiSharedService.IconButtonCentered(FontAwesomeIcon.Star, size, square: true, hoverFill: UiSharedService.ThemeListButtonHovered))
            {
                if (!bookmarks.Remove(id)) bookmarks.Add(id);
                _establishmentConfigService.Save();
            }
        }
        UiSharedService.AttachToolTip(Loc.Get(isBookmarked ? "Establishment.Directory.RemoveFavorite" : "Establishment.Directory.AddFavorite"));
    }

    internal static Vector4 GetAnnuaireCategoryColor(int category)
    {
        float r = 0f, g = 0f, b = 0f;
        float hue = (0.09f + Math.Max(0, category) / (float)AnnuaireCategoryIcons.Length) % 1f;
        ImGui.ColorConvertHSVtoRGB(hue, 0.5f, 0.95f, ref r, ref g, ref b);
        return new Vector4(r, g, b, 1f);
    }

    private bool DrawAnnuairePagination(string id, ref int page, int totalCount, int pageSize)
    {
        int totalPages = Math.Max(1, (totalCount + pageSize - 1) / Math.Max(pageSize, 1));
        var label = string.Format(CultureInfo.CurrentCulture, Loc.Get("Establishment.Directory.PageInfo"), page + 1, totalPages, totalCount);
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        float rowWidth = ImGui.CalcTextSize(label).X;
        if (totalPages > 1)
            rowWidth += _uiSharedService.GetIconButtonSize(FontAwesomeIcon.ChevronLeft).X + _uiSharedService.GetIconButtonSize(FontAwesomeIcon.ChevronRight).X + spacing * 2f;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, (ImGui.GetContentRegionAvail().X - rowWidth) / 2f));

        using var scope = ImRaii.PushId(id);
        int previousPage = page;
        if (totalPages > 1)
        {
            using (ImRaii.Disabled(page <= 0))
            {
                if (_uiSharedService.IconButton(FontAwesomeIcon.ChevronLeft)) page--;
            }
            ImGui.SameLine();
        }

        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled(label);
        if (totalPages > 1)
        {
            ImGui.SameLine();
            using (ImRaii.Disabled(previousPage >= totalPages - 1))
            {
                if (_uiSharedService.IconButton(FontAwesomeIcon.ChevronRight)) page++;
            }
        }

        return page != previousPage;
    }

    private async Task AnnuaireRefreshList()
    {
        if (_annuaireLoading) return;
        _annuaireLoading = true;
        try
        {
            var request = new EstablishmentListRequestDto
            {
                SearchText = string.IsNullOrWhiteSpace(_annuaireSearch) ? null : _annuaireSearch,
                Category = _annuaireCategory >= 0 ? _annuaireCategory : null,
                Page = _annuairePage,
                PageSize = 20
            };
            _annuaireResults = await _apiController.EstablishmentList(request).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error refreshing annuaire list");
        }
        finally
        {
            _annuaireLoading = false;
        }
    }

    private async Task AnnuaireRefreshOwned()
    {
        try
        {
            _annuaireOwned = await _apiController.EstablishmentGetByOwner().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error loading owned establishments");
        }
    }

    private AnnuaireLogo? GetAnnuaireLogo(Guid id, string? base64)
    {
        if (string.IsNullOrEmpty(base64)) return null;
        if (_annuaireLogoCache.TryGetValue(id, out var cached)) return cached;

        if (!_annuaireLogoTasks.TryGetValue(id, out var task))
        {
            _annuaireLogoTasks[id] = Task.Run(() => LoadAnnuaireLogoAsync(base64));
            return null;
        }

        if (!task.IsCompleted) return null;

        _annuaireLogoTasks.Remove(id);
        if (task.IsCompletedSuccessfully)
        {
            _annuaireLogoCache[id] = task.Result;
            return task.Result;
        }

        _logger.LogDebug(task.Exception?.GetBaseException(), "Logo d'établissement {id} illisible", id);
        _annuaireLogoCache[id] = null;
        return null;
    }

    private async Task<AnnuaireLogo> LoadAnnuaireLogoAsync(string base64)
    {
        var bytes = Convert.FromBase64String(base64);
        var tint = ProfileImage.FindMainColor(bytes);
        return new AnnuaireLogo(await _uiSharedService.LoadImageAsync(bytes).ConfigureAwait(false), tint);
    }

    private void AnnuaireRefreshAll()
    {
        _annuairePage = 0;
        foreach (var tex in _annuaireLogoCache.Values)
            tex?.Dispose();
        _annuaireLogoCache.Clear();
        foreach (var pending in _annuaireLogoTasks.Values)
        {
            _ = pending.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully) t.Result.Dispose();
            }, TaskScheduler.Default);
        }
        _annuaireLogoTasks.Clear();
        _annuaireBookmarkResults = null;
        _ = AnnuaireRefreshList();
        _ = AnnuaireRefreshOwned();
        _ = AnnuaireRefreshBookmarks();
        _ = AnnuaireRefreshUpcoming();
    }

    private async Task AnnuaireRefreshUpcoming()
    {
        if (_annuaireUpcomingLoading) return;
        _annuaireUpcomingLoading = true;
        try
        {
            var request = new EstablishmentListRequestDto { Page = 0, PageSize = 100 };
            var result = await _apiController.EstablishmentList(request).ConfigureAwait(false);
            if (result != null)
            {
                var now = DateTime.Now;
                var weekEnd = now.Date.AddDays(7);
                var upcoming = new List<UpcomingOccurrence>();

                foreach (var estab in result.Establishments)
                {
                    foreach (var evt in estab.Events)
                    {
                        var occurrence = EstablishmentReminderService.ComputeCurrentOrNextOccurrence(evt, DateTime.UtcNow);
                        if (occurrence is not { } occ) continue;

                        var localTime = occ.Start.ToLocalTime();
                        if (localTime >= now.AddHours(-1) && localTime.Date < weekEnd)
                            upcoming.Add(new UpcomingOccurrence(estab, evt, occ.Start, occ.End));
                    }
                }

                _annuaireUpcoming = upcoming.OrderBy(o => o.StartUtc).ToList();
                _logger.LogDebug("Found {count} upcoming events", _annuaireUpcoming.Count);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error loading upcoming events");
        }
        finally
        {
            _annuaireUpcomingLoading = false;
        }
    }

    private void DrawAnnuaireUpcoming()
    {
        if (_annuaireUpcomingLoading)
        {
            ImGui.TextDisabled(Loc.Get("Establishment.Directory.UpcomingLoading"));
            return;
        }

        if (_annuaireUpcoming == null || _annuaireUpcoming.Count == 0)
        {
            _uiSharedService.DrawEmptyState(FontAwesomeIcon.CalendarAlt,
                Loc.Get("EmptyState.Upcoming.Title"), Loc.Get("EmptyState.Upcoming.Hint"));
            return;
        }

        var now = DateTime.Now;
        var today = now.Date;

        var upcomingSearch = _annuaireLocalSearch[3];
        var upcomingCategory = _annuaireLocalCategory[3];
        var filteredUpcoming = _annuaireUpcoming
            .Where(e => MatchesAnnuaireFilter(e.Establishment, e.Event.Title, upcomingSearch, upcomingCategory))
            .ToList();

        var tonightEvents = filteredUpcoming
            .Where(e => e.StartUtc.ToLocalTime().Date == today && e.StartUtc.ToLocalTime() > now.AddHours(-1))
            .OrderBy(e => e.StartUtc)
            .ToList();

        var weekEvents = filteredUpcoming
            .Where(e => e.StartUtc.ToLocalTime().Date > today)
            .OrderBy(e => e.StartUtc)
            .ToList();

        if (tonightEvents.Count == 0 && weekEvents.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(upcomingSearch) || upcomingCategory >= 0)
                DrawAnnuaireNoResults();
            else
                _uiSharedService.DrawEmptyState(FontAwesomeIcon.CalendarAlt, Loc.Get("EmptyState.Upcoming.Title"), Loc.Get("EmptyState.Upcoming.Hint"));
            return;
        }

        using var scroll = ImRaii.Child("##annUpcomingScroll", new Vector2(0, 0));
        if (!scroll) return;

        if (tonightEvents.Count > 0)
        {
            UiSharedService.DrawSectionHeading(FontAwesomeIcon.Moon, Loc.Get("Establishment.Directory.Tonight"));
            UiSharedService.DrawCardGrid(tonightEvents, DrawAnnuaireUpcomingCard);
            if (weekEvents.Count > 0) ImGuiHelpers.ScaledDummy(8f);
        }

        if (weekEvents.Count > 0)
        {
            UiSharedService.DrawSectionHeading(FontAwesomeIcon.CalendarAlt, Loc.Get("Establishment.Directory.ThisWeek"));
            UiSharedService.DrawCardGrid(weekEvents, DrawAnnuaireUpcomingCard);
        }
    }

    #region Wild RP

    private void DrawAnnuaireWildRp()
    {
        DrawAnnuaireWildRpAnnounce();
        ImGuiHelpers.ScaledDummy(6f);
        DrawAnnuaireWildRpList();
    }

    private void DrawAnnuaireWildRpAnnounce()
    {
        if (_annuaireWildRpOwn is { } own)
        {
            UiSharedService.DrawSectionHeading(FontAwesomeIcon.Compass, Loc.Get("WildRp.YourAnnouncement"));
            UiSharedService.DrawCardGrid([own], (announcement, min, size, zoom) =>
                WildRpAnnouncementCard.Draw(announcement, _uiSharedService, _dalamudUtilService, min, size, zoom,
                    _configService.Current.TintCardsWithProfileColor, isOwn: true));
            ImGuiHelpers.ScaledDummy(4f);
            if (CapsuleButton.DrawInline(Loc.Get("WildRp.Withdraw"), FontAwesomeIcon.Times, CapsuleButtonRole.Destructive))
                _ = AnnuaireWildRpWithdraw();
            return;
        }

        var label = Loc.Get("WildRp.Announce");
        float buttonWidth = CapsuleButton.MeasureWidth(label, FontAwesomeIcon.Compass);
        float available = ImGui.GetContentRegionAvail().X;
        float inputWidth = available - buttonWidth - ImGui.GetStyle().ItemSpacing.X;
        bool sameRow = inputWidth >= 160f * ImGuiHelpers.GlobalScale;
        ImGui.SetNextItemWidth(sameRow ? inputWidth : available);
        ImGui.InputTextWithHint("##wildRpMsg", Loc.Get("WildRp.MessageHint"), ref _annuaireWildRpMessage, 200);
        if (sameRow) ImGui.SameLine();
        if (CapsuleButton.DrawInline(label, FontAwesomeIcon.Compass))
            _ = AnnuaireWildRpAnnounce();
    }

    private void DrawAnnuaireWildRpList()
    {
        if (ToggleSwitch.Draw(Loc.Get("WildRp.FilterWorld"), ref _annuaireWildRpFilterWorld))
        {
            _annuaireWildRpPage = 0;
            _ = AnnuaireRefreshWildRpList();
        }

        ImGui.SameLine();
        if (_uiSharedService.IconButton(FontAwesomeIcon.Sync))
        {
            _annuaireWildRpPage = 0;
            _ = AnnuaireRefreshWildRpList();
        }
        UiSharedService.AttachToolTip(Loc.Get("Establishment.Directory.Refresh"));
        ImGuiHelpers.ScaledDummy(2f);

        if (_annuaireWildRpLoading)
        {
            ImGui.TextDisabled(Loc.Get("WildRp.Loading"));
            return;
        }

        if (_annuaireWildRpResults.Announcements.Count == 0)
        {
            _uiSharedService.DrawEmptyState(FontAwesomeIcon.Compass, Loc.Get("WildRp.NoResults"), Loc.Get("EmptyState.WildRp.Hint"));
            return;
        }

        using (var scroll = ImRaii.Child("##annWildRpScroll", new Vector2(0, -ImGui.GetFrameHeightWithSpacing() - 4f * ImGuiHelpers.GlobalScale)))
        {
            if (scroll)
            {
                UiSharedService.DrawCardGrid(_annuaireWildRpResults.Announcements, DrawAnnuaireWildRpCard);
            }
        }

        if (DrawAnnuairePagination("wildRp", ref _annuaireWildRpPage, _annuaireWildRpResults.TotalCount, _annuaireWildRpResults.PageSize))
            _ = AnnuaireRefreshWildRpList();
    }

    private void DrawAnnuaireWildRpCard(WildRpAnnouncementDto announcement, Vector2 min, Vector2 size, float zoom)
        => WildRpAnnouncementCard.Draw(announcement, _uiSharedService, _dalamudUtilService, min, size, zoom,
            _configService.Current.TintCardsWithProfileColor, isOwn: false);

    private async Task AnnuaireRefreshWildRp()
    {
        try
        {
            _annuaireWildRpOwn = await _apiController.WildRpGetOwn().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error loading own wild RP announcement");
        }

        try
        {
            _annuaireWildRpProfiles = await _apiController.EstablishmentGetOwnRpProfiles().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error loading RP profiles for wild RP");
        }

        await AnnuaireRefreshWildRpList().ConfigureAwait(false);
    }

    private async Task AnnuaireRefreshWildRpList()
    {
        if (_annuaireWildRpLoading) return;
        _annuaireWildRpLoading = true;
        try
        {
            uint? worldFilter = null;
            if (_annuaireWildRpFilterWorld)
                worldFilter = await _dalamudUtilService.GetWorldIdAsync().ConfigureAwait(false);

            _annuaireWildRpResults = await _apiController.WildRpList(new WildRpListRequestDto
            {
                WorldId = worldFilter,
                Page = _annuaireWildRpPage,
                PageSize = 20
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error refreshing wild RP list");
        }
        finally
        {
            _annuaireWildRpLoading = false;
        }
    }

    private async Task AnnuaireWildRpAnnounce()
    {
        try
        {
            var mapData = await _dalamudUtilService.GetMapDataAsync().ConfigureAwait(false);
            var playerName = _uiSharedService.PlayerName;
            var matchingProfile = _annuaireWildRpProfiles?.FirstOrDefault(p =>
                string.Equals(p.CharacterName, playerName, StringComparison.OrdinalIgnoreCase));

            _annuaireWildRpOwn = await _apiController.WildRpAnnounce(new WildRpAnnounceRequestDto
            {
                WorldId = mapData.ServerId,
                TerritoryId = mapData.TerritoryId,
                WardId = mapData.WardId > 0 ? mapData.WardId : null,
                CharacterName = playerName,
                Message = string.IsNullOrWhiteSpace(_annuaireWildRpMessage) ? null : _annuaireWildRpMessage.Trim(),
                RpProfileId = matchingProfile?.Id
            }).ConfigureAwait(false);

            _annuaireWildRpMessage = string.Empty;
            await AnnuaireRefreshWildRpList().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error announcing wild RP");
        }
    }

    private async Task AnnuaireWildRpWithdraw()
    {
        try
        {
            await _apiController.WildRpWithdraw().ConfigureAwait(false);
            _annuaireWildRpOwn = null;
            _wildRpExpiryNotified.Clear();
            _wildRpExpiryTrackingId = null;
            await AnnuaireRefreshWildRpList().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error withdrawing wild RP");
        }
    }

    private void CheckWildRpExpiry()
    {
        if (_annuaireWildRpOwn == null) return;

        if (_wildRpExpiryTrackingId != _annuaireWildRpOwn.Id)
        {
            _wildRpExpiryTrackingId = _annuaireWildRpOwn.Id;
            _wildRpExpiryNotified.Clear();
        }

        var remaining = _annuaireWildRpOwn.ExpiresAtUtc - DateTime.UtcNow;
        var totalMinutes = remaining.TotalMinutes;

        if (totalMinutes <= 0 && _wildRpExpiryNotified.Add(0))
        {
            Mediator.Publish(new DualNotificationMessage(
                Loc.Get("WildRp.Tab.Title"),
                Loc.Get("WildRp.Expired"),
                MareConfiguration.Models.NotificationType.Warning,
                TimeSpan.FromSeconds(8)));
            _annuaireWildRpOwn = null;
        }
        else if (totalMinutes <= 2 && totalMinutes > 0 && _wildRpExpiryNotified.Add(2))
        {
            Mediator.Publish(new DualNotificationMessage(
                Loc.Get("WildRp.Tab.Title"),
                string.Format(CultureInfo.CurrentCulture, Loc.Get("WildRp.ExpiringSoon"), 2),
                MareConfiguration.Models.NotificationType.Warning,
                TimeSpan.FromSeconds(5)));
        }
        else if (totalMinutes <= 5 && totalMinutes > 2 && _wildRpExpiryNotified.Add(5))
        {
            Mediator.Publish(new DualNotificationMessage(
                Loc.Get("WildRp.Tab.Title"),
                string.Format(CultureInfo.CurrentCulture, Loc.Get("WildRp.ExpiringSoon"), 5),
                MareConfiguration.Models.NotificationType.Info,
                TimeSpan.FromSeconds(5)));
        }
    }

    #endregion

    private string? GetAnnuaireAddress(EstablishmentDto establishment)
    {
        var loc = establishment.Location;
        if (loc == null) return null;

        var housing = EstablishmentLocationText.FormatHousing(loc, _uiSharedService.WorldData);
        if (housing != null) return housing;

        return loc.TerritoryId != 0 && _dalamudUtilService.TerritoryData.Value.TryGetValue(loc.TerritoryId, out var territory)
            ? territory
            : null;
    }

    private void DrawAnnuaireUpcomingCard(UpcomingOccurrence occurrence, Vector2 min, Vector2 size, float zoom)
    {
        var max = min + size;
        if (!ImGui.IsRectVisible(min, max)) return;

        var establishment = occurrence.Establishment;
        using var id = ImRaii.PushId($"upcoming_{establishment.Id}_{occurrence.Event.Id}");
        using var fontZoom = UiSharedService.PushListZoom(zoom);
        float scale = ImGuiHelpers.GlobalScale;
        float pad = 8f * zoom * scale;
        int category = establishment.Category;
        bool knownCategory = category >= 0 && category < AnnuaireCategoryIcons.Length;

        ImGui.SetCursorScreenPos(min);
        if (ImGui.InvisibleButton("##openUpcoming", size))
            Mediator.Publish(new OpenEstablishmentDetailMessage(establishment.Id));
        UiSharedService.ShowHandOnHover();

        var logo = GetAnnuaireLogo(establishment.Id, establishment.LogoImageBase64);
        var color = logo?.Tint ?? GetAnnuaireCategoryColor(category);
        UiSharedService.DrawListCardBackground("hover", min, max, _configService.Current.TintCardsWithProfileColor ? color : null);
        float logoSize = size.Y - pad * 2f;
        _uiSharedService.DrawCardIcon(logo?.Texture, color, min + new Vector2(pad), logoSize,
            knownCategory ? AnnuaireCategoryIcons[category] : FontAwesomeIcon.QuestionCircle);

        var start = occurrence.StartUtc.ToLocalTime();
        var time = $"{start:HH}h{start:mm}";
        bool isRunning = occurrence.StartUtc <= DateTime.UtcNow && occurrence.EndUtc > DateTime.UtcNow;
        string when = string.Empty;
        if (isRunning) when = Loc.Get("Establishment.Detail.Fact.HappeningNow");
        else if (start.Date != DateTime.Now.Date) when = start.ToString("ddd d", Loc.CurrentCulture);

        float lineHeight = ImGui.GetTextLineHeight();
        float lineGap = 2f * zoom * scale;
        var address = GetAnnuaireAddress(establishment);
        int lines = string.IsNullOrEmpty(address) ? 2 : 3;
        float textX = min.X + pad * 2f + logoSize;
        float textY = min.Y + (size.Y - lineHeight * lines - lineGap * (lines - 1)) / 2f;
        float timeWidth = MathF.Max(ImGui.CalcTextSize(time).X, ImGui.CalcTextSize(when).X);
        float textWidth = MathF.Max(40f * scale, max.X - pad * 2f - timeWidth - textX);

        var drawList = ImGui.GetWindowDrawList();
        drawList.AddText(new Vector2(max.X - pad - ImGui.CalcTextSize(time).X, textY), ImGui.GetColorU32(UiSharedService.ThemeNavTextActive), time);
        drawList.AddText(new Vector2(max.X - pad - ImGui.CalcTextSize(when).X, textY + lineHeight + lineGap),
            ImGui.GetColorU32(isRunning ? UiSharedService.ThemeOnline : ImGuiColors.DalamudGrey), when);

        var name = UiSharedService.SanitizeOneLine(establishment.Name);
        var title = UiSharedService.SanitizeOneLine(occurrence.Event.Title);
        UiSharedService.DrawCardText(new Vector2(textX, textY), textWidth, title.Length > 0 ? title : name, UiSharedService.ThemeNavTextActive);
        textY += lineHeight + lineGap;
        UiSharedService.DrawCardText(new Vector2(textX, textY), textWidth, name, color);
        if (!string.IsNullOrEmpty(address))
            UiSharedService.DrawCardText(new Vector2(textX, textY + lineHeight + lineGap), max.X - pad - textX, address, ImGuiColors.DalamudGrey);
    }
}
