using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using UmbraSync.API.Dto;
using UmbraSync.API.Routes;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.Services.Notification;
using UmbraSync.Services.ServerConfiguration;
using UmbraSync.Utils; 
using UmbraSync.Localization;

namespace UmbraSync.WebAPI.SignalR;

public sealed class TokenProvider : IDisposable, IMediatorSubscriber
{
    private readonly DalamudUtilService _dalamudUtil;
    private readonly HttpClient _httpClient;
    private readonly ILogger<TokenProvider> _logger;
    private readonly ServerConfigurationManager _serverManager;
    private readonly NotificationTracker _notificationTracker;
    private static readonly TimeSpan RenewalTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RenewalRetryDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RejectionHold = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RejectedTokenMinAge = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<JwtIdentifier, CachedJwt> _tokenCache = new();
    private readonly SemaphoreSlim _renewGate = new(1, 1);
    private volatile Rejection? _rejection;
    private long _renewalRetryAtTicks;

    private sealed record Rejection(JwtIdentifier Identifier, string Reason, DateTime UntilUtc);

    private readonly record struct RenewalResult(string? Token, string? WellKnown, bool Rejected, string Reason);

    private readonly ConcurrentDictionary<string, string?> _wellKnownCache = new(StringComparer.Ordinal);
    private bool _secretKeyWarned;

