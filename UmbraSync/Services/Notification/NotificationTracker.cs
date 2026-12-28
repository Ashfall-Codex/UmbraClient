using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using UmbraSync.API.Dto.Establishment;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.Services.Mediator;

namespace UmbraSync.Services.Notification;

public enum NotificationCategory
{
    AutoDetect,
    Syncshell,
    McdfShare,
    Connection,
    PluginIntegration,
    Performance,
    UserStatus,
    Profile,
    System,
    Establishment,
    Place,
}

public enum NotificationKind
{
    Event,
    State,
    Request,
}

public sealed record NotificationEntry(NotificationCategory Category, string Id, string Title, string? Description, DateTime CreatedAt)
{
    public const string AffiliationRequestPrefix = "affiliation-request-";
    public const string EditedInCatalogPrefix = "edited-catalog-";
    public const string ConnectionLostId = "connection-lost";
    public const string AuthFailedId = "auth-refresh-failed";
    public const string ClientIncompatibleId = "client-incompatible";
    public const string ClientOutdatedId = "client-outdated";
    public const string PenumbraInactiveId = "penumbra-inactive";
    public const string GlamourerInactiveId = "glamourer-inactive";
    public const string ProfileSaveFailedId = "profile-save-failed";
    public const string SlotLeavingId = "slot-leaving";

    public static readonly IReadOnlyList<string> ConnectionStateIds = [ConnectionLostId, AuthFailedId, ClientIncompatibleId];

    public NotificationKind Kind { get; init; } = NotificationKind.Event;
    public string Scope { get; init; } = string.Empty;
    public Guid? Target { get; init; }
    public int Count { get; init; } = 1;
    public bool IsRepeatable { get; init; }
    public bool IsRead { get; init; }
    public bool NeedsAttention => !IsRead || Kind == NotificationKind.Request;

    public static string MissingPluginId(string pluginName) => $"missing-plugin-{pluginName}";

    public static string TemporarySyncshellExpiringId(string gid) => $"temp-syncshell-expiring-{gid}";

    public static NotificationEntry AutoDetect(string uid, string displayName)
    {
        var title = string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.AutoDetect.RequestTitle"), displayName);
        var desc = string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.AutoDetect.RequestBody"), displayName, uid);
        return new(NotificationCategory.AutoDetect, uid, title, desc, DateTime.UtcNow) { Kind = NotificationKind.Request };
    }

    public NotificationEntry AsExpiredPairRequest(string label)
        => this with { Kind = NotificationKind.Event, Title = label, Description = Loc.Get("Notification.AutoDetect.Expired") };

    public static string AffiliationRequestIdOf(Guid affiliationId) => AffiliationRequestPrefix + affiliationId.ToString("D", CultureInfo.InvariantCulture);

    public static NotificationEntry EstablishmentAffiliationRequested(EstablishmentAffiliationDto dto)
    {
        var rpName = $"{dto.RpFirstName} {dto.RpLastName}".Trim();
        var who = string.IsNullOrEmpty(rpName) ? dto.CharacterName : rpName;
        var body = string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.Establishment.AffiliationRequested.Body"), who);
        if (!string.IsNullOrWhiteSpace(dto.Message))
            body += "\n« " + dto.Message.Trim() + " »";
        return new(NotificationCategory.Establishment, AffiliationRequestIdOf(dto.Id),
            string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.Establishment.AffiliationRequested.Title"), dto.EstablishmentName),
            body, DateTime.UtcNow)
        {
            Kind = NotificationKind.Request,
            Target = dto.EstablishmentId,
        };
    }

    public static NotificationEntry EstablishmentAffiliationResponded(EstablishmentAffiliationDto dto)
    {
        var accepted = dto.Status == EstablishmentAffiliationStatus.Accepted;
        var key = accepted ? "Notification.Establishment.AffiliationAccepted" : "Notification.Establishment.AffiliationRefused";
        return new(NotificationCategory.Establishment, "affiliation-response-" + dto.Id.ToString("D", CultureInfo.InvariantCulture),
            string.Format(CultureInfo.CurrentCulture, Loc.Get(key + ".Title"), dto.EstablishmentName),
            string.Format(CultureInfo.CurrentCulture, Loc.Get(key + ".Body"), dto.CharacterName),
            DateTime.UtcNow)
        {
            Target = dto.EstablishmentId,
        };
    }

    public static NotificationEntry ContentEdited(Guid shareId, bool isInCatalog, string title, string description)
        => State(NotificationCategory.Place, (isInCatalog ? EditedInCatalogPrefix : "edited-") + shareId.ToString("N", CultureInfo.InvariantCulture), title, description);

