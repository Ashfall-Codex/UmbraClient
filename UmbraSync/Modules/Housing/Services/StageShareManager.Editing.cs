using Microsoft.Extensions.Logging;
using Stagehand.Api;
using Stagehand.Definitions;
using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using UmbraSync.API.Dto.StageShare;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.Services.Mediator;
using UmbraSync.Utils;

namespace UmbraSync.Modules.Housing.Services;

public sealed partial class StageShareManager
{
    private const string BackupFolderName = "stage_backups";
    private const string NoAnswerError = "Stages.Edit.Error.NoAnswer";
    private const string UnsupportedError = "Stages.Edit.Error.Unsupported";
    private const string NoLongerError = "Stages.Edit.Error.NoLonger";
    private const string LocalChangesError = "Stages.Edit.Error.LocalChanges";
    private const int ListingAttempts = 5;
    private const int ListingDelayMs = 1000;

    internal sealed record PublishedDecor(string StageName, byte[]? NpcBlock, IReadOnlyList<Vector3> Spots, bool IsDelegated)
    {
        public IReadOnlySet<string> KnownFiles { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record OnlineDecor(StageSharePlaintextV1? Content, int? Revision, string? Error);

    private readonly ConcurrentDictionary<Guid, byte> _conflicts = new();
    private readonly ConcurrentDictionary<Guid, byte> _localChanges = new();
    private string? _retrieveWarning;
    private readonly HousingVisitScope _lifetime = new();
    private volatile IReadOnlyList<StageShareEntryDto> _delegatedToMe = [];
    private volatile IReadOnlySet<Guid> _covered = new HashSet<Guid>();
    private volatile bool _isEditorOpen;
    private volatile bool _isRestorePending;
    private int _copiesVersion;

    public IReadOnlyList<StageShareEntryDto> DelegatedToMe => _delegatedToMe;
    public bool IsCoEditingUnsupported => _apiController.CoEditingUnsupported;
    public int CopiesVersion => Volatile.Read(ref _copiesVersion);
    public bool HasCopiesHere => _availableStages.Any(s => FindLink(s.Id) is { IsDelegated: true });

    public bool IsConflictPending(Guid shareId) => _conflicts.ContainsKey(shareId);

    public bool IsLocalChangePending(Guid shareId) => _localChanges.ContainsKey(shareId);

    public bool IsCoveredByCopy(Guid shareId) => _covered.Contains(shareId);

    public StageShareLink? GetWorkingCopy(Guid shareId) => FindLink(shareId);

    public string? GetWorkingPath(Guid shareId, bool isDelegated)
    {
        if (!isDelegated) return GetSourceFile(shareId);
        return FindLink(shareId) is { IsDelegated: true } copy ? copy.Path : null;
    }

    public bool IsOnlineNewer(StageShareEntryDto share)
        => share.ContentRevision is { } online && FindLink(share.Id)?.BaseRevision is { } known && online > known;

    public bool IsReplacedOnline(StageShareEntryDto share)
        => IsOnlineNewer(share) || (share.LastEditorUid is { Length: > 0 } && FindLink(share.Id)?.BaseRevision != share.ContentRevision);

    public void DismissEditPrompts(Guid shareId)
    {
        _conflicts.TryRemove(shareId, out _);
        _localChanges.TryRemove(shareId, out _);
    }

    public void NoteEditorOpen(bool isOpen) => _isEditorOpen = isOpen;

    private StageShareLink? FindLink(Guid shareId) => StageWorkingCopy.Find(_configService.Current.StageShareLinks, shareId, _apiController.AccountScope);

    private Dictionary<string, string> LinkedFiles()
    {
        string scope = _apiController.AccountScope;
        return _configService.Current.StageShareLinks.Where(l => string.Equals(l.Scope, scope, StringComparison.Ordinal))
            .GroupBy(l => l.ShareId).ToDictionary(g => g.Key.ToString(), g => g.Last().Path, StringComparer.Ordinal);
    }

    private void SaveLink(StageShareLink link)
    {
        _configService.Current.StageShareLinks = StageWorkingCopy.With(_configService.Current.StageShareLinks, link);
        if (!link.IsDelegated) _configService.Current.StageShareSourceFiles[link.ShareId.ToString()] = link.Path;
        _configService.Save();
        Interlocked.Increment(ref _copiesVersion);
    }

    private bool RemoveLink(Guid shareId, string scope)
    {
        var kept = StageWorkingCopy.Without(_configService.Current.StageShareLinks, shareId, scope);
        if (kept.Count == _configService.Current.StageShareLinks.Count) return false;
        _configService.Current.StageShareLinks = kept;
        DeleteBases(shareId, null);
        Interlocked.Increment(ref _copiesVersion);
        return true;
    }

    public async Task RefreshDelegationsAsync()
    {
        await _operationSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_disposed) await RefreshDelegatedInternalAsync(announceRevoked: true).ConfigureAwait(false);
        }
        finally
        {
            _operationSemaphore.Release();
        }
    }

