namespace UmbraSync.Modules.Housing.Services;

public sealed class SharedListReader
{
    private const int MaxRetries = 3;
    private const int MinRetryDelayMs = 15_000;
    private const int MaxRetryDelayMs = 30_000;

    private readonly HousingVisitScope _reading = new();

    public async Task ReadAsync(Func<Task<bool>> readAsync, Func<bool> isStillWanted, CancellationToken token, bool hasFailed = false)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(_reading.Renew(), token);
        if (!hasFailed && await readAsync().ConfigureAwait(false)) return;
        for (int retries = 0; retries < MaxRetries; retries++)
        {
            await Task.Delay(Random.Shared.Next(MinRetryDelayMs, MaxRetryDelayMs), waiting.Token).ConfigureAwait(false);
            if (!isStillWanted() || await readAsync().ConfigureAwait(false)) return;
        }
    }

    public void Stop() => _reading.Stop();
}
