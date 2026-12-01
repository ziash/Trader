using Trader.Core.OpenApi;

namespace Trader.Core.Tests;

/// <summary>
/// The two rules that keep a bot from sitting on a dead connection (open-code-pieces.md §3.1, issue-log.md #3):
/// a connect that cannot hang, and a watchdog that ends a bot which has had no connection for too long.
/// </summary>
public sealed class ConnectionTests
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(50);

    [Fact]
    public async Task A_connect_that_never_returns_times_out_and_names_the_host()
    {
        // The real failure of 24-Nov-2026: the connect neither finished nor failed.
        var hang = new TaskCompletionSource();
        var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
            CTraderSession.ConnectWithinAsync(() => hang.Task, "demo.ctraderapi.com", 5035, Short, default));

        Assert.Contains("demo.ctraderapi.com:5035", ex.Message);
        Assert.Contains("within", ex.Message);
    }

    [Fact]
    public async Task A_connect_that_finishes_in_time_passes()
    {
        var connects = 0;
        await CTraderSession.ConnectWithinAsync(
            () => { connects++; return Task.CompletedTask; }, "localhost", 5036, TimeSpan.FromSeconds(30), default);

        Assert.Equal(1, connects);
    }

    [Fact]
    public async Task A_failing_connect_keeps_its_own_error()
    {
        // A refused connection must stay what it is, so the loop's backoff treats it as before.
        var ex = await Assert.ThrowsAsync<IOException>(() => CTraderSession.ConnectWithinAsync(
            () => Task.FromException(new IOException("connection refused")), "localhost", 5036, TimeSpan.FromSeconds(30), default));

        Assert.Equal("connection refused", ex.Message);
    }

    [Fact]
    public async Task A_stopping_bot_does_not_wait_for_the_timeout()
    {
        using var stop = new CancellationTokenSource();
        var hang = new TaskCompletionSource();
        var connecting = CTraderSession.ConnectWithinAsync(() => hang.Task, "localhost", 5036, TimeSpan.FromHours(1), stop.Token);

        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
    }

    [Fact]
    public async Task The_watchdog_ends_the_bot_once_the_down_limit_passes()
    {
        var now = new DateTime(2026, 11, 24, 14, 48, 0, DateTimeKind.Utc);
        var down = now; // no ready connection since then

        var ex = await Assert.ThrowsAsync<ConnectionStalledException>(() => ConnectionManager.WatchdogAsync(
            () => down, () => now.AddMinutes(16), TimeSpan.FromMinutes(15), Short, default));

        Assert.Contains("16 min", ex.Message);
        Assert.Contains("14:48Z", ex.Message);
    }

    [Fact]
    public async Task The_watchdog_leaves_a_connected_bot_alone()
    {
        using var stop = new CancellationTokenSource();
        var watching = ConnectionManager.WatchdogAsync(
            () => null, () => DateTime.UtcNow, TimeSpan.FromMilliseconds(1), Short, stop.Token);

        await Task.Delay(Short * 4, CancellationToken.None);
        Assert.False(watching.IsCompleted); // a connected bot is never ended, however small the limit

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watching);
    }

    [Fact]
    public async Task The_watchdog_waits_while_the_bot_is_still_inside_the_limit()
    {
        using var stop = new CancellationTokenSource();
        var now = new DateTime(2026, 11, 24, 14, 48, 0, DateTimeKind.Utc);
        var watching = ConnectionManager.WatchdogAsync(
            () => now, () => now.AddMinutes(14), TimeSpan.FromMinutes(15), Short, stop.Token);

        await Task.Delay(Short * 4, CancellationToken.None);
        Assert.False(watching.IsCompleted); // 14 minutes down is not yet 15

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watching);
    }

    [Fact]
    public async Task A_limit_of_zero_turns_the_watchdog_off_without_ending_the_bot()
    {
        using var stop = new CancellationTokenSource();
        var now = new DateTime(2026, 11, 24, 14, 48, 0, DateTimeKind.Utc);
        var watching = ConnectionManager.WatchdogAsync(() => now, () => now.AddDays(6), TimeSpan.Zero, Short, stop.Token);

        await Task.Delay(Short * 4, CancellationToken.None);
        // Six days down and the watchdog says nothing — but it must not finish either: BotRunner stops the bot
        // as soon as any one of its jobs ends.
        Assert.False(watching.IsCompleted);

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watching);
    }

    [Fact]
    public void A_stalled_bot_exits_on_a_code_the_service_restarts()
    {
        // The services carry RestartPreventExitStatus=1 2, so the watchdog's code must be neither (§3.1).
        Assert.NotEqual(Hosting.BotRunner.ExitFatal, Hosting.BotRunner.ExitStalled);
        Assert.NotEqual(Hosting.BotRunner.ExitUsage, Hosting.BotRunner.ExitStalled);
        Assert.Equal(4, Hosting.BotRunner.ExitStalled);
    }

    [Fact]
    public void The_defaults_are_the_ones_the_document_states()
    {
        var options = new ConnectionOptions();
        Assert.Equal(TimeSpan.FromSeconds(30), options.ConnectTimeout);
        Assert.Equal(TimeSpan.FromMinutes(15), options.DownLimit);
    }
}
