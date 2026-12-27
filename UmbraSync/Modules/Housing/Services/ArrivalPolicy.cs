using UmbraSync.MareConfiguration.Models;

namespace UmbraSync.Modules.Housing.Services;

public sealed record ArrivalPack(VisitPack Pack, IReadOnlyList<VisitShare> Shares)
{
    public DateTime LatestUtc => Shares.Max(s => s.CreatedUtc);
}

public sealed record ArrivalPlan(IReadOnlyList<ArrivalPack> Automatic, IReadOnlyList<ArrivalPack> Ask)
{
    public static readonly ArrivalPlan Empty = new([], []);
}

public sealed record ArrivalRules(Func<string, bool> IsTrusted, ArrivalOfferMode TrustedMode, bool OffersFromOthers)
{
    public IReadOnlySet<PlaceElement> Occupied { get; init; } = new HashSet<PlaceElement>();
    public int DecorRoom { get; init; }
    public IReadOnlySet<PlaceElement> AskBefore { get; init; } = new HashSet<PlaceElement>();
    public IReadOnlySet<Guid> Refused { get; init; } = new HashSet<Guid>();
    public Func<VisitPack, PlaceElement, VisitShare?> Preferred { get; init; } = (pack, element) => pack.Latest(element);
}

public static class ArrivalPolicy
{
    public static ArrivalPlan Plan(IReadOnlyList<VisitPack> packs, ArrivalRules rules, ArrivalConsent consent, Func<VisitShare, bool> isShown)
    {
        List<ArrivalPack> automatic = [];
        List<ArrivalPack> ask = [];
        foreach (var pack in packs)
        {
            bool followed = rules.IsTrusted(pack.OwnerUid) && consent.HasAcceptedPack(pack.ConsentKey);
            var awaited = pack.Shares.Where(s => IsAwaited(pack, s)).Select(s => s.Element).ToHashSet();
            var takenElsewhere = packs.Where(other => !ReferenceEquals(other, pack))
                .SelectMany(other => other.Shares.Where(s => IsTaken(s) || (IsAwaited(other, s) && !awaited.Contains(s.Element)))).Select(s => s.Element).ToHashSet();
            bool addsDecor = rules.DecorRoom > 0 && pack.Elements.Contains(PlaceElement.Decor);
            if (rules.DecorRoom > 0) takenElsewhere.Remove(PlaceElement.Decor);
            bool isBeside = !followed && takenElsewhere.Count > 0 && awaited.Count == 0;
            if (isBeside && !addsDecor) continue;

            var waiting = Enum.GetValues<PlaceElement>().Where(e => !rules.Occupied.Contains(e) && !takenElsewhere.Contains(e) && (!isBeside || e == PlaceElement.Decor)).Select(e => PreferredOf(pack, e, rules, consent)).OfType<VisitShare>()
                .Where(s => !consent.IsQuiet(s.Id) && !rules.Refused.Contains(s.Id) && (followed ? !IsAccepted(s) : !IsTaken(s))
                    && !pack.Shares.Any(o => o.Id != s.Id && o.Element == s.Element && IsTaken(o))).ToList();
            if (waiting.Count == 0) continue;

            var free = waiting.Where(s => !rules.AskBefore.Contains(s.Element)).ToList();
            switch (ModeFor(pack, rules, consent))
            {
                case ArrivalOfferMode.Automatic when free.Count == waiting.Count || (followed && free.Count > 0):
                    automatic.Add(new ArrivalPack(pack, free));
                    break;
                case ArrivalOfferMode.Automatic or ArrivalOfferMode.Ask when !followed || rules.TrustedMode != ArrivalOfferMode.Never:
                    ask.Add(new ArrivalPack(pack, waiting));
                    break;
            }
        }
        return new ArrivalPlan(OnePerElement(automatic, rules.DecorRoom), ask);

        bool IsAccepted(VisitShare share) => consent.IsAccepted(share.Id, share.ModifiedUtc);

        bool IsTaken(VisitShare share) => isShown(share) || IsAccepted(share);

        bool IsAwaited(VisitPack pack, VisitShare share) => consent.WasAccepted(share.Id) && ModeFor(pack, rules, consent) != ArrivalOfferMode.Never;
    }

    public static ArrivalOfferMode ModeFor(VisitPack pack, ArrivalRules rules, ArrivalConsent consent)
    {
        if (!rules.IsTrusted(pack.OwnerUid)) return rules.OffersFromOthers ? ArrivalOfferMode.Ask : ArrivalOfferMode.Never;
        return consent.HasAcceptedPack(pack.ConsentKey) ? ArrivalOfferMode.Automatic : rules.TrustedMode;
    }

    private static VisitShare? PreferredOf(VisitPack pack, PlaceElement element, ArrivalRules rules, ArrivalConsent consent)
        => pack.Shares.Where(s => s.Element == element && consent.WasAccepted(s.Id)).MaxBy(s => s.CreatedUtc) ?? rules.Preferred(pack, element);

    private static List<ArrivalPack> OnePerElement(List<ArrivalPack> packs, int decorRoom)
    {
        var taken = new HashSet<PlaceElement>();
        int decors = 0;
        List<ArrivalPack> kept = [];
        foreach (var pack in packs.OrderByDescending(p => p.LatestUtc))
        {
            var shares = pack.Shares.Where(s => s.Element == PlaceElement.Decor && decorRoom > 0 ? decors++ < decorRoom : taken.Add(s.Element)).ToList();
            if (shares.Count > 0) kept.Add(pack with { Shares = shares });
        }
        return kept;
    }
}
