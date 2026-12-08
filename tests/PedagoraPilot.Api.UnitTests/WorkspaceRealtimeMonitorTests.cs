using PedagoraPilot.Api.Hubs;
using Xunit;

namespace PedagoraPilot.Api.UnitTests;

public sealed class WorkspaceRealtimeMonitorTests
{
    [Fact]
    public async Task Inactive_workspace_aborts_after_a_previously_valid_check()
    {
        var checks = 0; var aborts = 0;
        await WorkspaceRealtimeMonitor.WatchAsync(_ => Task.FromResult(++checks == 1), () => aborts++,
            DateTimeOffset.UtcNow.AddSeconds(5), CancellationToken.None, () => TimeSpan.Zero);
        Assert.Equal(2, checks); Assert.Equal(1, aborts);
    }

    [Fact]
    public async Task Authority_or_database_exception_is_fail_closed()
    {
        var aborts = 0;
        await WorkspaceRealtimeMonitor.WatchAsync(_ => throw new InvalidOperationException("fixture"), () => aborts++,
            DateTimeOffset.UtcNow.AddSeconds(5), CancellationToken.None, () => TimeSpan.Zero);
        Assert.Equal(1, aborts);
    }

    [Fact]
    public async Task Expired_ticket_never_calls_authority()
    {
        var checks = 0; var aborts = 0;
        await WorkspaceRealtimeMonitor.WatchAsync(_ => { checks++; return Task.FromResult(true); }, () => aborts++,
            DateTimeOffset.UtcNow.AddSeconds(-1), CancellationToken.None, () => TimeSpan.Zero);
        Assert.Equal(0, checks); Assert.Equal(1, aborts);
    }

    [Fact]
    public async Task Normal_disconnect_stops_watcher_without_extra_abort()
    {
        using var stop = new CancellationTokenSource(); var aborts = 0; var checks = 0;
        await WorkspaceRealtimeMonitor.WatchAsync(_ => { checks++; stop.Cancel(); return Task.FromResult(false); },
            () => aborts++, DateTimeOffset.UtcNow.AddSeconds(5), stop.Token, () => TimeSpan.Zero);
        Assert.Equal(1, checks); Assert.Equal(0, aborts);
    }

    [Fact]
    public async Task Already_disconnected_never_checks_or_aborts()
    {
        using var stop = new CancellationTokenSource(); stop.Cancel(); var aborts = 0; var checks = 0;
        await WorkspaceRealtimeMonitor.WatchAsync(_ => { checks++; return Task.FromResult(false); },
            () => aborts++, DateTimeOffset.UtcNow.AddSeconds(5), stop.Token, () => TimeSpan.Zero);
        Assert.Equal(0, checks); Assert.Equal(0, aborts);
    }

    [Fact]
    public async Task A_stalled_async_check_cannot_keep_a_connection_beyond_ticket_expiry()
    {
        var aborts = 0;
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await WorkspaceRealtimeMonitor.WatchAsync(_ => pending.Task, () => aborts++,
                DateTimeOffset.UtcNow.AddMilliseconds(150), CancellationToken.None, () => TimeSpan.Zero)
                .WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, aborts);
        }
        finally { pending.TrySetResult(false); }
    }
}
