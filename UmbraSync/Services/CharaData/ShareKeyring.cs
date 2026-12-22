using UmbraSync.API.Dto.McdfShare;
using UmbraSync.MareConfiguration;
using UmbraSync.Services.ServerConfiguration;

namespace UmbraSync.Services.CharaData;

public enum RecipientKeyTrust
{
    New,
    Known,
    Changed,
}

public sealed class ShareKeyring(ShareKeysConfigService configService, ServerConfigurationManager serverManager)
{
    private readonly ShareKeysConfigService _configService = configService;
    private readonly ServerConfigurationManager _serverManager = serverManager;
    private readonly Lock _lock = new();

    public byte[]? GetCurrentPublicKey(string uid)
    {
        var secretKey = _serverManager.GetSecretKey(out _);
        if (string.IsNullOrWhiteSpace(secretKey) || string.IsNullOrEmpty(uid)) return null;

        var identity = McdfShareCrypto.DeriveIdentity(secretKey);
        var encoded = Convert.ToBase64String(identity);
        lock (_lock)
        {
            var identities = GetIdentities(uid);
            if (identities.Count == 0 || !string.Equals(identities[^1], encoded, StringComparison.Ordinal))
            {
                List<string> updated = [.. identities.Where(i => !string.Equals(i, encoded, StringComparison.Ordinal)), encoded];
                _configService.Current.Identities[Scope(uid)] = updated;
                _configService.Save();
            }
        }

        return McdfShareCrypto.GetPublicKey(identity);
    }

    public byte[]? OpenEnvelope(McdfShareEnvelopeDto envelope, Guid shareId, string uid)
    {
        List<string> identities;
        lock (_lock)
        {
            identities = [.. GetIdentities(uid)];
        }

        for (int i = identities.Count - 1; i >= 0; i--)
        {
            var key = McdfShareCrypto.Unwrap(envelope, Convert.FromBase64String(identities[i]), shareId, uid);
            if (key != null) return key;
        }

        return null;
    }

    public RecipientKeyTrust Check(string recipientUid, byte[] publicKey)
    {
        lock (_lock)
        {
            if (!_configService.Current.KnownPublicKeys.TryGetValue(Scope(recipientUid), out var known)) return RecipientKeyTrust.New;
            return string.Equals(known, Convert.ToBase64String(publicKey), StringComparison.Ordinal) ? RecipientKeyTrust.Known : RecipientKeyTrust.Changed;
        }
    }

    public void Remember(IEnumerable<(string Uid, byte[] PublicKey)> recipients)
    {
        lock (_lock)
        {
            var changed = false;
            foreach (var (uid, publicKey) in recipients)
            {
                var encoded = Convert.ToBase64String(publicKey);
                if (_configService.Current.KnownPublicKeys.TryGetValue(Scope(uid), out var known) && string.Equals(known, encoded, StringComparison.Ordinal)) continue;
                _configService.Current.KnownPublicKeys[Scope(uid)] = encoded;
                changed = true;
            }

            if (changed) _configService.Save();
        }
    }

    public bool IsSyncshellTrusted(string gid)
    {
        lock (_lock)
        {
            return _configService.Current.TrustedSyncshells.Contains(Scope(gid), StringComparer.Ordinal);
        }
    }

    public void TrustSyncshell(string gid)
    {
        lock (_lock)
        {
            if (_configService.Current.TrustedSyncshells.Contains(Scope(gid), StringComparer.Ordinal)) return;
            _configService.Current.TrustedSyncshells.Add(Scope(gid));
            _configService.Save();
        }
    }

    public int CountTrustedSyncshells()
    {
        lock (_lock)
        {
            return _configService.Current.TrustedSyncshells.Count(IsCurrentServer);
        }
    }

    public void ClearTrustedSyncshells()
    {
        lock (_lock)
        {
            if (_configService.Current.TrustedSyncshells.RemoveAll(IsCurrentServer) > 0) _configService.Save();
        }
    }

    private bool IsCurrentServer(string scoped) => scoped.StartsWith(_serverManager.CurrentApiUrl + "|", StringComparison.Ordinal);

    private List<string> GetIdentities(string uid)
        => _configService.Current.Identities.TryGetValue(Scope(uid), out var identities) ? identities : [];

    private string Scope(string id) => _serverManager.CurrentApiUrl + "|" + id.Trim().ToUpperInvariant();
}
