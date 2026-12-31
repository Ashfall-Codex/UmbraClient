using Microsoft.Extensions.Logging;
using Stagehand.Definitions;
using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Text;
using UmbraSync.API.Data;
using UmbraSync.API.Dto.StageShare;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration.Models;

namespace UmbraSync.Modules.Housing.Services;

public sealed class DecorSession(Guid shareId, string scope)
{
    public Guid ShareId { get; } = shareId;
    public string Scope { get; } = scope;
    public IReadOnlyList<UserData> Participants { get; internal set; } = [];
    public DateTime? SyncedAt { get; internal set; }
    public bool IsWaitingForEditor { get; internal set; }
    public bool IsOffline { get; internal set; }
    public bool HasFailed { get; internal set; }
    public bool NeedsSync { get; internal set; }
    public bool IsSyncing { get; internal set; }

    internal int OnlineRevision { get; set; }
    internal string? AcceptedProblem { get; set; }
    internal string? AnnouncedProblem { get; set; }
    internal string? PendingProblem { get; set; }
    internal string? DismissedProblem { get; set; }
    internal HashSet<string> MyObjects { get; } = new(StringComparer.Ordinal);
    internal StageSharePlaintextV1? PreviousBase { get; set; }
    internal bool IsBaseUncertain { get; set; }
    internal bool WasEditorOpen { get; set; }
    internal long WrittenAt { get; set; } = long.MinValue;
    internal long NextBeatAt { get; set; }
    internal long RetryAt { get; set; }
    internal int Failures { get; set; }
    internal bool HasBackup { get; set; }
    internal string? OwnPath { get; init; }
    internal string? Error { get; set; }
    internal HashSet<string> Relocated { get; } = new(StringComparer.Ordinal);
    internal int Beating;
    internal int Syncing;
}

public sealed partial class StageShareManager
{
    private const string BaseFolderName = "stage_bases";
    private const int SessionBeatMs = 60_000;
    private const int SessionSaveDelayMs = 800;
    private const int SessionRetryMs = 30_000;
    private const int SessionMaxFailures = 3;
    private const int SessionMergeAttempts = 4;
    private const int EditorOpeningMs = 3_000;
    private const int MaxOverlapNames = 3;

    private readonly ConcurrentDictionary<string, long> _unsentNpcs = new(StringComparer.OrdinalIgnoreCase);
    private volatile DecorSession? _session;
    private DecorSession? _syncedSession;
    private string? _displayError;

    public DecorSession? Session => _session;

    public bool IsSessionAwaitingConfirmation => _session?.PendingProblem != null;

    public string? ConfirmationMessage => PublishAnyway != null ? LastError : _session?.PendingProblem;

    public Func<Task>? Confirmation => PublishAnyway ?? (_session is { PendingProblem: { } problem } session ? () => AcceptProblemAsync(session, problem) : null);

    public void DismissConfirmation()
    {
        if (PublishAnyway != null) ClearError();
        else if (_session is { PendingProblem: { } problem } session)
        {
            session.DismissedProblem = problem;
            session.PendingProblem = null;
        }
    }

    public bool IsInSession(Guid shareId) => _session?.ShareId == shareId;