    private async Task<bool> RefreshDelegatedInternalAsync(bool announceRevoked)
    {
        string scope = _apiController.AccountScope;
        var delegated = await _apiController.StageShareReadDelegatedToMe().ConfigureAwait(false);
        if (delegated == null || scope.Length == 0 || !string.Equals(scope, _apiController.AccountScope, StringComparison.Ordinal)) return false;

        List<StageShareEntryDto> shares = [.. delegated.Where(s => s is { IsOwner: false })];
        _delegatedToMe = shares;

        var config = _configService.Current;
        string prefix = scope + "|";
        var granted = shares.ToDictionary(s => prefix + s.Id.ToString("N", CultureInfo.InvariantCulture), StringComparer.Ordinal);
        var fresh = granted.Where(g => !config.KnownDelegatedStages.Contains(g.Key)).Select(g => g.Value).ToList();
        var known = config.KnownDelegatedStages.Where(k => !k.StartsWith(prefix, StringComparison.Ordinal)).Concat(granted.Keys).ToHashSet(StringComparer.Ordinal);
        var revoked = StageWorkingCopy.Revoked(config.StageShareLinks, shares.Select(s => s.Id).ToHashSet(), scope);
        if (!known.SetEquals(config.KnownDelegatedStages) || revoked.Count > 0)
        {
            config.KnownDelegatedStages = known;
            foreach (var link in revoked)
            {
                EndSessionOf(link.ShareId);
                RemoveLink(link.ShareId, scope);
            }
            _configService.Save();
        }

        foreach (var share in fresh) NotifyDelegated(share);
        foreach (var link in revoked)
        {
            _logger.LogInformation("Décor {ShareId} : modification plus autorisée, copie locale conservée et déliée", link.ShareId);
            ForgetEdits(link.ShareId);
            DismissEditPrompts(link.ShareId);
            if (announceRevoked) Notify("Stages.Edit.Revoked.Title", Loc.Get("Stages.Edit.Revoked.Body", Path.GetFileNameWithoutExtension(link.Path)), NotificationType.Warning);
        }
        return true;
    }

    private void NotifyDelegated(StageShareEntryDto share)
    {
        string owner = string.IsNullOrWhiteSpace(share.OwnerAlias) ? share.OwnerUid : share.OwnerAlias;
        Notify("Stages.Edit.Granted.Title", Loc.Get("Stages.Edit.Granted.Body", owner, share.StageName), NotificationType.Info);
    }

    private void Notify(string titleKey, string body, NotificationType type)
        => _mediator.Publish(new NotificationMessage(Loc.Get(titleKey), body, type, TimeSpan.FromSeconds(10)));

    private async Task<OnlineDecor> ReadOnlineAsync(Guid shareId)
    {
        var payload = await _apiController.StageShareDownload(shareId).ConfigureAwait(false);
        if (payload == null) return new OnlineDecor(null, null, _apiController.IsConnected ? NoLongerError : NoAnswerError);
        if (payload.CipherData == null || payload.Nonce == null || payload.Salt == null || payload.Tag == null) return new OnlineDecor(null, null, UnreadableError);
        try
        {
            var content = StageSharePayloadCodec.TryDecode(Decrypt(payload));
            return new OnlineDecor(content, payload.ContentRevision, content == null ? UnreadableError : null);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            _logger.LogWarning(ex, "Déchiffrement du Stage {ShareId} impossible", shareId);
            return new OnlineDecor(null, payload.ContentRevision, "Stages.Error.DecryptFailed");
        }
    }

