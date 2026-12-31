using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Numerics;
using System.Runtime.InteropServices;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.Localization;
using UmbraSync.Modules.Housing.Services;
using UmbraSync.UI;
using UmbraSync.UI.Components;

namespace UmbraSync.Modules.Housing.UI;

public sealed partial class HousingNpcSceneEditorUi
{
    private const string DesignPopupId = "##glamourerDesigns";
    private const string ArrPopupId = "##arrScenarios";
    private const float MenuRowHeight = 24f;
    private const float MenuLabelOffset = 34f;
    private const float MenuTailGap = 18f;
    private const float MenuTitleWidth = 240f;
    private const float ChoicesWidth = 360f;

    private IReadOnlyList<(string Path, string Title)>? _arrList;
    private bool _arrPopupRequested;
    private List<(Guid Id, string Name)>? _glamourerDesigns;
    private string _glamourerFilter = string.Empty;
    private bool _loadingDesigns;
    private bool _designPopupRequested;
    private (SceneEdit Edit, string ReplacedEntryId) _designTarget;

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct MenuItem(FontAwesomeIcon Icon, string Label, Action? Run)
    {
        public string? Blocked { get; init; }
        public string? Tooltip { get; init; }
        public string? Tail { get; init; }
        public bool NeedsCtrl { get; init; }
        public bool IsDestructive { get; init; }
        public bool StartsGroup { get; init; }
    }

    private static MenuItem Caption(string text, string? tooltip = null, bool startsGroup = false)
        => new(FontAwesomeIcon.None, text, null) { Tooltip = tooltip, StartsGroup = startsGroup };

    private static string? TailOf(MenuItem item) => item.Tail ?? (item.NeedsCtrl ? "Ctrl" : null);

    private static void DrawMenu(string id, Func<List<MenuItem>> build)
    {
        if (!ImGui.IsPopupOpen(id)) return;

        var items = build();
        float scale = ImGuiHelpers.GlobalScale;
        using var style = PopupMenu.PushStyle();
        float width = MathF.Ceiling(MathF.Max(220f * scale, items.Max(MeasureItem)) + ImGui.GetStyle().WindowPadding.X * 2f) + 1f;
        ImGui.SetNextWindowSizeConstraints(new Vector2(width, 0f), new Vector2(float.MaxValue, ImGui.GetMainViewport().Size.Y * 0.6f));
        using var popup = ImRaii.Popup(id);
        if (popup) DrawMenuItems(items);
    }