    public Task JoinSessionAsync(Guid shareId, CancellationToken ct = default)
    {
        return RunOperation(async () =>
        {
            if (IsInSession(shareId)) return;
            DismissEditPrompts(shareId);
            _pendingNpcLoss.TryRemove(shareId, out _);
            if (!_stagehand.APIAvailable)
            {
                LastError = Loc.Get("Stages.Error.StagehandMissing");
                return;
            }
            if (!await InternalRefreshAsync().ConfigureAwait(false))
            {
                LastError = Loc.Get(NoAnswerError);
                return;
            }
            if (FindShared(shareId) is not { } share)
            {
                LastError = Loc.Get(NoLongerError);
                return;
            }
            if (_session is { } previous)
            {
                await FinishSessionAsync(previous).ConfigureAwait(false);
                if (LastError != null) return;
            }

            var joined = await _apiController.StageEditTryJoin(shareId).ConfigureAwait(false);
            if (joined is not { IsOpen: true })
            {
                string error = joined == null ? NoAnswerError : NoLongerError;
                LastError = Loc.Get(_apiController.StageEditUnsupported ? "Stages.Session.Error.Unsupported" : error);
                return;
            }
            bool isReady = false;
            try
            {
                isReady = await PrepareSessionCopyAsync(share, ct).ConfigureAwait(false);
            }
            finally
            {
                if (!isReady) await _apiController.StageEditLeave(shareId).ConfigureAwait(false);
            }
            if (!isReady) return;

            var session = new DecorSession(shareId, _apiController.AccountScope)
            {
                WasEditorOpen = _isEditorOpen,
                NextBeatAt = Environment.TickCount64,
                OwnPath = share.IsOwner ? FindLink(shareId)?.Path : null,
            };
            ApplySession(session, joined);
            _session = session;
            _logger.LogInformation("Décor {ShareId} : session à plusieurs ouverte, {Count} participant(s)", shareId, joined.Participants?.Count ?? 0);
            await SyncSessionAsync(session, ct).ConfigureAwait(false);
            if (LastError == null) LastSuccess = HubSuccess.For(_retrieveWarning ?? Loc.Get("Stages.Session.Joined"), share.StageName);
        });
    }

    public Task LeaveSessionAsync()
    {
        return RunOperation(async () =>
        {
            if (_session is { } session) await FinishSessionAsync(session).ConfigureAwait(false);
        });
    }

    private async Task FinishSessionAsync(DecorSession session)
    {
        try
        {
            if (session.NeedsSync && _apiController.IsConnected) await SyncSessionAsync(session, _lifetime.Token).ConfigureAwait(false);
            if (session.PendingProblem is { } problem) LastError = problem;
        }
        finally
        {
            await CloseSessionAsync(session).ConfigureAwait(false);
        }
    }

    public void RetrySession()
    {
        if (_session is not { NeedsSync: true } session) return;
        session.Failures = 0;
        session.RetryAt = Environment.TickCount64 + SessionSaveDelayMs;
    }

    public void MarkNpcsEdited(string path, long changedAt)
    {
        MarkSourceEdited(path, changedAt);
        _unsentNpcs[path] = changedAt;
    }

    public bool UpdateSession(StageEditSessionDto update)
    {
        if (_session is not { } session || update.ShareId != session.ShareId) return false;
        if (!update.IsOpen)
        {
            EndSession(session, "Stages.Session.Ended.Refused");
            return false;
        }
        int known = session.OnlineRevision;
        ApplySession(session, update);
        return session.OnlineRevision != known;
    }

    public void WatchSession(bool isEditorOpen)
    {
        if (_session is not { } session) return;

        long now = Environment.TickCount64;
        bool isClosing = session.WasEditorOpen && !isEditorOpen;
        if (!session.WasEditorOpen && isEditorOpen && session.WrittenAt != long.MinValue && now - session.WrittenAt < EditorOpeningMs) session.IsBaseUncertain = true;
        session.WasEditorOpen = isEditorOpen;
        if (isClosing && session.IsWaitingForEditor)
        {
            session.NeedsSync = true;
            session.Failures = 0;
            session.RetryAt = now + SessionSaveDelayMs;
        }

        if (!_apiController.IsConnected)
        {
            session.IsOffline = true;
            return;
        }
        if (!string.Equals(session.Scope, _apiController.AccountScope, StringComparison.Ordinal))
        {
            if (_apiController.AccountScope.Length > 0) EndSession(session, null);
            return;
        }
        if (session.IsOffline)
        {
            session.IsOffline = false;
            session.Failures = 0;
            session.NextBeatAt = now + Random.Shared.Next(2000, 8000);
        }
        if (now >= session.NextBeatAt)
        {
            session.NextBeatAt = now + SessionBeatMs;
            FireSession(session, () => BeatAsync(session), "présence");
        }
        if (session.NeedsSync && now >= session.RetryAt && session.Failures < SessionMaxFailures && Interlocked.CompareExchange(ref session.Syncing, 1, 0) == 0)
            FireSession(session, () => RunSessionSyncAsync(session), "synchronisation");
    }