    private async Task<IReadOnlyList<Vector3>?> ReadPublishedSpotsAsync(Guid shareId)
        => (await ReadOnlineAsync(shareId).ConfigureAwait(false)).Content is { } content ? StageSpots.Of(content, includesOff: true) : null;

    public string AuthorOf(Guid shareId) => ShareAuthors.Of(_configService, shareId);

    public bool HasKnownVersion(Guid shareId) => FindLink(shareId)?.BaseRevision != null;

    private void ReportConflict(Guid shareId)
    {
        _conflicts[shareId] = 0;
        LastError = Loc.Get(HasKnownVersion(shareId) ? "Stages.Edit.Error.Conflict" : "Stages.Edit.Error.UnknownVersion");
    }

    private void ReportPublishFailure(Guid shareId, StageSharePublishResultDto? result, bool isDelegated, bool isCreation = false)
    {
        _logger.LogWarning("Publication du Stage {ShareId} refusée : {Status}", shareId, result?.Status.ToString() ?? "sans réponse");
        if (result?.Status == StageSharePublishStatus.Conflict)
        {
            ReportConflict(shareId);
            return;
        }

        LastError = Loc.Get(result?.Status switch
        {
            StageSharePublishStatus.Forbidden => isCreation ? "Places.Error.ServerLimit" : "Stages.Edit.Error.Forbidden",
            StageSharePublishStatus.NotFound => "Stages.Edit.Error.NotFound",
            StageSharePublishStatus.Invalid => "Stages.Edit.Error.Invalid",
            _ => isDelegated && _apiController.CoEditingUnsupported ? UnsupportedError : NoAnswerError,
        });
    }

    private async Task<StageSharePublishResultDto?> SendAsync(StageShareUploadRequestDto request)
    {
        if (!_apiController.CoEditingUnsupported || request.IsDelegated)
        {
            var result = await _apiController.StageShareTryPublish(request).ConfigureAwait(false);
            if (result != null || request.IsDelegated || !_apiController.CoEditingUnsupported) return result;
        }

        if (!_apiController.IsConnected) return null;
        await _apiController.StageShareUpload(request).ConfigureAwait(false);
        return new StageSharePublishResultDto { Status = StageSharePublishStatus.Success, ContentRevision = -1 };
    }

    private async Task<bool> PrepareOwnUpdateAsync(StageShareUploadRequestDto request, LocalStageDefinition stage, bool overwrite)
    {
        var shares = await _apiController.StageShareReadOwn().ConfigureAwait(false);
        var share = (shares ?? _ownShares).FirstOrDefault(s => s.Id == request.ShareId);
        if (share == null)
        {
            LastError = Loc.Get(shares == null ? NoAnswerError : "Stages.Edit.Error.NotFound");
            return false;
        }

        request.PlaceId ??= share.PlaceId;
        var baseRevision = StageWorkingCopy.BaseFor(FindLink(share.Id), ResolveLocalStagePath(stage) ?? string.Empty, share.ContentRevision,
            share.ContentRevision == 0, overwrite);
        if (baseRevision.IsConflict)
        {
            ReportConflict(share.Id);
            return false;
        }
        request.BaseContentRevision = baseRevision.Value;
        return true;
    }

