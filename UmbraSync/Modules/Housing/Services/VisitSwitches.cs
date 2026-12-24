using System.Security.Cryptography;
using System.Text;

namespace UmbraSync.Modules.Housing.Services;

public enum VisitSwitch
{
    Furniture,
    Npc,
    Decor,
    DecorNpc,
}

public sealed class VisitSwitches(Func<IReadOnlyDictionary<string, Guid>> read, Action<Dictionary<string, Guid>> write)
{
    private const int KeyBytes = 16;

    private readonly Lock _lock = new();

    public event Action? Changed;

    public static VisitSwitch Of(PlaceElement element) => element switch
    {
        PlaceElement.Furniture => VisitSwitch.Furniture,
        PlaceElement.Npc => VisitSwitch.Npc,
        _ => VisitSwitch.Decor,
    };

    public static IReadOnlyList<string> KeysOf(PlaceKey address, string ownerUid, Guid? placeId, Guid shareId)
        => [VisitShare.ConsentKeyOf(address, ownerUid, placeId), KeyOf(address, shareId)];

    public bool IsOff(VisitPack pack, VisitSwitch which) => IsOff(KeysOf(pack, which), which);

    public bool IsOff(IEnumerable<string> keys, VisitSwitch which) => Find(keys, which).Contains(Guid.Empty);

    public VisitShare? PreferredIn(VisitPack pack, PlaceElement element)
    {
        var which = Of(element);
        var chosen = Find(KeysOf(pack, which), which);
        return pack.Shares.FirstOrDefault(s => s.Element == element && chosen.Contains(s.Id)) ?? pack.Latest(element);
    }

    public void TurnOff(VisitPack pack, params IEnumerable<VisitSwitch> switches)
    {
        foreach (var which in switches) Change(KeysOf(pack, which), which, Guid.Empty);
    }

    public void TurnOn(VisitPack pack, params IEnumerable<VisitSwitch> switches)
    {
        foreach (var which in switches) TurnOn(KeysOf(pack, which), which);
    }

    public void TurnOn(IEnumerable<string> keys, VisitSwitch which) => Change(keys, which, null);

    public void Choose(VisitPack pack, VisitShare share)
    {
        var which = Of(share.Element);
        Change(KeysOf(pack, which), which, pack.Listed(share.Element).Count > 1 ? share.Id : null);
    }

    private static HashSet<string> KeysOf(VisitPack pack, VisitSwitch which)
    {
        if (pack.Shares.Count == 0) return [];
        var element = which switch
        {
            VisitSwitch.Furniture => PlaceElement.Furniture,
            VisitSwitch.Npc => PlaceElement.Npc,
            _ => PlaceElement.Decor,
        };
        var shares = pack.Listed(element);
        return [pack.ConsentKey, .. shares.Select(s => s.ConsentKey), .. shares.Select(s => KeyOf(s.Address, s.Id))];
    }

    private static string KeyOf(PlaceKey address, Guid shareId) => address + "|" + shareId.ToString("N");

    private HashSet<Guid> Find(IEnumerable<string> keys, VisitSwitch which)
    {
        var known = read();
        HashSet<Guid> found = [];
        if (known.Count == 0) return found;
        foreach (string key in keys)
        {
            if (known.TryGetValue(Conceal(key, which), out var value)) found.Add(value);
        }
        return found;
    }

    private void Change(IEnumerable<string> keys, VisitSwitch which, Guid? value)
    {
        bool isChanged = false;
        lock (_lock)
        {
            var known = new Dictionary<string, Guid>(read(), StringComparer.Ordinal);
            foreach (string key in keys.Select(k => Conceal(k, which)))
            {
                if (value is not { } wanted) isChanged |= known.Remove(key);
                else if (!known.TryGetValue(key, out var current) || current != wanted)
                {
                    known[key] = wanted;
                    isChanged = true;
                }
            }
            if (isChanged) write(known);
        }
        if (isChanged) Changed?.Invoke();
    }

    private static string Conceal(string key, VisitSwitch which)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key + "|" + which)).AsSpan(0, KeyBytes));
}
