using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using UmbraSync.API.Dto.DecorCatalog;
using UmbraSync.API.Dto.StageShare;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.PlayerData.Pairs;
using UmbraSync.Services.Mediator;
using UmbraSync.Services.Notification;
using UmbraSync.WebAPI.SignalR;

namespace UmbraSync.Modules.Housing.Services;

public sealed class ContentUpdateService(ILogger<ContentUpdateService> logger, MareMediator mediator, ApiController apiController, UmbraConfigService configService,
    StageShareManager stages, DecorCatalogManager catalog, HousingScenarioManager scenarios, HousingNpcScenarioService npcScenes, HousingNpcScenarioStore scenes,
    PlaceManager places, PairManager pairManager, NotificationTracker notifications) : IHostedService, IMediatorSubscriber
{
    private const int CalmSeconds = 2;
    private const long CatalogReadIntervalMs = 30_000;

    private readonly ContentUpdateQueue _queue = new(CalmSeconds * Stopwatch.Frequency);
    private readonly HousingVisitScope _lifetime = new();
    private readonly Dictionary<(ContentUpdateKind Kind, Guid Id), string> _listed = [];
    private volatile IReadOnlyList<DecorCatalogEntryDto> _catalogDecors = [];
    private volatile IReadOnlySet<Guid> _foreignDecors = new HashSet<Guid>();
    private volatile ContentUpdate? _current;
    private volatile ContentUpdate? _toConfirm;
    private long _catalogReadAt;

    public MareMediator Mediator => mediator;
    public ContentUpdate? Current => _toConfirm ?? _current;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ => Watch());
        mediator.Subscribe<DisconnectedMessage>(this, _ =>
        {
            _current = null;
            _toConfirm = null;
            _catalogDecors = [];
            _foreignDecors = new HashSet<Guid>();
            Interlocked.Exchange(ref _catalogReadAt, 0);
        });
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        mediator.UnsubscribeAll(this);
        _current = null;
        _toConfirm = null;
        _lifetime.Stop();
        return Task.CompletedTask;
    }

    public void Dismiss(ContentUpdate update)
    {
        if (update.PublishAnyway != null)
        {
            _toConfirm = null;
            return;
        }
        _queue.Answer(update);
        _current = null;
    }

    public void Accept(ContentUpdate update)
    {
        Dismiss(update);
        if (update.PublishAnyway is { } publishAnyway)
        {
            if (_current is { } edited && edited.IsSameContent(update)) Dismiss(edited);
            Fire(async () => Report(update, await ConfirmAsync(update, publishAnyway).ConfigureAwait(false)), "Mise à jour confirmée d'un contenu modifié");
            return;
        }
        if (update.IsOutdated)
        {
            mediator.Publish(new OpenStagesHubMessage());
            return;
        }
        Fire(async () => Report(update, await PublishAsync(update).ConfigureAwait(false)), "Mise à jour d'un contenu modifié");
    }

    private async Task<string?> ConfirmAsync(ContentUpdate update, Func<Task> publishAnyway)
    {
        if (update.Kind == ContentUpdateKind.CatalogDecor && (_catalogDecors.FirstOrDefault(d => d.Id == update.ShareId) is not { } decor
            || !PlaceKey.CanUpdateFrom(decor, await stages.GetLocationAsync().ConfigureAwait(false)))) return Loc.Get("ContentUpdate.Catalog.NotHere");
        await publishAnyway().ConfigureAwait(false);
        return ResultOf(update);
    }

    private void Report(ContentUpdate update, string? problem)
    {
        if (string.IsNullOrEmpty(problem)) return;
        if (ConfirmationOf(update, problem) is { } publishAnyway && !_lifetime.Token.IsCancellationRequested && apiController.IsConnected)
        {
            _toConfirm = update with { Problem = problem, PublishAnyway = publishAnyway };
            return;
        }
        mediator.Publish(new NotificationMessage(Loc.Get("ContentUpdate.Failed.Title"), Loc.Get("ContentUpdate.Failed.Body", problem), NotificationType.Warning, TimeSpan.FromSeconds(10)));
    }

    private Func<Task>? ConfirmationOf(ContentUpdate update, string problem)
    {
        var (error, publishAnyway) = update.Kind switch
        {
            ContentUpdateKind.Scene => (scenarios.LastError, scenarios.CanPublishAnyway(update.Source) ? scenarios.PublishAnyway : null),
            ContentUpdateKind.CatalogDecor => (catalog.LastError, catalog.PublishAnyway),
            _ => (stages.LastError, stages.PublishAnyway),
        };
        return string.Equals(error, problem, StringComparison.Ordinal) ? publishAnyway : null;
    }

    public static string TitleOf(ContentUpdate update)
        => update.PublishAnyway != null ? Loc.Get("ContentUpdate.Confirm.Title", update.Name) : Loc.Get(update.Kind == ContentUpdateKind.Scene ? "ContentUpdate.Scene.Title" : "ContentUpdate.Decor.Title", update.Name);

    public static string DetailOf(ContentUpdate update)
    {
        if (update.PublishAnyway != null) return Loc.Get("Places.Ui.Ground.ToConfirm");
        if (update.IsOutdated) return Loc.Get("ContentUpdate.Outdated");
        if (update.IsDelegated) return Loc.Get("ContentUpdate.Delegated", update.Owner);
        return Loc.Get(update.Kind == ContentUpdateKind.CatalogDecor ? "ContentUpdate.Catalog" : "ContentUpdate.Own");
    }

    private void Watch()
    {
        ForgetPublished();
        if (_toConfirm is { } toConfirm && !IsPending(toConfirm.Kind, toConfirm.ShareId)) _toConfirm = null;
        if (!apiController.IsConnected)
        {
            _current = null;
            return;
        }

        List<ContentUpdate> pending = [.. EditedDecors(), .. EditedCatalogDecors(), .. EditedScenes()];
        var previous = _current;
        var current = _queue.FindCurrent(pending, stages.IsStagehandEditorOpen, npcScenes.IsEditorOpen, StageShareManager.EditTimestamp);
        _current = current;
        if (current != null && previous?.IsSameContent(current) != true) Announce(current);
    }

    private void Announce(ContentUpdate update)
    {
        string title = TitleOf(update);
        string detail = DetailOf(update);
        var entry = NotificationEntry.ContentEdited(update.ShareId, update.Kind == ContentUpdateKind.CatalogDecor, title, detail);
        _listed[(update.Kind, update.ShareId)] = entry.Id;
        notifications.Upsert(entry);
        mediator.Publish(new NotificationMessage(title, detail, NotificationType.Info));
    }

    private void ForgetPublished()
    {
        foreach (var (key, entryId) in _listed.ToList())
        {
            if (IsPending(key.Kind, key.Id)) continue;
            _listed.Remove(key);
            notifications.Remove(NotificationCategory.Place, entryId);
        }
    }

    private bool IsPending(ContentUpdateKind kind, Guid id) => kind == ContentUpdateKind.Scene ? scenes.IsEdited(id) : stages.IsRepublishPending(id);

    private IEnumerable<ContentUpdate> EditedDecors()
    {
        if (!stages.IsStagehandAvailable) yield break;
        var shares = stages.OwnShares.Select(s => (Share: s, IsDelegated: false)).Concat(stages.DelegatedToMe.Select(s => (Share: s, IsDelegated: true)));
        foreach (var (share, isDelegated) in shares)
        {
            if (stages.EditedAt(share.Id) is not { } editedAt || stages.IsInSession(share.Id) || stages.GetWorkingPath(share.Id, isDelegated) is not { } path) continue;
            string name = string.IsNullOrWhiteSpace(share.StageName) ? Path.GetFileNameWithoutExtension(path) : share.StageName;
            yield return new ContentUpdate(ContentUpdateKind.Decor, share.Id, name, editedAt)
            {
                Source = path,
                Owner = isDelegated ? NameOf(share.OwnerUid, share.OwnerAlias) : string.Empty,
                IsDelegated = isDelegated,
                IsOutdated = isDelegated ? stages.IsOnlineNewer(share) : stages.IsReplacedOnline(share),
            };
        }
    }

    private List<ContentUpdate> EditedCatalogDecors()
    {
        if (!stages.IsStagehandAvailable) return [];
        List<ContentUpdate> updates = [];
        List<Guid> unknown = [];
        foreach (var (idText, path) in configService.Current.DecorCatalogSourceFiles.ToArray())
        {
            if (!Guid.TryParse(idText, out Guid id) || stages.EditedAt(id) is not { } editedAt) continue;
            if (_catalogDecors.FirstOrDefault(d => d.Id == id) is { } decor)
                updates.Add(new ContentUpdate(ContentUpdateKind.CatalogDecor, id, PlaceTitleText.WithoutMark(decor.Name), editedAt) { Source = path });
            else if (!_foreignDecors.Contains(id)) unknown.Add(id);
        }
        if (unknown.Count > 0) ReadCatalog(unknown);
        return updates;
    }

    private void ReadCatalog(IReadOnlyList<Guid> unknown)
    {
        long now = Environment.TickCount64;
        if (now < Interlocked.Read(ref _catalogReadAt)) return;
        Interlocked.Exchange(ref _catalogReadAt, now + CatalogReadIntervalMs);
        string scope = apiController.AccountScope;
        Fire(async () =>
        {
            if (await catalog.ListMineAsync(_lifetime.Token).ConfigureAwait(false) is not { } mine || !string.Equals(scope, apiController.AccountScope, StringComparison.Ordinal)) return;
            _catalogDecors = mine;
            _foreignDecors = _foreignDecors.Concat(unknown.Where(id => mine.All(d => d.Id != id))).ToHashSet();
        }, "Lecture de vos décors du catalogue");
    }

    private IEnumerable<ContentUpdate> EditedScenes()
    {
        foreach (var (scene, editedAt) in scenes.EditedScenes())
        {
            if (scene.Entries.Count == 0 || PlaceImportPolicy.LinkedShareOf(scene) is not { } shareId || scenarios.IsInSession(shareId)) continue;
            var shares = scene.LinkedShareIsDelegated ? scenarios.DelegatedToMe : scenarios.OwnShares;
            if (shares.FirstOrDefault(s => s.Id == shareId) is not { } share) continue;
            yield return new ContentUpdate(ContentUpdateKind.Scene, shareId, scene.Title, editedAt)
            {
                Source = scene.Id,
                Owner = scene.LinkedShareIsDelegated ? NameOf(share.OwnerUid, share.OwnerAlias) : string.Empty,
                IsDelegated = scene.LinkedShareIsDelegated,
                IsOutdated = scenarios.IsOnlineNewer(scene),
            };
        }
    }

    private Task<string?> PublishAsync(ContentUpdate update) => update.Kind switch
    {
        ContentUpdateKind.Scene => PublishSceneAsync(update),
        ContentUpdateKind.CatalogDecor => PublishCatalogDecorAsync(update),
        _ => PublishDecorAsync(update),
    };

    private async Task<string?> PublishDecorAsync(ContentUpdate update)
    {
        if (update.IsDelegated)
        {
            await stages.PublishEditedAsync(update.ShareId, ct: _lifetime.Token).ConfigureAwait(false);
            return ResultOf(update);
        }

        if (stages.OwnShares.FirstOrDefault(s => s.Id == update.ShareId) is not { } share) return Loc.Get("Stages.Edit.Error.NotFound");
        if (await stages.FindListedAsync(update.Source).ConfigureAwait(false) is not { } source) return Loc.Get("Stages.Edit.Error.NotListed");

        var (individuals, syncshells) = AccessOf(share.PlaceId, share.AllowedIndividuals, share.AllowedSyncshells);
        await stages.PublishAsync(source, share.Location, share.Description, individuals, syncshells, existingShareId: share.Id, placeId: share.PlaceId,
            ct: _lifetime.Token).ConfigureAwait(false);
        return ResultOf(update);
    }

    private string? ResultOf(ContentUpdate update)
    {
        if (update.Kind == ContentUpdateKind.CatalogDecor) return catalog.LastError;
        if (update.Kind == ContentUpdateKind.Decor)
            return stages.LastError ?? (stages.IsNpcLossPending(update.ShareId) ? Loc.Get("DecorNpc.Republish.Loss", update.Name) : null);

        if (scenarios.LastError is { Length: > 0 } error) return error;
        mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("ContentUpdate.Scene.Published", update.Name), NotificationType.Info));
        return null;
    }

    private async Task<string?> PublishCatalogDecorAsync(ContentUpdate update)
    {
        if (await catalog.ListMineAsync(_lifetime.Token).ConfigureAwait(false) is not { } mine) return Loc.Get("Stages.Edit.Error.NoAnswer");
        if (mine.FirstOrDefault(d => d.Id == update.ShareId) is not { } decor) return Loc.Get("Stages.Edit.Error.NotFound");
        if (await stages.FindListedAsync(update.Source).ConfigureAwait(false) is not { } source) return Loc.Get("Stages.Edit.Error.NotListed");
        if (decor.NpcCount > 0 && !stages.HasLocalNpcs(source)) return Loc.Get("DecorNpc.Republish.Loss", update.Name);
        if (!PlaceKey.CanUpdateFrom(decor, await stages.GetLocationAsync().ConfigureAwait(false))) return Loc.Get("ContentUpdate.Catalog.NotHere");

        await catalog.PublishAsync(source, decor.Name, decor.Description, null, decor.Id, npcConsent: decor.NpcCount > 0, ct: _lifetime.Token).ConfigureAwait(false);
        return ResultOf(update);
    }

    private async Task<string?> PublishSceneAsync(ContentUpdate update)
    {
        if (scenes.GetScene(update.Source) is not { } scene) return Loc.Get("HousingScenario.Error.NotLinked");
        if (update.IsDelegated)
        {
            await scenarios.RepublishEditedSceneAsync(scene).ConfigureAwait(false);
        }
        else
        {
            if (scenarios.OwnShares.FirstOrDefault(s => s.Id == update.ShareId) is not { } share) return Loc.Get("HousingScenario.Error.NoLongerPublished");
            var placeId = scene.PlaceId ?? share.PlaceId;
            var (individuals, syncshells) = AccessOf(placeId, share.AllowedIndividuals, share.AllowedSyncshells);
            await scenarios.PublishAsync(share.Location, scene, scene.Title, individuals, syncshells, allowedEditors: [.. share.AllowedEditors], placeId: placeId).ConfigureAwait(false);
        }

        return ResultOf(update);
    }

    private (List<string> Individuals, List<string> Syncshells) AccessOf(Guid? placeId, IReadOnlyList<string> individuals, IReadOnlyList<string> syncshells)
        => placeId is { } id && places.Find(id) is { } place ? places.PublishAccessOf(place, individuals, syncshells) : ([.. individuals], [.. syncshells]);

    private string NameOf(string uid, string? alias)
    {
        if (pairManager.GetPairByUID(uid)?.GetNoteOrName() is { Length: > 0 } known) return known;
        return string.IsNullOrWhiteSpace(alias) ? uid : alias;
    }

    private void Fire(Func<Task> operation, string description) => _ = Task.Run(async () =>
    {
        try
        {
            await operation().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            logger.LogTrace("{Operation} : interrompu", description);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{Operation} en échec", description);
        }
    });
}