    public Task PublishEditedAsync(Guid shareId, bool overwrite = false, CancellationToken ct = default)
    {
        return RunOperation(async () =>
        {
            DismissEditPrompts(shareId);
            if (RefuseInSession(shareId)) return;
            if (FindLink(shareId) is not { IsDelegated: true } link)
            {
                LastError = Loc.Get("Stages.Edit.Error.NoCopy");
                return;
            }
            if (!File.Exists(link.Path))
            {
                LastError = Loc.Get("Stages.Error.FileNotFound");
                return;
            }
            if (!await RefreshDelegatedInternalAsync(announceRevoked: true).ConfigureAwait(false))
            {
                LastError = Loc.Get(_apiController.CoEditingUnsupported ? UnsupportedError : NoAnswerError);
                return;
            }
            if (_delegatedToMe.FirstOrDefault(s => s.Id == shareId) is not { } share)
            {
                LastError = Loc.Get(NoLongerError);
                return;
            }
            if (await FindListedAsync(link.Path).ConfigureAwait(false) is not { } stage)
            {
                LastError = Loc.Get("Stages.Edit.Error.NotListed");
                return;
            }

            var online = await ReadOnlineAsync(shareId).ConfigureAwait(false);
            if (online.Content == null || online.Revision == null)
            {
                LastError = Loc.Get(online.Error ?? UnsupportedError);
                return;
            }
            var baseRevision = StageWorkingCopy.BaseFor(link, link.Path, online.Revision, canAdoptOnline: false, overwrite);
            if (baseRevision.IsConflict)
            {
                ReportConflict(shareId);
                return;
            }
            if (!StageWorkingCopy.IsNeutral(online.Content))
            {
                LastError = Loc.Get("Stages.Edit.Error.Moved");
                return;
            }

            ct.ThrowIfCancellationRequested();
            var published = new PublishedDecor(string.IsNullOrWhiteSpace(share.StageName) ? online.Content.StageName : share.StageName,
                online.Content.NpcBlock, StageSpots.Of(online.Content, includesOff: true), IsDelegated: true);
            await PublishInternalAsync(stage, new StageShareUploadRequestDto
            {
                ShareId = shareId,
                Location = share.Location,
                Description = share.Description,
                BaseContentRevision = baseRevision.Value,
                IsDelegated = true,
            }, published, ct).ConfigureAwait(false);
        });
    }

    public async Task<LocalStageDefinition?> FindListedAsync(string path)
    {
        foreach (var stage in await GetLocalStagesAsync().ConfigureAwait(false))
        {
            if (StageWorkingCopy.IsSamePath(ResolveLocalStagePath(stage), path)) return stage;
        }
        return null;
    }

    public Task RetrieveAsync(Guid shareId, bool discardLocalChanges = false, CancellationToken ct = default)
        => RunOperation(() => RefuseInSession(shareId) ? Task.CompletedTask : RetrieveInternalAsync(shareId, discardLocalChanges, ct));

    public Task RestoreOnlineAsync(Guid shareId, CancellationToken ct = default)
        => RunOperation(() => RefuseInSession(shareId) ? Task.CompletedTask : RetrieveInternalAsync(shareId, discardLocalChanges: true, ct, discardLocalNpcs: true));

    private string? LocalNpcHashOf(string? path)
        => path != null && _decorNpcStore.FindBySource(path) is { } decor ? SceneEdits.ContentOf(decor.Scene.Entries) : null;

    private bool HasUnsentNpcs(StageShareLink? link, string path)
        => link?.LocalNpcHash is { } sent ? !string.Equals(sent, LocalNpcHashOf(path), StringComparison.Ordinal) : _unsentNpcs.ContainsKey(path);

