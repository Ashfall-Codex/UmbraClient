using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Numerics;
using System.Text;
using UmbraSync.API.Dto.McdfShare;
using UmbraSync.Localization;
using UmbraSync.Services.CharaData.Models;
using UmbraSync.UI.Components;

namespace UmbraSync.UI;

public sealed partial class CharaDataHubUi
{
    private enum McdfDeleteKind { None, ServerShare, LocalFile, LocalFolder, LiveData, ReplaceShare }

    private readonly record struct McdfRowAction(FontAwesomeIcon Icon, string Tooltip, bool Enabled, Action OnClick);

    private const string McdfDeletePopupId = "##mcdfDeleteConfirm";

    private McdfDeleteKind _mcdfDeleteKind;
    private string _mcdfDeleteTarget = string.Empty;
    private string _mcdfDeleteLabel = string.Empty;
    private bool _mcdfDeleteModalOpen = true;
    private (Task Task, Guid ShareId)? _mcdfDeletedShare;
    private bool _mcdfOpenDeleteModal;
    private string? _mcdfShownSuccess;
    private DateTime _mcdfSuccessSince;


    private const int MaxPendingAccessRows = 15;
    private const int PendingAccessInlineRows = 2;

    private void DrawMcdfPendingAccess()
    {
        var pending = _mcdfShareManager.PendingAccess;
        if (pending.Count == 0) return;

        UiSharedService.BeginSectionCard(Loc.Get("CharaDataHub.Mcdf.Encryption.Pending.Title"), FontAwesomeIcon.UserLock,
            pending.Count.ToString(CultureInfo.CurrentCulture));
        if (pending.Count > PendingAccessInlineRows)
        {
            string toggleLabel = Loc.Get(_libraryPendingOpen ? "CharaDataHub.Library.Pending.Hide" : "CharaDataHub.Library.Pending.Review");
            var togglePos = BeginTrailingRow(ImGui.GetContentRegionAvail().X, CapsuleButton.MeasureWidth(toggleLabel), out float limit);
            ImGui.PushTextWrapPos(limit);
            ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("CharaDataHub.Mcdf.Encryption.Pending.Intro"));
            ImGui.PopTextWrapPos();
            ImGui.SameLine();
            ImGui.SetCursorPos(togglePos);
            if (CapsuleButton.Draw(toggleLabel)) _libraryPendingOpen = !_libraryPendingOpen;
            if (!_libraryPendingOpen) return;
        }
        else
        {
            UiSharedService.ColorTextWrapped(Loc.Get("CharaDataHub.Mcdf.Encryption.Pending.Intro"), ImGuiColors.DalamudGrey);
        }
        ImGuiHelpers.ScaledDummy(2f);