    public static NotificationEntry SyncshellNotPublic(string gid, string aliasOrGid)
        => new(NotificationCategory.Syncshell, gid,
            string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.Syncshell.NotPublic.Title"), aliasOrGid),
            Loc.Get("Notification.Syncshell.NotPublic.Body"), DateTime.UtcNow);

    public static NotificationEntry McdfShareReceived(string scope, Guid shareId, string? description, string owner)
        => new(NotificationCategory.McdfShare, $"received-{shareId:D}", ShareName(description), ShareOwner(owner), DateTime.UtcNow)
        {
            Scope = scope,
            Target = shareId,
        };

    public NotificationEntry WithShare(string? description, string owner)
        => this with { Title = ShareName(description), Description = ShareOwner(owner) };

    private static string ShareName(string? description)
        => string.IsNullOrWhiteSpace(description) ? Loc.Get("Notification.McdfShare.Unnamed") : description.Trim();

    private static string ShareOwner(string owner)
        => string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.McdfShare.Received.Body"), owner);

    // Performance Category
    public static NotificationEntry PlayerAutoBlockedTriangles(string uid, string aliasOrUid, long triUsage, long threshold)
        => new(NotificationCategory.Performance, $"autoblock-tri-{uid}",
            string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.Performance.AutoBlockTriangles.Title"), aliasOrUid),
            string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.Performance.AutoBlockTriangles.Body"), triUsage, threshold),
            DateTime.UtcNow);

    public static NotificationEntry PlayerAutoBlockedVRAM(string uid, string aliasOrUid, string vramUsage, long thresholdMiB)
        => new(NotificationCategory.Performance, $"autoblock-vram-{uid}",
            string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.Performance.AutoBlockVRAM.Title"), aliasOrUid),
            string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.Performance.AutoBlockVRAM.Body"), vramUsage, thresholdMiB),
            DateTime.UtcNow);

    // PluginIntegration Category
    public static NotificationEntry PenumbraInactive()
        => State(NotificationCategory.PluginIntegration, PenumbraInactiveId,
            Loc.Get("Notification.PluginIntegration.PenumbraInactive.Title"),
            Loc.Get("Notification.PluginIntegration.PenumbraInactive.Body"));

    public static NotificationEntry GlamourerInactive(string? description = null)
        => State(NotificationCategory.PluginIntegration, GlamourerInactiveId,
            Loc.Get("Notification.PluginIntegration.GlamourerInactive.Title"),
            description ?? Loc.Get("Notification.PluginIntegration.GlamourerInactive.Body"));

    public static NotificationEntry MissingPlugin(string pluginName)
        => State(NotificationCategory.PluginIntegration, MissingPluginId(pluginName),
            string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.PluginIntegration.MissingPlugin.Title"), pluginName),
            Loc.Get("Notification.PluginIntegration.MissingPlugin.Body"));

    // Connection Category
    public static NotificationEntry ConnectionLost()
        => State(NotificationCategory.Connection, ConnectionLostId,
            Loc.Get("Notification.Connection.Lost.Title"),
            Loc.Get("Notification.Connection.Lost.Body"));

    public static NotificationEntry AuthTokenRefreshFailed()
        => State(NotificationCategory.Connection, AuthFailedId,
            Loc.Get("Notification.Connection.AuthFailed.Title"),
            Loc.Get("Notification.Connection.AuthFailed.Body"));

