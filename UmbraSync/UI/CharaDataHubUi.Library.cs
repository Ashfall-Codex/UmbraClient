using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using UmbraSync.API.Data;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.API.Dto.McdfShare;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration.Models;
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
    private const float LibraryStarSlot = 22f;
    private const float LibraryKindSlot = 26f;
    private const float LibraryNameMinWidth = 150f;
    private const float LibraryTileMinWidth = 108f;
    private const string LibraryMenuPopupId = "##libraryRowMenu";
    private const string LibraryFilterPopupId = "##libraryFilters";

    private static readonly TimeSpan LibraryRebuildInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan LibraryFileScanInterval = TimeSpan.FromSeconds(2);

    private enum LibraryKind { OwnShare, ReceivedShare, LostShare, LocalFile, OwnLive, RemoteLive }

    private enum LibraryPanel { None, Save, Import }

    private sealed record LibraryItem(LibraryKind Kind, string Key, string Name, string Details, DateTime Date, string SearchText)
    {
        public string FavoriteId { get; init; } = string.Empty;
        public bool IsFavorite { get; init; }
        public McdfShareEntryDto? Share { get; init; }
        public LocalMcdfEntry? File { get; init; }
        public CharaDataFullExtendedDto? Live { get; init; }
        public CharaDataMetaInfoExtendedDto? Meta { get; init; }
        public string Owner { get; init; } = string.Empty;
        public bool WaitingForKey => Kind == LibraryKind.ReceivedShare && Share is { CanDecrypt: false } && Share.Format != 0;
        public long Size => Share?.DataSize ?? File?.FileSize ?? 0;
        public bool IsLive => Kind is LibraryKind.OwnLive or LibraryKind.RemoteLive;
    }

    private readonly record struct LibraryAction(FontAwesomeIcon Icon, string Label, Action OnClick,
        bool Enabled = true, string? Tooltip = null, bool Primary = false, bool Destructive = false);

    private readonly record struct LibraryBadge(FontAwesomeIcon Icon, Vector4 Color, string Tooltip, string? Text = null);

    private readonly record struct LibraryViewKey(int Tab, string Search, bool PoseOnly, bool WorldOnly, LibrarySortColumn Sort, bool Ascending);

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct LibraryColumns(float SizeX, float SizeWidth, float DateX, float DateWidth, float ApplyX, float MenuX)
    {
        public bool ShowSize => SizeWidth > 0f;
        public bool ShowDate => DateWidth > 0f;
        public float NameEnd => ShowSize ? SizeX : ShowDate ? DateX : ApplyX;
    }

    private List<LibraryItem> _libraryItems = [];
    private List<LibraryItem> _libraryVisible = [];
    private List<(string Folder, List<LibraryItem> Items)> _libraryFolders = [];
    private LibraryViewKey _libraryViewKey;
    private DateTime _libraryBuiltAt = DateTime.MinValue;
    private DateTime _libraryFetchAfter = DateTime.MinValue;
    private bool _localMcdfFolderExists;
    private int _libraryTab;
    private string _librarySearch = string.Empty;
    private string _librarySelectedKey = string.Empty;
    private LibraryPanel _libraryPanel = LibraryPanel.None;
    private int _librarySaveTarget = LibrarySaveOnline;
    private string _librarySaveName = string.Empty;
    private bool _libraryPendingOpen;
    private bool _libraryScrollTop;
    private float _libraryRowsWidth;
    private Task? _libraryUploadTask;

    private bool IsLibraryEditorOpen => _hubPage == HubPage.Library && !string.IsNullOrEmpty(SelectedDtoId) && !_isHandlingSelf;

    private void OpenLibraryReceived(UserData user)
    {
        _hubPage = HubPage.Library;
        _libraryTab = LibraryTabReceived;
        _librarySearch = user.AliasOrUID;
        _librarySelectedKey = string.Empty;
        SelectedDtoId = string.Empty;
    }

    private async Task RunLibraryTask(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Library action failed");
        }
    }

    private void DrawLibraryPage()
    {
        EnsureLibraryInitialized();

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
        DrawMcdfPendingAccess();

        if (!string.IsNullOrEmpty(_mcdfShareSourceId)) DrawMcdfShareForm();
        else if (_libraryPanel == LibraryPanel.Save) DrawLibrarySaveForm();
        else if (_libraryPanel == LibraryPanel.Import) DrawLibraryImportForm();
        UiSharedService.EndSectionCard();

        DrawLibraryBrowser();

        DrawMcdfDownloadPopup();
        DrawMcdfDeleteConfirm();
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
        _ = RunLibraryTask(() => _charaDataManager.GetAllData(token));
        _ = RunLibraryTask(() => _mcdfShareManager.RefreshAsync(CancellationToken.None));
        _localMcdfScanTime = DateTime.MinValue;
    }

    private void RefreshLibraryView()
    {
        var key = new LibraryViewKey(_libraryTab, _librarySearch.Trim(), _filterPoseOnly, _filterWorldOnly,
            _configService.Current.LibrarySort, _configService.Current.LibrarySortAscending);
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
    }

    private static IEnumerable<LibraryItem> SortLibraryItems(IEnumerable<LibraryItem> items, LibraryViewKey key) => key.Sort switch
    {
        LibrarySortColumn.Name when key.Ascending => items.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
        LibrarySortColumn.Name => items.OrderByDescending(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
        LibrarySortColumn.Size when key.Ascending => items.OrderBy(item => item.Size),
        LibrarySortColumn.Size => items.OrderByDescending(item => item.Size),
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
        return key.Search.Length == 0 || item.SearchText.Contains(key.Search, StringComparison.OrdinalIgnoreCase);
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
            items.Add(new LibraryItem(kind, favoriteId, name,
                JoinLibraryDetails(received ? string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Library.Origin.Received"), owner) : Loc.Get("CharaDataHub.Library.Origin.Online"),
                    entry.DataSize > 0 ? FormatFileSize(entry.DataSize) : null, FormatLibraryDate(entry.CreatedUtc)),
                entry.CreatedUtc, string.Join('\n', name, owner, entry.OwnerUid, entry.OwnerAlias, favorite?.CustomDescription))
            {
                FavoriteId = favoriteId,
                IsFavorite = isFavorite,
                Share = entry,
                Owner = owner,
            });
        }

        void AddRemoteLive(string fullId, CharaDataMetaInfoExtendedDto? meta)
        {
            if (!knownIds.Add(fullId)) return;
            bool isFavorite = favorites.TryGetValue(fullId, out var favorite);
            var uid = fullId.Split(':')[0];
            var owner = FormatLibraryOwner(uid, meta?.Uploader.Alias);
            var name = FirstNonEmpty(meta?.Description, favorite?.CustomDescription, fullId);
            items.Add(new LibraryItem(LibraryKind.RemoteLive, fullId, name,
                JoinLibraryDetails(string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Library.Origin.ReceivedLive"), owner),
                    FormatLibraryPoses(meta), meta == null ? null : FormatLibraryDate(meta.UpdatedDate)),
                meta?.UpdatedDate ?? DateTime.MinValue, string.Join('\n', name, owner, fullId, meta?.Uploader.Alias, favorite?.CustomDescription))
            {
                FavoriteId = fullId,
                IsFavorite = isFavorite,
                Meta = meta,
                Owner = owner,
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
            items.Add(new LibraryItem(LibraryKind.OwnLive, live.FullId, name,
                JoinLibraryDetails(Loc.Get("CharaDataHub.Library.Origin.Live"), FormatLibraryPoses(meta), FormatLibraryDate(live.UpdatedDate)),
                live.UpdatedDate, string.Join('\n', name, live.FullId, favorite?.CustomDescription))
            {
                FavoriteId = live.FullId,
                IsFavorite = isFavorite,
                Live = live,
                Meta = meta,
            });
        }

        foreach (var file in _localMcdfFiles)
        {
            if (string.IsNullOrEmpty(file.FilePath)) continue;
            items.Add(new LibraryItem(LibraryKind.LocalFile, "file:" + file.FilePath, file.Description,
                JoinLibraryDetails(Loc.Get("CharaDataHub.Library.Origin.File"), FormatFileSize(file.FileSize),
                    string.IsNullOrEmpty(file.SubFolder) ? FormatLibraryDate(file.LastModified) : file.SubFolder),
                file.LastModified.ToUniversalTime(), string.Join('\n', file.Description, file.SubFolder))
            {
                File = file,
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
            items.Add(new LibraryItem(LibraryKind.LostShare, id, name, Loc.Get("CharaDataHub.Library.Origin.Lost"), DateTime.MinValue, name)
            {
                FavoriteId = id,
                IsFavorite = true,
            });
        }

        if (favoritesChanged) _configService.Save();
        return items.OrderByDescending(item => item.Date).ToList();
    }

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
        bool shareFormOpen = !string.IsNullOrEmpty(_mcdfShareSourceId);
        ResetMcdfShare();
        _libraryPanel = !shareFormOpen && _libraryPanel == panel ? LibraryPanel.None : panel;
    }

    private void OpenLibraryShare(string sourceId, bool isLocal, string name, McdfShareEntryDto? entry = null)
    {
        _libraryPanel = LibraryPanel.None;
        BeginMcdfShare(sourceId, isLocal, name, entry?.AllowedIndividuals, entry?.AllowedSyncshells, entry?.ExpiresAtUtc);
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
        if (_libraryUploadTask is { IsCompleted: false }) progress = Loc.Get("CharaDataHub.Mcdf.Local.Uploading");
        else if (_charaDataManager.DataCreationTask is { IsCompleted: false }) progress = Loc.Get("CharaDataHub.Mcd.Online.Creating");

        string? error = _mcdfShareManager.LastError;
        if (string.IsNullOrEmpty(error) && _charaDataManager.DataCreationTask is { IsCompletedSuccessfully: true } creation && !creation.Result.Success)
            error = creation.Result.Output;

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
        bool canSave = !_mcdfShareManager.IsBusy && _apiController.IsConnected && !string.IsNullOrWhiteSpace(_librarySaveName);
        submitted |= DrawLibraryFormFooter(Loc.Get("CharaDataHub.Library.Save.Online.Confirm"), FontAwesomeIcon.CloudUploadAlt, canSave,
            Loc.Get("CharaDataHub.Library.Save.Online.Hint"));
        if (!submitted || !canSave) return;

        var name = _librarySaveName.Trim();
        _libraryUploadTask = RunLibraryTask(() => _mcdfShareManager.CreateShareAsync(name, [], [], null, CancellationToken.None));
        _librarySaveName = string.Empty;
        _libraryPanel = LibraryPanel.None;
    }

    private void DrawLibrarySaveFile()
    {
        UiSharedService.ColorTextWrapped(Loc.Get("CharaDataHub.Mcdf.Export.Help"), ImGuiColors.DalamudGrey);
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

        if (!DrawLibraryFormFooter(Loc.Get("CharaDataHub.Library.Save.File.Confirm"), FontAwesomeIcon.Save, _readExport, Loc.Get("CharaDataHub.Mcdf.Export.Note")))
            return;

        var description = _exportDescription;
        var defaultFileName = SanitizeFileName(description, "export") + ".mcdf";
        _uiSharedService.FileDialogManager.SaveFileDialog(Loc.Get("CharaDataHub.Mcdf.Export.DialogTitle"), ".mcdf", defaultFileName, ".mcdf", (success, path) =>
        {
            if (!success) return;

            _configService.Current.LastSavedCharaDataLocation = Path.GetDirectoryName(path) ?? string.Empty;
            _configService.Save();

            _charaDataManager.SaveMareCharaFile(description, path);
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
                if (!_configService.Current.LibraryIconView && _libraryVisible.Count > 0) DrawLibraryListHeader();
                using var rows = ImRaii.Child("library-rows", Vector2.Zero, false);
                if (rows) DrawLibraryRows(selected);
            }
        }

        if (!showDetail) return;
        ImGui.SameLine(0f, gap);
        using var detail = ImRaii.Child("library-detail", new Vector2(0f, height), false);
        if (detail) DrawLibraryDetail(selected!);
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
        float buttons = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Filter).X + _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Sync).X + spacing * 3f
            + _uiSharedService.GetIconButtonSize(FontAwesomeIcon.List).X + _uiSharedService.GetIconButtonSize(FontAwesomeIcon.ThLarge).X + ImGuiHelpers.GlobalScale;
        if (canAddFolder) buttons += _uiSharedService.GetIconButtonSize(FontAwesomeIcon.FolderPlus).X + spacing;

        ImGui.SetNextItemWidth(MathF.Max(100f * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - buttons));
        ImGui.InputTextWithHint("##librarySearch", Loc.Get("CharaDataHub.Library.Search"), ref _librarySearch, 128);

        ImGui.SameLine();
        using (ImRaii.PushColor(ImGuiCol.Text, UiSharedService.AccentColor, _filterPoseOnly || _filterWorldOnly))
        {
            if (_uiSharedService.IconButton(FontAwesomeIcon.Filter)) ImGui.OpenPopup(LibraryFilterPopupId);
        }
        UiSharedService.AttachToolTip(Loc.Get("CharaDataHub.Apply.Filters.Title"));
        if (ImGui.IsPopupOpen(LibraryFilterPopupId))
        {
            using var style = PopupMenu.PushStyle();
            using var popup = ImRaii.Popup(LibraryFilterPopupId);
            if (popup)
            {
                ToggleSwitch.Draw(Loc.Get("CharaDataHub.Apply.Filters.OnlyPose"), ref _filterPoseOnly);
                ToggleSwitch.Draw(Loc.Get("CharaDataHub.Apply.Filters.OnlyWorld"), ref _filterWorldOnly);
            }
        }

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

    private void DrawLibraryRows(LibraryItem? selected)
    {
        if (_libraryVisible.Count == 0 && _libraryFolders.Count == 0)
        {
            DrawLibraryEmptyState();
            return;
        }

        _libraryRowsWidth = ImGui.GetContentRegionAvail().X;
        if (_libraryTab != LibraryTabFiles)
        {
            DrawLibraryItems(_libraryVisible, 0f, selected);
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

        var columns = MeasureLibraryColumns(ImGui.GetContentRegionAvail().X);
        for (int i = 0; i < items.Count; i++) DrawLibraryRow(items[i], columns, indent, i % 2 == 1, ReferenceEquals(items[i], selected));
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

    private static float MeasureLibraryColumn(string labelKey, string sample)
    {
        float header = ImGui.CalcTextSize(Loc.Get(labelKey)).X + 4f * ImGuiHelpers.GlobalScale + UiSharedService.GetIconSize(FontAwesomeIcon.ChevronDown).X;
        return MathF.Max(header, ImGui.CalcTextSize(sample).X);
    }

    private LibraryColumns MeasureLibraryColumns(float width)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float gap = 14f * scale;
        float menuX = width - 6f * scale - _uiSharedService.GetIconButtonSize(FontAwesomeIcon.EllipsisH).X;
        float applyX = menuX;
        if (_uiSharedService.IsInGpose) applyX -= CapsuleButton.MeasureWidth(Loc.Get("CharaDataHub.Library.Apply")) + 8f * scale;

        float nameEnd = (8f + LibraryStarSlot + LibraryKindSlot + LibraryNameMinWidth) * scale;
        float dateWidth = MeasureLibraryColumn("CharaDataHub.Mcdf.Local.ColDate", "00/00/0000");
        float dateX = applyX - gap - dateWidth;
        if (dateX < nameEnd) return new LibraryColumns(0f, 0f, 0f, 0f, applyX, menuX);

        float sizeWidth = MeasureLibraryColumn("CharaDataHub.Mcdf.Local.ColSize", "0000.0 Mo");
        float sizeX = dateX - gap - sizeWidth;
        return sizeX < nameEnd
            ? new LibraryColumns(0f, 0f, dateX, dateWidth, applyX, menuX)
            : new LibraryColumns(sizeX, sizeWidth, dateX, dateWidth, applyX, menuX);
    }

    private void DrawLibraryListHeader()
    {
        float scale = ImGuiHelpers.GlobalScale;
        float width = _libraryRowsWidth > 0f ? MathF.Min(_libraryRowsWidth, ImGui.GetContentRegionAvail().X) : ImGui.GetContentRegionAvail().X;
        float height = ImGui.GetFrameHeight();
        var columns = MeasureLibraryColumns(width);
        var start = ImGui.GetCursorPos();
        var screen = ImGui.GetCursorScreenPos();

        using var id = ImRaii.PushId("libraryColumns");
        float nameX = (8f + LibraryStarSlot + LibraryKindSlot) * scale;
        DrawLibraryColumnHeader("CharaDataHub.Mcdf.Local.ColName", LibrarySortColumn.Name, start, nameX, columns.NameEnd - nameX - 8f * scale, false);
        if (columns.ShowSize) DrawLibraryColumnHeader("CharaDataHub.Mcdf.Local.ColSize", LibrarySortColumn.Size, start, columns.SizeX, columns.SizeWidth, true);
        if (columns.ShowDate) DrawLibraryColumnHeader("CharaDataHub.Mcdf.Local.ColDate", LibrarySortColumn.Date, start, columns.DateX, columns.DateWidth, false);

        ImGui.GetWindowDrawList().AddLine(screen + new Vector2(0f, height), screen + new Vector2(width, height), ImGui.GetColorU32(UiSharedService.ThemeSeparator), scale);
        ImGui.SetCursorPos(start);
        ImGui.Dummy(new Vector2(width, height));
    }

    private void DrawLibraryColumnHeader(string labelKey, LibrarySortColumn column, Vector2 start, float x, float width, bool alignRight)
    {
        var config = _configService.Current;
        bool active = config.LibrarySort == column;
        string label = Loc.Get(labelKey);
        float height = ImGui.GetFrameHeight();
        float iconGap = 4f * ImGuiHelpers.GlobalScale;

        ImGui.SetCursorPos(start + new Vector2(x, 0f));
        var min = ImGui.GetCursorScreenPos();
        if (ImGui.InvisibleButton(labelKey, new Vector2(MathF.Max(1f, width), height)))
        {
            config.LibrarySortAscending = active ? !config.LibrarySortAscending : column == LibrarySortColumn.Name;
            config.LibrarySort = column;
            _configService.Save();
        }

        uint color = ImGui.GetColorU32(active || ImGui.IsItemHovered() ? ImGuiColors.DalamudWhite : ImGuiColors.DalamudGrey);
        var icon = config.LibrarySortAscending ? FontAwesomeIcon.ChevronUp : FontAwesomeIcon.ChevronDown;
        var labelSize = ImGui.CalcTextSize(label);
        var iconSize = UiSharedService.GetIconSize(icon);
        float textX = min.X;
        if (alignRight) textX += width - labelSize.X - (active ? iconGap + iconSize.X : 0f);
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddText(new Vector2(textX, min.Y + (height - labelSize.Y) / 2f), color, label);
        if (!active) return;
        using (_uiSharedService.IconFont.Push())
        {
            drawList.AddText(new Vector2(textX + labelSize.X + iconGap, min.Y + (height - iconSize.Y) / 2f), color, icon.ToIconString());
        }
    }

    private void DrawLibraryRow(LibraryItem item, LibraryColumns columns, float indent, bool striped, bool selected)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float spacing = 8f * scale;
        float frameHeight = ImGui.GetFrameHeight();
        float rowHeight = frameHeight + 4f * scale;
        float width = ImGui.GetContentRegionAvail().X;
        var start = ImGui.GetCursorPos();
        var screenMin = ImGui.GetCursorScreenPos();
        var screenMax = screenMin + new Vector2(width, rowHeight);

        if (!ImGui.IsRectVisible(screenMin, screenMax))
        {
            ImGui.Dummy(new Vector2(width, rowHeight));
            ImGui.SetCursorPosY(start.Y + rowHeight);
            return;
        }

        using var rowId = ImRaii.PushId(item.Key);
        bool hovered = !_disableUI && ImGui.IsWindowHovered() && ImGui.IsMouseHoveringRect(screenMin, screenMax);
        Vector4? background = striped ? UiSharedService.ThemeHeaderBg : null;
        if (selected) background = UiSharedService.ThemeSelectedBg;
        else if (hovered) background = UiSharedService.ThemeFrameBgHovered with { W = 0.45f };
        if (background is { } fill) ImGui.GetWindowDrawList().AddRectFilled(screenMin, screenMax, ImGui.GetColorU32(fill), UiSharedService.RadiusControl * scale);

        float buttonY = start.Y + (rowHeight - frameHeight) / 2f;
        float textY = start.Y + (rowHeight - ImGui.GetTextLineHeight()) / 2f;
        float x = spacing + indent;
        bool hasStar = !string.IsNullOrEmpty(item.FavoriteId);
        if (hasStar)
        {
            ImGui.SetCursorPos(new Vector2(start.X + x, textY));
            DrawFavorite(item.FavoriteId, item.Name);
        }
        x += LibraryStarSlot * scale;
        float selectFromX = hasStar ? x : 0f;
        ImGui.SetCursorPos(new Vector2(start.X + x, textY));
        _uiSharedService.IconText(GetLibraryIcon(item), GetLibraryIconColor(item));
        UiSharedService.AttachToolTip(item.Details);
        x += LibraryKindSlot * scale;

        ImGui.SetCursorPos(new Vector2(start.X + columns.MenuX, buttonY));
        if (_uiSharedService.IconButton(FontAwesomeIcon.EllipsisH)) ImGui.OpenPopup(LibraryMenuPopupId);
        UiSharedService.AttachToolTip(Loc.Get("CharaDataHub.Library.More"));

        if (_uiSharedService.IsInGpose && item.Kind != LibraryKind.LostShare)
        {
            ImGui.SetCursorPos(new Vector2(start.X + columns.ApplyX, buttonY));
            string? blocked = GetApplyBlockedReason(item);
            using (ImRaii.Disabled(blocked != null))
            {
                if (CapsuleButton.DrawInline(Loc.Get("CharaDataHub.Library.Apply")) && blocked == null) ApplyLibraryItem(item);
            }
            UiSharedService.AttachToolTip(blocked ?? string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Apply.Meta.ApplyToTarget"), CharaName(_gposeTarget)));
        }

        if (columns.ShowSize && item.Size > 0)
        {
            string size = FormatFileSize(item.Size);
            ImGui.SetCursorPos(new Vector2(start.X + columns.SizeX + columns.SizeWidth - ImGui.CalcTextSize(size).X, textY));
            UiSharedService.ColorText(size, ImGuiColors.DalamudGrey);
        }
        if (columns.ShowDate && item.Date > DateTime.MinValue)
        {
            ImGui.SetCursorPos(new Vector2(start.X + columns.DateX, textY));
            UiSharedService.ColorText(FormatLibraryDate(item.Date), ImGuiColors.DalamudGrey);
        }

        float nameEnd = columns.NameEnd - spacing;
        foreach (var badge in GetLibraryBadges(item))
        {
            float badgeWidth = MeasureLibraryBadge(badge);
            if (nameEnd - badgeWidth - spacing < x + 60f * scale) break;
            nameEnd -= badgeWidth;
            ImGui.SetCursorPos(new Vector2(start.X + nameEnd, textY));
            DrawLibraryBadge(badge);
            nameEnd -= spacing;
        }

        float nameWidth = MathF.Max(20f * scale, nameEnd - x);
        string shownName = UiSharedService.TruncateToWidth(item.Name, nameWidth);
        ImGui.SetCursorPos(new Vector2(start.X + x, textY));
        ImGui.TextUnformatted(shownName);
        if (shownName.Length != item.Name.Length) UiSharedService.AttachToolTip(item.Name);
        else if (item.Owner.Length > 0)
        {
            float ownerX = x + ImGui.CalcTextSize(shownName).X + spacing;
            if (nameEnd - ownerX > 40f * scale)
            {
                ImGui.SetCursorPos(new Vector2(start.X + ownerX, textY));
                UiSharedService.ColorText(UiSharedService.TruncateToWidth(item.Owner, nameEnd - ownerX), ImGuiColors.DalamudGrey);
                UiSharedService.AttachToolTip(item.Details);
            }
        }

        HandleLibraryItemClick(item, hovered && ImGui.GetMousePos().X >= screenMin.X + selectFromX, hovered);
        DrawLibraryMenu(item);

        ImGui.SetCursorPos(start);
        ImGui.Dummy(new Vector2(width, rowHeight));
        ImGui.SetCursorPosY(start.Y + rowHeight);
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
        bool hovered = !_disableUI && ImGui.IsWindowHovered() && ImGui.IsMouseHoveringRect(min, max);
        if (selected) drawList.AddRectFilled(min, max, ImGui.GetColorU32(UiSharedService.ThemeSelectedBg), UiSharedService.RadiusCard * scale);
        else if (hovered) drawList.AddRectFilled(min, max, ImGui.GetColorU32(UiSharedService.ThemeFrameBgHovered with { W = 0.45f }), UiSharedService.RadiusCard * scale);

        string icon = GetLibraryIcon(item).ToIconString();
        using (_uiSharedService.LargeIconFont.Push())
        {
            drawList.AddText(new Vector2(min.X + (size.X - ImGui.CalcTextSize(icon).X) / 2f, min.Y + 12f * scale), ImGui.GetColorU32(GetLibraryIconColor(item)), icon);
        }

        float nameY = min.Y + iconHeight + 18f * scale;
        var (firstLine, secondLine) = SplitLibraryTileName(item.Name, size.X - pad * 2f);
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
            UiSharedService.AttachToolTip(item.Name + "\n" + item.Details + (badges.Length > 0 ? UiSharedService.TooltipSeparator + badges : string.Empty));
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
        else if (item.Share is { Format: McdfShareFormats.EndToEnd })
            yield return new LibraryBadge(FontAwesomeIcon.Lock, ImGuiColors.HealerGreen, Loc.Get("CharaDataHub.Mcdf.Encryption.LockTooltip"));

        if (item is { Kind: LibraryKind.OwnShare, Share: { } share })
        {
            int access = share.AllowedIndividuals.Count + share.AllowedSyncshells.Count;
            if (access > 0)
                yield return new LibraryBadge(FontAwesomeIcon.Users, UiSharedService.AccentColor, BuildMcdfAccessTooltip(share), access.ToString(CultureInfo.CurrentCulture));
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

    private void ApplyLibraryItem(LibraryItem item)
    {
        _ = RunLibraryTask(() =>
        {
            if (item.Share != null) return _mcdfShareManager.ApplyShareAsync(item.Share.Id, CancellationToken.None);
            if (item.Meta != null) return _charaDataManager.ApplyCharaDataToGposeTarget(item.Meta);
            if (item.File == null) return Task.CompletedTask;
            _charaDataManager.LoadMcdf(item.File.FilePath);
            return _charaDataManager.McdfApplyToGposeTarget();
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
                actions.Add(new LibraryAction(FontAwesomeIcon.Save, Loc.Get("CharaDataHub.Library.SaveAsFile"), () => SaveReceivedShare(item.Share!), !item.WaitingForKey,
                    item.WaitingForKey ? Loc.Get("CharaDataHub.Mcdf.Encryption.WaitingForAuthor") : null, Primary: true));
                break;
            case LibraryKind.LocalFile:
                AddFileActions(actions, item.File!, idle);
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
                }, Primary: true));
                break;
        }
        return actions;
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
            _mcdfDownloadTask = null;
            _mcdfOpenDownloadPopup = true;
        }, idle && _localMcdfFolderExists, Loc.Get(_localMcdfFolderExists ? "CharaDataHub.Mcdf.Online.DownloadTooltip" : "CharaDataHub.Mcdf.Local.NoFolder"), Primary: true));
        actions.Add(new LibraryAction(FontAwesomeIcon.Trash, Loc.Get("CharaDataHub.Library.DeleteOnline"),
            () => RequestMcdfDelete(McdfDeleteKind.ServerShare, id, item.Name), idle, Destructive: true));
    }

    private void AddFileActions(List<LibraryAction> actions, LocalMcdfEntry file, bool idle)
    {
        actions.Add(new LibraryAction(FontAwesomeIcon.CloudUploadAlt, Loc.Get("CharaDataHub.Library.Upload"),
            () => _libraryUploadTask = RunLibraryTask(() => _mcdfShareManager.CreateShareFromFileAsync(file.Description, file.FilePath, CancellationToken.None)),
            idle, Loc.Get("CharaDataHub.Mcdf.Local.UploadTooltip"), Primary: true));
        actions.Add(new LibraryAction(FontAwesomeIcon.ShareAlt, Loc.Get("CharaDataHub.Mcdf.Share.Create"), () => OpenLibraryShare(file.FilePath, true, file.Description),
            Tooltip: Loc.Get("CharaDataHub.Mcdf.Share.ActionTooltip"), Primary: true));
        actions.Add(new LibraryAction(FontAwesomeIcon.Trash, Loc.Get("CharaDataHub.Library.DeleteFile"),
            () => RequestMcdfDelete(McdfDeleteKind.LocalFile, file.FilePath, file.Description), Destructive: true));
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
        UiSharedService.BeginSectionCard(UiSharedService.TruncateToWidth(item.Name, titleWidth), GetLibraryIcon(item));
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
        if (item.Kind is LibraryKind.ReceivedShare or LibraryKind.RemoteLive)
            DrawLibraryFact("CharaDataHub.Library.Fact.From", item.Owner);

        if (item.Share is { } share)
        {
            if (item.Kind == LibraryKind.OwnShare) DrawLibraryFact("CharaDataHub.Mcdf.Share.Access", FormatLibraryShareAccess(share));
            DrawLibraryFact("CharaDataHub.Library.Fact.Encryption",
                Loc.Get(share.Format == McdfShareFormats.EndToEnd ? "CharaDataHub.Library.Encryption.EndToEnd" : "CharaDataHub.Library.Encryption.Legacy"));
            DrawLibraryFact("CharaDataHub.Library.Fact.Expires", share.ExpiresAtUtc is { } expires ? FormatLibraryDate(expires) : never);
            if (item.Kind == LibraryKind.OwnShare)
                DrawLibraryFact("CharaDataHub.Library.Fact.Downloads", share.DownloadCount.ToString(CultureInfo.CurrentCulture));
        }
        else if (item.File is { } file)
        {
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