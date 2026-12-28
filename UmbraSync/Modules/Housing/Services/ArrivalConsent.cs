using System.Numerics;

namespace UmbraSync.Modules.Housing.Services;

public sealed class ArrivalConsent(Func<long> clock, Func<(long Start, long End)>? lastLoading = null)
{
    public const long QuietMs = 30 * 60 * 1000;

    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, DateTime> _shares = [];
    private readonly Dictionary<string, HashSet<Guid>> _packs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _automaticPacks = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> _automaticShares = [];
    private readonly HashSet<Guid> _chosenByHand = [];
    private readonly Dictionary<Guid, long> _reached = [];
    private readonly Dictionary<Guid, long> _calledHere = [];
    private readonly Dictionary<Guid, long> _declined = [];
    private readonly List<Refusal> _refusals = [];
    private readonly Dictionary<int, List<(Guid Id, DateTime ModifiedUtc)>> _decors = [];
    private readonly Dictionary<Guid, PlaceKey> _stagePlaces = [];
    private readonly Dictionary<Guid, HousingVisitScope> _loads = [];

    private sealed record Refusal(string PackKey, long Since, IReadOnlyList<Vector3>? From, HashSet<Guid> Exempt);

    public event Action<Guid>? Declined;

    public bool IsAccepted(Guid shareId, DateTime modifiedUtc)
    {
        lock (_lock) return _shares.TryGetValue(shareId, out var accepted) && accepted == modifiedUtc;
    }

    public bool IsReached(Guid shareId)
    {
        var loading = LastLoading;
        lock (_lock) return IsSince(_reached, shareId, loading.End) || IsSince(_calledHere, shareId, loading.Start);
    }

    public bool Reach(Guid shareId)
    {
        var loading = LastLoading;
        lock (_lock)
        {
            bool isNew = !IsSince(_reached, shareId, loading.End);
            _reached[shareId] = clock();
            return isNew;
        }
    }

    public void ForgetReached()
    {
        lock (_lock) _reached.Clear();
    }

    public bool WasAccepted(Guid shareId)
    {
        lock (_lock) return _shares.ContainsKey(shareId);
    }

    public bool HasAcceptedPack(string packKey)
    {
        lock (_lock) return _packs.ContainsKey(packKey);
    }

    public bool IsQuiet(Guid shareId)
    {
        lock (_lock) return _declined.TryGetValue(shareId, out long since) && clock() - since < QuietMs;
    }

    public bool IsDeclinedSince(Guid shareId, long since)
    {
        lock (_lock) return _declined.TryGetValue(shareId, out long declinedAt) && declinedAt >= since;
    }

    public bool IsPackQuiet(VisitPack pack, Guid shareId, Func<IReadOnlyList<Vector3>, bool> isReachedFrom)
    {
        var keys = pack.GetConsentKeys();
        List<Refusal> refusals;
        lock (_lock) refusals = _refusals.FindAll(r => clock() - r.Since < QuietMs && keys.Contains(r.PackKey) && !r.Exempt.Contains(shareId));
        return refusals.Exists(r => r.From == null || isReachedFrom(r.From));
    }

    public void DeclinePack(IEnumerable<string> packKeys, IReadOnlyList<Vector3>? from, IEnumerable<Guid> kept)
    {
        List<string> keys = [.. packKeys.Distinct(StringComparer.Ordinal)];
        HashSet<Guid> exempt = [.. kept];
        lock (_lock)
        {
            long now = clock();
            exempt.UnionWith(_shares.Keys);
            _refusals.RemoveAll(r => now - r.Since >= QuietMs);
            _refusals.AddRange(keys.Select(key => new Refusal(key, now, from, exempt)));
        }
    }

    public void Accept(Guid shareId, DateTime modifiedUtc)
    {
        lock (_lock) AcceptShare(shareId, modifiedUtc);
    }

    public void AcceptStage(PlaceKey place, Guid shareId, DateTime modifiedUtc, bool keepOthers = false)
    {
        lock (_lock)
        {
            if (!keepOthers) ForgetStagesAt(place, shareId);
            AcceptShare(shareId, modifiedUtc);
            _stagePlaces[shareId] = place;
        }
    }

    public void ReleaseStagesAt(PlaceKey place, Guid keep)
    {
        lock (_lock) ForgetStagesAt(place, keep);
    }

    public void AcceptPack(VisitPack pack, IEnumerable<VisitShare> shares, bool automatic = false)
    {
        string packKey = pack.ConsentKey;
        var keys = pack.GetConsentKeys();
        List<VisitShare> accepted = [.. shares];
        lock (_lock)
        {
            if (!_packs.TryGetValue(packKey, out var known))
            {
                _packs[packKey] = known = [];
                if (automatic) _automaticPacks.Add(packKey);
            }
            if (!automatic) _automaticPacks.Remove(packKey);
            if (!automatic) _refusals.RemoveAll(r => keys.Contains(r.PackKey));
            bool isProvisional = _automaticPacks.Contains(packKey);
            foreach (var share in accepted)
            {
                known.Add(share.Id);
                AcceptShare(share.Id, share.ModifiedUtc);
                if (isProvisional && !_chosenByHand.Contains(share.Id)) _automaticShares.Add(share.Id);
                else _automaticShares.Remove(share.Id);
            }
        }
    }

