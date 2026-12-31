using Microsoft.Extensions.Logging;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using UmbraSync.API.Data;
using UmbraSync.API.Dto.HousingScenario;
using UmbraSync.API.Dto.StageShare;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.Services.Mediator;

namespace UmbraSync.Modules.Housing.Services;

public sealed class NpcSession(Guid shareId, string scope, string sceneId)
{
    public Guid ShareId { get; } = shareId;
    public string Scope { get; } = scope;
    public string SceneId { get; } = sceneId;
    public IReadOnlyList<UserData> Participants { get; internal set; } = [];
    public DateTime? SyncedAt { get; internal set; }
    public DateTime? SentAt { get; internal set; }
    public bool IsWaiting => NeedsSync || IsSyncing || SyncedAt == null;
    public bool IsOffline { get; internal set; }
    public bool IsSyncing { get; internal set; }
    public bool NeedsSync { get; internal set; }
    public string? Error { get; internal set; }
    public string? PendingProblem { get; internal set; }

    public (string Text, bool NeedsAttention) Describe()
    {
        if (IsOffline) return (Loc.Get("Places.Ui.Session.Npc.Offline"), true);
        if (PendingProblem != null) return (Loc.Get("Stages.Session.Confirm.Title"), true);
        if (Error != null && !IsSyncing) return (Loc.Get("Places.Ui.Session.Npc.Failed"), true);
        if (NeedsSync || IsSyncing || SyncedAt is not { } syncedAt) return (Loc.Get("Places.Ui.Session.Syncing"), false);
        return (Loc.Get("Places.Ui.Session.Npc.Live", syncedAt.ToString("t", Loc.CurrentCulture)), false);
    }

    internal CancellationTokenSource Lifetime { get; init; } = new();
    internal HousingNpcScenario Online { get; set; } = new();
    internal string LocalTitle { get; set; } = string.Empty;
    internal bool HasBackup { get; set; }
    internal (NpcExchange Exchange, IReadOnlyList<HousingNpcEntry> Entries)? Unconfirmed { get; set; }
    internal IReadOnlyList<HousingNpcEntry> Known { get; set; } = [];
    internal IReadOnlyList<HousingNpcEntry> LocalBase { get; set; } = [];
    internal int KnownRevision { get; set; }
    internal int OnlineRevision { get; set; }
    internal string? AcceptedProblem { get; set; }
    internal string WatchedState { get; set; } = string.Empty;
    internal long NextBeatAt { get; set; }
    internal long RetryAt { get; set; }
    internal long ResumeAt { get; set; }
    internal int Failures { get; set; }
    internal Task Display { get; set; } = Task.CompletedTask;
}

public sealed partial class HousingScenarioManager
{
    private const int SessionStepMs = 400;
    private const int SessionBeatMs = 60_000;
    private const int SessionCalmMs = 800;
    private const int SessionRetryMs = 30_000;
    private const int SessionMaxFailures = 3;
    private const int SessionMergeAttempts = 4;
    private const int MaxNamesInNotice = 3;

    private readonly HousingVisitScope _sessionLifetime = new();
    private volatile NpcSession? _session;

    private sealed record OnlineScene(HousingNpcScenario Scene, IReadOnlyList<HousingNpcEntry> Entries, int Revision);

    public NpcSession? Session => _session;

    public string OwnUid => _apiController.UID;

    public bool IsInSession(Guid shareId) => _session?.ShareId == shareId;

    public NpcSession? SessionOf(HousingNpcScenario scene)
        => _session is { } session && string.Equals(session.SceneId, scene.Id, StringComparison.Ordinal) ? session : null;

    public bool CanEditTogether(Guid shareId)
        => _ownShares.FirstOrDefault(s => s.Id == shareId) is { } own ? own.HasPlaceEditors || own.AllowedEditors.Count > 0 : FindEditable(shareId) != null;