    private static float MeasureItem(MenuItem item)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float label = ImGui.CalcTextSize(item.Label).X;
        if (item.Run == null) return label;
        return MathF.Min(label, MenuTitleWidth * scale) + (MenuLabelOffset + 8f) * scale
            + (TailOf(item) is { } tail ? ImGui.CalcTextSize(tail).X + MenuTailGap * scale : 0f);
    }

    private static void DrawMenuItems(List<MenuItem> items)
    {
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.StartsGroup && i > 0) PopupMenu.Divider();
            if (item.Run == null)
            {
                UiSharedService.ColorText(item.Label, ImGuiColors.DalamudGrey);
                if (item.Tooltip != null) UiSharedService.AttachToolTip(item.Tooltip);
                continue;
            }
            if (DrawMenuRow(item, "item" + i)) item.Run();
        }
    }

    private static bool DrawMenuRow(MenuItem item, string id)
    {
        float scale = ImGuiHelpers.GlobalScale;
        bool canClick = item.Blocked == null && (!item.NeedsCtrl || UiSharedService.CtrlPressed());
        Vector4? color = item.IsDestructive ? UiSharedService.ThemeDestructive : null;
        string? tail = TailOf(item);
        float tailWidth = tail == null ? 0f : ImGui.CalcTextSize(tail).X;
        float labelWidth = ImGui.GetContentRegionAvail().X - (MenuLabelOffset + 8f) * scale - (tail == null ? 0f : tailWidth + MenuTailGap * scale);
        string label = UiSharedService.TruncateToWidth(item.Label, labelWidth);

        bool clicked;
        using (ImRaii.Disabled(!canClick))
        {
            clicked = PopupMenu.Row(item.Icon, label, id, color, color) && canClick;
            if (tail != null)
            {
                var min = ImGui.GetItemRectMin();
                var max = ImGui.GetItemRectMax();
                ImGui.GetWindowDrawList().AddText(new Vector2(max.X - tailWidth - 8f * scale, MathF.Round((min.Y + max.Y - ImGui.GetTextLineHeight()) / 2f)),
                    ImGui.GetColorU32(ImGuiColors.DalamudGrey), tail);
            }
        }

        string? tooltip = item.Blocked ?? item.Tooltip;
        if (!string.Equals(label, item.Label, StringComparison.Ordinal)) tooltip = tooltip == null ? item.Label : item.Label + "\n" + tooltip;
        if (tooltip != null) UiSharedService.AttachToolTip(tooltip);
        return clicked;
    }

    private static void DrawChoices(string id, List<MenuItem> items)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float available = ImGui.GetContentRegionAvail().X;
        float width = MathF.Min(ChoicesWidth * scale, available);
        ImGuiHelpers.ScaledDummy(12f);

        using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(8f, 8f) * scale);
        using var spacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(8f, 2f) * scale);
        using var background = ImRaii.PushColor(ImGuiCol.ChildBg, UiSharedService.ThemeListCard);
        float height = items.Sum(item => (item.Run == null ? ImGui.GetTextLineHeight() : MenuRowHeight * scale) + 2f * scale + (item.StartsGroup ? 10f * scale : 0f)) + 18f * scale;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (available - width) / 2f);
        using var child = ImRaii.Child(id, new Vector2(width, height), true);
        if (child) DrawMenuItems(items);
    }

    private List<MenuItem> AppearanceChoices(SceneEdit edit, string replacedEntryId = "")
    {
        string sceneId = edit.Scene.Id;
        bool isAdding = replacedEntryId.Length == 0;
        string? blocked = isAdding ? edit.AddBlocked : null;
        return
        [
            new(FontAwesomeIcon.Magic, Loc.Get("HousingNpc.Editor.Source.SelfMods"), () => TakeOwnLook(true))
            {
                Blocked = blocked,
                Tooltip = Loc.Get(isAdding ? "HousingNpc.Editor.CaptureSelfLiveTip" : "HousingNpc.Editor.ReplaceFromSelfLiveTip"),
            },
            new(FontAwesomeIcon.User, Loc.Get("HousingNpc.Editor.Source.Self"), () => TakeOwnLook(false))
            {
                Blocked = blocked,
                Tooltip = Loc.Get(isAdding ? "HousingNpc.Editor.CaptureSelfTip" : "HousingNpc.Editor.ReplaceFromSelfTip"),
            },
            new(FontAwesomeIcon.Vest, Loc.Get("HousingNpc.Editor.Source.Design"), () => RequestGlamourerDesigns(edit, replacedEntryId))
            {
                Blocked = blocked,
                Tooltip = Loc.Get(isAdding ? "HousingNpc.Editor.CaptureGlamourerTip" : "HousingNpc.Editor.ReplaceFromDesignTip"),
            },
            new(FontAwesomeIcon.FileImport, Loc.Get("HousingNpc.Editor.Source.Chara"), PickCharaFile)
            {
                Blocked = blocked,
                Tooltip = Loc.Get(isAdding ? "HousingNpc.Editor.ImportCharaTip" : "HousingNpc.Editor.ReplaceFromCharaTip"),
            },
        ];

        void TakeOwnLook(bool includeMods)
        {
            if (!isAdding) _ = RunSafeAsync(() => _service.ReplaceEntryAppearanceFromSelfAsync(sceneId, replacedEntryId, includeMods));
            else if (includeMods) AddNpc(edit, () => _service.AddFromSelfLiveAsync(sceneId, string.Empty));
            else AddNpc(edit, () => _service.AddFromSelfAsync(sceneId, string.Empty));
        }

        void PickCharaFile()
            => _uiShared.FileDialogManager.OpenFileDialog(Loc.Get("HousingNpc.Editor.ImportPickFile"), ".chara", (success, paths) =>
            {
                if (!success || paths.FirstOrDefault() is not { } path) return;
                if (isAdding) AddNpc(edit, () => _service.AddFromCharaFileAsync(sceneId, path));
                else _ = RunSafeAsync(() => _service.ReplaceEntryAppearanceFromCharaFileAsync(sceneId, replacedEntryId, path));
            }, 1);
    }

    private List<MenuItem> SceneChoices(List<HousingNpcScenario> scenes, LocationInfo location)
    {
        List<MenuItem> items = [];
        if (scenes.Count > 0) items.Add(Caption(Loc.Get("HousingNpc.Editor.Scenes.Here")));
        foreach (var scene in scenes)
        {
            bool isDelegated = IsDelegated(scene);
            var icon = isDelegated ? FontAwesomeIcon.UserEdit : FontAwesomeIcon.TheaterMasks;
            if (string.Equals(scene.Id, _selectedSceneId, StringComparison.Ordinal)) icon = FontAwesomeIcon.Check;
            string sceneId = scene.Id;
            items.Add(new MenuItem(icon, scene.Title, () => _selectedSceneId = sceneId)
            {
                Tail = scene.Enabled ? CountOf(scene) : Loc.Get("HousingNpc.Editor.Scenes.Off"),
                Tooltip = isDelegated ? Loc.Get("HousingNpc.Editor.DelegatedBadgeTip") : null,
            });
        }

        AddDelegatedChoices(items);
        if (location.HouseId != 0) AddOrphanChoices(items);

        string? blocked = GroundBlockedReason(null);
        items.Add(new MenuItem(FontAwesomeIcon.Plus, Loc.Get("HousingNpc.Editor.NewScene"),
            () => _ = RunSafeAsync(() => CreateSceneAsync(Loc.Get("HousingNpc.Editor.NewScene")))) { Blocked = blocked, StartsGroup = true });
        items.Add(new MenuItem(FontAwesomeIcon.FileImport, Loc.Get("HousingNpc.Editor.ImportArr"), RequestArrScenarios)
        {
            Blocked = blocked,
            Tooltip = Loc.Get("HousingNpc.Editor.ImportArrTip"),
        });
        return items;
    }

    private static string CountOf(HousingNpcScenario scene)
        => Loc.Get(scene.Entries.Count == 1 ? "DecorNpc.Count.One" : "DecorNpc.Count.Many", scene.Entries.Count);

    private void AddDelegatedChoices(List<MenuItem> items)
    {
        bool isFirst = true;
        foreach (var share in _scenarioManager.GetEditableSharesHere())
        {
            if (_service.FindEditingCopyHere(share.Id) != null) continue;
            if (isFirst) items.Add(Caption(Loc.Get("HousingNpc.Editor.Scenes.Delegated"), Loc.Get("HousingNpc.Editor.DelegatedHeader"), startsGroup: true));
            isFirst = false;

            string owner = string.IsNullOrEmpty(share.OwnerAlias) ? share.OwnerUid : share.OwnerAlias;
            items.Add(new MenuItem(FontAwesomeIcon.UserEdit, string.IsNullOrWhiteSpace(share.Description) ? owner : $"{share.Description} · {owner}",
                () => _ = RunSafeAsync(() => _scenarioManager.EditSharedSceneAsync(share.Id)))
            {
                Tail = Loc.Get("HousingNpc.Editor.Scenes.ToRetrieve"),
                Tooltip = Loc.Get("HousingNpc.Editor.DelegatedImportTip", owner),
                Blocked = BusyReason,
            });
        }
    }

    private void AddOrphanChoices(List<MenuItem> items)
    {
        var orphans = _service.OrphanScenes().FindAll(s => s.HouseId != 0);
        if (orphans.Count == 0) return;

        items.Add(Caption(Loc.Get("HousingNpc.Editor.Scenes.Elsewhere"), Loc.Get("HousingNpc.Editor.OrphanHelp"), startsGroup: true));
        foreach (var scene in orphans)
        {
            var (tail, tip) = _service.IsLayoutCompatible(scene) switch
            {
                true => ((string?)null, "HousingNpc.Editor.OrphanMoveTipSameLayout"),
                false => (Loc.Get("HousingNpc.Editor.OrphanLayoutWarn"), "HousingNpc.Editor.OrphanMoveTipOtherLayout"),
                null => (Loc.Get("HousingNpc.Editor.OrphanLayoutUnknown"), "HousingNpc.Editor.OrphanMoveTipUnknownLayout"),
            };
            string? origin = scene.PlaceId is { } placeId ? _places.Find(placeId)?.Name : null;
            if (string.IsNullOrWhiteSpace(origin)) origin = PlaceKey.From(scene) is { } key ? _places.DescribeKey(key) : null;
            List<string> tooltip = [Loc.Get(tip)];
            if (!string.IsNullOrWhiteSpace(origin)) tooltip.Insert(0, Loc.Get("Places.Ui.Npc.Move.From", origin));
            if (CanPublishFromHere(scene)) tooltip.Add(Loc.Get("Places.Ui.Npc.Move.Published"));
            string sceneId = scene.Id;
            items.Add(new MenuItem(FontAwesomeIcon.PeopleCarry, Loc.Get("HousingNpc.Editor.OrphanMoveHere") + " · " + scene.Title, () => _ = RunSafeAsync(() => MoveSceneHereAsync(sceneId)))
            {
                Tail = tail,
                Tooltip = string.Join("\n", tooltip),
                NeedsCtrl = true,
            });
        }
    }

    private List<MenuItem> HousingActions(List<HousingNpcScenario> scenes, HousingNpcScenario? scene, string? placementBlocked)
    {
        List<MenuItem> items = [];
        if (scene != null)
        {
            items.Add(new MenuItem(FontAwesomeIcon.Pen, Loc.Get("HousingNpc.Editor.Rename"), () => BeginRename(scene))
            {
                Blocked = IsNameLocked(scene) ? Loc.Get("HousingScenario.Session.NameLocked") : null,
            });
            if (CanPublishFromHere(scene) && _scenarioManager.SessionOf(scene) == null)
            {
                var publish = PublishButton(scene, PublishBlockedReason(scene, placementBlocked));
                items.Add(new MenuItem(publish.Icon, publish.Label, publish.Run) { Blocked = publish.Blocked, Tooltip = publish.Tooltip });
                if (JoinButton(scene) is { } join)
                    items.Add(new MenuItem(join.Icon, join.Label, join.Run) { Blocked = join.Blocked, Tooltip = join.Tooltip });
                items.Add(new MenuItem(FontAwesomeIcon.Download, Loc.Get("Places.Ui.CoEdit.RetrieveOnline"), () => RetrieveOnline(scene))
                {
                    Blocked = BusyReason,
                    Tooltip = RetrieveTip(scene),
                    NeedsCtrl = true,
                });
            }
        }
        items.Add(new MenuItem(FontAwesomeIcon.Sync, Loc.Get("HousingNpc.Editor.Refresh"), ShowScenes) { Tooltip = Loc.Get("HousingNpc.Editor.RefreshTip") });

        var (total, shared) = _service.SpawnedCounts;
        int enabled = scenes.Count(s => s.Enabled);
        string shown = shared > 0 ? Loc.Get("HousingNpc.Editor.Shown.WithShared", total, shared) : Loc.Get("HousingNpc.Editor.Shown", total);
        items.Add(Caption(shown, Loc.Get(total == 0 ? "HousingNpc.Editor.NoneSpawnedTip" : "HousingNpc.Editor.SpawnedSummaryTip"), startsGroup: true));
        items.Add(new MenuItem(FontAwesomeIcon.EyeSlash, Loc.Get("HousingNpc.Editor.DespawnVisible"), () => _ = RunSafeAsync(_service.DespawnVisibleAsync))
        {
            Blocked = total == 0 ? Loc.Get("HousingNpc.Editor.NoneSpawned") : null,
            Tooltip = Loc.Get("HousingNpc.Editor.DespawnVisibleTip"),
        });
        if (enabled > 0)
        {
            items.Add(new MenuItem(FontAwesomeIcon.PowerOff, Loc.Get("HousingNpc.Editor.DisableAllScenes"), () => _ = RunSafeAsync(() => _service.SetAllScenesEnabledAsync(false)))
            {
                Tooltip = Loc.Get("HousingNpc.Editor.DisableAllScenesTip", enabled)
                    + (scenes.Exists(s => s.Enabled && s.LinkedShareIsDelegated && CanPublishFromHere(s)) ? "\n" + Loc.Get("HousingNpc.Editor.DisableAllScenesTip.Delegated") : string.Empty),
            });
        }

        if (scene != null)
        {
            items.Add(new MenuItem(FontAwesomeIcon.Trash, Loc.Get("HousingNpc.Editor.DeleteScene"), () => _ = RunSafeAsync(() => _service.RemoveSceneAsync(scene.Id)))
            {
                Tooltip = Loc.Get(DeleteSceneTip(scene)),
                NeedsCtrl = true,
                IsDestructive = true,
                StartsGroup = true,
            });
        }
        return items;
    }

    private string DeleteSceneTip(HousingNpcScenario scene)
    {
        if (!CanPublishFromHere(scene)) return "HousingNpc.Editor.DeleteSceneTip";
        return scene.LinkedShareIsDelegated ? "HousingNpc.Editor.DeleteSceneTip.Delegated" : "HousingNpc.Editor.DeleteSceneTip.Published";
    }

    private List<MenuItem> DecorActions(HousingNpcScenario? scene, string? placementBlocked) =>
    [
        new(FontAwesomeIcon.Sync, Loc.Get("DecorNpc.Editor.RefreshPreview"), () =>
        {
            if (scene == null) return;
            _editedDecors.Remove(scene.Id);
            _ = RunInBackgroundAsync(() => _service.RefreshPreviewAsync(scene.Id));
        })
        {
            Blocked = placementBlocked ?? (scene == null ? Loc.Get("DecorNpc.Editor.Unavailable") : null),
        },
    ];

    private void DrawPickers()
    {
        if (_designPopupRequested)
        {
            _designPopupRequested = false;
            ImGui.OpenPopup(DesignPopupId);
        }
        if (_arrPopupRequested)
        {
            _arrPopupRequested = false;
            ImGui.OpenPopup(ArrPopupId);
        }
        DrawGlamourerDesignPopup();
        DrawMenu(ArrPopupId, ArrChoices);
    }

    private void RequestArrScenarios()
    {
        _arrList = _service.ListArrScenarios();
        _arrPopupRequested = true;
    }

    private List<MenuItem> ArrChoices()
    {
        List<MenuItem> items = [Caption(Loc.Get("HousingNpc.Editor.ImportArrPick"))];
        if (_arrList is not { Count: > 0 }) items.Add(Caption(Loc.Get("HousingNpc.Editor.ImportArrEmpty")));
        else items.AddRange(_arrList.Select(scenario => new MenuItem(FontAwesomeIcon.FileAlt, scenario.Title, () => _ = RunSafeAsync(() => ImportArrSceneAsync(scenario.Path)))));

        items.Add(new MenuItem(FontAwesomeIcon.FolderOpen, Loc.Get("HousingNpc.Editor.ImportArrBrowse"), () =>
            _uiShared.FileDialogManager.OpenFileDialog(Loc.Get("HousingNpc.Editor.ImportArrPickFile"), ".json", (success, paths) =>
            {
                if (success && paths.FirstOrDefault() is { } path) _ = RunSafeAsync(() => ImportArrSceneAsync(path));
            }, 1)) { StartsGroup = true });
        return items;
    }

    private void RequestGlamourerDesigns(SceneEdit edit, string replacedEntryId)
    {
        _designTarget = (edit, replacedEntryId);
        _glamourerFilter = string.Empty;
        _loadingDesigns = true;
        _glamourerDesigns = null;
        _ = RunSafeAsync(LoadGlamourerDesignsAsync);
        _designPopupRequested = true;
    }

    private async Task LoadGlamourerDesignsAsync()
    {
        try
        {
            _glamourerDesigns = await _service.GetGlamourerDesignsAsync().ConfigureAwait(false);
        }
        finally
        {
            _loadingDesigns = false;
        }
    }

    private void DrawGlamourerDesignPopup()
    {
        if (!ImGui.IsPopupOpen(DesignPopupId)) return;

        float scale = ImGuiHelpers.GlobalScale;
        using var style = PopupMenu.PushStyle(300f);
        using var popup = ImRaii.Popup(DesignPopupId);
        if (!popup) return;

        UiSharedService.ColorText(Loc.Get("HousingNpc.Editor.CaptureGlamourerPick"), ImGuiColors.DalamudGrey);
        ImGui.SetNextItemWidth(280f * scale);
        if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
        ImGui.InputTextWithHint("##glamourerFilter", Loc.Get("HousingNpc.Editor.Filter"), ref _glamourerFilter, 64);

        if (_loadingDesigns)
        {
            UiSharedService.ColorText(Loc.Get("HousingNpc.Editor.CaptureGlamourerLoading"), ImGuiColors.DalamudGrey);
            return;
        }
        if (_glamourerDesigns is not { Count: > 0 } designs)
        {
            UiSharedService.ColorText(Loc.Get("HousingNpc.Editor.CaptureGlamourerEmpty"), ImGuiColors.DalamudGrey);
            return;
        }

        (Guid Id, string Name)? picked = null;
        using (var child = ImRaii.Child("##glamourerList", new Vector2(280f, 320f) * scale, false))
        {
            if (child)
            {
                foreach (var design in designs)
                {
                    if (_glamourerFilter.Length > 0 && !design.Name.Contains(_glamourerFilter, StringComparison.OrdinalIgnoreCase)) continue;
                    if (ImGui.Selectable(design.Name + "##" + design.Id)) picked = design;
                }
            }
        }
        if (picked is not { } chosen) return;

        var (edit, replacedEntryId) = _designTarget;
        string sceneId = edit.Scene.Id;
        if (replacedEntryId.Length == 0) AddNpc(edit, () => _service.AddFromGlamourerDesignAsync(sceneId, chosen.Id, chosen.Name));
        else _ = RunSafeAsync(() => _service.ReplaceEntryAppearanceFromDesignAsync(sceneId, replacedEntryId, chosen.Id, chosen.Name));
        ImGui.CloseCurrentPopup();
    }
}