    private async Task RetrieveInternalAsync(Guid shareId, bool discardLocalChanges, CancellationToken ct, bool discardLocalNpcs = false)
    {
        DismissEditPrompts(shareId);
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
        string scope = _apiController.AccountScope;
        if (_ownShares.Concat(_delegatedToMe).FirstOrDefault(s => s.Id == shareId) is not { } share || scope.Length == 0)
        {
            LastError = Loc.Get(NoLongerError);
            return;
        }
        if (await FindCopyFolderAsync().ConfigureAwait(false) is not { } folder)
        {
            LastError = Loc.Get("Stages.Edit.Error.NeedFolder");
            return;
        }

        var link = FindLink(shareId);
        string? current = link is { IsRetrieved: true } && StageWorkingCopy.IsInside(folder, link.Path) && File.Exists(link.Path) ? link.Path : null;
        if (current != null && !await CanReplaceAsync(link!, discardLocalChanges, ct).ConfigureAwait(false)) return;

        ProgressStatus = Loc.Get("Stages.Progress.Downloading");
        ProgressPercent = 0.10f;
        var online = await ReadOnlineAsync(shareId).ConfigureAwait(false);
        if (online.Content == null || online.Revision == null)
        {
            LastError = Loc.Get(online.Error ?? UnsupportedError);
            return;
        }
        if (await BuildCopyAsync(shareId, online.Content, ct).ConfigureAwait(false) is not { } text) return;

        string? previous = share.IsOwner ? current ?? GetSourceFile(shareId) : null;
        bool hasLocalNpcs = previous != null && _decorNpcStore.FindBySource(previous) != null;
        bool keepsLocalNpcs = hasLocalNpcs && StageWorkingCopy.HasSameNpcs(link, online.Content.NpcBlock) && !(discardLocalNpcs && HasUnsentNpcs(link, previous!));
        string? replaced = hasLocalNpcs && !keepsLocalNpcs ? current : null;
        if (replaced != null) current = null;
        if (current != null && !await CanReplaceAsync(link!, discardLocalChanges, ct).ConfigureAwait(false)) return;

        ProgressStatus = Loc.Get("Stages.Edit.Progress.Writing");
        ProgressPercent = 0.90f;
        string? path = current ?? StageWorkingCopy.NewPath(folder, StageWorkingCopy.FileNameFor(share.StageName, shareId), File.Exists);
        if (path == null || !await TryWriteCopyAsync(shareId, path, text, ct).ConfigureAwait(false))
        {
            LastError = Loc.Get("Stages.Edit.Error.Write");
            return;
        }

        var saved = new StageShareLink
        {
            ShareId = shareId,
            Scope = scope,
            Path = path,
            OriginalPath = replaced ?? (link is { IsRetrieved: true } ? link.OriginalPath : previous),
            FileHash = StageWorkingCopy.HashOf(text),
            NpcHash = StageWorkingCopy.NpcHashOf(online.Content.NpcBlock),
            LocalNpcHash = keepsLocalNpcs ? link?.LocalNpcHash : null,
            BaseRevision = online.Revision,
            IsDelegated = !share.IsOwner,
            IsRetrieved = true,
        };
        SaveLink(saved);
        ForgetEdits(shareId);
        await SaveBaseAsync(shareId, saved.FileHash, online.Content).ConfigureAwait(false);

        string? listed = await WaitForListingAsync(path).ConfigureAwait(false);
        if (listed != null && !string.Equals(listed, path, StringComparison.Ordinal))
        {
            saved = saved with { Path = listed };
            SaveLink(saved);
        }
        if (keepsLocalNpcs && current == null) _decorNpcStore.CopyScene(previous!, saved.Path);
        string message = Loc.Get(current == null ? "Stages.Edit.Success.Retrieved" : "Stages.Edit.Success.Replaced");
        string? notListed = listed == null ? Loc.Get("Stages.Edit.Success.NotListed") : null;
        string? onlineNpcs = hasLocalNpcs && !keepsLocalNpcs ? Loc.Get("Stages.Edit.Success.OnlineNpcs") : null;
        _retrieveWarning = notListed ?? onlineNpcs;
        LastSuccess = HubSuccess.For(notListed ?? message, Path.GetFileName(path), onlineNpcs);
    }

    private async Task<bool> CanReplaceAsync(StageShareLink link, bool discardLocalChanges, CancellationToken ct)
    {
        if (_isEditorOpen)
        {
            LastError = Loc.Get("Stages.Edit.Error.EditorOpen");
            return false;
        }
        if (discardLocalChanges || !File.Exists(link.Path)) return true;
        string text = await File.ReadAllTextAsync(link.Path, ct).ConfigureAwait(false);
        if (string.Equals(StageWorkingCopy.HashOf(text), link.FileHash, StringComparison.Ordinal)) return true;

        _localChanges[link.ShareId] = 0;
        LastError = Loc.Get(LocalChangesError);
        return false;
    }

    private async Task<string?> FindCopyFolderAsync()
    {
        var files = (await GetLocalStagesAsync().ConfigureAwait(false)).Select(ResolveLocalStagePath)
            .OfType<string>().Where(p => Path.IsPathRooted(p) && File.Exists(p));
        string? library = StageWorkingCopy.LibraryOf(files);
        if (library == null && _configService.Current.StagehandStagesPathOverride is { } chosen && Path.IsPathRooted(chosen) && Directory.Exists(chosen)) library = chosen;
        return library == null ? null : Path.Combine(library, StageWorkingCopy.FolderName);
    }