    private void NoteSessionEdit(string path)
    {
        if (_session is not { } session || FindLink(session.ShareId) is not { } link || !StageWorkingCopy.IsSamePath(link.Path, path)) return;
        session.Failures = 0;
        session.AnnouncedProblem = null;
        session.DismissedProblem = null;
        session.PendingProblem = null;
        session.RetryAt = Environment.TickCount64 + SessionSaveDelayMs;
        session.NeedsSync = true;
    }

    private static void ApplySession(DecorSession session, StageEditSessionDto update)
    {
        session.Participants = [.. (update.Participants ?? []).Where(p => p is { UID.Length: > 0 })];
        if (update.ContentRevision <= session.OnlineRevision) return;
        session.OnlineRevision = update.ContentRevision;
        session.Failures = 0;
        session.NeedsSync = true;
    }

    private void FireSession(DecorSession session, Func<Task> operation, string description)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await operation().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Session du décor {ShareId} : {Operation} en échec", session.ShareId, description);
            }
        });
    }

    private async Task BeatAsync(DecorSession session)
    {
        if (Interlocked.CompareExchange(ref session.Beating, 1, 0) != 0) return;
        try
        {
            var update = await _apiController.StageEditTryJoin(session.ShareId).ConfigureAwait(false);
            if (_session != session)
            {
                if (_session?.ShareId != session.ShareId) await _apiController.StageEditLeave(session.ShareId).ConfigureAwait(false);
            }
            else if (update != null)
            {
                UpdateSession(update);
            }
            else if (_apiController.StageEditUnsupported)
            {
                EndSession(session, "Stages.Session.Error.Unsupported");
            }
        }
        finally
        {
            Interlocked.Exchange(ref session.Beating, 0);
        }
    }

    private async Task RunSessionSyncAsync(DecorSession session)
    {
        try
        {
            await RunOperation(() => SyncSessionAsync(session, _lifetime.Token), keepsMessages: true).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref session.Syncing, 0);
        }
    }

    private async Task SyncSessionAsync(DecorSession session, CancellationToken ct)
    {
        if (_session != session) return;
        if (!CanSync(session))
        {
            session.NeedsSync = true;
            return;
        }
        session.NeedsSync = false;
        session.IsSyncing = true;
        _syncedSession = session;
        bool isDone = false;
        try
        {
            isDone = await ExchangeAsync(session, ct).ConfigureAwait(false);
        }
        finally
        {
            session.IsSyncing = false;
            session.HasFailed = !isDone;
            if (isDone)
            {
                if (session.Error != null && string.Equals(LastError, session.Error, StringComparison.Ordinal)) LastError = null;
                session.Error = null;
                session.PendingProblem = null;
                session.Failures = 0;
                session.SyncedAt = DateTime.Now;
            }
            else
            {
                session.Failures++;
                session.RetryAt = Environment.TickCount64 + SessionRetryMs;
                session.NeedsSync = true;
            }
        }
    }

    private bool CanSync(DecorSession session)
        => _apiController.IsConnected && string.Equals(session.Scope, _apiController.AccountScope, StringComparison.Ordinal);

    private async Task<bool> ExchangeAsync(DecorSession session, CancellationToken ct)
    {
        if (FindShared(session.ShareId) is not { } share || FindLink(session.ShareId) is not { IsRetrieved: true } link || !File.Exists(link.Path))
        {
            if (!CanSync(session)) return false;
            EndSession(session, "Stages.Session.Ended.NoCopy");
            return true;
        }

        var stamp = StampOf(link.Path);
        string text = await File.ReadAllTextAsync(link.Path, ct).ConfigureAwait(false);
        return string.Equals(StageWorkingCopy.HashOf(text), link.FileHash, StringComparison.Ordinal)
            ? await PullAsync(session, link, text, stamp, null, ct).ConfigureAwait(false)
            : await PushAsync(session, share, link, ct).ConfigureAwait(false);
    }

    private async Task<bool> PushAsync(DecorSession session, StageShareEntryDto share, StageShareLink link, CancellationToken ct)
    {
        Guid shareId = session.ShareId;
        if (await FindListedAsync(link.Path).ConfigureAwait(false) is not { } stage) return Fail("Stages.Edit.Error.NotListed");
        if (await ReadBaseAsync(link).ConfigureAwait(false) is not { } known) return Fail("Stages.Session.Error.NoBase");

        var online = await ReadOnlineAsync(shareId).ConfigureAwait(false);
        if (online.Content == null || online.Revision == null) return Fail(online.Error ?? NoAnswerError);
        if (!StageWorkingCopy.IsNeutral(online.Content)) return Fail("Stages.Edit.Error.Moved");

        long startedAt = EditTimestamp;
        var published = new PublishedDecor(share.IsOwner ? string.Empty : share.StageName, online.Content.NpcBlock, StageSpots.Of(online.Content, includesOff: true), IsDelegated: !share.IsOwner)
        {
            KnownFiles = known.ModFiles.Concat(session.PreviousBase?.ModFiles ?? []).Where(f => f.IsFile).Select(f => f.Hash).ToHashSet(StringComparer.OrdinalIgnoreCase),
        };
        var build = await BuildPlaintextAsync(stage, share.Location, ct, published, session.AcceptedProblem,
            share.IsOwner ? () => Task.FromResult<IReadOnlyList<Vector3>?>(published.Spots) : null, shareId).ConfigureAwait(false);
        session.PendingProblem = null;
        if (build.Plaintext == null || build.Path == null)
        {
            if (build is { CanOverride: true, ErrorDetail: { } problem })
            {
                if (session.Error != null && string.Equals(LastError, session.Error, StringComparison.Ordinal)) LastError = null;
                session.Failures = SessionMaxFailures;
                if (string.Equals(session.DismissedProblem, problem, StringComparison.Ordinal)) return false;
                session.PendingProblem = problem;
                if (!string.Equals(session.AnnouncedProblem, problem, StringComparison.Ordinal))
                    Notify("Stages.Session.Confirm.Title", Loc.Get("Stages.Session.Confirm.Body", problem), NotificationType.Warning);
                session.AnnouncedProblem = problem;
                return false;
            }
            LastError = build.ErrorDetail ?? Loc.Get(build.ErrorKey ?? "Stages.Error.ParseFailed");
            return false;
        }
        if (build.Skipped > 0)
        {
            LastError = Loc.Get("Stages.Edit.Error.UnreadableResources", build.Skipped);
            return false;
        }

        if (session is { IsBaseUncertain: true, PreviousBase: { } previous }) known = ClosestTo(build.Plaintext, known, previous);

        ProgressStatus = Loc.Get("Stages.Session.Progress.Merging");
        ProgressPercent = 0.80f;
        StageMergeResult? merge = null;
        int? revision = null;
        for (int attempt = 0; attempt < SessionMergeAttempts && revision == null; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var remote = online.Content!;
            merge = await Task.Run(() => StageMerge.Merge(known, build.Plaintext, remote, Normalize, session.Relocated), ct).ConfigureAwait(false);
            if (merge == null) return Fail("Stages.Error.ParseFailed");
            if (merge.AddsNothing)
            {
                revision = online.Revision;
                break;
            }
            if (merge.Content.ModFiles.Count > MaxFileCount || Encoding.UTF8.GetByteCount(merge.Content.DefinitionJson) > MaxDefinitionJsonBytes) return Fail("Stages.Error.TooLarge");
            if (merge.Content.ModFiles.Sum(f => f.Size) > MaxModBytes)
            {
                LastError = Loc.Get("Stages.Error.ModsTooLarge", MaxModBytes >> 20);
                return false;
            }

            var request = new StageShareUploadRequestDto
            {
                ShareId = shareId,
                Location = share.Location,
                Description = share.Description,
                AllowedIndividuals = [.. share.AllowedIndividuals],
                AllowedSyncshells = [.. share.AllowedSyncshells],
                PlaceId = share.PlaceId,
                BaseContentRevision = online.Revision,
                IsDelegated = !share.IsOwner,
            };
            if (!TrySeal(request, merge.Content)) return false;
            var sent = await _apiController.StageShareTryPublish(request).ConfigureAwait(false);
            if (sent is { Status: StageSharePublishStatus.Success })
            {
                revision = sent.ContentRevision;
                break;
            }
            if (sent is not { Status: StageSharePublishStatus.Conflict })
            {
                ReportPublishFailure(shareId, sent, request.IsDelegated);
                return false;
            }
            online = await ReadOnlineAsync(shareId).ConfigureAwait(false);
            if (online.Content == null || online.Revision == null) return Fail(online.Error ?? NoAnswerError);
        }
        if (merge == null || revision is not { } current) return Fail("Stages.Session.Error.Busy");

        SaveLink(link with
        {
            FileHash = build.FileHash,
            NpcHash = StageWorkingCopy.NpcHashOf(merge.Content.NpcBlock),
            BaseRevision = merge.MatchesMine ? current : link.BaseRevision,
        });
        await SaveBaseAsync(shareId, build.FileHash, build.Plaintext).ConfigureAwait(false);
        MarkPublished(shareId, build.Path, startedAt);
        if (StageMerge.ChangedObjects(known, build.Plaintext, Normalize) is { } mine) session.MyObjects.UnionWith(mine.Keys);
        session.OnlineRevision = Math.Max(session.OnlineRevision, current);
        session.IsBaseUncertain = false;
        session.PreviousBase = null;
        _logger.LogInformation("Décor {ShareId} : enregistrement fusionné et envoyé (révision {Revision}, {Overlaps} objet(s) modifié(s) des deux côtés)", shareId, current, merge.Overlaps.Count);

        session.Relocated.UnionWith(merge.Relocated);
        if (merge.Moved.Count > 0)
            Notify("Stages.Session.Moved.Title", Loc.Get("Stages.Session.Moved.Body", DescribeObjects(merge.Moved)), NotificationType.Warning);
        if (merge.Restored.Count > 0)
            Notify("Stages.Session.Restored.Title", Loc.Get("Stages.Session.Restored.Body", DescribeObjects(merge.Restored)), NotificationType.Warning);
        if (merge.Overlaps.Count > 0)
            Notify("Stages.Session.Overlap.Title", Loc.Get("Stages.Session.Overlap.Body", DescribeObjects(merge.Overlaps)), NotificationType.Warning);
        await InternalRefreshAsync().ConfigureAwait(false);

        if (merge.MatchesMine)
        {
            session.IsWaitingForEditor = false;
            return true;
        }
        if (FindLink(shareId) is not { } saved || !File.Exists(saved.Path)) return true;
        var stamp = StampOf(saved.Path);
        string text = await File.ReadAllTextAsync(saved.Path, ct).ConfigureAwait(false);
        if (!string.Equals(StageWorkingCopy.HashOf(text), saved.FileHash, StringComparison.Ordinal))
        {
            session.NeedsSync = true;
            return true;
        }
        return await PullAsync(session, saved, text, stamp, new OnlineDecor(merge.Content, current, null), ct).ConfigureAwait(false);
    }

    private async Task<bool> PullAsync(DecorSession session, StageShareLink link, string text, (DateTime, long) stamp, OnlineDecor? online, CancellationToken ct)
    {
        Guid shareId = session.ShareId;
        if (online == null && link.BaseRevision == session.OnlineRevision)
        {
            session.IsWaitingForEditor = false;
            return true;
        }
        if (_isEditorOpen)
        {
            WaitForEditor(session);
            return true;
        }

        online ??= await ReadOnlineAsync(shareId).ConfigureAwait(false);
        if (online.Content == null || online.Revision is not { } revision) return Fail(online.Error ?? NoAnswerError);
        var known = await ReadBaseAsync(link).ConfigureAwait(false);
        if (await BuildCopyAsync(shareId, online.Content, ct, known == null ? null : (text, known)).ConfigureAwait(false) is not { } updated) return false;

        bool wasEditorOpen = false;
        bool wasEdited = false;
        bool isWritten = await TryWriteCopyAsync(shareId, link.Path, updated, ct, backsUp: !session.HasBackup, canReplace: () =>
        {
            wasEditorOpen = _stagehand.IsEditorOpen();
            wasEdited = StampOf(link.Path) != stamp;
            return !wasEditorOpen && !wasEdited;
        }).ConfigureAwait(false);
        if (!isWritten)
        {
            if (wasEdited)
            {
                session.RetryAt = Environment.TickCount64 + SessionSaveDelayMs;
                session.NeedsSync = true;
                return true;
            }
            if (!wasEditorOpen) return Fail("Stages.Edit.Error.Write");
            WaitForEditor(session);
            return true;
        }

        session.WrittenAt = Environment.TickCount64;
        session.HasBackup = true;
        session.Relocated.Clear();
        session.PreviousBase = known;
        session.IsBaseUncertain = false;
        session.IsWaitingForEditor = false;
        session.OnlineRevision = Math.Max(session.OnlineRevision, revision);
        string hash = StageWorkingCopy.HashOf(updated);
        SaveLink(link with { FileHash = hash, NpcHash = StageWorkingCopy.NpcHashOf(online.Content.NpcBlock), BaseRevision = revision });
        await SaveBaseAsync(shareId, hash, online.Content).ConfigureAwait(false);
        ForgetEdits(shareId);
        await InternalRefreshAsync().ConfigureAwait(false);

        if (known == null || StageMerge.ChangedObjects(known, online.Content, Normalize) is not { } changed) return true;
        List<string> touched = [.. changed.Where(c => session.MyObjects.Contains(c.Key)).Select(c => c.Value)];
        session.MyObjects.ExceptWith(changed.Keys);
        _logger.LogInformation("Décor {ShareId} : {Count} objet(s) reçu(s) (révision {Revision})", shareId, changed.Count, revision);
        if (touched.Count > 0) Notify("Stages.Session.Touched.Title", Loc.Get("Stages.Session.Touched.Body", DescribeObjects(touched)), NotificationType.Info);
        return true;
    }

    private void WaitForEditor(DecorSession session)
    {
        if (session.IsWaitingForEditor) return;
        session.IsWaitingForEditor = true;
        Notify("Stages.Session.Waiting.Title", Loc.Get("Stages.Session.Waiting.Body"), NotificationType.Info);
    }

    private Task AcceptProblemAsync(DecorSession session, string problem)
    {
        session.AcceptedProblem = problem;
        session.PendingProblem = null;
        session.Failures = 0;
        return RunOperation(async () =>
        {
            if (_session == session) await SyncSessionAsync(session, _lifetime.Token).ConfigureAwait(false);
            else LastError = problem;
        });
    }

    private static (DateTime, long) StampOf(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? (file.LastWriteTimeUtc, file.Length) : default;
    }

    private bool RefuseInSession(Guid shareId)
    {
        if (!IsInSession(shareId)) return false;
        LastError = Loc.Get("Stages.Session.Error.LeaveFirst");
        return true;
    }

    private bool Fail(string key)
    {
        LastError = Loc.Get(key);
        return false;
    }

    private StageShareEntryDto? FindShared(Guid shareId) => _ownShares.Concat(_delegatedToMe).FirstOrDefault(s => s.Id == shareId);

    private async Task<bool> PrepareSessionCopyAsync(StageShareEntryDto share, CancellationToken ct)
    {
        _retrieveWarning = null;
        if (FindLink(share.Id) is { IsRetrieved: true } link && File.Exists(link.Path))
        {
            if (await ReadBaseAsync(link).ConfigureAwait(false) != null) return true;
            string text = await File.ReadAllTextAsync(link.Path, ct).ConfigureAwait(false);
            if (!string.Equals(StageWorkingCopy.HashOf(text), link.FileHash, StringComparison.Ordinal))
            {
                _localChanges[share.Id] = 0;
                return Fail(LocalChangesError);
            }
        }
        else if (IsRepublishPending(share.Id))
        {
            return Fail("Stages.Session.Error.PublishFirst");
        }

        await RetrieveInternalAsync(share.Id, discardLocalChanges: false, ct).ConfigureAwait(false);
        return LastError == null;
    }

    private async Task CloseSessionAsync(DecorSession session)
    {
        if (_session == session) _session = null;
        ReleaseSession(session);
        await _apiController.StageEditLeave(session.ShareId).ConfigureAwait(false);
        _logger.LogInformation("Décor {ShareId} : session à plusieurs quittée", session.ShareId);
    }

    private void EndSession(DecorSession session, string? reasonKey)
    {
        if (_session != session) return;
        _session = null;
        ReleaseSession(session);
        FireSession(session, () => IsInSession(session.ShareId) ? Task.CompletedTask : _apiController.StageEditLeave(session.ShareId), "départ");
        _logger.LogInformation("Décor {ShareId} : session à plusieurs terminée ({Reason})", session.ShareId, reasonKey ?? "sans avis");
        if (reasonKey != null) Notify("Stages.Session.Ended.Title", Loc.Get(reasonKey), NotificationType.Warning);
    }

    private void EndSessionOf(Guid shareId)
    {
        if (_session is { } session && session.ShareId == shareId) EndSession(session, null);
    }

    private void ReleaseSession(DecorSession session)
    {
        if (session.OwnPath is { } path && _unsentNpcs.ContainsKey(path)) MarkSourceEdited(path, EditTimestamp);
    }

    private static StageSharePlaintextV1 ClosestTo(StageSharePlaintextV1 mine, StageSharePlaintextV1 current, StageSharePlaintextV1 previous)
    {
        int fromCurrent = StageMerge.ChangedObjects(current, mine, Normalize)?.Count ?? int.MaxValue;
        int fromPrevious = StageMerge.ChangedObjects(previous, mine, Normalize)?.Count ?? int.MaxValue;
        return fromPrevious < fromCurrent ? previous : current;
    }

    private static string? Normalize(string definition)
    {
        try
        {
            return StageDefinition.TryParseDefinitionString(definition, out StageDefinition? parsed) ? parsed.ToDefinitionString() : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string DescribeObjects(IReadOnlyCollection<string> names)
    {
        List<string> shown = [.. names.Select(n => n.Length == 0 ? Loc.Get("Stages.Session.Unnamed") : n).Distinct(StringComparer.Ordinal).Take(MaxOverlapNames)];
        string text = string.Join(", ", shown);
        return names.Count > shown.Count ? Loc.Get("Stages.Session.AndOthers", text, names.Count - shown.Count) : text;
    }

    private string BaseFolder => Path.Combine(_configService.ConfigurationDirectory, BaseFolderName);

    private static string BasePrefix(Guid shareId) => shareId.ToString("N", CultureInfo.InvariantCulture) + "-";

    private static string BaseName(Guid shareId, string fileHash) => BasePrefix(shareId) + fileHash + ".bin";

    private async Task SaveBaseAsync(Guid shareId, string fileHash, StageSharePlaintextV1 content)
    {
        if (fileHash.Length == 0) return;
        try
        {
            Directory.CreateDirectory(BaseFolder);
            await File.WriteAllBytesAsync(Path.Combine(BaseFolder, BaseName(shareId, fileHash)), StageSharePayloadCodec.Encode(content)).ConfigureAwait(false);
            DeleteBases(shareId, fileHash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Version de référence du décor {ShareId} non enregistrée", shareId);
        }
    }

    private async Task<StageSharePlaintextV1?> ReadBaseAsync(StageShareLink link)
    {
        string path = Path.Combine(BaseFolder, BaseName(link.ShareId, link.FileHash));
        if (link.FileHash.Length == 0 || !File.Exists(path)) return null;
        try
        {
            return StageSharePayloadCodec.TryDecode(await File.ReadAllBytesAsync(path).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Version de référence du décor {ShareId} illisible", link.ShareId);
            return null;
        }
    }

    private void DeleteBases(Guid shareId, string? exceptHash)
    {
        if (!Directory.Exists(BaseFolder)) return;
        var kept = _configService.Current.StageShareLinks.Where(l => l.ShareId == shareId).Select(l => BaseName(shareId, l.FileHash)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (exceptHash != null) kept.Add(BaseName(shareId, exceptHash));
        foreach (string file in Directory.EnumerateFiles(BaseFolder, BasePrefix(shareId) + "*.bin").ToList())
        {
            if (!kept.Contains(Path.GetFileName(file))) DeleteQuietly(file);
        }
    }
}