    public async Task JoinSessionAsync(Guid shareId)
    {
        if (IsInSession(shareId)) return;
        if (!_ownShares.Any(s => s.Id == shareId) && !await EditSharedSceneAsync(shareId).ConfigureAwait(false)) return;

        await RunPublication(async () =>
        {
            if (IsInSession(shareId)) return;
            if (_session is { } previous)
            {
                await FinishSessionAsync(previous).ConfigureAwait(false);
                if (LastError != null) return;
            }

            NpcSession? session = null;
            await RunOperation(async () => session = await OpenSessionAsync(shareId).ConfigureAwait(false)).ConfigureAwait(false);
            if (session == null) return;

            _session = session;
            _logger.LogInformation("Scène {ShareId} : session à plusieurs ouverte, {Count} participant(s)", shareId, session.Participants.Count);
            _ = Task.Run(() => RepeatInSessionAsync(session, BeatSessionAsync));
            await SyncSessionAsync(session).ConfigureAwait(false);
            _ = Task.Run(() => RepeatInSessionAsync(session, StepSessionAsync));
            if (_session == session && session.Error == null)
                LastSuccess = HubSuccess.For(Loc.Get("HousingScenario.Session.Joined"), session.HasBackup ? Loc.Get("HousingScenario.Success.Retrieved.Backup") : null);
        }).ConfigureAwait(false);
    }

    public Task LeaveSessionAsync()
        => RunPublication(async () =>
        {
            if (_session is { } session) await FinishSessionAsync(session).ConfigureAwait(false);
        });

    public void ConfirmSession()
    {
        if (_session is not { PendingProblem: { } problem } session) return;
        session.AcceptedProblem = problem;
        session.PendingProblem = null;
        session.Failures = 0;
        session.RetryAt = 0;
        session.NeedsSync = true;
    }

    public void UpdateSession(StageEditSessionDto update)
    {
        if (_session is not { } session || update.ShareId != session.ShareId) return;
        if (update.IsOpen) NoteOnline(session, update);
        else EndSession(session, "HousingScenario.Session.Ended.Refused");
    }

    private static void NoteOnline(NpcSession session, StageEditSessionDto update)
    {
        session.Participants = [.. (update.Participants ?? []).Where(p => p is { UID.Length: > 0 })];
        if (update.ContentRevision <= session.OnlineRevision) return;
        session.OnlineRevision = update.ContentRevision;
        session.Failures = 0;
        session.RetryAt = 0;
        session.NeedsSync = true;
    }

    private HousingScenarioEntryDto? FindSessionShare(Guid shareId) => _ownShares.FirstOrDefault(s => s.Id == shareId) ?? FindEditable(shareId);

    private bool IsOwnShare(Guid shareId) => _ownShares.Any(s => s.Id == shareId);

    private bool RefuseInSession(Guid? shareId)
    {
        if (shareId is not { } id || !IsInSession(id)) return false;
        LastError = Loc.Get("HousingScenario.Session.Error.LeaveFirst");
        return true;
    }

    private async Task<NpcSession?> OpenSessionAsync(Guid shareId)
    {
        if (!await InternalRefreshAsync().ConfigureAwait(false))
        {
            LastError = Loc.Get("HousingScenario.Error.NoAnswer");
            return null;
        }
        if (FindSessionShare(shareId) == null)
        {
            LastError = Loc.Get(UnavailableError);
            return null;
        }
        if ((IsOwnShare(shareId) ? _npcService.FindOwnScene(shareId) : _npcService.FindEditingCopyHere(shareId)) is not { } scene)
        {
            LastError = Loc.Get("HousingScenario.Error.NotLinked");
            return null;
        }

        var joined = await _apiController.StageEditTryJoin(shareId).ConfigureAwait(false);
        if (joined is not { IsOpen: true })
        {
            bool hasNoAnswer = joined == null && !_apiController.StageEditUnsupported;
            LastError = Loc.Get(hasNoAnswer ? "HousingScenario.Error.NoAnswer" : "HousingScenario.Session.Error.Unavailable");
            return null;
        }

        NpcSession? session = null;
        try
        {
            session = await PrepareSessionAsync(scene, shareId, joined).ConfigureAwait(false);
        }
        finally
        {
            if (session == null) await _apiController.StageEditLeave(shareId).ConfigureAwait(false);
        }
        return session;
    }

