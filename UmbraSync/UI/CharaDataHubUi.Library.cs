using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Numerics;
using UmbraSync.API.Data;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.API.Dto.McdfShare;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.Services.CharaData;
using UmbraSync.Services.CharaData.Models;
using UmbraSync.UI.Components;

namespace UmbraSync.UI;

public sealed partial class CharaDataHubUi
{
    private const int LibraryTabFavorites = 1;
    private const int LibraryTabOwn = 2;
    private const int LibraryTabReceived = 3;
    private const int LibraryTabFiles = 4;
    private const int LibrarySaveOnline = 0;
    private const int LibrarySaveFile = 1;
    private const int LibrarySaveLive = 2;
    private const int LibraryMaxAccessNames = 8;
    private const float LibrarySplitMinWidth = 700f;
    private const float LibraryDetailWidth = 280f;
    private const float LibraryListMinHeight = 260f;
    private const float LibraryFooterHintMinWidth = 560f;
    private const float LibraryFactLabelWidth = 118f;
    private const float LibraryRowPadding = 8f;
    private const float LibraryRowIconSize = 32f;
    private const float LibraryRowGap = 2f;
    private const float LibraryTileMinWidth = 108f;
    private const string LibraryMenuPopupId = "##libraryRowMenu";
    private const string LibraryCharacterPopupId = "##libraryCharacter";
    private const string LibraryRenamePopupId = "##libraryRename";
    private const int LibraryCharacterRows = 8;
    private const string LibraryOptionsPopupId = "##libraryOptions";

    private static readonly TimeSpan LibraryRebuildInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan LibraryFileScanInterval = TimeSpan.FromSeconds(2);

    private enum LibraryKind { OwnShare, ReceivedShare, LostShare, LocalFile, OwnLive, RemoteLive }

    private enum LibraryPanel { None, Save, Import, Share }

    private readonly record struct LibraryFileFormat(bool Readable, UfcBlock? Block);

    private sealed record LibraryItem(LibraryKind Kind, string Key, string Name, string Details, DateTime Date, string SearchText)
    {
        public string FavoriteId { get; init; } = string.Empty;
        public bool IsFavorite { get; init; }
        public McdfShareEntryDto? Share { get; init; }
        public LocalMcdfEntry? File { get; init; }
        public CharaDataFullExtendedDto? Live { get; init; }
        public CharaDataMetaInfoExtendedDto? Meta { get; init; }
        public string Owner { get; init; } = string.Empty;
        public string Subtitle { get; init; } = string.Empty;
        public string Character { get; init; } = string.Empty;
        public string? CustomName { get; init; }
        public string DisplayName => CustomName ?? Name;
        public string FullName => CustomName == null ? Name : $"{CustomName} ({Name})";
        public bool WaitingForKey => Kind == LibraryKind.ReceivedShare && Share is { CanDecrypt: false } && Share.Format != 0;
        public long Size => Share?.DataSize ?? File?.FileSize ?? 0;
        public bool IsLive => Kind is LibraryKind.OwnLive or LibraryKind.RemoteLive;
    }

    private readonly record struct LibraryAction(FontAwesomeIcon Icon, string Label, Action OnClick,
        bool Enabled = true, string? Tooltip = null, bool Primary = false, bool Destructive = false);

    private readonly record struct LibraryBadge(FontAwesomeIcon Icon, Vector4 Color, string Tooltip, string? Text = null);

    private readonly record struct LibraryViewKey(int Tab, string Search, bool PoseOnly, bool WorldOnly, LibrarySortColumn Sort, bool Ascending, bool IconView);

    private sealed record LibrarySection(string Title, bool ShowCount, List<LibraryItem> Items);

    private List<LibraryItem> _libraryItems = [];
    private List<LibraryItem> _libraryVisible = [];
    private List<(string Folder, List<LibraryItem> Items)> _libraryFolders = [];
    private List<LibrarySection> _librarySections = [];
    private LibraryViewKey _libraryViewKey;
    private DateTime _libraryBuiltAt = DateTime.MinValue;
    private DateTime _libraryFetchAfter = DateTime.MinValue;
    private bool _localMcdfFolderExists;
    private int _libraryTab;
    private string _librarySearch = string.Empty;
    private string _librarySelectedKey = string.Empty;
    private LibraryPanel _libraryPanel = LibraryPanel.None;
    private LibraryPanel _libraryDrawnPanel = LibraryPanel.None;
    private readonly SlideDrawer _libraryDrawer = new();
    private int _librarySaveTarget = LibrarySaveOnline;
    private string _librarySaveName = string.Empty;
    private bool _libraryPendingOpen;
    private bool _libraryScrollTop;
    private string _libraryFormatKey = string.Empty;
    private Task<LibraryFileFormat>? _libraryFormatTask;
    private LibraryFileFormat? _libraryFormat;
    private static readonly UfcQuality[] UfcQualities = [UfcQuality.Standard, UfcQuality.Light, UfcQuality.Original];
    private Task<bool>? _libraryFetchTask;
    private bool _libraryFetchFailed;
    private readonly ActivityBanner _libraryBanner = new();
    private int _libraryBannerFrame;
    private LibraryItem? _libraryCharacterItem;
    private bool _libraryOpenCharacterPopup;
    private string _libraryCharacterInput = string.Empty;
    private LibraryItem? _libraryRenameItem;
    private bool _libraryOpenRenamePopup;
    private string _libraryRenameInput = string.Empty;

    private bool IsLibraryEditorOpen => _hubPage == HubPage.Library && !string.IsNullOrEmpty(SelectedDtoId) && !_isHandlingSelf;

    private void OpenLibraryReceived(UserData user)
    {
        _hubPage = HubPage.Library;
        _libraryTab = LibraryTabReceived;
        _librarySearch = user.AliasOrUID;
        _librarySelectedKey = string.Empty;
        SelectedDtoId = string.Empty;
    }

    public void OpenReceivedShare(Guid shareId)
    {
        _hubPage = HubPage.Library;
        _libraryTab = LibraryTabReceived;
        _librarySearch = string.Empty;
        _filterPoseOnly = false;
        _filterWorldOnly = false;
        _librarySelectedKey = $"mcdf:{shareId:D}";
        SelectedDtoId = string.Empty;
    }