        bool enabled = !_mcdfShareManager.IsBusy;
        var unchanged = pending.Where(p => !p.KeyChanged).ToList();
        using (ImRaii.Disabled(!enabled))
        {
            if (unchanged.Count > 1)
            {
                if (CapsuleButton.Draw(string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Mcdf.Encryption.Pending.ApproveAll"), unchanged.Count), FontAwesomeIcon.Check))
                    _ = _mcdfShareManager.ApproveAccessAsync(unchanged);
                UiSharedService.AttachToolTip(Loc.Get("CharaDataHub.Mcdf.Encryption.Pending.ApproveAll.Tooltip"));
            }

            foreach (var gid in unchanged.SelectMany(p => p.Syncshells).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                using var id = ImRaii.PushId("trust" + gid);
                if (CapsuleButton.Draw(string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Mcdf.Encryption.Pending.Trust"), FormatSyncshellLabel(gid)), FontAwesomeIcon.Users))
                    _ = _mcdfShareManager.TrustSyncshellAsync(gid);
                UiSharedService.AttachToolTip(Loc.Get("CharaDataHub.Mcdf.Encryption.Pending.Trust.Tooltip"));
            }
        }
        ImGuiHelpers.ScaledDummy(2f);

        foreach (var access in pending.Take(MaxPendingAccessRows))
        {
            var label = FormatUidWithName(access.Uid);
            if (string.Equals(label, access.Uid, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(access.Alias)) label = access.Alias;
            var origin = access.Syncshells.Count == 0 ? string.Empty : string.Join(", ", access.Syncshells.Select(FormatSyncshellLabel)) + " · ";

            DrawMcdfRow("pending" + access.Uid, 0f, () =>
            {
                ImGui.TextUnformatted(label);
                UiSharedService.AttachToolTip(access.Uid);
                if (access.KeyChanged)
                {
                    ImGui.SameLine();
                    _uiSharedService.IconText(FontAwesomeIcon.ExclamationTriangle, ImGuiColors.DalamudYellow);
                    UiSharedService.AttachToolTip(Loc.Get("CharaDataHub.Mcdf.Encryption.Pending.KeyChanged"));
                }
            }, origin + string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Mcdf.Encryption.Pending.ShareCount"), access.ShareIds.Count),
            [
                new(FontAwesomeIcon.Check, Loc.Get("CharaDataHub.Mcdf.Encryption.Pending.Approve"), enabled,
                    () => _ = _mcdfShareManager.ApproveAccessAsync([access])),
            ]);
        }

        if (pending.Count > MaxPendingAccessRows)
        {
            UiSharedService.ColorTextWrapped(string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Mcdf.Encryption.Pending.More"),
                pending.Count - MaxPendingAccessRows), ImGuiColors.DalamudGrey);
        }
    }

    private string BuildMcdfAccessTooltip(McdfShareEntryDto entry)
    {
        var sb = new StringBuilder();
        if (entry.AllowedIndividuals.Count > 0)
        {
            sb.Append(Loc.Get("CharaDataHub.Mcdf.Share.AllowedUids"));
            foreach (var uid in entry.AllowedIndividuals)
                sb.Append("\n• ").Append(FormatUidWithName(uid));
        }
        if (entry.AllowedSyncshells.Count > 0)
        {
            if (sb.Length > 0) sb.Append(UiSharedService.TooltipSeparator);
            sb.Append(Loc.Get("CharaDataHub.Mcdf.Share.AllowedSyncshells"));
            foreach (var gid in entry.AllowedSyncshells)
                sb.Append("\n• ").Append(FormatSyncshellLabel(gid));
        }
        return sb.ToString();
    }

    private void DrawMcdfNewFolderInput(float scale)
    {
        bool createFolder = false;
        ImGui.SetNextItemWidth(250f * scale);
        if (ImGui.InputTextWithHint("##mcdfNewFolder", Loc.Get("CharaDataHub.Mcdf.Local.NewFolderPlaceholder"), ref _mcdfNewFolderName, 64,
            ImGuiInputTextFlags.EnterReturnsTrue))
        {
            createFolder = true;
        }
        ImGui.SameLine();
        using (ImRaii.PushId("mcdfNewFolderConfirm"))
        {
            if (_uiSharedService.IconButton(FontAwesomeIcon.Check))
                createFolder = true;
        }
        ImGui.SameLine();
        using (ImRaii.PushId("mcdfNewFolderCancel"))
        {
            if (_uiSharedService.IconButton(FontAwesomeIcon.Times))
            {
                _mcdfNewFolderName = string.Empty;
                _mcdfShowNewFolderInput = false;
            }
        }

        if (!createFolder || string.IsNullOrWhiteSpace(_mcdfNewFolderName)) return;
        try
        {
            Directory.CreateDirectory(Path.Combine(_configService.Current.McdfLocalFolder, _mcdfNewFolderName.Trim()));
            _localMcdfScanTime = DateTime.MinValue;
            _mcdfNewFolderName = string.Empty;
            _mcdfShowNewFolderInput = false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create MCDF folder {Name}", _mcdfNewFolderName);
        }
    }

    private void DrawMcdfFolderRow(string subFolder, bool collapsed)
    {
        int count = 0;
        foreach (var file in _localMcdfFiles)
        {
            if (!string.IsNullOrEmpty(file.FilePath) && string.Equals(file.SubFolder, subFolder, StringComparison.Ordinal))
                count++;
        }

        bool toggle = false;
        DrawMcdfRow("folder_" + subFolder, 0f, () =>
        {
            ImGui.BeginGroup();
            _uiSharedService.IconText(collapsed ? FontAwesomeIcon.CaretRight : FontAwesomeIcon.CaretDown, UiSharedService.AccentColor);
            ImGui.SameLine();
            _uiSharedService.IconText(collapsed ? FontAwesomeIcon.FolderClosed : FontAwesomeIcon.FolderOpen, UiSharedService.AccentColor);
            ImGui.SameLine();
            UiSharedService.ColorText(subFolder, UiSharedService.AccentColor);
            ImGui.SameLine();
            UiSharedService.ColorText(count.ToString(CultureInfo.CurrentCulture), ImGuiColors.DalamudGrey);
            ImGui.EndGroup();
            if (ImGui.IsItemClicked()) toggle = true;
        }, null,
        [
            new(FontAwesomeIcon.Trash, Loc.Get("CharaDataHub.Mcdf.Local.DeleteFolderTooltip"), true,
                () => RequestMcdfDelete(McdfDeleteKind.LocalFolder, subFolder, subFolder)),
        ], header: true);

        if (!toggle) return;
        if (collapsed) _collapsedMcdfFolders.Remove(subFolder);
        else _collapsedMcdfFolders.Add(subFolder);
    }

    // Ligne de liste : fond arrondi qui s'éclaircit au survol, contenu à gauche, informations grises
    // puis boutons calés à droite. Un en-tête (dossier) n'a de fond qu'au survol.
    private void DrawMcdfRow(string id, float indent, Action drawLeft, string? meta, McdfRowAction[] actions, bool header = false)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float frameHeight = ImGui.GetFrameHeight();
        float rowHeight = frameHeight + 8f * scale;
        float buttonGap = 4f * scale;
        float width = ImGui.GetContentRegionAvail().X;
        var start = ImGui.GetCursorPos();
        var screen = ImGui.GetCursorScreenPos();
        var rowMax = screen + new Vector2(width, rowHeight);

        using var rowId = ImRaii.PushId(id);

        bool hovered = ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) && ImGui.IsMouseHoveringRect(screen, rowMax);
        if (hovered || !header)
        {
            ImGui.GetWindowDrawList().AddRectFilled(screen, rowMax,
                ImGui.GetColorU32(hovered ? UiSharedService.ThemeFrameBgHovered with { W = 0.45f } : UiSharedService.ThemeHeaderBg),
                UiSharedService.RadiusControl * scale);
        }

        float contentY = start.Y + (rowHeight - frameHeight) / 2f;
        ImGui.SetCursorPos(new Vector2(start.X + 8f * scale + indent, contentY));
        ImGui.AlignTextToFramePadding();
        drawLeft();
        float leftRight = ImGui.GetItemRectMax().X - screen.X + start.X;

        float actionsWidth = 0f;
        foreach (var action in actions)
            actionsWidth += _uiSharedService.GetIconButtonSize(action.Icon).X;
        actionsWidth += buttonGap * Math.Max(0, actions.Length - 1);
        float x = start.X + width - 6f * scale - actionsWidth;

        if (!string.IsNullOrEmpty(meta))
        {
            float metaX = x - 14f * scale - ImGui.CalcTextSize(meta).X;
            // Trop étroit pour tout afficher : les informations passent en infobulle plutôt que sous le nom.
            if (metaX > leftRight + ImGui.GetStyle().ItemSpacing.X)
            {
                ImGui.SetCursorPos(new Vector2(metaX, contentY));
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(ImGuiColors.DalamudGrey, meta);
            }
            else if (hovered && !ImGui.IsAnyItemHovered())
            {
                ImGui.SetTooltip(meta);
            }
        }

        for (int i = 0; i < actions.Length; i++)
        {
            var action = actions[i];
            ImGui.SetCursorPos(new Vector2(x, contentY));
            using (ImRaii.PushId(i))
            using (ImRaii.Disabled(!action.Enabled))
            {
                if (_uiSharedService.IconButton(action.Icon))
                    action.OnClick();
            }
            UiSharedService.AttachToolTip(action.Tooltip);
            x += _uiSharedService.GetIconButtonSize(action.Icon).X + buttonGap;
        }

        ImGui.SetCursorPos(start);
        ImGui.Dummy(new Vector2(width, rowHeight));
    }

    private void DrawLibraryImportForm()
    {
        using var id = ImRaii.PushId("libraryImport");
        UiSharedService.BeginSectionCard(Loc.Get("CharaDataHub.Mcdf.Import.Title"), FontAwesomeIcon.FileImport);
        DrawMcdfImportContent();
        if (CapsuleButton.Draw(Loc.Get("CharaDataHub.Mcdf.Download.Close"))) _libraryPanel = LibraryPanel.None;
        UiSharedService.EndSectionCard();
    }

    private static string DescribeMcdfFormat(UfcBlock? ufc)
    {
        if (ufc is not { IsValid: true } || ufc.KnownQuality == UfcQuality.Original) return Loc.Get("CharaDataHub.Ufc.Import.FormatMcdf");
        return ufc.KnownQuality is { } quality
            ? Loc.Get("CharaDataHub.Ufc.Import.FormatUfc", Loc.Get("CharaDataHub.Ufc.Quality." + quality))
            : UfcBlock.FormatName;
    }

    private void DrawMcdfImportContent()
    {
        UiSharedService.ColorTextWrapped(Loc.Get("CharaDataHub.Mcdf.Import.Help"), ImGuiColors.DalamudGrey);
        ImGuiHelpers.ScaledDummy(3f);

        if (_charaDataManager.LoadedMcdfHeader != null && !_charaDataManager.LoadedMcdfHeader.IsCompleted)
        {
            UiSharedService.ColorTextWrapped(Loc.Get("CharaDataHub.Mcdf.Import.Loading"), UiSharedService.AccentColor);
            return;
        }

        if (CapsuleButton.Draw(Loc.Get("CharaDataHub.Mcdf.Import.Load"), FontAwesomeIcon.FolderOpen))
        {
            _fileDialogManager.OpenFileDialog(Loc.Get("CharaDataHub.Mcdf.Import.PickFile"), ".mcdf", (success, paths) =>
            {
                if (!success) return;
                if (paths.FirstOrDefault() is not { } path) return;

                _configService.Current.LastSavedCharaDataLocation = Path.GetDirectoryName(path) ?? string.Empty;
                _configService.Save();

                _charaDataManager.LoadMcdf(path);
            }, 1, Directory.Exists(_configService.Current.LastSavedCharaDataLocation) ? _configService.Current.LastSavedCharaDataLocation : null);
        }
        UiSharedService.AttachToolTip(Loc.Get("CharaDataHub.Mcdf.Import.LoadTooltip"));

        if (_charaDataManager.LoadedMcdfHeader?.IsCompletedSuccessfully ?? false)
        {
            var loaded = _charaDataManager.LoadedMcdfHeader.Result.LoadedFile;
            float labelColumn = 120f * ImGuiHelpers.GlobalScale;
            ImGuiHelpers.ScaledDummy(3f);
            ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("CharaDataHub.Mcdf.Import.LoadedFile"));
            ImGui.SameLine(labelColumn);
            UiSharedService.TextWrapped(loaded.FilePath);
            ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("CharaDataHub.Apply.Description"));
            ImGui.SameLine(labelColumn);
            UiSharedService.TextWrapped(loaded.CharaFileData.Description);
            ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("CharaDataHub.Ufc.Import.Format"));
            ImGui.SameLine(labelColumn);
            UiSharedService.TextWrapped(DescribeMcdfFormat(loaded.CharaFileData.Ufc));
            ImGuiHelpers.ScaledDummy(3f);