    public TokenProvider(ILogger<TokenProvider> logger, ServerConfigurationManager serverManager,
        DalamudUtilService dalamudUtil, MareMediator mareMediator, NotificationTracker notificationTracker)
    {
        _logger = logger;
        _serverManager = serverManager;
        _dalamudUtil = dalamudUtil;
        _notificationTracker = notificationTracker;
        _httpClient = new(
            new HttpClientHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5
            }
        );
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        Mediator = mareMediator;
        Mediator.Subscribe<DalamudLogoutMessage>(this, (_) => ResetState());
        Mediator.Subscribe<DalamudLoginMessage>(this, (_) => ResetState());
        var versionString = ver is null ? "unknown" : $"{ver.Major}.{ver.Minor}.{ver.Build}";
        _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("UmbraSync", versionString));
    }

    public MareMediator Mediator { get; }

    private JwtIdentifier? _lastJwtIdentifier;

    public void Dispose()
    {
        Mediator.UnsubscribeAll(this);
        _httpClient.Dispose();
    }

    private void ResetState()
    {
        _lastJwtIdentifier = null;
        _tokenCache.Clear();
        _wellKnownCache.Clear();
        _secretKeyWarned = false;
        _rejection = null;
        Interlocked.Exchange(ref _renewalRetryAtTicks, 0);
    }

    public async Task<string> GetNewToken(JwtIdentifier identifier, CancellationToken token)
    {
        Uri tokenUri;
        HttpResponseMessage result;

        try
        {
            _logger.LogDebug("GetNewToken: Requesting");

            tokenUri = MareAuth.AuthV2FullPath(new Uri(_serverManager.CurrentApiUrl
                .Replace("wss://", "https://", StringComparison.OrdinalIgnoreCase)
                .Replace("ws://", "http://", StringComparison.OrdinalIgnoreCase)));
            var secretKey = _serverManager.GetSecretKey(out _)!;
            var auth = secretKey.GetHash256();
            result = await _httpClient.PostAsync(tokenUri, new FormUrlEncodedContent([
                new("auth", auth),
                new("charaIdent", await _dalamudUtil.GetPlayerNameHashedAsync().ConfigureAwait(false)),
            ]), token).ConfigureAwait(false);

            if (!result.IsSuccessStatusCode)
            {
                var textResponse = await result.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                _logger.LogWarning("GetNewToken: auth rejetée par le serveur ({status}): {body}", (int)result.StatusCode, textResponse);
                Mediator.Publish(new NotificationMessage(Loc.Get("Notification.Connection.AuthFailed.Title"), Loc.Get("Notification.Connection.AuthFailed.Body"), NotificationType.Error));
                _notificationTracker.Upsert(NotificationEntry.AuthTokenRefreshFailed());
                Mediator.Publish(new DisconnectedMessage());
                throw new MareAuthFailureException(textResponse);
            }

            var response = await result.Content.ReadFromJsonAsync<AuthReplyDto>(token).ConfigureAwait(false) ?? new();
            if (string.IsNullOrEmpty(response.Token))
                throw new HttpRequestException("Authentication reply did not contain a token");

            _tokenCache[identifier] = CachedJwt.Create(response.Token, DateTime.UtcNow);
            _wellKnownCache[_serverManager.CurrentApiUrl] = response.WellKnown;
            _rejection = null;
            return response.Token;
        }
        catch (HttpRequestException ex)
        {
            _tokenCache.TryRemove(identifier, out _);
            _wellKnownCache.TryRemove(_serverManager.CurrentApiUrl, out _);

            _logger.LogError(ex, "GetNewToken: Failure to get token");

            if (ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                Mediator.Publish(new NotificationMessage(Loc.Get("Notification.Connection.AuthFailed.Title"), Loc.Get("Notification.Connection.AuthFailed.Body"), NotificationType.Error));
                _notificationTracker.Upsert(NotificationEntry.AuthTokenRefreshFailed());
                Mediator.Publish(new DisconnectedMessage());
                throw new MareAuthFailureException(ex.Message);
            }

            throw new HttpRequestException("Failed to acquire authentication token from server", ex);
        }
    }

    private async Task<JwtIdentifier?> GetIdentifier()
    {
        JwtIdentifier jwtIdentifier;
        try
        {
            var playerIdentifier = await _dalamudUtil.GetPlayerNameHashedAsync().ConfigureAwait(false);

            if (string.IsNullOrEmpty(playerIdentifier))
            {
                _logger.LogTrace("GetIdentifier: PlayerIdentifier was null, returning last identifier {identifier}", _lastJwtIdentifier);
                return _lastJwtIdentifier;
            }

            var secretKey = _serverManager.GetSecretKey(out var hasMultiple);
            if (hasMultiple || string.IsNullOrWhiteSpace(secretKey))
            {
                if (!_secretKeyWarned)
                {
                    _logger.LogWarning("GetIdentifier: no usable secret key configured for current character, skipping token generation");
                    _secretKeyWarned = true;
                }
                return null;
            }

            jwtIdentifier = new(_serverManager.CurrentApiUrl,
                                playerIdentifier,
                                secretKey);
            _lastJwtIdentifier = jwtIdentifier;
        }
        catch (Exception ex)
        {
            if (_lastJwtIdentifier == null)
            {
                _logger.LogError("GetIdentifier: No last identifier found, aborting");
                return null;
            }

            _logger.LogWarning(ex, "GetIdentifier: Could not get JwtIdentifier for some reason or another, reusing last identifier {identifier}", _lastJwtIdentifier);
            jwtIdentifier = _lastJwtIdentifier;
        }

        _logger.LogDebug("GetIdentifier: Using identifier {identifier}", jwtIdentifier);
        return jwtIdentifier;
    }

    public async Task<string?> GetToken(CancellationToken ct = default)
    {
        JwtIdentifier? jwtIdentifier = await GetIdentifier().ConfigureAwait(false);
        if (jwtIdentifier == null) return null;

        if (_tokenCache.TryGetValue(jwtIdentifier, out CachedJwt? cached))
        {
            return cached.IsDue(DateTime.UtcNow)
                ? await RenewAsync(jwtIdentifier, cached, ct).ConfigureAwait(false)
                : cached.Token;
        }

        ThrowIfRejected(jwtIdentifier);
        throw new InvalidOperationException("No token present");
    }

    public async Task<string?> GetOrUpdateToken(CancellationToken ct)
    {
        JwtIdentifier? jwtIdentifier = await GetIdentifier().ConfigureAwait(false);
        if (jwtIdentifier == null) return null;

        if (_tokenCache.TryGetValue(jwtIdentifier, out CachedJwt? cached))
        {
            return cached.IsDue(DateTime.UtcNow)
                ? await RenewAsync(jwtIdentifier, cached, ct).ConfigureAwait(false)
                : cached.Token;
        }

        ThrowIfRejected(jwtIdentifier);
        _logger.LogTrace("GetOrUpdate: Getting new token");
        return await GetNewToken(jwtIdentifier, ct).ConfigureAwait(false);
    }

    public void ReportRejected(string? rejectedToken = null)
    {
        DateTime now = DateTime.UtcNow;
        foreach (KeyValuePair<JwtIdentifier, CachedJwt> entry in _tokenCache)
        {
            CachedJwt cached = entry.Value;
            if (rejectedToken != null && !string.Equals(cached.Token, rejectedToken, StringComparison.Ordinal)) continue;
            if (cached.IsDue(now) || now - cached.ObtainedUtc < RejectedTokenMinAge) continue;

            _tokenCache.TryUpdate(entry.Key, cached with { RenewAfter = TimeSpan.Zero }, cached);
        }
    }

    public bool HasStaleToken()
    {
        JwtIdentifier? identifier = _lastJwtIdentifier;
        return identifier != null
            && _tokenCache.TryGetValue(identifier, out CachedJwt? cached)
            && cached.IsDue(DateTime.UtcNow);
    }

    private void ThrowIfRejected(JwtIdentifier identifier)
    {
        Rejection? rejection = _rejection;
        if (rejection != null && rejection.Identifier == identifier && DateTime.UtcNow < rejection.UntilUtc)
            throw new MareAuthFailureException(rejection.Reason);
    }

    private async Task<string> RenewAsync(JwtIdentifier identifier, CachedJwt stale, CancellationToken ct)
    {
        string reason;
        await _renewGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfRejected(identifier);

            if (!_tokenCache.TryGetValue(identifier, out CachedJwt? current))
                return stale.Token;

            DateTime now = DateTime.UtcNow;
            if (!current.IsDue(now) || now.Ticks < Interlocked.Read(ref _renewalRetryAtTicks))
                return current.Token;

            RenewalResult result = await RequestRenewalAsync(identifier, ct).ConfigureAwait(false);
            if (!result.Rejected)
            {
                if (string.IsNullOrEmpty(result.Token))
                {
                    Interlocked.Exchange(ref _renewalRetryAtTicks, (DateTime.UtcNow + RenewalRetryDelay).Ticks);
                    return current.Token;
                }

                _tokenCache[identifier] = CachedJwt.Create(result.Token, DateTime.UtcNow);
                _wellKnownCache[identifier.ApiUrl] = result.WellKnown;
                _logger.LogDebug("Jeton renouvelé avant expiration");
                return result.Token;
            }

            _tokenCache.TryRemove(identifier, out _);
            reason = result.Reason;
            _rejection = new Rejection(identifier, reason, DateTime.UtcNow + RejectionHold);
        }
        finally
        {
            _renewGate.Release();
        }

        _logger.LogWarning("Renouvellement du jeton refusé par le serveur d'authentification");
        Mediator.Publish(new NotificationMessage(Loc.Get("Notification.Connection.AuthFailed.Title"), Loc.Get("Notification.Connection.AuthFailed.Body"), NotificationType.Error));
        _notificationTracker.Upsert(NotificationEntry.AuthTokenRefreshFailed());
        Mediator.Publish(new AuthTokenRejectedMessage(reason));
        throw new MareAuthFailureException(reason);
    }

    private async Task<RenewalResult> RequestRenewalAsync(JwtIdentifier identifier, CancellationToken ct)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(RenewalTimeout);

        try
        {
            Uri tokenUri = MareAuth.AuthV2FullPath(new Uri(identifier.ApiUrl
                .Replace("wss://", "https://", StringComparison.OrdinalIgnoreCase)
                .Replace("ws://", "http://", StringComparison.OrdinalIgnoreCase)));
            using HttpResponseMessage result = await _httpClient.PostAsync(tokenUri, new FormUrlEncodedContent([
                new("auth", identifier.SecretKey.GetHash256()),
                new("charaIdent", identifier.CharaHash),
            ]), timeoutCts.Token).ConfigureAwait(false);

            if (result.StatusCode == HttpStatusCode.Unauthorized)
            {
                string reason = await result.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                return new RenewalResult(null, null, true, reason);
            }

            if (!result.IsSuccessStatusCode)
            {
                _logger.LogWarning("Renouvellement du jeton : réponse {status}, l'ancien jeton est conservé", (int)result.StatusCode);
                return default;
            }

            AuthReplyDto? reply = await result.Content.ReadFromJsonAsync<AuthReplyDto>(timeoutCts.Token).ConfigureAwait(false);
            if (reply == null || string.IsNullOrEmpty(reply.Token))
            {
                _logger.LogWarning("Renouvellement du jeton : réponse sans jeton, l'ancien jeton est conservé");
                return default;
            }

            return new RenewalResult(reply.Token, reply.WellKnown, false, string.Empty);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Renouvellement du jeton impossible, l'ancien jeton est conservé");
            return default;
        }
    }

    public async Task<string?> ForceRefreshToken(CancellationToken ct)
    {
        JwtIdentifier? jwtIdentifier = await GetIdentifier().ConfigureAwait(false);
        if (jwtIdentifier == null) return null;

        _tokenCache.TryRemove(jwtIdentifier, out _);
        _logger.LogTrace("ForceRefresh: Getting new token");
        return await GetNewToken(jwtIdentifier, ct).ConfigureAwait(false);
    }

    public string? GetStapledWellKnown(string apiUrl)
    {
        _wellKnownCache.TryGetValue(apiUrl, out var wellKnown);
        // Treat an empty string as null -- it won't decode as JSON anyway
        if (string.IsNullOrEmpty(wellKnown))
            return null;
        return wellKnown;
    }
}