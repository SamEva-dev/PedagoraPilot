namespace PedagoraPilot.Api.Hubs;

/// <summary>Connection-local monitor. No scoped provider, HTTP request or credential is stored here.</summary>
public static class WorkspaceRealtimeMonitor
{
    public static async Task WatchAsync(Func<CancellationToken, Task<bool>> validate, Action invalidate,
        DateTimeOffset expiresAt, CancellationToken lifetime, Func<TimeSpan>? interval = null)
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var remaining = expiresAt - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero) break;
                // Jitter avoids synchronized permission requests from every connection.
                var delay = interval?.Invoke() ?? TimeSpan.FromSeconds(Random.Shared.Next(15, 21));
                await Task.Delay(delay < remaining ? delay : remaining, lifetime);
                if (lifetime.IsCancellationRequested) return;
                remaining = expiresAt - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero) break;
                var maximumWait = remaining < TimeSpan.FromSeconds(8) ? remaining : TimeSpan.FromSeconds(8);
                // Close even if an asynchronous dependency does not honor its cancellation budget.
                if (!await validate(lifetime).WaitAsync(maximumWait, lifetime) ||
                    expiresAt <= DateTimeOffset.UtcNow) break;
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
        catch (Exception) { /* Unexpected authority/dependency failure must not keep the connection open. */ }
        if (!lifetime.IsCancellationRequested) invalidate();
    }
}
