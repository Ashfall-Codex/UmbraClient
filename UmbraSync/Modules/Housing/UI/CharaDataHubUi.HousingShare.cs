using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.Localization;

namespace UmbraSync.UI;

public sealed partial class CharaDataHubUi
{
    private readonly PolledUiValue<LocationInfo> _housingLocationPoll;
    private readonly Dictionary<string, string> _pairPickerSearch = new(StringComparer.Ordinal);
    private void DrawPairPicker(string id, string currentValue, IReadOnlyCollection<string> alreadyChosen, Action<string> onPick)
    {
        ImGui.SetNextItemWidth(MathF.Min(280f * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X));
        var previewLabel = string.IsNullOrEmpty(currentValue)
            ? Loc.Get("HousingScenario.SelectPair")
            : FormatPairLabel(currentValue);

        using var combo = UiSharedService.Combo("##" + id, previewLabel, ImGuiComboFlags.HeightLarge);
        if (!combo) return;

        var search = _pairPickerSearch.TryGetValue(id, out var stored) ? stored : string.Empty;
        ImGui.SetNextItemWidth(-1f);
        if (ImGui.InputTextWithHint("##" + id + "Search", Loc.Get("HousingScenario.Editors.Search"), ref search, 64))
            _pairPickerSearch[id] = search;
        ImGui.Separator();

        var matches = _pairManager.DirectPairs
            .Where(p => MatchesPairSearch(p, search))
            .OrderBy(p => p.GetNoteOrName() ?? p.UserData.AliasOrUID, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (matches.Count == 0)
        {
            ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("HousingScenario.Editors.NoMatch"));
        }

        foreach (var pair in matches)
        {
            var uid = pair.UserData.UID;
            bool already = alreadyChosen.Any(e => string.Equals(e, uid, StringComparison.OrdinalIgnoreCase));

            using (ImRaii.Disabled(already))
            {
                var label = already
                    ? $"{FormatPairLabel(uid)}  ({Loc.Get("HousingScenario.Editors.AlreadyAllowed")})"
                    : FormatPairLabel(uid);
                if (ImGui.Selectable(label + "##" + id + uid, string.Equals(uid, currentValue, StringComparison.OrdinalIgnoreCase)))
                {
                    onPick(uid);
                    _pairPickerSearch[id] = string.Empty;
                }
            }
        }

        string typed = search.Trim();
        bool IsTyped(string? value) => string.Equals(value, typed, StringComparison.OrdinalIgnoreCase);
        if (!matches.Exists(p => IsTyped(p.UserData.UID) || IsTyped(p.UserData.Alias) || IsTyped(p.GetNote()) || IsTyped(p.PlayerName)))
            DrawTypedPickerEntry(id, NormalizeUidCandidate(search), alreadyChosen, onPick);
    }

    /// <summary>Recherche sur tout ce par quoi on désigne une paire : UID, alias, note, nom en jeu.</summary>
    private static bool MatchesPairSearch(PlayerData.Pairs.Pair pair, string search)
    {
        if (string.IsNullOrWhiteSpace(search)) return true;

        var needle = search.Trim();
        bool Contains(string? value) =>
            !string.IsNullOrEmpty(value) && value.Contains(needle, StringComparison.OrdinalIgnoreCase);

        return Contains(pair.UserData.UID)
            || Contains(pair.UserData.Alias)
            || Contains(pair.GetNote())
            || Contains(pair.PlayerName);
    }

    private void DrawTypedPickerEntry(string id, string typed, IReadOnlyCollection<string> alreadyChosen, Action<string> onPick)
    {
        if (string.IsNullOrWhiteSpace(typed) || alreadyChosen.Contains(typed, StringComparer.OrdinalIgnoreCase)) return;
        if (!ImGui.Selectable(Loc.Get("Places.Ui.Audience.AddTyped", typed) + "##" + id + "Typed")) return;
        onPick(typed);
        _pairPickerSearch[id] = string.Empty;
    }

    private void DrawSyncshellPicker(string id, List<string> chosen)
    {
        ImGui.SetNextItemWidth(MathF.Min(280f * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X));
        using var combo = UiSharedService.Combo("##" + id, Loc.Get("Stages.Access.PickSyncshell"), ImGuiComboFlags.HeightLarge);
        if (!combo) return;

        string search = _pairPickerSearch.TryGetValue(id, out string? stored) ? stored : string.Empty;
        ImGui.SetNextItemWidth(-1f);
        if (ImGui.InputTextWithHint("##" + id + "Search", Loc.Get("HousingScenario.SyncshellHint"), ref search, 64))
            _pairPickerSearch[id] = search;
        ImGui.Separator();

        var matches = _pairManager.Groups.Values
            .Select(g => (g.GID, Label: FormatSyncshellLabel(g.GID)))
            .Where(g => string.IsNullOrWhiteSpace(search) || g.GID.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase)
                || g.Label.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderBy(g => g.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var (gid, label) in matches)
        {
            using (ImRaii.Disabled(chosen.Contains(gid, StringComparer.OrdinalIgnoreCase)))
            {
                if (ImGui.Selectable(label + "##" + gid)) AddUnique(chosen, gid);
            }
        }
        string typed = search.Trim();
        if (!matches.Exists(g => string.Equals(g.GID, typed, StringComparison.OrdinalIgnoreCase) || string.Equals(g.Label, typed, StringComparison.OrdinalIgnoreCase)))
            DrawTypedPickerEntry(id, NormalizeSyncshellCandidate(search), chosen, gid => AddUnique(chosen, gid));
    }
}
