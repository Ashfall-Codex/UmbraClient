using UmbraSync.MareConfiguration;

namespace UmbraSync.Services.Notification;

public sealed class ReceivedShareLedger(NotificationsConfigService configService)
{
    private const int MaxPerScope = 1000;
    private readonly Lock _lock = new();

    public IReadOnlyList<Guid> TakeNew(string scope, IReadOnlyList<Guid> present, IReadOnlySet<Guid> justSent)
    {
        using (_lock.EnterScope())
        {
            var announced = configService.Current.AnnouncedShares;
            bool isKnown = announced.TryGetValue(scope, out var known);
            known ??= [];
            var fresh = present.Except(known).ToList();
            if (isKnown && fresh.Count == 0) return [];

            configService.Current.AnnouncedShares = new Dictionary<string, List<Guid>>(announced, StringComparer.Ordinal)
            {
                [scope] = known.Except(present).Concat(present).TakeLast(MaxPerScope).ToList(),
            };
            configService.Save();
            return isKnown ? fresh : fresh.Where(justSent.Contains).ToList();
        }
    }

    public IReadOnlyDictionary<string, List<Guid>> GetAll()
    {
        using (_lock.EnterScope())
        {
            return new Dictionary<string, List<Guid>>(configService.Current.AnnouncedShares, StringComparer.Ordinal);
        }
    }

    public void Reset()
    {
        using (_lock.EnterScope())
        {
            if (configService.Current.AnnouncedShares.Count == 0) return;
            configService.Current.AnnouncedShares = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
            configService.Save();
        }
    }
}