    private async Task<string?> BuildCopyAsync(Guid shareId, StageSharePlaintextV1 content, CancellationToken ct, (string Text, StageSharePlaintextV1 Content)? local = null)
    {
        try
        {
            if (JsonNode.Parse(content.DefinitionJson) is not JsonObject root)
            {
                LastError = Loc.Get(UnreadableError);
                return null;
            }

            var mods = ModFilesOf(content);
            var problem = StageWorkingCopy.Check(content, root, mods, SupportedFormatVersion, MaxModBytes, GamePathPolicy.IsUnrootedPath, GamePathPolicy.IsFileHash);
            if (problem == StageCopyProblem.None && StageDefinitionRewriter.RestoreResources(root, mods) != mods.Count) problem = StageCopyProblem.Incomplete;
            if (problem != StageCopyProblem.None)
            {
                _logger.LogWarning("Stage {ShareId} non récupéré : {Problem}", shareId, problem);
                LastError = DescribeCopyProblem(problem);
                return null;
            }
            if (local is { } copy && JsonNode.Parse(copy.Text) is { } source)
            {
                var hashes = ModFilesOf(copy.Content).Where(f => f.IsFile).DistinctBy(f => (f.ModpackId, f.GamePath)).ToDictionary(f => (f.ModpackId, f.GamePath), f => f.Hash);
                StageDefinitionRewriter.ReuseEmbedded(root, source, hashes);
            }
            string? text = await EmbedFilesAsync(shareId, root, ct).ConfigureAwait(false);
            if (text != null) _textureLightener.RememberLight(content);
            return text;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Définition de Stage illisible pour {ShareId}", shareId);
            LastError = Loc.Get(UnreadableError);
            return null;
        }
    }

    private async Task<string?> EmbedFilesAsync(Guid shareId, JsonObject root, CancellationToken ct)
    {
        List<StageShareModRef> wanted = [.. StageDefinitionRewriter.EnumerateResources(root)
            .Select(r => new StageShareModRef { Hash = StageDefinitionRewriter.ReadMarker(r.Node) ?? string.Empty, GamePath = r.GamePath })
            .Where(f => f.Hash.Length > 0)];
        var (resolved, missing) = FindFiles(wanted);
        if (missing.Count > 0 && !await DownloadFilesAsync(shareId, missing, resolved, null, _lifetime.Token, ct).ConfigureAwait(false))
        {
            LastError = DescribeCopyProblem(StageCopyProblem.TooLarge);
            return null;
        }

        int absent = wanted.Select(f => f.Hash).Distinct(StringComparer.Ordinal).Count(h => !resolved.ContainsKey(h));
        if (absent == 0)
        {
            var embedded = await Task.Run(() => StageDefinitionRewriter.ResolveMarkers(root, resolved.GetValueOrDefault, MaxModBytes, ct, forEditing: true), ct).ConfigureAwait(false);
            if (embedded.Oversized > 0)
            {
                LastError = DescribeCopyProblem(StageCopyProblem.TooLarge);
                return null;
            }
            absent = wanted.Count - embedded.Resolved;
        }
        if (absent > 0)
        {
            _logger.LogWarning("Stage {ShareId} non récupéré : {Count} fichier(s) de mods absent(s)", shareId, absent);
            LastError = Loc.Get("Stages.Edit.Error.MissingFiles", absent);
            return null;
        }

        StageDefinitionRewriter.DropUnsafeModDirectories(root);
        string text = await Task.Run(() => StageDefinitionRewriter.Serialize(root), ct).ConfigureAwait(false);
        using var written = new MemoryStream(Encoding.UTF8.GetBytes(text));
        if (StageDefinitionRewriter.IsSelfContained(root) && StageDefinition.TryParseJSONStream(written, out StageDefinition? parsed) && parsed != null) return text;

        _logger.LogWarning("Stage {ShareId} non récupéré : fichier final non conforme", shareId);
        LastError = DescribeCopyProblem(StageCopyProblem.Unsafe);
        return null;
    }