    private async Task<NpcSession?> PrepareSessionAsync(HousingNpcScenario scene, Guid shareId, StageEditSessionDto joined)
    {
        if (await DownloadAndDecryptSceneAsync(shareId).ConfigureAwait(false) is not { } online) return null;

        Normalize(online);
        _npcService.PersistScenes();
        string onlineTitle = FindSessionShare(shareId)?.Description ?? string.Empty;
        bool isCurrent = scene.LinkedShareRevision == joined.ContentRevision
            && (string.IsNullOrEmpty(scene.OnlineFingerprint) || string.Equals(scene.OnlineFingerprint, SceneEdits.ContentOf(online.Entries), StringComparison.Ordinal));
        bool isEdited = scene.EditedSincePublish;
        if (!isCurrent && isEdited)
        {
            LastError = Loc.Get("HousingScenario.Session.Error.PublishFirst");
            return null;
        }
        bool hasBackup = !isCurrent && IsOwnShare(shareId) && _npcService.KeepBackup(scene.Id, online, NpcSceneMerge.LosesOriginals(scene.Entries, online.Entries));
        if (_npcService.StartSession(scene.Id, online.Entries, isCurrent ? null : (online, joined.ContentRevision, onlineTitle)) is not { } started)
        {
            LastError = Loc.Get("HousingScenario.Error.NotLinked");
            return null;
        }

        var session = new NpcSession(shareId, _apiController.AccountScope, scene.Id)
        {
            Lifetime = CancellationTokenSource.CreateLinkedTokenSource(_sessionLifetime.Token),
            Online = online,
            Known = Copy(online.Entries),
            LocalBase = isEdited ? [] : started.Entries,
            LocalTitle = isEdited ? onlineTitle : scene.Title,
            HasBackup = hasBackup,
            KnownRevision = joined.ContentRevision,
            OnlineRevision = joined.ContentRevision,
            NextBeatAt = Environment.TickCount64 + SessionBeatMs,
        };
        NoteOnline(session, joined);
        if (started.IsChanged) await _npcService.RefreshLocalScenesAsync().ConfigureAwait(false);
        return session;
    }

    private async Task FinishSessionAsync(NpcSession session)
    {
        try
        {
            if (CanSync(session)) await SyncSessionAsync(session).ConfigureAwait(false);
            if ((session.PendingProblem ?? session.Error) is { } problem) LastError = problem;
        }
        finally
        {
            if (_session == session) _session = null;
            await session.Lifetime.CancelAsync().ConfigureAwait(false);
            _npcService.PersistScenes();
            await _apiController.StageEditLeave(session.ShareId).ConfigureAwait(false);
            _logger.LogInformation("Scène {ShareId} : session à plusieurs quittée", session.ShareId);
        }
    }

    private void EndSession(NpcSession session, string? reasonKey)
    {
        if (_session != session) return;
        _session = null;
        session.Lifetime.Cancel();
        LastSuccess = null;
        _logger.LogInformation("Scène {ShareId} : session à plusieurs terminée ({Reason})", session.ShareId, reasonKey ?? "sans avis");
        if (reasonKey != null) Notify("Stages.Session.Ended.Title", Loc.Get(reasonKey), NotificationType.Warning);
        _ = LeaveQuietlyAsync(session.ShareId);
    }

    private void EndSessionOf(Guid shareId)
    {
        if (_session is { } session && session.ShareId == shareId) EndSession(session, null);
    }

