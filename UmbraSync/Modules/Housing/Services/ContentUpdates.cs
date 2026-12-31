using System.Security.Cryptography;
using System.Text.Json;

namespace UmbraSync.Modules.Housing.Services;

public enum ContentUpdateKind
{
    Decor,
    CatalogDecor,
    Scene,
}

public sealed record ContentUpdate(ContentUpdateKind Kind, Guid ShareId, string Name, long EditedAt)
{
    public string Source { get; init; } = string.Empty;
    public string Owner { get; init; } = string.Empty;
    public bool IsDelegated { get; init; }
    public bool IsOutdated { get; init; }
    public string Problem { get; init; } = string.Empty;
    public Func<Task>? PublishAnyway { get; init; }

    public bool IsSameContent(ContentUpdate other) => Kind == other.Kind && ShareId == other.ShareId;
}

public sealed class ContentUpdateQueue(long calm)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<(ContentUpdateKind, Guid), long> _answered = [];
    private readonly HashSet<(ContentUpdateKind, Guid)> _untilEditorCloses = [];
    private ContentUpdate? _shown;

    public ContentUpdate? FindCurrent(IReadOnlyCollection<ContentUpdate> pending, bool isStagehandEditorOpen, bool isNpcEditorOpen, long now)
    {
        lock (_lock)
        {
            if (!isStagehandEditorOpen && !isNpcEditorOpen) _untilEditorCloses.Clear();
            var waiting = pending.Where(u => !_answered.TryGetValue(KeyOf(u), out long answered) || u.EditedAt > answered).ToList();
            _shown = (_shown is { } shown ? waiting.Find(shown.IsSameContent) : null)
                ?? (isNpcEditorOpen ? null : waiting.Where(u => now - u.EditedAt >= calm && !_untilEditorCloses.Contains(KeyOf(u))).MinBy(u => u.EditedAt));
            return _shown;
        }
    }

    public void Answer(ContentUpdate update)
    {
        lock (_lock)
        {
            _answered[KeyOf(update)] = update.EditedAt;
            _untilEditorCloses.Add(KeyOf(update));
            if (_shown?.IsSameContent(update) == true) _shown = null;
        }
    }

    private static (ContentUpdateKind, Guid) KeyOf(ContentUpdate update) => (update.Kind, update.ShareId);
}

public sealed class SceneEdits
{
    private readonly Dictionary<string, string> _published = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _seen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _editedAt = new(StringComparer.Ordinal);

    public long? EditedAt(string sceneId) => _editedAt.TryGetValue(sceneId, out long at) ? at : null;

    public void Check(HousingNpcScenario scene, long now)
    {
        if (string.IsNullOrEmpty(scene.LinkedShareId))
        {
            Forget(scene.Id);
            scene.EditedSincePublish = false;
            return;
        }

        string current = FingerprintOf(scene);
        if (!_published.TryGetValue(scene.Id, out string? published) && !scene.EditedSincePublish) published = _published[scene.Id] = current;
        bool isEdited = !string.Equals(published, current, StringComparison.Ordinal);
        bool hasChanged = _seen.TryGetValue(scene.Id, out string? seen) && !string.Equals(seen, current, StringComparison.Ordinal);
        if (!isEdited) _editedAt.Remove(scene.Id);
        else if (hasChanged || !scene.EditedSincePublish) _editedAt[scene.Id] = now;
        _seen[scene.Id] = current;
        scene.EditedSincePublish = isEdited;
    }

    public void MarkPublished(HousingNpcScenario scene, string fingerprint) => _published[scene.Id] = fingerprint;

    public void Forget(string sceneId)
    {
        _published.Remove(sceneId);
        _seen.Remove(sceneId);
        _editedAt.Remove(sceneId);
    }

    public static string FingerprintOf(HousingNpcScenario scene) => FingerprintOf(scene.Title, scene.Entries);

    public static string FingerprintOf(string title, List<HousingNpcEntry> entries)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Title = title, Entries = entries })));

    public static string ContentOf(IEnumerable<HousingNpcEntry> entries)
    {
        HousingNpcEntry[] all = [.. entries];
        byte[] content = JsonSerializer.SerializeToUtf8Bytes(all.Select(e => new
        {
            e.DisplayName, e.Appearance, e.LiveData, e.X, e.Y, e.Z, e.Rotation, e.FacePlayer, e.PoseKey, e.Actions, e.Looping, e.LoopDelay,
        }));
        if (Array.Exists(all, e => e.IsOff)) content = [.. content, .. JsonSerializer.SerializeToUtf8Bytes(all.Select(e => e.IsOff))];
        return Convert.ToHexString(SHA256.HashData(content));
    }
}