    public void ForgetAutomatic()
    {
        lock (_lock)
        {
            foreach (var shareId in _automaticShares)
            {
                _shares.Remove(shareId);
                _stagePlaces.Remove(shareId);
            }
            foreach (string key in _automaticPacks) _packs.Remove(key);
            _automaticShares.Clear();
            _automaticPacks.Clear();
        }
    }

    public bool IsDecorAccepted(int territory, Guid decorId, DateTime modifiedUtc)
    {
        lock (_lock) return _decors.TryGetValue(territory, out var accepted) && accepted.Contains((decorId, modifiedUtc));
    }

    public Guid? AcceptedDecorAt(int territory) => AcceptedDecorsAt(territory) is { Count: > 0 } accepted ? accepted[^1] : null;

    public IReadOnlyList<Guid> AcceptedDecorsAt(int territory)
    {
        lock (_lock) return _decors.TryGetValue(territory, out var accepted) ? [.. accepted.Select(d => d.Id)] : [];
    }

    public void AcceptDecor(int territory, Guid decorId, DateTime modifiedUtc, bool keepOthers = false)
    {
        lock (_lock)
        {
            if (!keepOthers || !_decors.TryGetValue(territory, out var accepted)) _decors[territory] = accepted = [];
            accepted.RemoveAll(d => d.Id == decorId);
            accepted.Add((decorId, modifiedUtc));
            _declined.Remove(decorId);
        }
    }

    public void ForgetDecorAt(int territory)
    {
        lock (_lock) _decors.Remove(territory);
    }

    public void ForgetDecorAt(int territory, Guid decorId)
    {
        lock (_lock) _decors.GetValueOrDefault(territory)?.RemoveAll(d => d.Id == decorId);
    }

    public bool IsChosenByHand(Guid shareId)
    {
        lock (_lock) return _chosenByHand.Contains(shareId);
    }

    public void ChooseByHand(Guid shareId)
    {
        lock (_lock)
        {
            _chosenByHand.Add(shareId);
            _calledHere[shareId] = clock();
            _automaticShares.Remove(shareId);
            _declined.Remove(shareId);
        }
    }

    public void CallHere(IEnumerable<Guid> shareIds)
    {
        lock (_lock)
        {
            foreach (var shareId in shareIds) _calledHere[shareId] = clock();
        }
    }

    public void Decline(Guid shareId, bool keepPack = false)
    {
        lock (_lock)
        {
            Forget(shareId, keepPack);
            _declined[shareId] = clock();
        }
        Declined?.Invoke(shareId);
    }

    public CancellationTokenSource LinkLoad(Guid shareId, CancellationToken visit)
    {
        lock (_lock)
        {
            if (!_loads.TryGetValue(shareId, out var load)) _loads[shareId] = load = new HousingVisitScope();
            return CancellationTokenSource.CreateLinkedTokenSource(visit, load.Token);
        }
    }

    public void Release(Guid shareId)
    {
        lock (_lock) Forget(shareId, keepPack: true);
    }

    public void EndSilence(Guid shareId)
    {
        lock (_lock) _declined.Remove(shareId);
    }

    private (long Start, long End) LastLoading => lastLoading?.Invoke() ?? default;

    private static bool IsSince(Dictionary<Guid, long> marks, Guid shareId, long tick) => marks.TryGetValue(shareId, out long at) && at >= tick;

    private void ForgetStagesAt(PlaceKey place, Guid keep)
    {
        foreach (var shareId in _stagePlaces.Where(s => s.Value == place && s.Key != keep).Select(s => s.Key).ToList()) Forget(shareId, keepPack: true);
    }

    private void Forget(Guid shareId, bool keepPack)
    {
        if (_loads.Remove(shareId, out var load)) load.Cancel();
        _stagePlaces.Remove(shareId);
        _shares.Remove(shareId);
        _automaticShares.Remove(shareId);
        _chosenByHand.Remove(shareId);
        _calledHere.Remove(shareId);
        foreach (var accepted in _decors.Values) accepted.RemoveAll(d => d.Id == shareId);
        foreach (var (key, known) in _packs.Where(p => p.Value.Contains(shareId)).ToList())
        {
            known.Remove(shareId);
            if (keepPack && known.Count > 0) continue;
            _packs.Remove(key);
            _automaticPacks.Remove(key);
        }
    }

    private void AcceptShare(Guid shareId, DateTime modifiedUtc)
    {
        _shares[shareId] = modifiedUtc;
        foreach (var refusal in _refusals) refusal.Exempt.Add(shareId);
        _declined.Remove(shareId);
    }
}