    private async Task LeaveQuietlyAsync(Guid shareId)
    {
        try
        {
            if (!IsInSession(shareId)) await _apiController.StageEditLeave(shareId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Scène {ShareId} : départ de la session non signalé au serveur", shareId);
        }
    }

    private bool CanSync(NpcSession session)
        => _apiController.IsConnected && string.Equals(session.Scope, _apiController.AccountScope, StringComparison.Ordinal);

    private async Task RepeatInSessionAsync(NpcSession session, Func<NpcSession, CancellationToken, Task> step)
    {
        var token = session.Lifetime.Token;
        while (_session == session)
        {
            try
            {
                await Task.Delay(SessionStepMs, token).ConfigureAwait(false);
                await step(session, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Scène {ShareId} : suivi de la session en échec", session.ShareId);
            }
        }
    }

    private async Task BeatSessionAsync(NpcSession session, CancellationToken token)
    {
        long now = Environment.TickCount64;
        if (!_apiController.IsConnected)
        {
            session.IsOffline = true;
            return;
        }
        if (!CanSync(session))
        {
            if (_apiController.AccountScope.Length > 0) EndSession(session, null);
            return;
        }
        if (session.IsOffline)
        {
            session.Failures = 0;
            session.NextBeatAt = session.ResumeAt = now + Random.Shared.Next(2000, 8000);
            session.IsOffline = false;
        }
        if (now < session.NextBeatAt) return;

        session.NextBeatAt = now + SessionBeatMs;
        if (await _apiController.StageEditTryJoin(session.ShareId).ConfigureAwait(false) is { } update) UpdateSession(update);
        if (_session != session) await LeaveQuietlyAsync(session.ShareId).ConfigureAwait(false);
    }

    private async Task StepSessionAsync(NpcSession session, CancellationToken token)
    {
        long now = Environment.TickCount64;
        if (_session != session || session.IsOffline || !CanSync(session)) return;

        NoteLocalChanges(session, now);
        if (!session.NeedsSync || now < Math.Max(session.RetryAt, session.ResumeAt) || session.Failures >= SessionMaxFailures) return;

        await _publishSemaphore.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await SyncSessionAsync(session).ConfigureAwait(false);
        }
        finally
        {
            _publishSemaphore.Release();
        }
    }

    private void NoteLocalChanges(NpcSession session, long now)
    {
        string state = _npcService.FindSessionScene(session.SceneId, session.ShareId) is { } scene ? StateOf(scene) : string.Empty;
        if (string.Equals(state, session.WatchedState, StringComparison.Ordinal)) return;
        session.WatchedState = state;
        session.Failures = 0;
        session.PendingProblem = null;
        session.RetryAt = now + SessionCalmMs;
        session.NeedsSync = true;
    }

    private static string StateOf(HousingNpcScenario scene)
    {
        try
        {
            return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                scene.Title,
                Entries = scene.SnapshotEntries().Select(e => new
                {
                    e.Id, e.DisplayName, e.Appearance, Mods = e.LiveData == null ? 0 : RuntimeHelpers.GetHashCode(e.LiveData),
                    e.X, e.Y, e.Z, e.Rotation, e.FacePlayer, e.IsOff, e.PoseKey, e.Actions, e.Looping, e.LoopDelay,
                }),
            })));
        }
        catch (InvalidOperationException)
        {
            return Guid.NewGuid().ToString("N");
        }
    }

    private async Task SyncSessionAsync(NpcSession session)
    {
        if (_session != session || !CanSync(session)) return;
        var token = session.Lifetime.Token;
        session.NeedsSync = false;
        session.IsSyncing = true;
        bool isDone = false;
        try
        {
            isDone = await ExchangeAsync(session, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _logger.LogDebug("Scène {ShareId} : échange interrompu, session terminée", session.ShareId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Scène {ShareId} : échange de la session en échec", session.ShareId);
            session.Error = Loc.Get("HousingScenario.Error.Unexpected");
        }
        finally
        {
            ReportProgress(null, 0f);
            session.IsSyncing = false;
            if (isDone)
            {
                session.Error = null;
                session.PendingProblem = null;
                session.Failures = 0;
                session.SyncedAt = DateTime.Now;
            }
            else
            {
                session.Failures++;
                session.RetryAt = Environment.TickCount64 + (session.Failures == 1 ? SessionCalmMs : SessionRetryMs);
                session.NeedsSync = true;
            }
        }
    }

    private async Task<bool> ExchangeAsync(NpcSession session, CancellationToken token)
    {
        Guid shareId = session.ShareId;
        if (FindSessionShare(shareId) is not { } share || _npcService.FindSessionScene(session.SceneId, shareId) is not { } scene)
        {
            if (!CanSync(session)) return false;
            EndSession(session, "HousingScenario.Session.Ended.NoCopy");
            return true;
        }

        bool isOwner = IsOwnShare(shareId);
        session.WatchedState = StateOf(scene);
        string title = scene.Title;
        var snapshot = Copy(scene.Entries);
        bool isRenamed = isOwner && title.Length > 0 && !string.Equals(title, session.LocalTitle, StringComparison.Ordinal) && !string.Equals(title, share.Description, StringComparison.Ordinal);
        if (session.SyncedAt != null && session.Unconfirmed == null && !isRenamed && session.OnlineRevision <= session.KnownRevision && NpcSceneMerge.IsSame(snapshot, session.LocalBase)) return true;

        var heavy = snapshot.Where(e => NpcSceneMerge.NeedsLightening(e, session.LocalBase)).ToList();
        var light = heavy.Count == 0 ? null : await _textureLightener.LightenAsync(heavy, scene.LightTextures, playerOnly: false,
            p => ReportProgress(Loc.Get("DecorNpc.Progress.Textures", p.Done, p.Total), (float)p.Done / p.Total), token).ConfigureAwait(false);
        var mine = NpcSceneMerge.InOnlineForm(snapshot, session.LocalBase, session.Known, light?.Entries ?? []);
        foreach (var entry in mine) Utils.GamePathPolicy.Sanitize(entry.LiveData);

        OnlineScene? online = new(session.Online, session.Known, session.KnownRevision);
        if (session.OnlineRevision > session.KnownRevision || session.Unconfirmed != null) online = await ReadOnlineAsync(session).ConfigureAwait(false);

        for (int attempt = 0; attempt < SessionMergeAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (online == null) return false;
            if (session.Unconfirmed is { } lost)
            {
                session.Unconfirmed = null;
                if (online.Revision > session.KnownRevision && NpcSceneMerge.IsSame(lost.Entries, online.Entries))
                {
                    session.SentAt = DateTime.Now;
                    if (!Receive(session, isOwner, lost.Exchange, online)) return true;
                    await ReloadShareAsync(session, isOwner).ConfigureAwait(false);
                    return await ExchangeAsync(session, token).ConfigureAwait(false);
                }
            }

            var merge = NpcSceneMerge.Merge(session.Known, mine, online.Entries);
            var exchange = new NpcExchange(title, snapshot, mine, merge.Entries);
            if (merge.AddsNothing && !isRenamed) return await CompleteAsync(session, isOwner, exchange, merge, online).ConfigureAwait(false);

            if (await FindRefusalAsync(session, share, isOwner, merge.Entries, online.Entries, token).ConfigureAwait(false) is { } refusal)
            {
                if (online.Revision > session.KnownRevision)
                    await CompleteAsync(session, isOwner, exchange with { Title = isRenamed ? session.LocalTitle : title }, merge, online).ConfigureAwait(false);
                return Block(session, refusal);
            }

            var marks = (light?.LightTextures ?? []).Concat(online.Scene.LightTextures ?? []).Concat(session.Online.LightTextures ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string sceneJson = SerializeScene(session.SceneId, isOwner ? title : online.Scene.Title, merge.Entries,
                NpcTextureRules.Marks(NpcTextureRules.Files(merge.Entries, playerOnly: false), marks.Contains));
            if (ParseScene(sceneJson, shareId).Scene is not { } published) return Fail(session, "HousingScenario.Error.Unexpected");

            string description = string.Empty;
            if (isOwner) description = isRenamed ? title : share.Description;
            var request = new HousingScenarioUploadRequestDto
            {
                ShareId = shareId,
                Location = share.Location,
                Description = description,
                AllowedIndividuals = [.. share.AllowedIndividuals],
                AllowedSyncshells = [.. share.AllowedSyncshells],
                AllowedEditors = [.. share.AllowedEditors],
                BaseContentRevision = online.Revision,
                IsDelegated = !isOwner,
                PlaceId = isOwner ? share.PlaceId : null,
            };
            Seal(request, sceneJson);
            token.ThrowIfCancellationRequested();
            session.Unconfirmed = (exchange, Copy(published.Entries));
            var sent = await _apiController.HousingScenarioUpload(request).ConfigureAwait(false);
            if (sent != null) session.Unconfirmed = null;
            switch (sent?.Status)
            {
                case HousingScenarioUploadStatus.Success:
                    session.SentAt = DateTime.Now;
                    return await CompleteAsync(session, isOwner, exchange, merge, new OnlineScene(published, Copy(published.Entries), sent.ContentRevision)).ConfigureAwait(false);
                case HousingScenarioUploadStatus.Conflict:
                    online = await ReadOnlineAsync(session).ConfigureAwait(false);
                    break;
                case HousingScenarioUploadStatus.Forbidden or HousingScenarioUploadStatus.NotFound:
                    EndSession(session, "HousingScenario.Session.Ended.Refused");
                    return true;
                default:
                    return Fail(session, "HousingScenario.Error.NoAnswer");
            }
        }
        return Fail(session, "Stages.Session.Error.Busy");
    }

    private bool Receive(NpcSession session, bool isOwner, NpcExchange exchange, OnlineScene online)
    {
        if (isOwner && !session.HasBackup && NpcSceneMerge.LosesOriginals(exchange.Mine, exchange.Merged) && _npcService.KeepBackup(session.SceneId, online.Scene, losesOriginals: true))
        {
            session.HasBackup = true;
            Notify("HousingScenario.Session.Backup.Title", Loc.Get("HousingScenario.Session.Backup.Body"), NotificationType.Info);
        }
        if (_npcService.ApplySession(session.SceneId, session.ShareId, exchange, online.Scene, online.Revision, session.LocalBase, session.Known) is not { } applied)
        {
            EndSession(session, "HousingScenario.Session.Ended.NoCopy");
            return false;
        }
        session.LocalBase = applied.LocalBase;
        session.LocalTitle = exchange.Title;
        session.Online = online.Scene;
        session.Known = online.Entries;
        session.KnownRevision = online.Revision;
        session.OnlineRevision = Math.Max(session.OnlineRevision, online.Revision);
        if (!applied.Changes.IsEmpty) session.Display = ShowChangesAsync(session.Display, session.SceneId, applied.Changes);
        if (session.OnlineRevision > session.KnownRevision) session.NeedsSync = true;
        _logger.LogDebug("Scène {ShareId} : {Received} PNJ reçu(s) à la révision {Revision}", session.ShareId,
            applied.Changes.Added.Count + applied.Changes.Changed.Count + applied.Changes.Removed.Count, online.Revision);
        return true;
    }

    private async Task<bool> CompleteAsync(NpcSession session, bool isOwner, NpcExchange exchange, NpcMergeResult merge, OnlineScene online)
    {
        bool isNewRevision = online.Revision != session.KnownRevision;
        if (!Receive(session, isOwner, exchange, online)) return true;

        if (merge.Overlaps.Count > 0) Notify("Stages.Session.Overlap.Title", Loc.Get("HousingScenario.Session.Overlap.Body", DescribeNpcs(merge.Overlaps)), NotificationType.Warning);
        if (merge.Restored.Count > 0) Notify("Stages.Session.Restored.Title", Loc.Get("HousingScenario.Session.Restored.Body", DescribeNpcs(merge.Restored)), NotificationType.Warning);
        if (!isNewRevision) return true;

        _logger.LogInformation("Scène {ShareId} : session à jour (révision {Revision}, {Overlaps} PNJ modifié(s) des deux côtés)", session.ShareId, online.Revision, merge.Overlaps.Count);
        await ReloadShareAsync(session, isOwner).ConfigureAwait(false);
        return true;
    }

    private async Task ReloadShareAsync(NpcSession session, bool isOwner)
    {
        await RefreshSilentlyAsync().ConfigureAwait(false);
        if (!isOwner && _consent.WasAccepted(session.ShareId) && FindEditable(session.ShareId) is { } current) _consent.Accept(session.ShareId, ModifiedUtcOf(current));
    }

    private async Task<OnlineScene?> ReadOnlineAsync(NpcSession session)
    {
        if (await _apiController.StageEditTryJoin(session.ShareId).ConfigureAwait(false) is not { } update)
        {
            Fail(session, "HousingScenario.Error.NoAnswer");
            return null;
        }
        UpdateSession(update);
        if (!update.IsOpen) return null;

        var (sceneJson, error) = await DownloadSceneJsonAsync(session.ShareId).ConfigureAwait(false);
        HousingNpcScenario? scene = null;
        if (sceneJson != null) (scene, error) = ParseScene(sceneJson, session.ShareId);
        if (scene == null)
        {
            Fail(session, error ?? UnavailableError);
            return null;
        }
        Normalize(scene);
        return new OnlineScene(scene, Copy(scene.Entries), update.ContentRevision);
    }

    private static void Normalize(HousingNpcScenario scene)
    {
        foreach (var entry in scene.Entries) entry.MigrateLegacyToActions();
        NpcSceneMerge.MakeIdsUnique(scene.Entries);
    }

    private async Task<string?> FindRefusalAsync(NpcSession session, HousingScenarioEntryDto share, bool isOwner, IReadOnlyList<HousingNpcEntry> merged, IReadOnlyList<HousingNpcEntry> online, CancellationToken token)
    {
        if (merged.Count == 0) return Loc.Get("HousingScenario.Session.Error.Empty");

        List<GroundElement> moved = [.. merged.Where(e => (NpcSceneMerge.Differences(online.FirstOrDefault(o => string.Equals(o.Id, e.Id, StringComparison.Ordinal)), e) & (NpcParts.Spot | NpcParts.Actions)) != NpcParts.None)
            .Select(StageNpcTransform.ToGround)];
        IReadOnlyList<Vector3> published = [.. online.SelectMany(StageNpcTransform.Route)];
        if (moved.Count > 0 && await _ground.FindProblemAsync(PlaceKey.From(share.Location), moved, isOwner ? null : "HousingScenario.Error.TooFar.Edited", published,
                acceptedProblem: session.AcceptedProblem, readAuthorSpots: isOwner ? () => Task.FromResult<IReadOnlyList<Vector3>?>(published) : null, shareId: share.Id).ConfigureAwait(false) is { } problem)
        {
            if (problem.CanOverride) session.PendingProblem = problem.Message;
            return problem.Message;
        }

        var files = CollectModHashes(merged);
        files.ExceptWith(CollectModHashes(online));
        if (files.Count > 0) ReportProgress(Loc.Get("DecorNpc.Progress.Uploading"), 0f);
        return await SendNpcFilesAsync(files, token).ConfigureAwait(false);
    }

    private static bool Fail(NpcSession session, string key)
    {
        session.Error = Loc.Get(key);
        return false;
    }

    private static bool Block(NpcSession session, string error)
    {
        session.Error = error;
        session.Failures = SessionMaxFailures;
        return false;
    }

    private async Task ShowChangesAsync(Task previous, string sceneId, NpcSceneChanges changes)
    {
        try
        {
            await previous.ConfigureAwait(false);
            await _npcService.ShowSessionChangesAsync(sceneId, changes).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Affichage des changements reçus interrompu : lieu quitté");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Affichage des changements reçus en échec");
        }
    }

    private void Notify(string titleKey, string body, NotificationType type)
        => _mediator.Publish(new NotificationMessage(Loc.Get(titleKey), body, type, TimeSpan.FromSeconds(8)));

    private static string DescribeNpcs(IReadOnlyCollection<string> names)
    {
        List<string> shown = [.. names.Select(n => string.IsNullOrWhiteSpace(n) ? Loc.Get("HousingScenario.Session.Unnamed") : n).Distinct(StringComparer.Ordinal).Take(MaxNamesInNotice)];
        string text = string.Join(", ", shown);
        return names.Count > shown.Count ? Loc.Get("Stages.Session.AndOthers", text, names.Count - shown.Count) : text;
    }

    private static List<HousingNpcEntry> Copy(IEnumerable<HousingNpcEntry> entries)
    {
        var snapshot = entries.ToArray();
        return [.. snapshot.Select(StageNpcTransform.Clone)];
    }
}