    public static NotificationEntry ClientIncompatible(string currentVersion, string requiredVersion)
        => State(NotificationCategory.Connection, ClientIncompatibleId,
            Loc.Get("Notification.System.ClientIncompatible.Title"),
            string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.System.ClientIncompatible.Body"), currentVersion, requiredVersion));

    // System Category
    public static NotificationEntry ClientOutdated(string currentVersion, string latestVersion)
        => State(NotificationCategory.System, ClientOutdatedId,
            Loc.Get("Notification.System.ClientOutdated.Title"),
            string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.System.ClientOutdated.Body"), currentVersion, latestVersion));

    public static NotificationEntry ServerMessageError(string serverName, string message)
        => ServerMessage("server-error", string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.System.ServerError.Title"), serverName), message);

    public static NotificationEntry ServerMessageWarning(string serverName, string message)
        => ServerMessage("server-warning", string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.System.ServerWarning.Title"), serverName), message);

    private static NotificationEntry ServerMessage(string prefix, string title, string message)
        => new(NotificationCategory.System, $"{prefix}-{Fingerprint(title + "\n" + message)}", title, message, DateTime.UtcNow) { IsRepeatable = true };

    private static string Fingerprint(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 8);

    // Profile Category
    public static NotificationEntry ProfileSaveFailed()
        => State(NotificationCategory.Profile, ProfileSaveFailedId,
            Loc.Get("Notification.Profile.SaveFailed.Title"),
            Loc.Get("Notification.Profile.SaveFailed.Body"));

    // UserStatus Category
    public static NotificationEntry SyncshellJoinFailed(string syncshellName)
        => new(NotificationCategory.UserStatus, $"syncshell-join-failed-{syncshellName}",
            Loc.Get("Notification.UserStatus.SyncshellJoinFailed.Title"),
            string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.UserStatus.SyncshellJoinFailed.Body"), syncshellName),
            DateTime.UtcNow);

    public static NotificationEntry AcceptPairRequestFailed(string uid, string label)
        => new(NotificationCategory.UserStatus, $"accept-failed-{uid}",
            Loc.Get("Notification.UserStatus.AcceptFailed.Title"),
            string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.UserStatus.AcceptFailed.Body"), label),
            DateTime.UtcNow);

    public static NotificationEntry NearbyRequestFailed(string reason)
        => new(NotificationCategory.UserStatus, "nearby-request-failed",
            Loc.Get("Notification.UserStatus.NearbyRequestFailed.Title"),
            reason,
            DateTime.UtcNow);

    public static NotificationEntry SlotLeaving(string syncshellName, DateTime leavesAt)
        => State(NotificationCategory.UserStatus, SlotLeavingId,
            Loc.Get("Notification.UserStatus.SlotLeaving.Title"),
            string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.UserStatus.SlotLeaving.Body"), syncshellName, leavesAt.ToString("t", Loc.CurrentCulture)));

    public static NotificationEntry TemporarySyncshellExpiring(string gid, string syncshellName, string expiresAtLocal)
        => State(NotificationCategory.Syncshell, TemporarySyncshellExpiringId(gid),
            Loc.Get("Notification.Syncshell.TempExpiring.Title"),
            string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.Syncshell.TempExpiring.Body"), syncshellName, expiresAtLocal));

    public static NotificationEntry TemporarySyncshellExpired(string gid, string syncshellName)
        => new(NotificationCategory.Syncshell, gid,
            Loc.Get("Notification.Syncshell.TempExpired.Title"),
            string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.Syncshell.TempExpired.Body"), syncshellName), DateTime.UtcNow);

    private static NotificationEntry State(NotificationCategory category, string id, string title, string description)
        => new(category, id, title, description, DateTime.UtcNow) { Kind = NotificationKind.State };
}

public sealed class NotificationTracker
{
    private const int MaxStored = 100;
    private static readonly TimeSpan MaxStoredAge = TimeSpan.FromDays(30);

    private readonly MareMediator _mediator;
    private readonly NotificationsConfigService _configService;
    private readonly Dictionary<(NotificationCategory Category, string Id), NotificationEntry> _entries = new();
    private readonly Lock _lock = new();
    private string _scope = string.Empty;

    [Flags]
    private enum Change
    {
        None = 0,
        Shown = 1,
        Stored = 2,
    }

    public NotificationTracker(MareMediator mediator, NotificationsConfigService configService)
    {
        _mediator = mediator;
        _configService = configService;
        LoadPersisted();
        PublishState();
    }

    public void OnConnected(string scope)
    {
        Commit(() =>
        {
            var change = string.Equals(_scope, scope, StringComparison.Ordinal) ? Change.None : Change.Shown;
            _scope = scope;
            return change | RemoveConnectionStates_NoLock();
        });
    }

    public void OnConnecting() => Commit(RemoveConnectionStates_NoLock);

    public void Upsert(NotificationEntry entry) => Upsert([entry]);

    public void Upsert(IEnumerable<NotificationEntry> entries)
    {
        Commit(() =>
        {
            var change = Change.None;
            foreach (var entry in entries)
            {
                var added = entry;
                if (added.Kind != NotificationKind.State && added.Scope.Length == 0) added = added with { Scope = _scope };
                if (added.IsRepeatable && _entries.TryGetValue(KeyOf(added), out var previous)) added = added with { Count = previous.Count + 1 };
                _entries[KeyOf(added)] = added;
                change |= ChangeOf(added);
            }
            return change;
        });
    }

    public void Update(Func<NotificationEntry, NotificationEntry?> update)
    {
        Commit(() =>
        {
            var change = Change.None;
            foreach (var entry in _entries.Values.ToList())
            {
                var updated = update(entry);
                if (updated == entry) continue;
                _entries.Remove(KeyOf(entry));
                if (updated != null) _entries[KeyOf(updated)] = updated;
                change |= ChangeOf(entry);
            }
            return change;
        });
    }

    public void ExpirePairRequest(string uid, string label) => Update(entry =>
    {
        if (entry.Category != NotificationCategory.AutoDetect || !string.Equals(entry.Id, uid, StringComparison.Ordinal)) return entry;
        return entry.IsRead ? null : entry.AsExpiredPairRequest(label);
    });

    public void Remove(NotificationCategory category, string id)
        => Commit(() => Remove_NoLock((category, id)));

    public void Remove(IReadOnlyCollection<NotificationEntry> entries)
        => Commit(() => entries.Aggregate(Change.None, (change, entry) => change | Remove_NoLock(KeyOf(entry))));

    public void Reset()
        => Commit(() =>
        {
            _entries.Clear();
            return Change.Shown | Change.Stored;
        });

    public void MarkAllRead() => Update(entry => IsVisible(entry) && !entry.IsRead ? entry with { IsRead = true } : entry);

    public IReadOnlyList<NotificationEntry> GetEntries()
    {
        using (_lock.EnterScope())
        {
            return _entries.Values.Where(IsVisible).OrderByDescending(e => e.CreatedAt).ToList();
        }
    }

    public IReadOnlyList<NotificationEntry> GetAllEntries()
    {
        using (_lock.EnterScope())
        {
            return _entries.Values.OrderBy(e => e.CreatedAt).ToList();
        }
    }

    public int UnreadCount
    {
        get
        {
            using (_lock.EnterScope())
            {
                return _entries.Values.Count(e => IsVisible(e) && e.NeedsAttention);
            }
        }
    }

    private void Commit(Func<Change> mutate)
    {
        Change change;
        using (_lock.EnterScope())
        {
            change = mutate();
            if (change == Change.None) return;
            TrimIfNecessary_NoLock();
            if (change.HasFlag(Change.Stored)) Persist_NoLock();
        }
        PublishState();
    }

    private static (NotificationCategory Category, string Id) KeyOf(NotificationEntry entry) => (entry.Category, entry.Id);

    private static Change ChangeOf(NotificationEntry entry) => IsStored(entry) ? Change.Shown | Change.Stored : Change.Shown;

    private bool IsVisible(NotificationEntry entry) => entry.Scope.Length == 0 || string.Equals(entry.Scope, _scope, StringComparison.Ordinal);

    private Change Remove_NoLock((NotificationCategory Category, string Id) key)
        => _entries.Remove(key, out var removed) ? ChangeOf(removed) : Change.None;

    private Change RemoveConnectionStates_NoLock()
        => NotificationEntry.ConnectionStateIds.Aggregate(Change.None, (change, id) => change | Remove_NoLock((NotificationCategory.Connection, id)));

    private void PublishState()
    {
        _mediator.Publish(new NotificationStateChanged(UnreadCount));
    }

    private void LoadPersisted()
    {
        try
        {
            var oldest = DateTime.UtcNow - MaxStoredAge;
            foreach (var stored in _configService.Current.Notifications)
            {
                if (stored.Read is not { } isRead || stored.CreatedAtUtc < oldest) continue;
                if (!Enum.TryParse<NotificationCategory>(stored.Category, out var category)) continue;
                var entry = new NotificationEntry(category, stored.Id, stored.Title, stored.Description, stored.CreatedAtUtc)
                {
                    Scope = stored.Scope ?? string.Empty,
                    Target = stored.Target,
                    Count = Math.Max(1, stored.Count),
                    IsRead = isRead,
                };
                if (IsStored(entry)) _entries[KeyOf(entry)] = entry;
            }
            TrimIfNecessary_NoLock();
        }
        catch
        {
            // ignore load errors, start empty
        }
    }

    private void Persist_NoLock()
    {
        try
        {
            _configService.Current.Notifications = _entries.Values
                .Where(IsStored)
                .OrderBy(e => e.CreatedAt)
                .Select(e => new StoredNotification
                {
                    Category = e.Category.ToString(),
                    Id = e.Id,
                    Title = e.Title,
                    Description = e.Category == NotificationCategory.McdfShare ? null : e.Description,
                    CreatedAtUtc = e.CreatedAt,
                    Scope = e.Scope,
                    Target = e.Target,
                    Count = e.Count,
                    Read = e.IsRead,
                })
                .ToList();
            _configService.Save();
        }
        catch
        {
            // ignore persistence errors
        }
    }

    private static bool IsStored(NotificationEntry entry)
        => entry.Kind == NotificationKind.Event
            && entry.Category is NotificationCategory.McdfShare or NotificationCategory.Syncshell or NotificationCategory.System;

    private void TrimIfNecessary_NoLock()
    {
        if (_entries.Count <= MaxStored) return;
        foreach (var entry in _entries.Values
            .OrderByDescending(e => e.Kind == NotificationKind.Request)
            .ThenByDescending(e => e.CreatedAt)
            .Skip(MaxStored)
            .ToList())
        {
            _entries.Remove(KeyOf(entry));
        }
    }
}
