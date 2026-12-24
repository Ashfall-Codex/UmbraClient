using Microsoft.Extensions.Logging;
using System.Security.Cryptography;
using UmbraSync.API.Dto.McdfShare;
using UmbraSync.Localization;

namespace UmbraSync.Services.CharaData;

public sealed record PendingShareAccess(string Uid, string Alias, byte[] PublicKey, IReadOnlyList<Guid> ShareIds, IReadOnlyList<string> Syncshells, bool KeyChanged);

public sealed partial class McdfShareManager
{
    private const int MaxSharesPerEnvelopeRequest = 200;
    private const int MaxEnvelopesPerRequest = 1000;

    private sealed record PreparedShare(McdfShareUploadRequestDto Request, int WithoutKey);

    private readonly Dictionary<Guid, McdfShareOwnKeyDto> _ownKeys = [];
    private volatile IReadOnlyList<PendingShareAccess> _pendingAccess = [];
    private CancellationTokenSource? _keySessionCts;
    private bool _keyPublished;
    private bool? _serverSupportsEncryption;

    public bool EncryptionUnsupported => _serverSupportsEncryption == false;

    public IReadOnlyList<PendingShareAccess> PendingAccess => _pendingAccess;

    public void StartKeySession()
    {
        ResetKeySession();
        _keySessionCts = new CancellationTokenSource();
        _ = RunKeySessionAsync(_keySessionCts.Token);
    }

    private void ResetKeySession()
    {
        _keySessionCts?.Cancel();
        _keySessionCts?.Dispose();
        _keySessionCts = null;
        _keyPublished = false;
        _serverSupportsEncryption = null;
        _pendingAccess = [];
    }

