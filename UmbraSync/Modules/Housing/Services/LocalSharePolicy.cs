using UmbraSync.API.Dto.CharaData;
using UmbraSync.Services;

namespace UmbraSync.Modules.Housing.Services;

public static class LocalSharePolicy
{
    public static T? Select<T>(IEnumerable<T> enabled, T? chosen, Func<T, bool> isAccepted, Func<T, DateTime> createdUtc)
        where T : class
        => chosen != null && isAccepted(chosen) ? chosen : enabled.Where(isAccepted).MaxBy(createdUtc);

    public static bool ReplacesShared(IEnumerable<HousingNpcScenario> shown, Guid shareId)
        => shown.Any(s => s.LinkedShareIsDelegated && Guid.TryParseExact(s.LinkedShareId, "N", out Guid linked) && linked == shareId);

    public static bool IsEditingCopy(HousingNpcScenario scene, Guid shareId, string scope)
        => scene.LinkedShareIsDelegated && (scene.LinkedShareScope == null || string.Equals(scene.LinkedShareScope, scope, StringComparison.Ordinal))
            && PlaceImportPolicy.LinkedShareOf(scene) == shareId;

    public static bool IsForAccount(HousingNpcScenario scene, string scope)
        => !scene.LinkedShareIsDelegated || scene.LinkedShareScope == null || scope.Length == 0 || string.Equals(scene.LinkedShareScope, scope, StringComparison.Ordinal);

    public static List<HousingNpcScenario> ShownHere(IEnumerable<HousingNpcScenario> here, string scope)
    {
        var shown = here.Where(s => s.Enabled && !s.HiddenByPlace && IsForAccount(s, scope)).ToList();
        if (scope.Length == 0)
        {
            var owned = shown.Where(s => !s.LinkedShareIsDelegated && s.LinkedShareId.Length > 0).Select(s => s.LinkedShareId).ToHashSet(StringComparer.Ordinal);
            shown.RemoveAll(s => s is { LinkedShareIsDelegated: true, LinkedShareScope: not null } && owned.Contains(s.LinkedShareId));
        }
        HashSet<string> copied = new(StringComparer.Ordinal);
        shown.RemoveAll(s => s.LinkedShareIsDelegated && s.LinkedShareId.Length > 0 && !copied.Add(s.LinkedShareId));
        shown.RemoveAll(s => !s.LinkedShareIsDelegated && copied.Contains(s.LinkedShareId));
        return shown;
    }

    public static bool IsOwnScene(HousingNpcScenario scene) => !scene.LinkedShareIsDelegated || scene.LinkedShareId.Length == 0;

    public static List<HousingNpcScenario> OwnTurnedOn(IEnumerable<HousingNpcScenario> here, string? exceptSceneId = null, bool includeHidden = false)
        => [.. here.Where(s => s is { Enabled: true, Entries.Count: > 0 } && (includeHidden || !s.HiddenByPlace) && IsOwnScene(s) && !string.Equals(s.Id, exceptSceneId, StringComparison.Ordinal))];

    public static T? OwnToShow<T>(IEnumerable<T> own, Func<T, Guid> id, Func<T, DateTime> createdUtc, IEnumerable<HousingNpcScenario> scenes, IEnumerable<HousingNpcScenario> here)
        where T : class
    {
        if (own.MaxBy(createdUtc) is not { } latest || OwnTurnedOn(here).Count > 0) return null;
        return scenes.Any(s => !s.LinkedShareIsDelegated && PlaceImportPolicy.LinkedShareOf(s) == id(latest)) ? null : latest;
    }

    public static bool NeedsBackup(HousingNpcScenario scene, IEnumerable<HousingNpcEntry> online)
    {
        if (scene.Entries.Count == 0) return false;
        string current = SceneEdits.ContentOf(scene.Entries);
        return !string.Equals(current, scene.OnlineFingerprint, StringComparison.Ordinal) && !string.Equals(current, SceneEdits.ContentOf(online), StringComparison.Ordinal);
    }

    public static bool IsRevoked(HousingNpcScenario copy, IReadOnlySet<string> stillGranted, string scope)
        => string.Equals(copy.LinkedShareScope, scope, StringComparison.Ordinal) && !stillGranted.Contains(copy.LinkedShareId);

    public static LocationInfo? PublishAddress(LocationInfo location)
        => OutdoorAreas.IsOutdoor(location) ? OutdoorAreas.Normalize(location) : location;

    public static bool CanHoldFurniture(LocationInfo location)
        => !OutdoorAreas.IsOutdoor(location) || OutdoorAreas.IsResidential(location);
}