    private async Task<bool> RunLibraryTask(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Library action failed");
            return false;
        }
    }

    private void DrawLibraryPage()
    {
        EnsureLibraryInitialized();
        ForgetDeletedShare();
        if (_uiSharedService.IsInGpose || _isHandlingSelf) _libraryPanel = LibraryPanel.None;

        if (IsLibraryEditorOpen)
        {
            DrawLibraryEditor();
            return;
        }

        if ((DateTime.UtcNow - _localMcdfScanTime) > LibraryFileScanInterval)
        {
            _localMcdfFolderExists = Directory.Exists(_configService.Current.McdfLocalFolder);
            ScanLocalMcdfFolder();
        }
        RefreshLibraryView();
        SelectNewLiveEntry();

        if (_libraryScrollTop)
        {
            _libraryScrollTop = false;
            ImGui.SetScrollY(0f);
        }

        if (!_uiSharedService.IsInGpose) DrawLibraryHeader();
        DrawLibraryStatus();
        UpdateLibraryBanner();
        DrawMcdfPendingAccess();

        UiSharedService.EndSectionCard();

        var panel = _mcdfShareOpen ? LibraryPanel.Share : _libraryPanel;
        if (panel != LibraryPanel.None) _libraryDrawnPanel = panel;
        _libraryDrawer.Draw("library-panel", panel != LibraryPanel.None, DrawLibraryPanel);

        DrawLibraryBrowser();

        DrawLibraryCharacterPopup();
        DrawLibraryRenamePopup();
        DrawMcdfDownloadPopup();
        DrawMcdfDeleteConfirm();
        DisableDisabled(() => _libraryBanner.DrawOverlay("library-banner"));
    }

    private void DrawLibraryPanel()
    {
        switch (_libraryDrawnPanel)
        {
            case LibraryPanel.Save:
                DrawLibrarySaveForm();
                break;
            case LibraryPanel.Import:
                DrawLibraryImportForm();
                break;
            case LibraryPanel.Share:
                DrawMcdfShareForm();
                break;
        }
        UiSharedService.EndSectionCard();
    }

    private void EnsureLibraryInitialized()
    {
        if (_mcdfShareInitialized || _mcdfShareManager.IsBusy || !_apiController.IsConnected || DateTime.UtcNow < _libraryFetchAfter) return;
        _mcdfShareInitialized = true;
        FetchLibrary();
    }

    private void FetchLibrary()
    {
        var token = EnsureFreshCts(ref _disposalCts).Token;
        _libraryFetchFailed = false;
        _libraryFetchTask = FetchLibraryAsync(token);
        _localMcdfScanTime = DateTime.MinValue;
    }

    private async Task<bool> FetchLibraryAsync(CancellationToken token)
    {
        var results = await Task.WhenAll(
            RunLibraryTask(() => FetchLiveDataAsync(token)),
            RunLibraryTask(() => _mcdfShareManager.RefreshAsync(CancellationToken.None))).ConfigureAwait(false);
        return Array.TrueForAll(results, success => success) && string.IsNullOrEmpty(_mcdfShareManager.LastError);
    }

    private async Task FetchLiveDataAsync(CancellationToken token)
    {
        await _charaDataManager.GetAllData(token).ConfigureAwait(false);
        bool sharedCooldown = _charaDataManager.GetSharedWithYouTimeoutTask is { IsCompleted: false };
        if (!sharedCooldown && _charaDataManager.GetSharedWithYouTask == null)
            await _charaDataManager.GetAllSharedData(token).ConfigureAwait(false);
    }

    private bool IsLibraryFetching
        => _libraryFetchTask is { IsCompleted: false } || (!_mcdfShareInitialized && _apiController.IsConnected);

    private void UpdateLibraryBanner()
    {
        int frame = ImGui.GetFrameCount();
        if (frame - _libraryBannerFrame > 1) _libraryBanner.Hide();
        _libraryBannerFrame = frame;

        bool visible = _libraryBanner.Opacity > 0f;
        var fetch = DescribeLibraryFetch(visible);
        var transfer = DescribeLibraryTransfer(visible);
        _libraryBanner.Update(transfer ?? fetch, ImGui.GetIO().DeltaTime);
    }

    private ActivityBannerContent? DescribeLibraryFetch(bool visible)
    {
        if (IsLibraryFetching)
        {
            return new ActivityBannerContent(FontAwesomeIcon.Sync, Loc.Get("CharaDataHub.Library.Fetch.Title"),
                Loc.Get("CharaDataHub.Library.Fetch.Detail"), null);
        }
        if (_libraryFetchTask is not { IsCompleted: true } finished) return null;

        _libraryFetchTask = null;
        _libraryFetchFailed = !finished.IsCompletedSuccessfully || !finished.Result;
        _libraryBuiltAt = DateTime.MinValue;
        RefreshLibraryView();
        if (_libraryFetchFailed || !visible) return null;

        int own = _libraryItems.Count(item => item.Kind is LibraryKind.OwnShare or LibraryKind.OwnLive);
        int received = _libraryItems.Count(item => item.Kind is LibraryKind.ReceivedShare or LibraryKind.RemoteLive);
        return new ActivityBannerContent(FontAwesomeIcon.Sync, Loc.Get("CharaDataHub.Library.Fetch.Done"),
            Loc.Get("CharaDataHub.Library.Fetch.Count", own, received), 1f, Completed: true);
    }

    private ActivityBannerContent? DescribeLibraryTransfer(bool visible)
    {
        if (_mcdfShareManager.Transfer is not { } transfer) return null;

        var (icon, name) = transfer.Kind switch
        {
            McdfTransferKind.Upload => (FontAwesomeIcon.CloudUploadAlt, "Upload"),
            McdfTransferKind.Download => (FontAwesomeIcon.CloudDownloadAlt, "Download"),
            McdfTransferKind.Generate => (FontAwesomeIcon.File, "Generate"),
            _ => (FontAwesomeIcon.User, "Apply"),
        };
        string prefix = "CharaDataHub.Library.Transfer." + name;
        if (transfer.Step == McdfTransferStep.Completed)
        {
            _mcdfShareManager.DismissCompletedTransfer();
            _localMcdfScanTime = DateTime.MinValue;
            _libraryBuiltAt = DateTime.MinValue;
            return visible ? new ActivityBannerContent(icon, Loc.Get(prefix + ".Done"), transfer.Name, 1f, (int)transfer.Step, Completed: true) : null;
        }

        if (transfer.Kind == McdfTransferKind.Apply && _charaDataManager.ApplyStep is var applyStep and not AppearanceApplyStep.None)
        {
            return new ActivityBannerContent(icon, Loc.Get(prefix, transfer.Name), Loc.Get(prefix + ".Step." + applyStep),
                (int)applyStep / (float)AppearanceApplyStep.Body, (int)McdfTransferStep.Finishing);
        }

        string detail = transfer.Step switch
        {
            McdfTransferStep.Transferring when transfer.Transferred > 0 =>
                Loc.Get("CharaDataHub.Library.Transfer.Progress", FormatFileSize(transfer.Transferred), FormatFileSize(transfer.Total)),
            McdfTransferStep.Transferring => FormatFileSize(transfer.Total),
            McdfTransferStep.Finishing => Loc.Get(prefix + ".Finishing"),
            McdfTransferStep.Preparing when transfer.Total > 0 => Loc.Get("CharaDataHub.Ufc.Progress.Textures", transfer.Transferred, transfer.Total),
            _ => Loc.Get(prefix + ".Preparing"),
        };
        return new ActivityBannerContent(icon, Loc.Get(prefix, transfer.Name), detail, transfer.Fraction, (int)transfer.Step);
    }

    private void RefreshLibraryView()
    {
        var key = new LibraryViewKey(_libraryTab, _librarySearch.Trim(), _filterPoseOnly, _filterWorldOnly,
            _configService.Current.LibrarySort, _configService.Current.LibrarySortAscending, _configService.Current.LibraryIconView);
        bool stale = DateTime.UtcNow - _libraryBuiltAt >= LibraryRebuildInterval;
        if (!stale && key == _libraryViewKey) return;

        if (stale)
        {
            _libraryBuiltAt = DateTime.UtcNow;
            try
            {
                _libraryItems = BuildLibraryItems();
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogTrace(ex, "Library data changed while it was being read");
            }
        }

        _libraryViewKey = key;
        _libraryVisible = SortLibraryItems(_libraryItems.Where(item => MatchesLibraryView(item, key)), key).ToList();
        _libraryFolders = key.Tab == LibraryTabFiles ? BuildLibraryFolders(key) : [];
        _librarySections = key.Tab == LibraryTabFiles ? [] : BuildLibrarySections(key);
    }

    private List<LibrarySection> BuildLibrarySections(LibraryViewKey key)
    {
        if (key.Sort == LibrarySortColumn.Character)
        {
            return _libraryVisible
                .GroupBy(item => item.Character, StringComparer.OrdinalIgnoreCase)
                .Select(group => new LibrarySection(group.Key.Length == 0 ? Loc.Get("CharaDataHub.Library.Character.None") : group.Key, true, group.ToList()))
                .ToList();
        }
        if (key is { Sort: LibrarySortColumn.Date, IconView: false })
        {
            return _libraryVisible
                .GroupBy(item => LibraryMonthOf(item.Date))
                .Select(group => new LibrarySection(FormatLibraryMonth(group.First().Date), false, group.ToList()))
                .ToList();
        }
        return [new LibrarySection(string.Empty, false, _libraryVisible)];
    }

    private static IEnumerable<LibraryItem> SortLibraryItems(IEnumerable<LibraryItem> items, LibraryViewKey key) => key.Sort switch
    {
        LibrarySortColumn.Name when key.Ascending => items.OrderBy(item => item.DisplayName, StringComparer.CurrentCultureIgnoreCase),
        LibrarySortColumn.Name => items.OrderByDescending(item => item.DisplayName, StringComparer.CurrentCultureIgnoreCase),
        LibrarySortColumn.Size when key.Ascending => items.OrderBy(item => item.Size),
        LibrarySortColumn.Size => items.OrderByDescending(item => item.Size),
        LibrarySortColumn.Character => items
            .OrderBy(item => item.Character.Length == 0)
            .ThenBy(item => item.Character, StringComparer.CurrentCultureIgnoreCase)
            .ThenByDescending(item => item.Date),
        _ when key.Ascending => items.OrderBy(item => item.Date),
        _ => items.OrderByDescending(item => item.Date),
    };

    private static bool MatchesLibraryView(LibraryItem item, LibraryViewKey key)
    {
        bool inTab = key.Tab switch
        {
            LibraryTabFavorites => item.IsFavorite,
            LibraryTabOwn => item.Kind is LibraryKind.OwnShare or LibraryKind.OwnLive,
            LibraryTabReceived => item.Kind is LibraryKind.ReceivedShare or LibraryKind.RemoteLive,
            LibraryTabFiles => item.Kind == LibraryKind.LocalFile,
            _ => item.Kind != LibraryKind.LostShare,
        };
        if (!inTab) return false;
        if (key.PoseOnly && !(item.Meta?.HasPoses ?? false)) return false;
        if (key.WorldOnly && !(item.Meta?.HasWorldData ?? false)) return false;
        return key.Search.Length == 0 || item.SearchText.Contains(key.Search, StringComparison.OrdinalIgnoreCase)
            || item.Character.Contains(key.Search, StringComparison.OrdinalIgnoreCase)
            || item.DisplayName.Contains(key.Search, StringComparison.OrdinalIgnoreCase);
    }

    private List<(string Folder, List<LibraryItem> Items)> BuildLibraryFolders(LibraryViewKey key)
    {
        var byFolder = _libraryVisible.ToLookup(item => item.File!.SubFolder, StringComparer.Ordinal);
        bool filtered = key.Search.Length > 0 || key.PoseOnly || key.WorldOnly;
        return _localMcdfFiles
            .Select(file => file.SubFolder)
            .Distinct(StringComparer.Ordinal)
            .Where(folder => !filtered || byFolder.Contains(folder))
            .OrderBy(folder => folder, StringComparer.OrdinalIgnoreCase)
            .Select(folder => (folder, byFolder[folder].ToList()))
            .ToList();
    }

    private List<LibraryItem> BuildLibraryItems()
    {
        var items = new List<LibraryItem>();
        var favorites = new Dictionary<string, CharaDataFavorite>(_configService.Current.FavoriteCodes, StringComparer.Ordinal);
        var knownIds = new HashSet<string>(StringComparer.Ordinal);
        bool favoritesChanged = false;

        void AddShare(McdfShareEntryDto entry, LibraryKind kind)
        {
            var favoriteId = $"mcdf:{entry.Id:D}";
            if (!knownIds.Add(favoriteId)) return;
            bool isFavorite = favorites.TryGetValue(favoriteId, out var favorite);
            if (isFavorite && string.IsNullOrEmpty(favorite!.CustomDescription) && !string.IsNullOrEmpty(entry.Description))
            {
                favorite.CustomDescription = entry.Description;
                favoritesChanged = true;
            }

            var name = string.IsNullOrEmpty(entry.Description) ? entry.Id.ToString("D", CultureInfo.InvariantCulture) : entry.Description;
            bool received = kind == LibraryKind.ReceivedShare;
            var owner = received ? FormatLibraryOwner(entry.OwnerUid, entry.OwnerAlias) : string.Empty;
            var subtitle = JoinLibraryDetails(
                received ? string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Library.Origin.Received"), owner) : Loc.Get("CharaDataHub.Library.Origin.Online"),
                entry.DataSize > 0 ? FormatFileSize(entry.DataSize) : null);
            items.Add(new LibraryItem(kind, favoriteId, name, JoinLibraryDetails(subtitle, FormatLibraryDate(entry.CreatedUtc)),
                entry.CreatedUtc, string.Join('\n', name, owner, entry.OwnerUid, entry.OwnerAlias, favorite?.CustomDescription))
            {
                FavoriteId = favoriteId,
                IsFavorite = isFavorite,
                Share = entry,
                Owner = owner,
                Subtitle = subtitle,
            });
        }

        void AddRemoteLive(string fullId, CharaDataMetaInfoExtendedDto? meta)
        {
            if (!knownIds.Add(fullId)) return;
            bool isFavorite = favorites.TryGetValue(fullId, out var favorite);
            var uid = fullId.Split(':')[0];
            var owner = FormatLibraryOwner(uid, meta?.Uploader.Alias);
            var name = FirstNonEmpty(meta?.Description, favorite?.CustomDescription, fullId);
            var subtitle = JoinLibraryDetails(string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Library.Origin.ReceivedLive"), owner), FormatLibraryPoses(meta));
            items.Add(new LibraryItem(LibraryKind.RemoteLive, fullId, name,
                JoinLibraryDetails(subtitle, meta == null ? null : FormatLibraryDate(meta.UpdatedDate)),
                meta?.UpdatedDate ?? DateTime.MinValue, string.Join('\n', name, owner, fullId, meta?.Uploader.Alias, favorite?.CustomDescription))
            {
                FavoriteId = fullId,
                IsFavorite = isFavorite,
                Meta = meta,
                Owner = owner,
                Subtitle = subtitle,
            });
        }

        foreach (var entry in _mcdfShareManager.OwnShares) AddShare(entry, LibraryKind.OwnShare);
        foreach (var entry in _mcdfShareManager.SharedShares) AddShare(entry, LibraryKind.ReceivedShare);

        foreach (var live in _charaDataManager.OwnCharaData.Values)
        {
            knownIds.Add(live.FullId);
            _ = _charaDataManager.TryGetMetaInfo(live.FullId, out var meta);
            bool isFavorite = favorites.TryGetValue(live.FullId, out var favorite);
            var name = FirstNonEmpty(live.Description, favorite?.CustomDescription, live.Id);
            var subtitle = JoinLibraryDetails(Loc.Get("CharaDataHub.Library.Origin.Live"), FormatLibraryPoses(meta));
            items.Add(new LibraryItem(LibraryKind.OwnLive, live.FullId, name, JoinLibraryDetails(subtitle, FormatLibraryDate(live.UpdatedDate)),
                live.UpdatedDate, string.Join('\n', name, live.FullId, favorite?.CustomDescription))
            {
                FavoriteId = live.FullId,
                IsFavorite = isFavorite,
                Live = live,
                Meta = meta,
                Subtitle = subtitle,
            });
        }

        foreach (var file in _localMcdfFiles)
        {
            if (string.IsNullOrEmpty(file.FilePath)) continue;
            var subtitle = JoinLibraryDetails(Loc.Get("CharaDataHub.Library.Origin.File"), FormatFileSize(file.FileSize));
            items.Add(new LibraryItem(LibraryKind.LocalFile, "file:" + file.FilePath, file.Description,
                JoinLibraryDetails(subtitle, string.IsNullOrEmpty(file.SubFolder) ? FormatLibraryDate(file.LastModified) : file.SubFolder),
                file.LastModified.ToUniversalTime(), string.Join('\n', file.Description, file.SubFolder))
            {
                File = file,
                Subtitle = subtitle,
            });
        }

        foreach (var meta in _charaDataManager.SharedWithYouData.Values.SelectMany(list => list))
            AddRemoteLive(meta.FullId, meta);

        foreach (var (id, favorite) in favorites)
        {
            if (!id.StartsWith("mcdf:", StringComparison.Ordinal))
            {
                _ = _charaDataManager.TryGetMetaInfo(id, out var meta);
                AddRemoteLive(id, meta);
                continue;
            }
            if (!knownIds.Add(id)) continue;
            var name = FirstNonEmpty(favorite.CustomDescription, id["mcdf:".Length..]);
            var lost = Loc.Get(_mcdfShareManager.HasLoadedShares ? "CharaDataHub.Library.Origin.Lost" : "CharaDataHub.Library.Origin.Pending");
            items.Add(new LibraryItem(LibraryKind.LostShare, id, name, lost, DateTime.MinValue, name)
            {
                Subtitle = lost,
                FavoriteId = id,
                IsFavorite = true,
            });
        }

        if (favoritesChanged) _configService.Save();
        var customNames = _configService.Current.LibraryNames;
        var named = items.ConvertAll(item => customNames.TryGetValue(item.Key, out var customName) ? item with { CustomName = customName } : item);
        return AssignLibraryCharacters(named).OrderByDescending(item => item.Date).ToList();
    }

    private IEnumerable<LibraryItem> AssignLibraryCharacters(List<LibraryItem> items)
    {
        var chosen = _configService.Current.LibraryCharacters;
        var guessed = AppearanceCharacterGuesser.Guess(items.Where(HasLibraryName).Select(item => item.DisplayName), chosen.Values.ToList());
        return items.Select(item => item with { Character = CharacterOf(item) });

        string CharacterOf(LibraryItem item)
        {
            if (chosen.TryGetValue(item.Key, out var character)) return character;
            return HasLibraryName(item) ? guessed[item.DisplayName] : string.Empty;
        }
    }

    private static bool HasLibraryName(LibraryItem item)
        => item.CustomName != null || (!string.Equals(item.Name, item.Key, StringComparison.Ordinal) && !Guid.TryParse(item.Name, out _)
            && !string.Equals(item.Name, item.Live?.Id, StringComparison.Ordinal));

    private string FormatLibraryOwner(string uid, string? alias)
    {
        var name = FormatUidWithName(uid);
        return string.Equals(name, uid, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(alias) ? alias : name;
    }

    private static string? FormatLibraryPoses(CharaDataMetaInfoExtendedDto? meta)
        => meta is { HasPoses: true }
            ? string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Library.Poses"), meta.PoseExtended.Count)
            : null;

    private static string FormatLibraryDate(DateTime date) => date.ToLocalTime().ToString("dd/MM/yyyy", CultureInfo.CurrentCulture);

    private static string FormatLibraryShortDate(DateTime date)
    {
        var local = date.ToLocalTime();
        return local.ToString(local.Year == DateTime.Now.Year ? "d MMM" : "d MMM yyyy", Loc.CurrentCulture);
    }

    private static string FormatLibraryMonth(DateTime date)
    {
        if (date == DateTime.MinValue) return Loc.Get("CharaDataHub.Library.Undated");
        var month = date.ToLocalTime().ToString("MMMM yyyy", Loc.CurrentCulture);
        return char.ToUpper(month[0], Loc.CurrentCulture) + month[1..];
    }

    private static int LibraryMonthOf(DateTime date)
    {
        if (date == DateTime.MinValue) return 0;
        var local = date.ToLocalTime();
        return local.Year * 12 + local.Month;
    }

    private static string FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;

    private static string JoinLibraryDetails(params string?[] parts) => string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p)));

    private void DrawLibraryHeader()
    {
        using var id = ImRaii.PushId("libraryHeader");
        using var disabled = ImRaii.Disabled(_isHandlingSelf);
        bool save = DrawHubPageHeader(Loc.Get("CharaDataHub.Library.Intro"), Loc.Get("CharaDataHub.Library.Save.Open"), FontAwesomeIcon.Plus,
            Loc.Get("CharaDataHub.Library.Import.Open"), FontAwesomeIcon.FileImport, out bool import);
        if (_isHandlingSelf) UiSharedService.AttachToolTip(Loc.Get("CharaDataHub.CreationDisabledTooltip"));
        if (save) ToggleLibraryPanel(LibraryPanel.Save);
        else if (import) ToggleLibraryPanel(LibraryPanel.Import);
    }

    private void ToggleLibraryPanel(LibraryPanel panel)
    {
        bool shareFormOpen = _mcdfShareOpen;
        _mcdfShareOpen = false;
        _libraryPanel = !shareFormOpen && _libraryPanel == panel ? LibraryPanel.None : panel;
    }

    private void OpenLibraryShare(string sourceId, bool isLocal, string name, McdfShareEntryDto? entry = null)
    {
        _libraryPanel = LibraryPanel.None;
        BeginMcdfShare(sourceId, isLocal, name, entry);
        _libraryScrollTop = true;
    }

    private void DrawLibraryStatus()
    {
        var success = _mcdfShareManager.LastSuccess;
        if (!string.Equals(success, _mcdfShownSuccess, StringComparison.Ordinal))
        {
            _mcdfShownSuccess = success;
            _mcdfSuccessSince = DateTime.UtcNow;
        }

        string? progress = null;
        if (_charaDataManager.DataCreationTask is { IsCompleted: false }) progress = Loc.Get("CharaDataHub.Mcd.Online.Creating");

        string? error = _mcdfShareManager.LastError;
        if (string.IsNullOrEmpty(error) && _charaDataManager.DataCreationTask is { IsCompletedSuccessfully: true } creation && !creation.Result.Success)
            error = creation.Result.Output;

        if (string.IsNullOrEmpty(error) && _libraryFetchFailed) error = Loc.Get("CharaDataHub.Library.Fetch.Failed");

        bool showSuccess = (DateTime.UtcNow - _mcdfSuccessSince).TotalSeconds < 6;
        DrawHubPageStatus(progress, error, showSuccess ? success : null);
    }

    private void SelectNewLiveEntry()
    {
        if (!_selectNewEntry) return;
        var liveItems = _libraryItems.Where(item => item.Kind == LibraryKind.OwnLive).ToList();
        if (liveItems.Count <= _dataEntries) return;

        SelectedDtoId = liveItems.MaxBy(item => item.Live!.CreatedDate)!.Live!.Id;
        _selectNewEntry = false;
        _libraryPanel = LibraryPanel.None;
    }

    private void DrawLibrarySaveForm()
    {
        using var id = ImRaii.PushId("librarySave");
        UiSharedService.BeginSectionCard(Loc.Get("CharaDataHub.Library.Save.Title"), FontAwesomeIcon.Camera);
        DrawSubTabButtons(
            [Loc.Get("CharaDataHub.Library.Save.Online"), Loc.Get("CharaDataHub.Library.Save.File"), Loc.Get("CharaDataHub.Library.Save.Live")],
            [FontAwesomeIcon.CloudUploadAlt, FontAwesomeIcon.File, FontAwesomeIcon.Edit],
            ref _librarySaveTarget, UiSharedService.AccentColor);
        ImGuiHelpers.ScaledDummy(4f);

        switch (_librarySaveTarget)
        {
            case LibrarySaveFile:
                DrawLibrarySaveFile();
                break;
            case LibrarySaveLive:
                DrawLibrarySaveLive();
                break;
            default:
                DrawLibrarySaveOnline();
                break;
        }
        UiSharedService.EndSectionCard();
    }

    private bool DrawLibraryFormFooter(string confirmLabel, FontAwesomeIcon icon, bool canConfirm, string? hint = null, string? tooltip = null)
    {
        if (hint != null && ImGui.GetContentRegionAvail().X < LibraryFooterHintMinWidth * ImGuiHelpers.GlobalScale)
        {
            UiSharedService.ColorTextWrapped(hint, ImGuiColors.DalamudGrey);
            hint = null;
        }
        bool confirmed = DrawHubFormFooter(hint, Loc.Get("Common.Cancel"), confirmLabel, icon, canConfirm, tooltip, out bool cancelled);
        if (cancelled) _libraryPanel = LibraryPanel.None;
        return confirmed;
    }

    private static void SetLibraryFieldWidth()
        => ImGui.SetNextItemWidth(MathF.Min(420f * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X));

    private void DrawLibrarySaveOnline()
    {
        UiSharedService.ColorTextWrapped(Loc.Get("CharaDataHub.Library.Save.Online.Help"), ImGuiColors.DalamudGrey);
        ImGuiHelpers.ScaledDummy(2f);
        SetLibraryFieldWidth();
        bool submitted = ImGui.InputTextWithHint("##librarySaveName", Loc.Get("CharaDataHub.Mcdf.NewSnapshot.Placeholder"), ref _librarySaveName, 128,
            ImGuiInputTextFlags.EnterReturnsTrue);
        DrawLibraryReplaceNotice(_librarySaveName, keepsRecipients: true);
        bool canUpload = DrawMcdfEncryptionWarning();
        ImGuiHelpers.ScaledDummy(4f);
        DrawLibraryEncryptionOption(Loc.Get("CharaDataHub.Library.Save.Online.Confirm"), FontAwesomeIcon.CloudUploadAlt);
        bool canSave = canUpload && _mcdfShareManager.HasLoadedShares && !_mcdfShareManager.IsBusy && _apiController.IsConnected && !string.IsNullOrWhiteSpace(_librarySaveName);
        submitted |= DrawLibraryFormFooter(Loc.Get("CharaDataHub.Library.Save.Online.Confirm"), FontAwesomeIcon.CloudUploadAlt, canSave);
        if (!submitted || !canSave) return;

        var name = _librarySaveName.Trim();
        _ = RunLibraryTask(() => _mcdfShareManager.CreateShareAsync(name, [], [], null, CancellationToken.None));
        _librarySaveName = string.Empty;
        _libraryPanel = LibraryPanel.None;
    }

    private void DrawLibraryReplaceNotice(string name, bool keepsRecipients)
    {
        if (string.IsNullOrWhiteSpace(name) || _mcdfShareManager.FindOwnShare(name) is not { } existing) return;
        UiSharedService.ColorTextWrapped(DescribeReplacement(existing, keepsRecipients), ImGuiColors.DalamudYellow);
    }

    private static string DescribeReplacement(McdfShareEntryDto existing, bool keepsRecipients)
    {
        int recipients = existing.AllowedIndividuals.Count + existing.AllowedSyncshells.Count;
        return keepsRecipients && recipients > 0
            ? string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Library.Replace.Recipients"), recipients)
            : Loc.Get("CharaDataHub.Library.Replace.Notice");
    }

    private void DrawLibraryEncryptionOption(string confirmLabel, FontAwesomeIcon confirmIcon)
    {
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        float buttons = CapsuleButton.MeasureWidth(Loc.Get("Common.Cancel")) + spacing + CapsuleButton.MeasureWidth(confirmLabel, confirmIcon);
        float option = ToggleSwitch.MeasureWidth(Loc.Get("CharaDataHub.Mcdf.Encryption.Toggle")) + spacing + ImGui.GetFrameHeight();
        if (option + spacing * 2f + buttons > ImGui.GetContentRegionAvail().X)
        {
            DrawMcdfEncryptionToggle();
            ImGuiHelpers.ScaledDummy(2f);
            return;
        }

        float rowY = ImGui.GetCursorPosY();
        ImGui.SetCursorPosY(rowY + MathF.Max(0f, (CapsuleButton.HitRegionHeight - ImGui.GetFrameHeight()) / 2f));
        DrawMcdfEncryptionToggle();
        ImGui.SetCursorPosY(rowY);
    }

    private void DrawMcdfEncryptionToggle()
    {
        bool encrypt = _mareConfigService.Current.EncryptMcdfShares;
        ImGui.AlignTextToFramePadding();
        using (ImRaii.Disabled(_mcdfShareManager.EncryptionUnsupported && !encrypt))
        {
            if (ToggleSwitch.Draw(Loc.Get("CharaDataHub.Mcdf.Encryption.Toggle") + "##mcdfEncrypt", ref encrypt))
            {
                _mareConfigService.Current.EncryptMcdfShares = encrypt;
                _mareConfigService.Save();
            }
        }
        _uiSharedService.DrawHelpText(Loc.Get("Settings.Transfer.EncryptMcdfShares.Help"));
    }

    private bool DrawMcdfEncryptionWarning()
    {
        if (!_mcdfShareManager.EncryptionUnsupported) return true;

        bool encrypt = _mareConfigService.Current.EncryptMcdfShares;
        UiSharedService.ColorTextWrapped(Loc.Get(encrypt ? "CharaDataHub.Mcdf.Encryption.Toggle.Blocked" : "CharaDataHub.Mcdf.Encryption.Toggle.Unsupported"),
            encrypt ? ImGuiColors.DalamudYellow : ImGuiColors.DalamudGrey);
        return !encrypt;
    }

    private void DrawMcdfDownloadToggle(bool encrypted, bool wasAllowed)
    {
        bool allow = !encrypted || _mcdfShareAllowDownload;
        ImGui.AlignTextToFramePadding();
        using (ImRaii.Disabled(!encrypted))
        {
            if (ToggleSwitch.Draw(Loc.Get("CharaDataHub.Mcdf.Save.Toggle") + "##mcdfAllowDownload", ref allow)) _mcdfShareAllowDownload = allow;
        }
        _uiSharedService.DrawHelpText(Loc.Get("CharaDataHub.Mcdf.Save.Toggle.Help"));

        if (!encrypted) UiSharedService.ColorTextWrapped(Loc.Get("CharaDataHub.Mcdf.Save.Toggle.NotEncrypted"), ImGuiColors.DalamudGrey);
        else if (allow) UiSharedService.ColorTextWrapped(Loc.Get("CharaDataHub.Mcdf.Save.Toggle.On"), ImGuiColors.DalamudYellow);
        else UiSharedService.ColorTextWrapped(Loc.Get(wasAllowed ? "CharaDataHub.Mcdf.Save.Toggle.OffLate" : "CharaDataHub.Mcdf.Save.Toggle.Off"), ImGuiColors.DalamudGrey);
    }

    private void DrawLibrarySaveFile()
    {
        UiSharedService.ColorTextWrapped(Loc.Get("CharaDataHub.Library.Save.File.Help"), ImGuiColors.DalamudGrey,
            ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - ImGui.GetFrameHeight() - ImGui.GetStyle().ItemSpacing.X);
        _uiSharedService.DrawHelpText(Loc.Get("CharaDataHub.Mcdf.Export.Help") + "\n\n" + Loc.Get("CharaDataHub.Mcdf.Export.Note"));
        ImGuiHelpers.ScaledDummy(2f);
        ThemedCheckbox.Draw("##readExport", ref _readExport);
        ImGui.SameLine();
        UiSharedService.TextWrapped(Loc.Get("CharaDataHub.Mcdf.Export.Consent"));
        ImGuiHelpers.ScaledDummy(2f);
        using (ImRaii.Disabled(!_readExport))
        {
            SetLibraryFieldWidth();
            ImGui.InputTextWithHint("##exportDescription", Loc.Get("CharaDataHub.Mcdf.Export.DescriptionHint"), ref _exportDescription, 255);
        }

        ImGuiHelpers.ScaledDummy(2f);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(Loc.Get("CharaDataHub.Ufc.Quality.Label"));
        ImGui.SameLine();
        ImGui.SetNextItemWidth(160f * ImGuiHelpers.GlobalScale);
        _uiSharedService.DrawCombo("##ufcQuality", UfcQualities, q => Loc.Get("CharaDataHub.Ufc.Quality." + q), q => _exportQuality = q, _exportQuality);
        _uiSharedService.DrawHelpText(Loc.Get("CharaDataHub.Ufc.Quality.Help"));

        if (!DrawLibraryFormFooter(Loc.Get("CharaDataHub.Library.Save.File.Confirm"), FontAwesomeIcon.Save, _readExport && !_mcdfShareManager.IsBusy))
            return;

        var description = _exportDescription;
        var quality = _exportQuality;
        var defaultFileName = UfcFileName.For(SanitizeFileName(description, "export"), quality);
        _uiSharedService.FileDialogManager.SaveFileDialog(Loc.Get("CharaDataHub.Mcdf.Export.DialogTitle"), ".mcdf", defaultFileName, ".mcdf", (success, path) =>
        {
            if (!success) return;

            _configService.Current.LastSavedCharaDataLocation = Path.GetDirectoryName(path) ?? string.Empty;
            _configService.Save();

            _ = RunLibraryTask(() => _mcdfShareManager.GenerateFileAsync(description, path, quality, CancellationToken.None));
            _exportDescription = string.Empty;
            _libraryPanel = LibraryPanel.None;
        }, GetMcdfDialogFolder());
    }

    private string? GetMcdfDialogFolder()
    {
        if (_localMcdfFolderExists) return _configService.Current.McdfLocalFolder;
        var last = _configService.Current.LastSavedCharaDataLocation;
        return Directory.Exists(last) ? last : null;
    }

    private void DrawLibrarySaveLive()
    {
        int count = _charaDataManager.OwnCharaData.Count;
        int max = _charaDataManager.MaxCreatableCharaData;
        UiSharedService.ColorTextWrapped(Loc.Get("CharaDataHub.Library.Save.Live.Help"), ImGuiColors.DalamudGrey);
        if (_charaDataManager.Initialized && count >= max)
            UiSharedService.ColorTextWrapped(Loc.Get("CharaDataHub.Mcd.Online.EntryMaxed"), ImGuiColors.DalamudYellow);

        bool canCreate = _charaDataManager.Initialized && _apiController.IsConnected && _charaDataManager.DataCreationTask == null && count < max;
        string? tooltip = _charaDataManager.DataCreationTask != null ? Loc.Get("CharaDataHub.Mcd.Online.NewEntryCooldown") : null;
        string? hint = _charaDataManager.Initialized
            ? string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Mcd.Online.EntryCount"), count, max)
            : null;
        if (!DrawLibraryFormFooter(Loc.Get("CharaDataHub.Library.Save.Live.Confirm"), FontAwesomeIcon.Plus, canCreate, hint, tooltip)) return;

        _dataEntries = count;
        _charaDataManager.CreateCharaDataEntry(EnsureFreshCts(ref _closalCts).Token);
        _selectNewEntry = true;
    }

    private void DrawLibraryBrowser()
    {
        float scale = ImGuiHelpers.GlobalScale;
        var avail = ImGui.GetContentRegionAvail();
        float height = MathF.Max(LibraryListMinHeight * scale, avail.Y);
        bool split = avail.X >= LibrarySplitMinWidth * scale;

        var selected = _libraryItems.Find(item => string.Equals(item.Key, _librarySelectedKey, StringComparison.Ordinal));
        if (!split && selected != null)
        {
            using var detailOnly = ImRaii.Child("library-detail", new Vector2(0f, height), false);
            if (!detailOnly) return;
            if (CapsuleButton.Draw(Loc.Get("CharaDataHub.Library.Back"), FontAwesomeIcon.ArrowLeft)) _librarySelectedKey = string.Empty;
            DrawLibraryDetail(selected);
            _libraryBanner.ReserveOverlaySpace();
            return;
        }

        if (split && (selected == null || !_libraryVisible.Contains(selected))) selected = _libraryVisible.FirstOrDefault();
        bool showDetail = split && selected != null;
        float gap = ImGui.GetStyle().ItemSpacing.X;
        float listWidth = showDetail ? avail.X - LibraryDetailWidth * scale - gap : 0f;

        using (var list = ImRaii.Child("library-list", new Vector2(listWidth, height), false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if (list)
            {
                DrawLibraryToolbar();
                using var rows = ImRaii.Child("library-rows", Vector2.Zero, false);
                if (rows)
                {
                    DrawLibraryRows(selected);
                    _libraryBanner.ReserveOverlaySpace();
                }
            }
        }

        if (!showDetail) return;
        ImGui.SameLine(0f, gap);
        using var detail = ImRaii.Child("library-detail", new Vector2(0f, height), false);
        if (!detail) return;
        DrawLibraryDetail(selected!);
        _libraryBanner.ReserveOverlaySpace();
    }

    private void DrawLibraryToolbar()
    {
        DrawSubTabButtons(
            [
                Loc.Get("CharaDataHub.Library.All"),
                Loc.Get("CharaDataHub.Apply.Tabs.Favorites"),
                Loc.Get("CharaDataHub.Apply.Tabs.YourOwn"),
                Loc.Get("CharaDataHub.Library.Tab.Received"),
                Loc.Get("CharaDataHub.Library.Tab.Files"),
            ],
            [FontAwesomeIcon.LayerGroup, FontAwesomeIcon.Star, FontAwesomeIcon.User, FontAwesomeIcon.ShareAlt, FontAwesomeIcon.File],
            ref _libraryTab, UiSharedService.AccentColor);
        ImGuiHelpers.ScaledDummy(2f);

        bool canAddFolder = _libraryTab == LibraryTabFiles && _localMcdfFolderExists;
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        float buttons = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.SlidersH).X + _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Sync).X + spacing * 3f
            + _uiSharedService.GetIconButtonSize(FontAwesomeIcon.List).X + _uiSharedService.GetIconButtonSize(FontAwesomeIcon.ThLarge).X + ImGuiHelpers.GlobalScale;
        if (canAddFolder) buttons += _uiSharedService.GetIconButtonSize(FontAwesomeIcon.FolderPlus).X + spacing;

        ImGui.SetNextItemWidth(MathF.Max(100f * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - buttons));
        ImGui.InputTextWithHint("##librarySearch", Loc.Get("CharaDataHub.Library.Search"), ref _librarySearch, 128);

        ImGui.SameLine();
        using (ImRaii.PushColor(ImGuiCol.Text, UiSharedService.AccentColor, _filterPoseOnly || _filterWorldOnly))
        {
            if (_uiSharedService.IconButton(FontAwesomeIcon.SlidersH)) ImGui.OpenPopup(LibraryOptionsPopupId);
        }
        UiSharedService.AttachToolTip(Loc.Get("CharaDataHub.Library.Options"));
        DrawLibraryOptions();

        ImGui.SameLine();
        bool cooldown = _charaDataManager.DataGetTimeoutTask is { IsCompleted: false };
        bool fetching = _charaDataManager.GetAllDataTask is { IsCompleted: false } || _mcdfShareManager.IsBusy;
        using (ImRaii.Disabled(cooldown || fetching || !_apiController.IsConnected))
        {
            if (_uiSharedService.IconButton(FontAwesomeIcon.Sync)) FetchLibrary();
        }
        UiSharedService.AttachToolTip(Loc.Get(cooldown ? "CharaDataHub.Mcd.Online.DownloadAllCooldown" : "CharaDataHub.Mcd.Online.Refresh"));

        ImGui.SameLine();
        DrawLibraryViewButton(FontAwesomeIcon.List, "CharaDataHub.Library.View.List", false);
        ImGui.SameLine(0f, ImGuiHelpers.GlobalScale);
        DrawLibraryViewButton(FontAwesomeIcon.ThLarge, "CharaDataHub.Library.View.Icons", true);

        if (canAddFolder)
        {
            ImGui.SameLine();
            if (_uiSharedService.IconButton(FontAwesomeIcon.FolderPlus))
            {
                _mcdfShowNewFolderInput = !_mcdfShowNewFolderInput;
                _mcdfNewFolderName = string.Empty;
            }
            UiSharedService.AttachToolTip(Loc.Get("CharaDataHub.Mcdf.Local.NewFolder"));
            if (_mcdfShowNewFolderInput) DrawMcdfNewFolderInput(ImGuiHelpers.GlobalScale);
        }
        ImGuiHelpers.ScaledDummy(2f);
    }

    private void DrawLibraryOptions()
    {
        if (!ImGui.IsPopupOpen(LibraryOptionsPopupId)) return;
        using var style = PopupMenu.PushStyle();
        using var popup = ImRaii.Popup(LibraryOptionsPopupId);
        if (!popup) return;

        UiSharedService.ColorText(Loc.Get("CharaDataHub.Library.Sort.Title"), ImGuiColors.DalamudGrey);
        DrawLibrarySortRow("CharaDataHub.Library.Sort.Newest", LibrarySortColumn.Date, false);
        DrawLibrarySortRow("CharaDataHub.Library.Sort.Oldest", LibrarySortColumn.Date, true);
        DrawLibrarySortRow("CharaDataHub.Library.Sort.Character", LibrarySortColumn.Character, true);
        DrawLibrarySortRow("CharaDataHub.Library.Sort.Name", LibrarySortColumn.Name, true);
        DrawLibrarySortRow("CharaDataHub.Library.Sort.Size", LibrarySortColumn.Size, false);
        PopupMenu.Section(Loc.Get("CharaDataHub.Apply.Filters.Title"));
        ToggleSwitch.Draw(Loc.Get("CharaDataHub.Apply.Filters.OnlyPose"), ref _filterPoseOnly);
        ToggleSwitch.Draw(Loc.Get("CharaDataHub.Apply.Filters.OnlyWorld"), ref _filterWorldOnly);
    }

    private void DrawLibrarySortRow(string labelKey, LibrarySortColumn column, bool ascending)
    {
        var config = _configService.Current;
        bool active = config.LibrarySort == column && config.LibrarySortAscending == ascending;
        if (!PopupMenu.Row(FontAwesomeIcon.Check, Loc.Get(labelKey), labelKey, active ? null : Vector4.Zero) || active) return;
        config.LibrarySort = column;
        config.LibrarySortAscending = ascending;
        _configService.Save();
    }

    private void DrawLibraryRows(LibraryItem? selected)
    {
        if (_libraryVisible.Count == 0 && _libraryFolders.Count == 0)
        {
            if (!IsLibraryFetching) DrawLibraryEmptyState();
            return;
        }

        if (_libraryTab != LibraryTabFiles)
        {
            for (int i = 0; i < _librarySections.Count; i++)
            {
                var section = _librarySections[i];
                if (section.Title.Length > 0) DrawLibrarySectionTitle(section, i == 0);
                DrawLibraryItems(section.Items, 0f, selected);
            }
            return;
        }

        bool searching = _libraryViewKey.Search.Length > 0;
        float indent = 18f * ImGuiHelpers.GlobalScale;
        foreach (var (folder, items) in _libraryFolders)
        {
            bool root = string.IsNullOrEmpty(folder);
            bool collapsed = !root && !searching && _collapsedMcdfFolders.Contains(folder);
            if (!root) DrawMcdfFolderRow(folder, collapsed);
            if (!collapsed) DrawLibraryItems(items, root ? 0f : indent, selected);
        }
    }

    private void DrawLibraryItems(List<LibraryItem> items, float indent, LibraryItem? selected)
    {
        if (_configService.Current.LibraryIconView)
        {
            DrawLibraryGrid(items, selected);
            return;
        }

        for (int i = 0; i < items.Count; i++)
        {
            var next = i + 1 < items.Count ? items[i + 1] : null;
            bool isSelected = ReferenceEquals(items[i], selected);
            DrawLibraryRow(items[i], indent, next != null && !isSelected && !ReferenceEquals(next, selected), isSelected);
        }
    }

    private void DrawLibraryEmptyState()
    {
        float padding = 24f * ImGuiHelpers.GlobalScale;
        if (_libraryViewKey.Search.Length > 0 || _filterPoseOnly || _filterWorldOnly)
        {
            _uiSharedService.DrawEmptyState(FontAwesomeIcon.Search, Loc.Get("CharaDataHub.Library.Empty.Search.Title"),
                Loc.Get("CharaDataHub.Library.Empty.Search.Hint"), topPadding: padding);
            return;
        }

        switch (_libraryTab)
        {
            case LibraryTabFavorites:
                _uiSharedService.DrawEmptyState(FontAwesomeIcon.Star, Loc.Get("CharaDataHub.Library.Empty.Favorites.Title"),
                    Loc.Get("CharaDataHub.Library.Empty.Favorites.Hint"), topPadding: padding);
                break;
            case LibraryTabReceived:
                _uiSharedService.DrawEmptyState(FontAwesomeIcon.ShareAlt, Loc.Get("CharaDataHub.Library.Empty.Received.Title"),
                    Loc.Get("CharaDataHub.Library.Empty.Received.Hint"), topPadding: padding);
                break;
            case LibraryTabFiles:
                _uiSharedService.DrawEmptyState(FontAwesomeIcon.FolderOpen,
                    Loc.Get(_localMcdfFolderExists ? "CharaDataHub.Library.Empty.Files.Title" : "CharaDataHub.Library.Empty.Folder.Title"),
                    Loc.Get(_localMcdfFolderExists ? "CharaDataHub.Library.Empty.Files.Hint" : "CharaDataHub.Library.Empty.Folder.Hint"),
                    topPadding: padding);
                break;
            default:
                _uiSharedService.DrawEmptyState(FontAwesomeIcon.BookOpen, Loc.Get("CharaDataHub.Library.Empty.All.Title"),
                    Loc.Get("CharaDataHub.Library.Empty.All.Hint"), topPadding: padding);
                break;
        }
    }

    private void DrawLibraryViewButton(FontAwesomeIcon icon, string tooltipKey, bool iconView)
    {
        bool active = _configService.Current.LibraryIconView == iconView;
        using (ImRaii.PushColor(ImGuiCol.Button, UiSharedService.AccentColor, active))
        {
            if (_uiSharedService.IconButton(icon) && !active)
            {
                _configService.Current.LibraryIconView = iconView;
                _configService.Save();
            }
        }
        UiSharedService.AttachToolTip(Loc.Get(tooltipKey));
    }

    private static void DrawLibrarySectionTitle(LibrarySection section, bool first)
    {
        ImGuiHelpers.ScaledDummy(first ? 2f : 10f);
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + LibraryRowPadding * ImGuiHelpers.GlobalScale);
        UiSharedService.ColorText(section.Title, UiSharedService.ThemeNavText);
        if (section.ShowCount)
        {
            ImGui.SameLine();
            UiSharedService.ColorText(section.Items.Count.ToString(CultureInfo.CurrentCulture), ImGuiColors.DalamudGrey);
        }
        ImGuiHelpers.ScaledDummy(1f);
    }

    private void DrawLibraryRow(LibraryItem item, float indent, bool divided, bool selected)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float pad = LibraryRowPadding * scale;
        float lineHeight = ImGui.GetTextLineHeight();
        float smallSize = ImGui.GetFontSize() * UiSharedService.ContentFontScale;
        float textBlock = lineHeight + 2f * scale + smallSize;
        float rowHeight = MathF.Round(MathF.Max(LibraryRowIconSize * scale, textBlock) + pad * 2f);
        float rowEnd = rowHeight + LibraryRowGap * scale;
        float width = ImGui.GetContentRegionAvail().X;
        var start = ImGui.GetCursorPos();
        var min = ImGui.GetCursorScreenPos() + new Vector2(indent, 0f);
        var max = new Vector2(min.X - indent + width, min.Y + rowHeight);

        if (!ImGui.IsRectVisible(min, max))
        {
            ImGui.Dummy(new Vector2(width, rowHeight));
            ImGui.SetCursorPosY(start.Y + rowEnd);
            return;
        }

        using var rowId = ImRaii.PushId(item.Key);
        var drawList = ImGui.GetWindowDrawList();
        bool hovered = !_disableUI && ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) && ImGui.IsMouseHoveringRect(min, max);
        bool active = hovered || selected || ImGui.IsPopupOpen(LibraryMenuPopupId);
        if (selected) drawList.AddRectFilled(min, max, ImGui.GetColorU32(UiSharedService.ThemeSelectedBg), UiSharedService.RadiusCard * scale);
        else if (hovered) drawList.AddRectFilled(min, max, ImGui.GetColorU32(UiSharedService.ThemeFrameBgHovered with { W = 0.45f }), UiSharedService.RadiusCard * scale);

        DrawLibraryRowIcon(item, new Vector2(min.X + pad, min.Y + (rowHeight - LibraryRowIconSize * scale) / 2f), selected);
        float textX = indent + pad + (LibraryRowIconSize + 10f) * scale;
        float textEnd = DrawLibraryRowTrailing(item, start, width - pad, textX, rowHeight, active, out bool overControl);

        float textWidth = MathF.Max(20f * scale, textEnd - textX);
        string name = UiSharedService.TruncateToWidth(item.DisplayName, textWidth);
        string subtitle = UiSharedService.TruncateToWidth(item.Subtitle, textWidth / UiSharedService.ContentFontScale);
        var textMin = new Vector2(min.X - indent + textX, MathF.Round(min.Y + (rowHeight - textBlock) / 2f));
        drawList.AddText(textMin, ImGui.GetColorU32(ImGuiCol.Text), name);
        drawList.AddText(ImGui.GetFont(), smallSize, textMin + new Vector2(0f, lineHeight + 2f * scale), ImGui.GetColorU32(ImGuiColors.DalamudGrey), subtitle);
        if (divided && !hovered)
        {
            float lineY = max.Y + LibraryRowGap * scale / 2f;
            drawList.AddLine(new Vector2(textMin.X, lineY), new Vector2(max.X - pad, lineY), ImGui.GetColorU32(UiSharedService.ThemeSeparator), scale);
        }

        HandleLibraryItemClick(item, hovered && !overControl, hovered);
        DrawLibraryMenu(item);

        ImGui.SetCursorPos(start);
        ImGui.Dummy(new Vector2(width, rowHeight));
        bool truncated = name.Length != item.DisplayName.Length || subtitle.Length != item.Subtitle.Length;
        if (truncated && hovered && ImGui.GetMousePos().X < textMin.X + textWidth) UiSharedService.AttachToolTip(item.FullName + "\n" + item.Details);
        ImGui.SetCursorPosY(start.Y + rowEnd);
    }

    private void DrawLibraryRowIcon(LibraryItem item, Vector2 min, bool selected)
    {
        float size = LibraryRowIconSize * ImGuiHelpers.GlobalScale;
        var color = GetLibraryIconColor(item);
        var icon = GetLibraryIcon(item);
        var iconSize = UiSharedService.GetIconSize(icon);
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(min, min + new Vector2(size, size), ImGui.GetColorU32(color with { W = selected ? 0.85f : 0.18f }), UiSharedService.RadiusCard * ImGuiHelpers.GlobalScale);
        using (_uiSharedService.IconFont.Push())
        {
            var position = min + (new Vector2(size, size) - iconSize) / 2f;
            drawList.AddText(new Vector2(MathF.Round(position.X), MathF.Round(position.Y)), ImGui.GetColorU32(selected ? ImGuiColors.DalamudWhite : color), icon.ToIconString());
        }
    }

    private float DrawLibraryRowTrailing(LibraryItem item, Vector2 start, float right, float textX, float rowHeight, bool active, out bool overControl)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float gap = 10f * scale;
        float buttonY = start.Y + (rowHeight - ImGui.GetFrameHeight()) / 2f;
        float textY = start.Y + (rowHeight - ImGui.GetTextLineHeight()) / 2f;
        float nameMin = textX + 80f * scale;
        overControl = false;

        string date = item.Date > DateTime.MinValue ? FormatLibraryShortDate(item.Date) : string.Empty;
        float dateWidth = ImGui.CalcTextSize(date).X;
        float menuWidth = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.EllipsisH).X;
        if (active)
        {
            ImGui.SetCursorPos(new Vector2(start.X + right - menuWidth, buttonY));
            if (_uiSharedService.IconButton(FontAwesomeIcon.EllipsisH)) ImGui.OpenPopup(LibraryMenuPopupId);
            UiSharedService.AttachToolTip(Loc.Get("CharaDataHub.Library.More"));
        }
        else if (date.Length > 0)
        {
            ImGui.SetCursorPos(new Vector2(start.X + right - dateWidth, textY));
            UiSharedService.ColorText(date, ImGuiColors.DalamudGrey);
        }
        float x = right - MathF.Max(dateWidth, menuWidth) - gap;

        if (active && _uiSharedService.IsInGpose && item.Kind != LibraryKind.LostShare)
        {
            float applyWidth = CapsuleButton.MeasureWidth(Loc.Get("CharaDataHub.Library.Apply"));
            x = right - menuWidth - 8f * scale - applyWidth;
            ImGui.SetCursorPos(new Vector2(start.X + x, buttonY));
            string? blocked = GetApplyBlockedReason(item);
            using (ImRaii.Disabled(blocked != null))
            {
                if (CapsuleButton.DrawInline(Loc.Get("CharaDataHub.Library.Apply")) && blocked == null) ApplyLibraryItem(item);
            }
            UiSharedService.AttachToolTip(blocked ?? string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Apply.Meta.ApplyToTarget"), CharaName(_gposeTarget)));
            x -= gap;
        }

        foreach (var badge in GetLibraryBadges(item))
        {
            float badgeWidth = MeasureLibraryBadge(badge);
            if (x - badgeWidth < nameMin) break;
            x -= badgeWidth;
            ImGui.SetCursorPos(new Vector2(start.X + x, textY));
            DrawLibraryBadge(badge);
            x -= gap;
        }

        if (string.IsNullOrEmpty(item.FavoriteId) || (!item.IsFavorite && !active)) return x;
        x -= UiSharedService.GetIconSize(FontAwesomeIcon.Star).X;
        ImGui.SetCursorPos(new Vector2(start.X + x, textY));
        DrawFavorite(item.FavoriteId, item.Name);
        overControl = ImGui.IsItemHovered();
        return x - gap;
    }

    private void DrawLibraryGrid(List<LibraryItem> items, LibraryItem? selected)
    {
        if (items.Count == 0) return;
        float scale = ImGuiHelpers.GlobalScale;
        float gap = 6f * scale;
        float width = ImGui.GetContentRegionAvail().X;
        int perRow = Math.Max(1, (int)((width + gap) / (LibraryTileMinWidth * scale + gap)));
        float iconHeight;
        using (_uiSharedService.LargeIconFont.Push()) iconHeight = ImGui.GetTextLineHeight();
        var tile = new Vector2(MathF.Floor((width - gap * (perRow - 1)) / perRow),
            iconHeight + ImGui.GetTextLineHeight() * 2f + 28f * scale);
        var origin = ImGui.GetCursorPos();

        for (int i = 0; i < items.Count; i++)
        {
            ImGui.SetCursorPos(origin + new Vector2(i % perRow * (tile.X + gap), i / perRow * (tile.Y + gap)));
            DrawLibraryTile(items[i], tile, iconHeight, ReferenceEquals(items[i], selected));
        }

        int rows = (items.Count + perRow - 1) / perRow;
        ImGui.SetCursorPos(origin);
        ImGui.Dummy(new Vector2(width, rows * (tile.Y + gap) - gap));
    }

    private void DrawLibraryTile(LibraryItem item, Vector2 size, float iconHeight, bool selected)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float pad = 8f * scale;
        var start = ImGui.GetCursorPos();
        var min = ImGui.GetCursorScreenPos();
        var max = min + size;
        if (!ImGui.IsRectVisible(min, max)) return;

        using var tileId = ImRaii.PushId(item.Key);
        var drawList = ImGui.GetWindowDrawList();
        bool hovered = !_disableUI && ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) && ImGui.IsMouseHoveringRect(min, max);
        if (selected) drawList.AddRectFilled(min, max, ImGui.GetColorU32(UiSharedService.ThemeSelectedBg), UiSharedService.RadiusCard * scale);
        else if (hovered) drawList.AddRectFilled(min, max, ImGui.GetColorU32(UiSharedService.ThemeFrameBgHovered with { W = 0.45f }), UiSharedService.RadiusCard * scale);

        string icon = GetLibraryIcon(item).ToIconString();
        using (_uiSharedService.LargeIconFont.Push())
        {
            drawList.AddText(new Vector2(min.X + (size.X - ImGui.CalcTextSize(icon).X) / 2f, min.Y + 12f * scale), ImGui.GetColorU32(GetLibraryIconColor(item)), icon);
        }

        float nameY = min.Y + iconHeight + 18f * scale;
        var (firstLine, secondLine) = SplitLibraryTileName(item.DisplayName, size.X - pad * 2f);
        uint textColor = ImGui.GetColorU32(ImGuiCol.Text);
        drawList.AddText(new Vector2(min.X + (size.X - ImGui.CalcTextSize(firstLine).X) / 2f, nameY), textColor, firstLine);
        if (secondLine.Length > 0)
            drawList.AddText(new Vector2(min.X + (size.X - ImGui.CalcTextSize(secondLine).X) / 2f, nameY + ImGui.GetTextLineHeight()), textColor, secondLine);

        bool overControl = false;
        if (!string.IsNullOrEmpty(item.FavoriteId) && (item.IsFavorite || hovered))
        {
            ImGui.SetCursorPos(start + new Vector2(pad, pad));
            DrawFavorite(item.FavoriteId, item.Name);
            overControl = ImGui.IsItemHovered();
        }

        if (hovered)
        {
            ImGui.SetCursorPos(start + new Vector2(size.X - 4f * scale - _uiSharedService.GetIconButtonSize(FontAwesomeIcon.EllipsisH).X, 4f * scale));
            if (_uiSharedService.IconButton(FontAwesomeIcon.EllipsisH)) ImGui.OpenPopup(LibraryMenuPopupId);
            overControl |= ImGui.IsItemHovered();
            UiSharedService.AttachToolTip(Loc.Get("CharaDataHub.Library.More"));
        }
        else
        {
            float x = size.X - pad;
            foreach (var badge in GetLibraryBadges(item))
            {
                float badgeWidth = MeasureLibraryBadge(badge);
                if (x - badgeWidth < size.X / 2f) break;
                x -= badgeWidth;
                ImGui.SetCursorPos(start + new Vector2(x, pad));
                DrawLibraryBadge(badge);
                x -= 6f * scale;
            }
        }

        HandleLibraryItemClick(item, hovered && !overControl, hovered);
        DrawLibraryMenu(item);

        ImGui.SetCursorPos(start);
        ImGui.Dummy(size);
        if (hovered && !overControl)
        {
            var badges = string.Join('\n', GetLibraryBadges(item).Select(badge => badge.Tooltip));
            UiSharedService.AttachToolTip(item.FullName + "\n" + item.Details + (badges.Length > 0 ? UiSharedService.TooltipSeparator + badges : string.Empty));
        }
    }

    private static (string First, string Second) SplitLibraryTileName(string name, float width)
    {
        if (ImGui.CalcTextSize(name).X <= width) return (name, string.Empty);
        int fit = 1;
        while (fit < name.Length && ImGui.CalcTextSize(name[..(fit + 1)]).X <= width) fit++;
        int cut = name.LastIndexOfAny([' ', '-', '_'], fit - 1) + 1;
        if (cut <= 0) cut = fit;
        return (name[..cut].TrimEnd(), UiSharedService.TruncateToWidth(name[cut..].TrimStart(), width));
    }

    private void HandleLibraryItemClick(LibraryItem item, bool canSelect, bool hovered)
    {
        if (!hovered || ImGui.IsAnyItemHovered()) return;
        if (ImGui.IsMouseClicked(ImGuiMouseButton.Right)) ImGui.OpenPopup(LibraryMenuPopupId);
        else if (canSelect && ImGui.IsMouseClicked(ImGuiMouseButton.Left)) _librarySelectedKey = item.Key;
    }

    private static FontAwesomeIcon GetLibraryIcon(LibraryItem item) => item.Kind switch
    {
        LibraryKind.LocalFile => FontAwesomeIcon.File,
        LibraryKind.OwnLive or LibraryKind.RemoteLive => FontAwesomeIcon.Edit,
        LibraryKind.OwnShare => FontAwesomeIcon.CloudUploadAlt,
        _ => FontAwesomeIcon.ShareAlt,
    };

    private static Vector4 GetLibraryIconColor(LibraryItem item) => item.Kind switch
    {
        LibraryKind.OwnShare or LibraryKind.OwnLive => UiSharedService.AccentColor,
        LibraryKind.ReceivedShare or LibraryKind.RemoteLive => ImGuiColors.TankBlue,
        _ => ImGuiColors.DalamudGrey,
    };

    private static float MeasureLibraryBadge(LibraryBadge badge)
    {
        float width = UiSharedService.GetIconSize(badge.Icon).X;
        return badge.Text == null ? width : width + ImGui.CalcTextSize(badge.Text).X + 4f * ImGuiHelpers.GlobalScale;
    }

    private void DrawLibraryBadge(LibraryBadge badge)
    {
        using (ImRaii.Group())
        {
            _uiSharedService.IconText(badge.Icon, badge.Color);
            if (badge.Text != null)
            {
                ImGui.SameLine(0f, 4f * ImGuiHelpers.GlobalScale);
                UiSharedService.ColorText(badge.Text, badge.Color);
            }
        }
        UiSharedService.AttachToolTip(badge.Tooltip);
    }

    private IEnumerable<LibraryBadge> GetLibraryBadges(LibraryItem item)
    {
        if (item.WaitingForKey)
            yield return new LibraryBadge(FontAwesomeIcon.HourglassHalf, ImGuiColors.DalamudYellow, Loc.Get("CharaDataHub.Mcdf.Encryption.WaitingForAuthor"));

        if (item is { Kind: LibraryKind.OwnShare, Share: { } share })
        {
            int access = share.AllowedIndividuals.Count + share.AllowedSyncshells.Count;
            if (access > 0)
                yield return new LibraryBadge(FontAwesomeIcon.Users, ImGuiColors.DalamudGrey, BuildMcdfAccessTooltip(share), access.ToString(CultureInfo.CurrentCulture));
        }

        if (item.Live != null && (_charaDataManager.GetUpdateDto(item.Live.Id)?.HasChanges ?? false))
            yield return new LibraryBadge(FontAwesomeIcon.Pen, ImGuiColors.DalamudYellow, Loc.Get("CharaDataHub.Mcd.Online.UnsavedEntry"));
        if (item.Meta is { CanBeDownloaded: false })
            yield return new LibraryBadge(FontAwesomeIcon.ExclamationTriangle, ImGuiColors.DalamudYellow, Loc.Get("CharaDataHub.Apply.Meta.Incomplete"));
    }

    private void DrawLibraryMenu(LibraryItem item)
    {
        if (!ImGui.IsPopupOpen(LibraryMenuPopupId)) return;
        using var style = PopupMenu.PushStyle();
        using var popup = ImRaii.Popup(LibraryMenuPopupId);
        if (!popup) return;

        bool divided = false;
        int index = 0;
        foreach (var action in GetLibraryActions(item))
        {
            if (action.Destructive && !divided && index > 0)
            {
                PopupMenu.Divider();
                divided = true;
            }
            Vector4? color = action.Destructive ? UiSharedService.ThemeDestructive : null;
            using (ImRaii.Disabled(!action.Enabled))
            {
                if (PopupMenu.Row(action.Icon, action.Label, "action" + index++, color, color) && action.Enabled) action.OnClick();
            }
            if (!string.IsNullOrEmpty(action.Tooltip)) UiSharedService.AttachToolTip(action.Tooltip);
        }
    }

    private string? GetApplyBlockedReason(LibraryItem item, bool spawning = false)
    {
        if (item.IsLive && item.Meta == null) return Loc.Get("CharaDataHub.Library.Blocked.NoInfo");
        if (item.Meta is { CanBeDownloaded: false }) return Loc.Get("CharaDataHub.Apply.Meta.Incomplete");
        if (item.WaitingForKey) return Loc.Get("CharaDataHub.Mcdf.Encryption.WaitingForAuthor");
        if (!_uiSharedService.IsInGpose) return Loc.Get("CharaDataHub.Library.Blocked.Gpose");
        if (spawning) return _charaDataManager.BrioAvailable ? null : Loc.Get("CharaDataHub.BrioRequired");
        return _hasValidGposeTarget ? null : Loc.Get("CharaDataHub.Target.None.Tooltip");
    }

    private static string? GetSaveBlockedReason(LibraryItem item)
    {
        if (item.WaitingForKey) return Loc.Get("CharaDataHub.Mcdf.Encryption.WaitingForAuthor");
        return item.Share is { DownloadBlocked: true } ? Loc.Get("CharaDataHub.Mcdf.Save.Blocked") : null;
    }

    private void ApplyLibraryItem(LibraryItem item)
    {
        _ = RunLibraryTask(() =>
        {
            if (item.Share != null) return _mcdfShareManager.ApplyShareAsync(item.Share.Id, CancellationToken.None);
            if (item.Meta != null) return _charaDataManager.ApplyCharaDataToGposeTarget(item.Meta);
            return item.File == null ? Task.CompletedTask : _mcdfShareManager.ApplyFileAsync(item.DisplayName, item.File.FilePath);
        });
    }

    private List<LibraryAction> GetLibraryActions(LibraryItem item)
    {
        var actions = new List<LibraryAction>(6);
        bool idle = !_mcdfShareManager.IsBusy;

        if (_uiSharedService.IsInGpose && item.Kind != LibraryKind.LostShare)
        {
            string? blocked = GetApplyBlockedReason(item);
            actions.Add(new LibraryAction(FontAwesomeIcon.ArrowRight, Loc.Get("CharaDataHub.Library.Apply"), () => ApplyLibraryItem(item), blocked == null, blocked, Primary: true));
            if (item is { IsLive: true, Meta: { } spawnMeta })
            {
                string? spawnBlocked = GetApplyBlockedReason(item, spawning: true);
                actions.Add(new LibraryAction(FontAwesomeIcon.UserPlus, Loc.Get("CharaDataHub.Library.Spawn"),
                    () => _ = RunLibraryTask(() => _charaDataManager.SpawnAndApplyData(spawnMeta)), spawnBlocked == null,
                    spawnBlocked ?? Loc.Get("CharaDataHub.Apply.Meta.SpawnAndApply")));
            }
        }

        switch (item.Kind)
        {
            case LibraryKind.OwnShare:
                AddOwnShareActions(actions, item, item.Share!, idle);
                break;
            case LibraryKind.ReceivedShare:
                string? saveBlocked = GetSaveBlockedReason(item);
                actions.Add(new LibraryAction(FontAwesomeIcon.Save, Loc.Get("CharaDataHub.Library.SaveAsFile"), () => SaveReceivedShare(item.Share!), saveBlocked == null,
                    saveBlocked, Primary: true));
                break;
            case LibraryKind.LocalFile:
                AddFileActions(actions, item, item.File!, idle);
                break;
            case LibraryKind.OwnLive:
                AddOwnLiveActions(actions, item, item.Live!);
                break;
            case LibraryKind.RemoteLive:
                bool refreshing = _charaDataManager.IsInTimeout(item.Key);
                actions.Add(new LibraryAction(FontAwesomeIcon.Sync, Loc.Get("CharaDataHub.Mcd.Online.Refresh"), () => _charaDataManager.DownloadMetaInfo(item.Key, false),
                    !refreshing, Loc.Get(refreshing ? "CharaDataHub.Apply.Favorites.RefreshTimeout" : "CharaDataHub.Apply.Favorites.RefreshTooltip"), Primary: true));
                break;
            case LibraryKind.LostShare:
                actions.Add(new LibraryAction(FontAwesomeIcon.Star, Loc.Get("CharaDataHub.Library.RemoveFavorite"), () =>
                {
                    _configService.Current.FavoriteCodes.Remove(item.FavoriteId);
                    _configService.Save();
                }, _mcdfShareManager.HasLoadedShares, Primary: true));
                break;
        }

        if (item.Kind != LibraryKind.LostShare)
        {
            int destructive = actions.FindIndex(action => action.Destructive);
            actions.Insert(destructive < 0 ? actions.Count : destructive,
                new LibraryAction(FontAwesomeIcon.User, Loc.Get("CharaDataHub.Library.Character.Choose"), () =>
                {
                    _libraryCharacterItem = item;
                    _libraryCharacterInput = item.Character;
                    _libraryOpenCharacterPopup = true;
                }));
            if (item.Kind != LibraryKind.OwnLive)
            {
                actions.Insert(destructive < 0 ? actions.Count - 1 : destructive,
                    new LibraryAction(FontAwesomeIcon.Pen, Loc.Get("CharaDataHub.Library.Rename"), () =>
                    {
                        _libraryRenameItem = item;
                        _libraryRenameInput = item.DisplayName;
                        _libraryOpenRenamePopup = true;
                    }, Tooltip: Loc.Get("CharaDataHub.Library.Rename.Help")));
            }
        }
        return actions;
    }

    private void DrawLibraryCharacterPopup()
    {
        bool opening = _libraryOpenCharacterPopup;
        if (opening)
        {
            _libraryOpenCharacterPopup = false;
            ImGui.OpenPopup(LibraryCharacterPopupId);
        }
        if (_libraryCharacterItem is not { } item || !ImGui.IsPopupOpen(LibraryCharacterPopupId)) return;

        using var style = PopupMenu.PushStyle(280f);
        using var popup = ImRaii.Popup(LibraryCharacterPopupId);
        if (!popup) return;

        float scale = ImGuiHelpers.GlobalScale;
        UiSharedService.ColorText(Loc.Get("CharaDataHub.Library.Character.Title"), ImGuiColors.DalamudGrey);
        if (DrawLibraryNameInput("CharaDataHub.Library.Character.Hint", opening, ref _libraryCharacterInput, 64))
        {
            SetLibraryCharacter(item, _libraryCharacterInput);
            return;
        }

        var characters = _libraryItems.Select(entry => entry.Character).Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToList();
        if (characters.Count > 0)
        {
            PopupMenu.Divider();
            float rowHeight = 24f * scale + ImGui.GetStyle().ItemSpacing.Y;
            using var list = ImRaii.Child("libraryCharacters", new Vector2(0f, rowHeight * MathF.Min(characters.Count, LibraryCharacterRows)), false);
            if (list)
            {
                foreach (var name in characters)
                {
                    bool current = string.Equals(name, item.Character, StringComparison.OrdinalIgnoreCase);
                    if (PopupMenu.Row(FontAwesomeIcon.Check, name, name, current ? null : Vector4.Zero)) SetLibraryCharacter(item, name);
                }
            }
        }

        if (!_configService.Current.LibraryCharacters.ContainsKey(item.Key)) return;
        PopupMenu.Divider();
        if (PopupMenu.Row(FontAwesomeIcon.Undo, Loc.Get("CharaDataHub.Library.Character.Reset"), "characterReset")) SetLibraryCharacter(item, null);
    }

    private static bool DrawLibraryNameInput(string hintKey, bool focus, ref string value, int maxLength)
    {
        string confirm = Loc.Get("CharaDataHub.Library.Character.Confirm");
        if (focus) ImGui.SetKeyboardFocusHere();
        ImGui.SetNextItemWidth(MathF.Max(120f * ImGuiHelpers.GlobalScale,
            ImGui.GetContentRegionAvail().X - CapsuleButton.MeasureWidth(confirm) - ImGui.GetStyle().ItemSpacing.X));
        bool submitted = ImGui.InputTextWithHint("##libraryNameInput", Loc.Get(hintKey), ref value, maxLength, ImGuiInputTextFlags.EnterReturnsTrue);
        bool canConfirm = !string.IsNullOrWhiteSpace(value);
        ImGui.SameLine();
        using (ImRaii.Disabled(!canConfirm))
        {
            submitted |= CapsuleButton.DrawInline(confirm);
        }
        return submitted && canConfirm;
    }

    private void DrawLibraryRenamePopup()
    {
        bool opening = _libraryOpenRenamePopup;
        if (opening)
        {
            _libraryOpenRenamePopup = false;
            ImGui.OpenPopup(LibraryRenamePopupId);
        }
        if (_libraryRenameItem is not { } item || !ImGui.IsPopupOpen(LibraryRenamePopupId)) return;

        using var style = PopupMenu.PushStyle(320f);
        using var popup = ImRaii.Popup(LibraryRenamePopupId);
        if (!popup) return;

        UiSharedService.ColorText(Loc.Get("CharaDataHub.Library.Rename.Title"), ImGuiColors.DalamudGrey);
        if (DrawLibraryNameInput("CharaDataHub.Library.Rename.Hint", opening, ref _libraryRenameInput, 128))
        {
            SetLibraryName(item, _libraryRenameInput.Trim());
            return;
        }
        UiSharedService.ColorTextWrapped(Loc.Get("CharaDataHub.Library.Rename.Help"), ImGuiColors.DalamudGrey, ImGui.GetCursorPosX() + 304f * ImGuiHelpers.GlobalScale);

        if (item.CustomName == null) return;
        PopupMenu.Divider();
        if (PopupMenu.Row(FontAwesomeIcon.Undo, Loc.Get("CharaDataHub.Library.Rename.Reset"), "renameReset")) SetLibraryName(item, item.Name);
    }

    private void SetLibraryName(LibraryItem item, string name)
    {
        if (string.Equals(name, item.Name, StringComparison.Ordinal)) _configService.Current.LibraryNames.Remove(item.Key);
        else _configService.Current.LibraryNames[item.Key] = name;
        _configService.Save();
        _libraryBuiltAt = DateTime.MinValue;
        _libraryRenameItem = null;
        ImGui.CloseCurrentPopup();
    }

    private void SetLibraryCharacter(LibraryItem item, string? character)
    {
        if (character == null) _configService.Current.LibraryCharacters.Remove(item.Key);
        else _configService.Current.LibraryCharacters[item.Key] = character.Trim();
        _configService.Save();
        _libraryBuiltAt = DateTime.MinValue;
        _libraryCharacterItem = null;
        ImGui.CloseCurrentPopup();
    }

    private void AddOwnShareActions(List<LibraryAction> actions, LibraryItem item, McdfShareEntryDto share, bool idle)
    {
        var id = share.Id.ToString("D", CultureInfo.InvariantCulture);
        actions.Add(new LibraryAction(FontAwesomeIcon.ShareAlt, Loc.Get("CharaDataHub.Mcdf.Share.Create"), () => OpenLibraryShare(id, false, item.Name, share),
            Tooltip: Loc.Get("CharaDataHub.Mcdf.Share.ActionTooltip"), Primary: true));
        actions.Add(new LibraryAction(FontAwesomeIcon.Download, Loc.Get("CharaDataHub.Mcdf.Download.Start"), () =>
        {
            _mcdfDownloadEntry = share;
            _mcdfDownloadFolder = string.Empty;
            _mcdfDownloadNewFolder = string.Empty;
            _mcdfOpenDownloadPopup = true;
        }, idle && _localMcdfFolderExists, Loc.Get(_localMcdfFolderExists ? "CharaDataHub.Mcdf.Online.DownloadTooltip" : "CharaDataHub.Mcdf.Local.NoFolder"), Primary: true));
        actions.Add(new LibraryAction(FontAwesomeIcon.Trash, Loc.Get("CharaDataHub.Library.DeleteOnline"),
            () => RequestMcdfDelete(McdfDeleteKind.ServerShare, id, item.FullName), idle, Destructive: true));
    }

    private void AddFileActions(List<LibraryAction> actions, LibraryItem item, LocalMcdfEntry file, bool idle)
    {
        actions.Add(new LibraryAction(FontAwesomeIcon.CloudUploadAlt, Loc.Get("CharaDataHub.Library.Upload"),
            () => RequestFileUpload(file),
            idle && _mcdfShareManager.HasLoadedShares, Loc.Get("CharaDataHub.Mcdf.Local.UploadTooltip"), Primary: true));
        actions.Add(new LibraryAction(FontAwesomeIcon.ShareAlt, Loc.Get("CharaDataHub.Mcdf.Share.Create"), () => OpenLibraryShare(file.FilePath, true, GetUploadName(file)),
            Tooltip: Loc.Get("CharaDataHub.Mcdf.Share.ActionTooltip"), Primary: true));
        actions.Add(new LibraryAction(FontAwesomeIcon.Trash, Loc.Get("CharaDataHub.Library.DeleteFile"),
            () => RequestMcdfDelete(McdfDeleteKind.LocalFile, file.FilePath, item.FullName), Destructive: true));
    }

    private void RequestFileUpload(LocalMcdfEntry file)
    {
        var name = GetUploadName(file);
        if (_mcdfShareManager.FindOwnShare(name) == null)
            _ = RunLibraryTask(() => _mcdfShareManager.CreateShareFromFileAsync(name, file.FilePath, CancellationToken.None));
        else
            RequestMcdfDelete(McdfDeleteKind.ReplaceShare, file.FilePath, name);
    }

    private string GetUploadName(LocalMcdfEntry file)
    {
        bool ambiguous = _localMcdfFiles.Any(other => !string.Equals(other.FilePath, file.FilePath, StringComparison.Ordinal)
            && string.Equals(other.Description, file.Description, StringComparison.OrdinalIgnoreCase));
        return ambiguous ? Path.GetFileNameWithoutExtension(file.FilePath) : file.Description;
    }

    private void AddOwnLiveActions(List<LibraryAction> actions, LibraryItem item, CharaDataFullExtendedDto live)
    {
        actions.Add(new LibraryAction(FontAwesomeIcon.Edit, Loc.Get("CharaDataHub.Library.Edit"), () => SelectedDtoId = live.Id, !_isHandlingSelf,
            _isHandlingSelf ? Loc.Get("CharaDataHub.Apply.Meta.CannotWhileApplied") : null, Primary: true));
        actions.Add(new LibraryAction(FontAwesomeIcon.Copy, Loc.Get("CharaDataHub.Library.CopyCode"), () => ImGui.SetClipboardText(live.Id),
            Tooltip: Loc.Get("CharaDataHub.Mcd.Online.CopyCode"), Primary: true));
        actions.Add(new LibraryAction(FontAwesomeIcon.Trash, Loc.Get("CharaDataHub.Library.DeleteOnline"),
            () => RequestMcdfDelete(McdfDeleteKind.LiveData, live.Id, item.Name), Destructive: true));
    }

    private void SaveReceivedShare(McdfShareEntryDto share)
    {
        var baseName = SanitizeFileName(share.Description, share.Id.ToString("D", CultureInfo.InvariantCulture));
        _fileDialogManager.SaveFileDialog(Loc.Get("CharaDataHub.Apply.SharedWithYou.SaveDialog"), ".mcdf", baseName + ".mcdf", ".mcdf", (success, path) =>
        {
            if (!success || string.IsNullOrEmpty(path)) return;
            _ = RunLibraryTask(() => _mcdfShareManager.ExportShareAsync(share.Id, path, CancellationToken.None));
        }, GetMcdfDialogFolder());
    }

    private void DrawLibraryDetail(LibraryItem item)
    {
        using var id = ImRaii.PushId("detail" + item.Key);
        float titleWidth = ImGui.GetContentRegionAvail().X - 48f * ImGuiHelpers.GlobalScale;
        UiSharedService.BeginSectionCard(UiSharedService.TruncateToWidth(item.DisplayName, titleWidth), GetLibraryIcon(item));
        UiSharedService.ColorTextWrapped(item.Details, ImGuiColors.DalamudGrey);

        DrawLibraryDetailActions(item);
        if (item.WaitingForKey) UiSharedService.ColorTextWrapped(Loc.Get("CharaDataHub.Mcdf.Encryption.WaitingForAuthor"), ImGuiColors.DalamudYellow);
        else if (item.Meta is { CanBeDownloaded: false }) UiSharedService.ColorTextWrapped(Loc.Get("CharaDataHub.Apply.Meta.Incomplete"), ImGuiColors.DalamudYellow);
        else if (item.Kind == LibraryKind.RemoteLive && item.Meta == null) UiSharedService.ColorTextWrapped(Loc.Get("CharaDataHub.Library.Blocked.NoInfo"), ImGuiColors.DalamudYellow);

        ImGuiHelpers.ScaledDummy(2f);
        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(2f);
        DrawLibraryFacts(item);
        DrawLibraryNote(item);

        if (item.Meta is { HasPoses: true })
        {
            ImGuiHelpers.ScaledDummy(4f);
            UiSharedService.ColorText(Loc.Get("CharaDataHub.Apply.Poses"), ImGuiColors.DalamudGrey);
            DrawPoseData(item.Meta, _gposeTarget, _hasValidGposeTarget);
        }
        UiSharedService.EndSectionCard();
    }

    private void DrawLibraryDetailActions(LibraryItem item)
    {
        float right = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
        float rowY = ImGui.GetCursorPosY();
        bool first = true;
        foreach (var action in GetLibraryActions(item))
        {
            if (!action.Primary) continue;
            if (!first)
            {
                ImGui.SameLine();
                if (ImGui.GetCursorPosX() + CapsuleButton.MeasureWidth(action.Label) > right)
                {
                    ImGui.NewLine();
                    rowY = ImGui.GetCursorPosY();
                }
                else
                {
                    ImGui.SetCursorPosY(rowY);
                }
            }
            first = false;
            using (ImRaii.Disabled(!action.Enabled))
            {
                if (CapsuleButton.Draw(action.Label) && action.Enabled) action.OnClick();
            }
            if (!string.IsNullOrEmpty(action.Tooltip)) UiSharedService.AttachToolTip(action.Tooltip);
        }

        ImGui.SameLine();
        if (ImGui.GetCursorPosX() + _uiSharedService.GetIconButtonSize(FontAwesomeIcon.EllipsisH).X > right) ImGui.NewLine();
        else ImGui.SetCursorPosY(rowY + (CapsuleButton.HitRegionHeight - ImGui.GetFrameHeight()) / 2f);
        if (_uiSharedService.IconButton(FontAwesomeIcon.EllipsisH)) ImGui.OpenPopup(LibraryMenuPopupId);
        UiSharedService.AttachToolTip(Loc.Get("CharaDataHub.Library.More"));
        DrawLibraryMenu(item);
        ImGui.SetCursorPosY(MathF.Max(ImGui.GetCursorPosY(), rowY + CapsuleButton.HitRegionHeight));
    }

    private static void DrawLibraryFact(string labelKey, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        UiSharedService.ColorText(Loc.Get(labelKey), ImGuiColors.DalamudGrey);
        ImGui.SameLine(LibraryFactLabelWidth * ImGuiHelpers.GlobalScale);
        UiSharedService.TextWrapped(value);
    }

    private void DrawLibraryFacts(LibraryItem item)
    {
        string never = Loc.Get("CharaDataHub.Apply.Never");
        if (item.CustomName != null) DrawLibraryFact("CharaDataHub.Library.Fact.OriginalName", item.Name);
        DrawLibraryFact("CharaDataHub.Library.Sort.Character", item.Character);
        if (item.Kind is LibraryKind.ReceivedShare or LibraryKind.RemoteLive)
            DrawLibraryFact("CharaDataHub.Library.Fact.From", item.Owner);

        if (item.Share is { } share)
        {
            if (item.Kind == LibraryKind.OwnShare) DrawLibraryFact("CharaDataHub.Mcdf.Share.Access", FormatLibraryShareAccess(share));
            DrawLibraryFact("CharaDataHub.Library.Fact.Encryption",
                Loc.Get(share.Format == McdfShareFormats.EndToEnd ? "CharaDataHub.Library.Encryption.EndToEnd" : "CharaDataHub.Library.Encryption.Legacy"));
            DrawLibraryFact("CharaDataHub.Library.Fact.Saving",
                Loc.Get(share.DownloadBlocked ? "CharaDataHub.Library.Saving.Blocked" : "CharaDataHub.Library.Saving.Allowed"));
            DrawLibraryFact("CharaDataHub.Library.Fact.Expires", share.ExpiresAtUtc is { } expires ? FormatLibraryDate(expires) : never);
            if (item.Kind == LibraryKind.OwnShare)
                DrawLibraryFact("CharaDataHub.Library.Fact.Downloads", share.DownloadCount.ToString(CultureInfo.CurrentCulture));
        }
        else if (item.File is { } file)
        {
            DrawLibraryFact("CharaDataHub.Ufc.Import.Format", DescribeLibraryFormat(file));
            DrawLibraryFact("CharaDataHub.Library.Fact.Folder", string.IsNullOrEmpty(file.SubFolder) ? Loc.Get("CharaDataHub.Library.RootFolder") : file.SubFolder);
            DrawLibraryFact("CharaDataHub.Library.Fact.Modified", file.LastModified.ToString("g", CultureInfo.CurrentCulture));
        }
        else if (item.Live is { } live)
        {
            DrawLibraryFact("CharaDataHub.Mcdf.Share.Access", Loc.Get(live.AccessType switch
            {
                AccessTypeDto.ClosePairs => "CharaDataHub.Mcd.Access.Mode.Pairs",
                AccessTypeDto.AllPairs => "CharaDataHub.Mcd.Access.Mode.AllPairs",
                AccessTypeDto.Public => "CharaDataHub.Mcd.Access.Mode.Public",
                _ => "CharaDataHub.Mcd.Access.Mode.Invitation",
            }));
            DrawLibraryFact("CharaDataHub.Library.Fact.Expires", live.ExpiryDate == DateTime.MaxValue ? never : FormatLibraryDate(live.ExpiryDate));
            DrawLibraryFact("CharaDataHub.Library.Fact.Downloads", live.DownloadCount.ToString(CultureInfo.CurrentCulture));
        }

        if (item is { IsFavorite: true, IsLive: true } && _configService.Current.FavoriteCodes.TryGetValue(item.FavoriteId, out var favorite)
            && favorite.LastDownloaded != DateTime.MaxValue)
        {
            DrawLibraryFact("CharaDataHub.Library.Fact.LastUse", favorite.LastDownloaded.ToLocalTime().ToString("g", CultureInfo.CurrentCulture));
        }
    }

    private string DescribeLibraryFormat(LocalMcdfEntry file)
    {
        var key = string.Create(CultureInfo.InvariantCulture, $"{file.FilePath}|{file.LastModified.Ticks}|{file.FileSize}");
        if (!string.Equals(key, _libraryFormatKey, StringComparison.Ordinal))
        {
            _libraryFormatKey = key;
            _libraryFormat = null;
            _libraryFormatTask = ReadLibraryFormatAsync(file.FilePath);
        }

        if (UiSharedService.TryConsumeUiTask(ref _libraryFormatTask, _logger, out var read)) _libraryFormat = read;
        if (_libraryFormat is not { } format) return "–";
        return format.Readable ? DescribeMcdfFormat(format.Block) : Loc.Get("CharaDataHub.Ufc.Import.Unreadable");
    }

    private async Task<LibraryFileFormat> ReadLibraryFormatAsync(string filePath)
    {
        try
        {
            return new LibraryFileFormat(true, await CharaDataFileHandler.ReadUfcBlockAsync(filePath).ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Lecture du type de fichier impossible");
            return new LibraryFileFormat(false, null);
        }
    }

    private string FormatLibraryShareAccess(McdfShareEntryDto share)
    {
        int total = share.AllowedIndividuals.Count + share.AllowedSyncshells.Count;
        if (total == 0) return Loc.Get("CharaDataHub.Library.Access.OnlyYou");
        var names = share.AllowedIndividuals.Select(FormatUidWithName).Concat(share.AllowedSyncshells.Select(FormatSyncshellLabel)).Take(LibraryMaxAccessNames);
        var text = string.Join(", ", names);
        return total > LibraryMaxAccessNames
            ? text + " " + string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Library.Access.More"), total - LibraryMaxAccessNames)
            : text;
    }

    private void DrawLibraryNote(LibraryItem item)
    {
        if (!item.IsFavorite || !_configService.Current.FavoriteCodes.TryGetValue(item.FavoriteId, out var favorite)) return;
        ImGuiHelpers.ScaledDummy(4f);
        UiSharedService.ColorText(Loc.Get("CharaDataHub.Library.Note"), ImGuiColors.DalamudGrey);
        var note = favorite.CustomDescription;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        if (ImGui.InputTextWithHint("##libraryNote", Loc.Get("CharaDataHub.Apply.FavoriteDescPlaceholder"), ref note, 100)) favorite.CustomDescription = note;
        if (ImGui.IsItemDeactivatedAfterEdit()) _configService.Save();
    }

    private void DrawLibraryEditor()
    {
        if (CapsuleButton.Draw(Loc.Get("CharaDataHub.Library.Back"), FontAwesomeIcon.ArrowLeft))
        {
            SelectedDtoId = string.Empty;
            return;
        }

        if (!_charaDataManager.OwnCharaData.TryGetValue(SelectedDtoId, out var dto) && _charaDataManager.GetAllDataTask == null)
        {
            SelectedDtoId = string.Empty;
            return;
        }
        DrawEditCharaData(dto);
    }
}