            var mcdfLocalFolder = _configService.Current.McdfLocalFolder;
            if (!string.IsNullOrEmpty(mcdfLocalFolder))
            {
                var importDir = Path.Combine(mcdfLocalFolder, "Import");
                var destPath = Path.Combine(importDir, Path.GetFileName(loaded.FilePath));
                bool alreadyExists = File.Exists(destPath);

                using (ImRaii.Disabled(alreadyExists))
                {
                    if (CapsuleButton.Draw(Loc.Get("CharaDataHub.Mcdf.Import.SaveToImport"), FontAwesomeIcon.Save))
                    {
                        try
                        {
                            Directory.CreateDirectory(importDir);
                            File.Copy(loaded.FilePath, destPath, false);
                            _localMcdfScanTime = DateTime.MinValue;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Failed to copy MCDF to import folder");
                        }
                    }
                }
                UiSharedService.AttachToolTip(alreadyExists
                    ? Loc.Get("CharaDataHub.Mcdf.Import.AlreadyExists")
                    : string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Mcdf.Import.SaveToImportTooltip"), importDir));
            }
            else
            {
                UiSharedService.ColorTextWrapped(Loc.Get("CharaDataHub.Mcdf.Import.NoFolderConfigured"), ImGuiColors.DalamudGrey);
            }

            ImGuiHelpers.ScaledDummy(3f);
            UiSharedService.ColorTextWrapped(Loc.Get("CharaDataHub.Mcdf.Import.ApplyHint"), ImGuiColors.DalamudGrey);
        }

