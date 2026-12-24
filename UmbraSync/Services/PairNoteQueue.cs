using System.Runtime.InteropServices;

namespace UmbraSync.Services;

public enum PairNameKind
{
    Note,
    Roleplay,
    Character,
}

public sealed record PairName(PairNameKind Kind, string Text);

[StructLayout(LayoutKind.Auto)]
public readonly record struct PairNames(string? Note, string? Roleplay, string? Character, bool MayImprove);

public sealed record PairNotePrompt(string Uid, string? Character, IReadOnlyList<PairName> Names)
{
    public string Proposed => Names.Count > 0 ? Names[0].Text : string.Empty;

    public static PairNotePrompt From(string uid, PairNames names)
    {
        var known = new List<PairName>();
        Add(PairNameKind.Note, names.Note);
        Add(PairNameKind.Roleplay, names.Roleplay);
        Add(PairNameKind.Character, names.Character);
        return new PairNotePrompt(uid, names.Character, known);

        void Add(PairNameKind kind, string? text)
        {
            text = text?.Trim();
            if (!string.IsNullOrEmpty(text) && !known.Exists(name => string.Equals(name.Text, text, StringComparison.CurrentCultureIgnoreCase)))
                known.Add(new PairName(kind, text));
        }
    }
}

public sealed class PairNoteQueue
{
    private const long PauseMs = 500;
    private const long PatienceMs = 2500;
    private const long ReturnWindowMs = 15_000;

    private readonly List<(string Uid, long AddedAtMs)> _waiting = [];
    private PairNotePrompt? _current;
    private long _resumeAtMs;
    private long _waitFromMs;
    private long _namelessUntilMs;
    private long? _missingSinceMs;

    public void Add(string uid, long nowMs)
    {
        if (!string.Equals(_current?.Uid, uid, StringComparison.Ordinal) && !_waiting.Exists(entry => string.Equals(entry.Uid, uid, StringComparison.Ordinal)))
            _waiting.Add((uid, nowMs));
    }

    public PairNotePrompt? FindCurrent(Func<string, bool> isPaired, Func<string, PairNames> namesOf, bool isBlocked, bool isEdited, long nowMs)
    {
        if (isBlocked)
        {
            _waitFromMs = nowMs;
            return _current;
        }

        if (_current is { } current)
        {
            if (isPaired(current.Uid)) _missingSinceMs = null;
            else if (!isEdited || nowMs - (_missingSinceMs ??= nowMs) >= ReturnWindowMs) Leave(nowMs);
        }
        if (_current != null)
        {
            if (!isEdited) CompleteNameless(namesOf, nowMs);
            return _current;
        }

        _waiting.RemoveAll(entry => !isPaired(entry.Uid));
        if (_waiting.Count == 0 || nowMs < _resumeAtMs) return null;

        var (uid, addedAtMs) = _waiting[0];
        long waitedMs = nowMs - Math.Max(addedAtMs, _waitFromMs);
        var names = namesOf(uid);
        if (waitedMs < PauseMs || names.MayImprove && waitedMs < PatienceMs) return null;

        _waiting.RemoveAt(0);
        _current = PairNotePrompt.From(uid, names);
        _namelessUntilMs = nowMs;
        return _current;
    }

    public void Leave(long nowMs)
    {
        if (_current == null) return;
        _current = null;
        _missingSinceMs = null;
        _resumeAtMs = nowMs + PauseMs;
        _waitFromMs = nowMs;
    }

    public void Clear(long nowMs)
    {
        _waiting.Clear();
        Leave(nowMs);
    }

    private void CompleteNameless(Func<string, PairNames> namesOf, long nowMs)
    {
        if (_current is not { Names.Count: 0 } nameless) return;

        var names = namesOf(nameless.Uid);
        var named = PairNotePrompt.From(nameless.Uid, names);
        if (named.Names.Count == 0) _namelessUntilMs = nowMs;
        else if (!names.MayImprove || nowMs - _namelessUntilMs >= PatienceMs) _current = named;
    }
}
