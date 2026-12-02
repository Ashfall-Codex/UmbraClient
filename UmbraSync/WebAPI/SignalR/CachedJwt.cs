namespace UmbraSync.WebAPI.SignalR;

public sealed record CachedJwt(string Token, DateTime ObtainedUtc, TimeSpan? RenewAfter)
{
    public static CachedJwt Create(string token, DateTime nowUtc) => new(token, nowUtc, JwtLifetime.RenewAfter(token));

    public bool IsDue(DateTime nowUtc) => RenewAfter is { } renewAfter && (nowUtc - ObtainedUtc >= renewAfter || ObtainedUtc - nowUtc > TimeSpan.FromMinutes(1));
}