        if ((_charaDataManager.LoadedMcdfHeader?.IsFaulted ?? false) || (_charaDataManager.McdfApplicationTask?.IsFaulted ?? false))
        {
            UiSharedService.ColorTextWrapped(Loc.Get("CharaDataHub.Mcdf.Import.ReadError"), UiSharedService.AccentColor);
            UiSharedService.ColorTextWrapped(Loc.Get("CharaDataHub.Mcdf.Import.ReadErrorNote"), UiSharedService.AccentColor);
        }
    }

    private void RequestMcdfDelete(McdfDeleteKind kind, string target, string label)
    {
        _mcdfDeleteKind = kind;
        _mcdfDeleteTarget = target;
        _mcdfDeleteLabel = label;
        _mcdfOpenDeleteModal = true;
    }

    private void ClearMcdfDelete()
    {
        _mcdfDeleteKind = McdfDeleteKind.None;
        _mcdfDeleteTarget = string.Empty;
        _mcdfDeleteLabel = string.Empty;
    }

    private void DrawMcdfDeleteConfirm()
    {
        if (_mcdfOpenDeleteModal)
        {
            _mcdfOpenDeleteModal = false;
            _mcdfDeleteModalOpen = true;
            ImGui.OpenPopup(McdfDeletePopupId);
        }

        if (!ImGui.BeginPopupModal(McdfDeletePopupId, ref _mcdfDeleteModalOpen, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoTitleBar))
            return;

        string message = _mcdfDeleteKind switch
        {
            McdfDeleteKind.ServerShare => string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Mcdf.Delete.ServerConfirm"), _mcdfDeleteLabel),
            McdfDeleteKind.LiveData => string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Library.DeleteLiveConfirm"), _mcdfDeleteLabel),
            McdfDeleteKind.LocalFile => string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Mcdf.Delete.LocalConfirm"), _mcdfDeleteLabel),
            McdfDeleteKind.LocalFolder => string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Mcdf.Local.DeleteFolderConfirm"), _mcdfDeleteLabel,
                _localMcdfFiles.Count(f => !string.IsNullOrEmpty(f.FilePath) && string.Equals(f.SubFolder, _mcdfDeleteTarget, StringComparison.Ordinal))),
            McdfDeleteKind.ReplaceShare => _mcdfShareManager.FindOwnShare(_mcdfDeleteLabel) is { } existing
                ? $"« {_mcdfDeleteLabel} »\n{DescribeReplacement(existing, keepsRecipients: true)}"
                : _mcdfDeleteLabel,
            _ => string.Empty,
        };

        UiSharedService.TextWrapped(message, ImGui.GetFontSize() * 26f);
        ImGuiHelpers.ScaledDummy(5f);
        if (CapsuleButton.Draw(Loc.Get("CharaDataHub.Mcdf.Local.DeleteFolderNo")))
        {
            ClearMcdfDelete();
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        bool replacing = _mcdfDeleteKind == McdfDeleteKind.ReplaceShare;
        if (CapsuleButton.Draw(Loc.Get(replacing ? "CharaDataHub.Library.Replace.Confirm" : "CharaDataHub.Mcdf.Local.DeleteFolderYes"),
            replacing ? FontAwesomeIcon.CloudUploadAlt : FontAwesomeIcon.Trash, CapsuleButtonRole.Destructive))
        {
            ExecuteMcdfDelete();
            ClearMcdfDelete();
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    private void ForgetDeletedShare()
    {
        if (_mcdfDeletedShare is not { Task.IsCompleted: true, ShareId: var shareId }) return;
        _mcdfDeletedShare = null;
        if (_mcdfShareManager.OwnShares.Any(share => share.Id == shareId)) return;

        var key = $"mcdf:{shareId:D}";
        bool forgotten = _configService.Current.FavoriteCodes.Remove(key);
        forgotten |= _configService.Current.LibraryCharacters.Remove(key);
        forgotten |= _configService.Current.LibraryNames.Remove(key);
        if (forgotten) _configService.Save();
        _libraryBuiltAt = DateTime.MinValue;
    }

    private void ForgetFilesUnder(string folderPath)
    {
        const string filePrefix = "file:";
        var root = Path.GetFullPath(folderPath) + Path.DirectorySeparatorChar;
        bool forgotten = false;
        foreach (var names in new[] { _configService.Current.LibraryNames, _configService.Current.LibraryCharacters })
        {
            foreach (var key in names.Keys.Where(key => key.StartsWith(filePrefix, StringComparison.Ordinal)
                && Path.GetFullPath(key[filePrefix.Length..]).StartsWith(root, StringComparison.OrdinalIgnoreCase)).ToList())
                forgotten |= names.Remove(key);
        }
        if (forgotten) _configService.Save();
    }

    private void ExecuteMcdfDelete()
    {
        switch (_mcdfDeleteKind)
        {
            case McdfDeleteKind.ServerShare:
                if (!Guid.TryParse(_mcdfDeleteTarget, out var shareId)) return;
                _mcdfDeletedShare = (RunLibraryTask(() => _mcdfShareManager.DeleteShareAsync(shareId)), shareId);
                break;

            case McdfDeleteKind.ReplaceShare:
                var (path, name) = (_mcdfDeleteTarget, _mcdfDeleteLabel);
                _ = RunLibraryTask(() => _mcdfShareManager.CreateShareFromFileAsync(name, path, CancellationToken.None));
                break;

            case McdfDeleteKind.LiveData:
                if (_charaDataManager.OwnCharaData.TryGetValue(_mcdfDeleteTarget, out var live))
                    _ = RunLibraryTask(() => _charaDataManager.DeleteCharaData(live));
                break;

            case McdfDeleteKind.LocalFile:
                try
                {
                    _logger.LogInformation("Deleting local MCDF file '{Description}' at {FilePath}", _mcdfDeleteLabel, _mcdfDeleteTarget);
                    File.Delete(_mcdfDeleteTarget);
                    bool forgotten = _configService.Current.LibraryCharacters.Remove("file:" + _mcdfDeleteTarget);
                    forgotten |= _configService.Current.LibraryNames.Remove("file:" + _mcdfDeleteTarget);
                    if (forgotten) _configService.Save();
                    _localMcdfScanTime = DateTime.MinValue;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to delete local MCDF file at {FilePath}", _mcdfDeleteTarget);
                }
                break;

            case McdfDeleteKind.LocalFolder:
                try
                {
                    var folderPath = Path.Combine(_configService.Current.McdfLocalFolder, _mcdfDeleteTarget);
                    if (Directory.Exists(folderPath))
                    {
                        Directory.Delete(folderPath, true);
                        ForgetFilesUnder(folderPath);
                        _localMcdfScanTime = DateTime.MinValue;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to delete MCDF folder {Folder}", _mcdfDeleteTarget);
                }
                break;
        }
    }
}