    private async Task RunKeySessionAsync(CancellationToken token)
    {
        try
        {
            await LeaveOtherScopeAsync(token).ConfigureAwait(false);
            await Task.Delay(Random.Shared.Next(2000, 8000), token).ConfigureAwait(false);
            if (!await EnsureKeyPublishedAsync(token).ConfigureAwait(false)) return;
            if (_configService.Current.EncryptMcdfShares)
                await RunOperation(() => InternalRefreshAsync(token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Déconnexion pendant l'attente.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Publication de la clé de partage échouée");
        }
    }

    private async Task<bool> EnsureKeyPublishedAsync(CancellationToken token)
    {
        if (_keyPublished) return true;

        var publicKey = _keyring.GetCurrentPublicKey(_apiController.UID);
        if (publicKey == null) return false;

        var published = await _apiController.McdfShareKeyPublish(publicKey, token).ConfigureAwait(false);
        _serverSupportsEncryption = published.HasValue;
        _keyPublished = published == true;
        return _keyPublished;
    }

    private static PreparedShare PrepareLegacy(Guid shareId, byte[] mcdfBytes)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        var encrypted = McdfShareCrypto.Encrypt(mcdfBytes, McdfShareCrypto.DeriveLegacyKey(shareId, salt), associatedData: null);
        return new PreparedShare(new McdfShareUploadRequestDto
        {
            CipherData = encrypted.Cipher,
            Nonce = encrypted.Nonce,
            Tag = encrypted.Tag,
            Salt = salt,
            Format = McdfShareFormats.Legacy,
        }, 0);
    }

    private async Task<PreparedShare?> PrepareEndToEndAsync(Guid shareId, byte[] mcdfBytes,
        IReadOnlyList<string> individuals, IReadOnlyList<string> syncshells, CancellationToken token)
    {
        if (!await EnsureKeyPublishedAsync(token).ConfigureAwait(false))
        {
            LastError = Loc.Get(_serverSupportsEncryption == false ? "CharaDataHub.Mcdf.Encryption.ServerUnsupported" : "CharaDataHub.Mcdf.Encryption.NoKey");
            return null;
        }

        var contentKey = McdfShareCrypto.CreateContentKey();
        var recipients = await CreateEnvelopesAsync(contentKey, shareId, individuals, syncshells, token).ConfigureAwait(false);
        if (recipients == null)
        {
            LastError = Loc.Get("CharaDataHub.Mcdf.Encryption.NoKey");
            return null;
        }

        var encrypted = McdfShareCrypto.Encrypt(mcdfBytes, contentKey, McdfShareCrypto.ContentAssociatedData(shareId, _apiController.UID));
        return new PreparedShare(new McdfShareUploadRequestDto
        {
            CipherData = encrypted.Cipher,
            Nonce = encrypted.Nonce,
            Tag = encrypted.Tag,
            Format = McdfShareFormats.EndToEnd,
            Envelopes = recipients.Value.Envelopes,
        }, recipients.Value.WithoutKey);
    }

    private async Task<(List<McdfShareEnvelopeDto> Envelopes, int WithoutKey)?> CreateEnvelopesAsync(byte[] contentKey, Guid shareId,
        IReadOnlyList<string> individuals, IReadOnlyList<string> syncshells, CancellationToken token)
    {
        var ownUid = _apiController.UID;
        var ownPublicKey = _keyring.GetCurrentPublicKey(ownUid);
        var ownEnvelope = ownPublicKey == null ? null : McdfShareCrypto.Wrap(contentKey, ownPublicKey, shareId, ownUid);
        if (ownEnvelope == null) return null;

        List<McdfShareEnvelopeDto> envelopes = [ownEnvelope];
        if (individuals.Count == 0 && syncshells.Count == 0) return (envelopes, 0);

        var keys = await _apiController.McdfShareGetRecipientKeys(new McdfRecipientKeysRequestDto
        {
            Individuals = individuals.ToList(),
            Syncshells = syncshells.ToList(),
        }, token).ConfigureAwait(false);
        if (keys == null) return null;

        List<(string Uid, byte[] PublicKey)> accepted = [];
        foreach (var key in keys.Where(k => IsUsableKey(k.Uid, k.PublicKey) && !IsSelf(k.Uid)).DistinctBy(k => k.Uid, StringComparer.OrdinalIgnoreCase))
        {
            if (_keyring.Check(key.Uid, key.PublicKey) == RecipientKeyTrust.Changed) continue;

            var envelope = McdfShareCrypto.Wrap(contentKey, key.PublicKey, shareId, key.Uid);
            if (envelope == null) continue;
            envelopes.Add(envelope);
            accepted.Add((key.Uid, key.PublicKey));
        }

        _keyring.Remember(accepted);
        var withoutKey = individuals.Count(uid => !IsSelf(uid) && !accepted.Exists(a => string.Equals(a.Uid, uid.Trim(), StringComparison.OrdinalIgnoreCase)));
        return (envelopes, withoutKey);
    }

    private async Task<List<McdfShareEnvelopeDto>> CreateEnvelopesForUpdateAsync(McdfShareUpdateRequestDto request, CancellationToken token)
    {
        if (!_ownKeys.TryGetValue(request.ShareId, out var ownKey)) return [];

        var contentKey = GetOwnContentKey(ownKey);
        if (contentKey == null) return [];

        var result = await CreateEnvelopesAsync(contentKey, request.ShareId, request.AllowedIndividuals, request.AllowedSyncshells, token).ConfigureAwait(false);
        return result?.Envelopes ?? [];
    }

    private byte[]? GetPayloadKey(McdfSharePayloadDto payload)
    {
        if (payload.Envelope != null)
        {
            _ = _keyring.GetCurrentPublicKey(_apiController.UID);
            var key = _keyring.OpenEnvelope(payload.Envelope, payload.ShareId, _apiController.UID);
            if (key != null) return key;
        }

        if (payload.Format != McdfShareFormats.EndToEnd && payload.Salt is { Length: > 0 })
            return McdfShareCrypto.DeriveLegacyKey(payload.ShareId, payload.Salt);

        if (_ownShares.Any(share => share.Id == payload.ShareId)) LastError = Loc.Get("CharaDataHub.Mcdf.Encryption.OwnKeyLost");
        else LastError = Loc.Get(payload.Envelope == null ? "CharaDataHub.Mcdf.Encryption.WaitingForAuthor" : "CharaDataHub.Mcdf.Encryption.KeyLost");
        return null;
    }

    private byte[]? GetOwnContentKey(McdfShareOwnKeyDto ownKey)
    {
        var key = ownKey.Envelope == null ? null : _keyring.OpenEnvelope(ownKey.Envelope, ownKey.ShareId, _apiController.UID);
        if (key != null) return key;
        return IsReadableByServer(ownKey) ? McdfShareCrypto.DeriveLegacyKey(ownKey.ShareId, ownKey.Salt) : null;
    }

    private async Task SyncShareKeysAsync(CancellationToken token)
    {
        if (_ownShares.Count == 0 || !await EnsureKeyPublishedAsync(token).ConfigureAwait(false))
        {
            _ownKeys.Clear();
            _pendingAccess = [];
            return;
        }

        var state = await _apiController.McdfShareGetKeyState(_configService.Current.EncryptMcdfShares, token).ConfigureAwait(false);
        if (state?.Shares == null || state.Pending == null) return;

        _ownKeys.Clear();
        foreach (var share in state.Shares) _ownKeys[share.ShareId] = share;

        var ownPublicKey = _keyring.GetCurrentPublicKey(_apiController.UID);
        List<PendingShareAccess> waiting = [];
        List<(PendingShareAccess Access, IReadOnlyList<Guid> ShareIds)> automatic = [];
        foreach (var pending in state.Pending)
        {
            if (!IsUsableKey(pending.Uid, pending.PublicKey) || pending.ShareIds is not { Count: > 0 }) continue;

            var access = new PendingShareAccess(pending.Uid, pending.Alias, pending.PublicKey, pending.ShareIds, pending.Syncshells ?? [],
                _keyring.Check(pending.Uid, pending.PublicKey) == RecipientKeyTrust.Changed);
            if (IsSelf(pending.Uid))
            {
                if (ownPublicKey != null && ownPublicKey.AsSpan().SequenceEqual(pending.PublicKey)) automatic.Add((access, access.ShareIds));
                continue;
            }

            var allowed = access.KeyChanged ? [] : access.ShareIds.Where(id => CanGrantAutomatically(id, access.Syncshells)).ToList();
            if (allowed.Count > 0) automatic.Add((access, allowed));

            var remaining = access.ShareIds.Except(allowed).Where(_ownKeys.ContainsKey).ToList();
            if (remaining.Count > 0) waiting.Add(access with { ShareIds = remaining });
        }

        if (automatic.Count > 0) await GrantAsync(automatic, token).ConfigureAwait(false);
        _pendingAccess = waiting.OrderBy(w => w.Alias.Length > 0 ? w.Alias : w.Uid, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public Task ApproveAccessAsync(IReadOnlyList<PendingShareAccess> accesses)
    {
        return RunOperation(() => Task.Run(async () =>
        {
            var granted = await GrantAsync(accesses.Select(a => (a, a.ShareIds)).ToList(), CancellationToken.None).ConfigureAwait(false);
            await SyncShareKeysAsync(CancellationToken.None).ConfigureAwait(false);
            if (granted) LastSuccess = Loc.Get("CharaDataHub.Mcdf.Encryption.Approved");
            else LastError = Loc.Get("CharaDataHub.Mcdf.Encryption.ApproveFailed");
        }));
    }

    public Task TrustSyncshellAsync(string gid)
    {
        _keyring.TrustSyncshell(gid);
        return RunOperation(() => SyncShareKeysAsync(CancellationToken.None));
    }

    private async Task<bool> GrantAsync(IReadOnlyList<(PendingShareAccess Access, IReadOnlyList<Guid> ShareIds)> grants, CancellationToken token)
    {
        Dictionary<Guid, byte[]?> contentKeys = [];
        Dictionary<Guid, McdfShareEnvelopesRequestDto> requests = [];
        foreach (var (access, shareIds) in grants)
        {
            foreach (var shareId in shareIds)
            {
                if (!contentKeys.TryGetValue(shareId, out var contentKey))
                {
                    contentKey = _ownKeys.TryGetValue(shareId, out var ownKey) ? GetOwnContentKey(ownKey) : null;
                    contentKeys[shareId] = contentKey;
                }

                var envelope = contentKey == null ? null : McdfShareCrypto.Wrap(contentKey, access.PublicKey, shareId, access.Uid);
                if (envelope == null) continue;

                if (!requests.TryGetValue(shareId, out var request))
                {
                    request = new McdfShareEnvelopesRequestDto { ShareId = shareId };
                    requests[shareId] = request;
                }
                request.Envelopes.Add(envelope);
            }
        }

        if (requests.Count == 0) return false;

        List<McdfShareEnvelopesRequestDto> batch = [];
        foreach (var request in requests.Values)
        {
            if (batch.Count > 0 && (batch.Count == MaxSharesPerEnvelopeRequest || batch.Sum(b => b.Envelopes.Count) + request.Envelopes.Count > MaxEnvelopesPerRequest))
            {
                if (!await _apiController.McdfShareAddEnvelopes(batch, token).ConfigureAwait(false)) return false;
                batch = [];
            }
            batch.Add(request);
        }
        if (!await _apiController.McdfShareAddEnvelopes(batch, token).ConfigureAwait(false)) return false;

        _keyring.Remember(grants.Where(g => !IsSelf(g.Access.Uid)).Select(g => (g.Access.Uid, g.Access.PublicKey)));
        return true;
    }

    private bool CanGrantAutomatically(Guid shareId, IReadOnlyList<string> recipientSyncshells)
    {
        if (!_ownKeys.TryGetValue(shareId, out var ownKey)) return false;
        if (IsReadableByServer(ownKey)) return true;

        var shareSyncshells = _ownShares.Find(s => s.Id == shareId)?.AllowedSyncshells ?? [];
        return recipientSyncshells.Any(gid => shareSyncshells.Contains(gid, StringComparer.OrdinalIgnoreCase) && _keyring.IsSyncshellTrusted(gid));
    }

    private static bool IsReadableByServer(McdfShareOwnKeyDto ownKey) => ownKey.Format != McdfShareFormats.EndToEnd && ownKey.Salt is { Length: > 0 };

    private static bool IsUsableKey(string? uid, byte[]? publicKey) => !string.IsNullOrWhiteSpace(uid) && publicKey is { Length: McdfShareFormats.PublicKeyLength };

    private bool IsSelf(string uid) => string.Equals(uid.Trim(), _apiController.UID, StringComparison.OrdinalIgnoreCase);
}