    private static string DescribeCopyProblem(StageCopyProblem problem) => problem switch
    {
        StageCopyProblem.NewerFormat => Loc.Get("Stages.Edit.Error.NewerFormat"),
        StageCopyProblem.Moved => Loc.Get("Stages.Edit.Error.Moved"),
        StageCopyProblem.Incomplete => Loc.Get("Stages.Edit.Error.Incomplete"),
        StageCopyProblem.TooLarge => Loc.Get("Stages.Error.ModsTooLarge", MaxModBytes >> 20),
        _ => Loc.Get("Stages.Edit.Error.Unsafe"),
    };

    private async Task<bool> TryWriteCopyAsync(Guid shareId, string path, string text, CancellationToken ct, bool backsUp = true, Func<bool>? canReplace = null)
    {
        string temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(temp, text, ct).ConfigureAwait(false);
            if (backsUp && File.Exists(path)) BackUp(shareId, path);
            if (canReplace == null)
            {
                File.Move(temp, path, overwrite: true);
            }
            else if (!await _dalamudUtil.RunOnFrameworkThread(() =>
                {
                    if (!canReplace()) return false;
                    File.Move(temp, path, overwrite: true);
                    return true;
                }).ConfigureAwait(false))
            {
                return false;
            }
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Écriture de la copie du Stage {ShareId} impossible", shareId);
            return false;
        }
        finally
        {
            DeleteQuietly(temp);
        }
    }

    private void BackUp(Guid shareId, string path)
    {
        string folder = Path.Combine(_configService.ConfigurationDirectory, BackupFolderName);
        Directory.CreateDirectory(folder);
        string prefix = shareId.ToString("N", CultureInfo.InvariantCulture);
        string stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
        File.Copy(path, Path.Combine(folder, $"{prefix}-{stamp}.json"), overwrite: false);
        foreach (string old in Directory.EnumerateFiles(folder, prefix + "-*.json").OrderDescending(StringComparer.Ordinal).Skip(StageWorkingCopy.KeptBackups).ToList())
            DeleteQuietly(old);
    }

    private void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Suppression d'un ancien fichier de décor impossible");
        }
    }

    private async Task<string?> WaitForListingAsync(string path)
    {
        for (int i = 0; i < ListingAttempts; i++)
        {
            await Task.Delay(ListingDelayMs, _lifetime.Token).ConfigureAwait(false);
            if (await FindListedAsync(path).ConfigureAwait(false) is { } stage) return ResolveLocalStagePath(stage);
        }
        return null;
    }

    private async Task CoverAsync(IEnumerable<string> visible, bool isEditorOpen)
    {
        var files = visible.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var copies = _availableStages.Select(s => (Share: s, Link: FindLink(s.Id))).Where(c => c.Link is { IsDelegated: true } link && File.Exists(link.Path))
            .Select(c => new OwnDecor(c.Share.Id, c.Share.PlaceId, c.Share.CreatedUtc, Path.GetFullPath(c.Link!.Path)));
        var covered = OwnDecorPolicy.CoveredByCopies(copies, files, isEditorOpen);
        if (_covered.Any(id => !covered.Contains(id))) _isRestorePending = true;
        _covered = covered;
        foreach (var applied in _appliedStages.Where(a => a.Source == AppliedStageSource.Location && covered.Contains(a.ShareId)).ToList())
            await RemoveAppliedInternalAsync(applied).ConfigureAwait(false);
    }

    private async Task CoverHereAsync()
    {
        List<string> visible = [];
        if (HasCopiesHere)
        {
            foreach (var stage in await GetLocalStagesAsync().ConfigureAwait(false))
            {
                if (stage.IsVisible && ResolveLocalStagePath(stage) is { } path) visible.Add(path);
            }
        }
        await CoverAsync(visible, _isEditorOpen).ConfigureAwait(false);
    }

    private async Task<bool> RestoreUncoveredAsync(long epoch, CancellationToken ct)
    {
        if (!_isRestorePending || AppliedLocation is not { } location) return true;
        if (!await ShowAcceptedAsync(location, epoch, ct).ConfigureAwait(false)) return false;
        _isRestorePending = false;
        return true;
    }
}
