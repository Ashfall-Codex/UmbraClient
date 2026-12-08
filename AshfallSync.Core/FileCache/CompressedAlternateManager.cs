using System.Collections.Concurrent;
using System.Globalization;

namespace UmbraSync.FileCache;

// Mapping hash_source -> hash_bc7 appris via getFileSizes, rechargé depuis l'index du cache au démarrage.
// Permet à PairHandler de rediriger vers l'alternate sans re-questionner le serveur à chaque apply.
// - alternate connu OU "n'aura jamais d'alternate" -> revérifié après 7 jours (le serveur peut changer d'avis)
// - en attente (ni l'un ni l'autre) -> re-check après 2 min
public sealed class CompressedAlternateManager
{
    private readonly record struct Entry(string? AlternateHash, DateTimeOffset NextCheck, bool Never);
    private const double PendingRecheckMinutes = 2;
    private const int KnownStatusLifetimeDays = 7;
    private const char IndexSeparator = ':';

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _sourceByAlternate = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _time;
    private string? _fileServer;

    public CompressedAlternateManager() : this(TimeProvider.System)
    {
    }

    public CompressedAlternateManager(TimeProvider time)
    {
        _time = time;
    }

    public void UseFileServer(string? address)
    {
        if (string.IsNullOrEmpty(address)) return;

        string? previous = Interlocked.Exchange(ref _fileServer, address);
        if (previous == null || string.Equals(previous, address, StringComparison.Ordinal)) return;

        _entries.Clear();
        _sourceByAlternate.Clear();
    }

    public void SetCompressedAlternate(string sourceHash, string? alternateHash, bool neverWillHaveAlternate)
    {
        var now = _time.GetUtcNow();
        if (alternateHash != null)
        {
            Store(sourceHash, alternateHash, now.AddDays(KnownStatusLifetimeDays));
            return;
        }

        if (_sourceByAlternate.ContainsKey(sourceHash))
        {
            _entries[sourceHash] = new Entry(null, DateTimeOffset.MaxValue, Never: true);
            return;
        }

        ForgetAlternateOf(sourceHash);
        _entries[sourceHash] = neverWillHaveAlternate
            ? new Entry(null, now.AddDays(KnownStatusLifetimeDays), Never: true)
            : new Entry(null, now.AddMinutes(PendingRecheckMinutes), Never: false);
    }

    public bool TryGetCachedCompressedAlternate(string sourceHash, out string? alternateHash)
    {
        if (_entries.TryGetValue(sourceHash, out var e) && _time.GetUtcNow() < e.NextCheck)
        {
            alternateHash = e.AlternateHash;
            return true;
        }
        alternateHash = null;
        return false;
    }

    public string DescribeForIndex(string hash)
    {
        var now = _time.GetUtcNow();
        if (_sourceByAlternate.TryGetValue(hash, out var sourceHash))
        {
            if (!_entries.TryGetValue(sourceHash, out var source) || source.NextCheck <= now
                || !string.Equals(source.AlternateHash, hash, StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            return ToDay(source.NextCheck).ToString(CultureInfo.InvariantCulture) + IndexSeparator + sourceHash;
        }

        if (_entries.TryGetValue(hash, out var e) && e.Never && e.NextCheck > now && e.NextCheck != DateTimeOffset.MaxValue)
            return ToDay(e.NextCheck).ToString(CultureInfo.InvariantCulture);

        return string.Empty;
    }

    public void RestoreFromIndex(string hash, string? value)
    {
        if (string.IsNullOrEmpty(hash) || string.IsNullOrEmpty(value)) return;

        int separator = value.IndexOf(IndexSeparator, StringComparison.Ordinal);
        ReadOnlySpan<char> dayPart = separator < 0 ? value.AsSpan() : value.AsSpan(0, separator);
        if (!int.TryParse(dayPart, NumberStyles.None, CultureInfo.InvariantCulture, out int day)) return;

        var now = _time.GetUtcNow();
        long maxDay = ToDay(now) + KnownStatusLifetimeDays;
        if (day > maxDay) return;

        var nextCheck = DateTimeOffset.UnixEpoch.AddDays(day);
        if (nextCheck <= now) return;

        if (separator < 0)
        {
            _entries.TryAdd(hash, new Entry(null, nextCheck, Never: true));
            return;
        }

        string sourceHash = value[(separator + 1)..];
        if (!LooksLikeHash(sourceHash) || string.Equals(sourceHash, hash, StringComparison.OrdinalIgnoreCase)) return;

        Store(sourceHash, hash, nextCheck);
    }

    private void Store(string sourceHash, string alternateHash, DateTimeOffset nextCheck)
    {
        ForgetAlternateOf(sourceHash, keep: alternateHash);
        _entries[sourceHash] = new Entry(alternateHash, nextCheck, Never: false);
        _sourceByAlternate[alternateHash] = sourceHash;
        _entries[alternateHash] = new Entry(null, DateTimeOffset.MaxValue, Never: true);
    }

    private void ForgetAlternateOf(string sourceHash, string? keep = null)
    {
        if (!_entries.TryGetValue(sourceHash, out var previous) || previous.AlternateHash == null) return;
        if (string.Equals(previous.AlternateHash, keep, StringComparison.OrdinalIgnoreCase)) return;

        if (_sourceByAlternate.TryGetValue(previous.AlternateHash, out var owner)
            && string.Equals(owner, sourceHash, StringComparison.OrdinalIgnoreCase))
        {
            _sourceByAlternate.TryRemove(previous.AlternateHash, out _);
            _entries.TryRemove(previous.AlternateHash, out _);
        }
    }

    private static long ToDay(DateTimeOffset value) => value.ToUnixTimeSeconds() / 86400;

    private static bool LooksLikeHash(string value)
    {
        if (value.Length is not (40 or 64)) return false;
        foreach (char c in value)
        {
            if (!char.IsAsciiHexDigit(c)) return false;
        }

        return true;
    }
}
