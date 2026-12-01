// TM — Trade Manually (docs/bots/tm.md). The owner opens positions by hand in cTrader; TM mirrors each
// one and hedges both legs, manages the hedges, protects each leg at 1R, applies the 2R/3R loss rules and cleans
// up when the owner closes. Demo accounts only.
// - Reads ~/tradebot/config/tm.json (accounts, symbols, rule values), news-releases.json and notifications.json.
// - Pop-ups before each NFP/CPI release and the Friday close, and when the connection is down (tm.md §6).
// - Remembers its trades in ~/tradebot/run/tm/<broker>-<ctid>.json.
// - Logs to ~/tradebot/logs/<broker>/<ctid>/<instanceId>/<date>/events.csv and actions.csv.
// - Acts on an account only while it is Primary there (one TM copy acts; open-code-pieces.md §6).
//
// Options: --config-dir <dir> (default ~/tradebot/config), plus the common ones (--help, --test-notification).

using Trader.Core.OpenApi;
using Trader.Core.Csv;
using Trader.Core.Hosting;
using Trader.Core.Logging;
using Trader.Core.MarketData;
using Trader.TM;

var configDir = TradebotPaths.Config;
if (Array.IndexOf(args, "--config-dir") is var dirIndex and >= 0)
{
    if (dirIndex + 1 >= args.Length)
    {
        Console.Error.WriteLine("--config-dir needs a folder");
        return BotRunner.ExitUsage;
    }
    configDir = args[dirIndex + 1];
}

TmConfig config;
IReadOnlyList<NewsRelease> news;
try
{
    config = TmConfig.Load(Path.Combine(configDir, TmConfig.FileName));
    news = NewsCalendar.Load(Path.Combine(configDir, NewsCalendar.FileName));
}
catch (Exception ex) when (ex is TmConfigException or NewsCalendarException)
{
    Console.Error.WriteLine($"Config problem: {ex.Message}");
    return BotRunner.ExitFatal;
}

return await BotRunner.RunAsync(TmConfig.BotName, args, async (bot, ct) =>
{
    string Folder(TmAccount a) => Path.Combine(TradebotPaths.Logs, a.Broker, a.AccountId.ToString(), bot.Identity.InstanceId);
    string DayFile(TmAccount a, DateOnly d, string file) => Path.Combine(Folder(a), d.ToString("yyyy-MM-dd"), file);

    var lockStep = LockStep.FromArgs(bot.Args, bot.SecretsPath); // a replay on Rewind, run in step with it (open-code-pieces.md §3)
    var feed = new PriceFeed();
    var events = new CsvEventSink();
    var registry = new InstanceRegistry(TradebotPaths.Instances, bot.Identity, bot.Log);
    // The Status page tells a bot that is running from one that is working (open-code-pieces.md §3.1).
    registry.ConnectionDownSince = () => bot.Connection.DownSinceUtc;
    var writers = new List<DailyCsvWriter>();
    var managers = new List<AccountManager>();
    foreach (var a in config.Accounts)
    {
        var eventsCsv = new DailyCsvWriter(d => DayFile(a, d, "events.csv"), CsvEventSink.Header);
        var actionsCsv = new DailyCsvWriter(d => DayFile(a, d, "actions.csv"), AccountManager.Header);
        writers.AddRange([eventsCsv, actionsCsv]);
        events.AddAccount(a.AccountId, eventsCsv);
        registry.Register(a.Broker, a.AccountId, a.Symbols);
        var book = TradeBook.Load(Path.Combine(TradebotPaths.Root, "run", "tm", $"{a.Broker}-{a.AccountId}.json"));
        managers.Add(new AccountManager(a, config, bot.Identity, bot.Log, bot.Notify, registry, feed, book, actionsCsv, lockStep));
        bot.Log.Information("{Broker} (account {Ctid}): {Symbols}; {Trades} remembered trade(s) → {Folder}",
            a.Broker, a.AccountId, string.Join(", ", a.Symbols), book.Trades.Count, Folder(a));
    }
    bot.LogTap.Add(events);
    bot.Log.Information("Rules: hedge {Pct} % of the {Days}-day range (min {Floor} × spread), arm {Arm}R, hedge stop {Stop}R, warn {Warn}R, close {Close}R",
        config.RangePercent, config.RangeDays, config.SpreadFloor, config.ArmR, config.HedgeStopR, config.WarnR, config.CloseR);
    bot.Log.Information("Spikes (tm.md §5.2): hedges and TM's stops trigger {Trigger}; spread guard above {Factor} × the usual spread, at most {Max} min; rollover window {Before} min before a close to {After} min after a reopening",
        config.TriggerMethod, config.SpreadGuardFactor, config.SpreadGuardMaxMinutes, config.RolloverBeforeMinutes, config.RolloverAfterMinutes);
    bot.Log.Information("Takes over: {Labels} (tm.md §2)",
        string.Join(", ", config.TakeOverLabels.Select(t => t.Length == 0 ? "no label (owner's trades)" : $"labels starting \"{t}\"")));

    var upcoming = news.Where(n => n.Utc > DateTime.UtcNow).ToList();
    if (upcoming.Count > 0)
        bot.Log.Information("News pop-ups {Lead} min before {Count} release(s), next {Event} {Time:yyyy-MM-dd HH:mm} New York; Friday close pop-up; disconnect pop-up after {Down} s",
            config.AlertMinutesBefore, upcoming.Count, upcoming[0].Event, upcoming[0].NewYorkTime, config.DisconnectAlertSeconds);
    else
        bot.Log.Event("NoNews").Warning("No upcoming releases in {File}: no news pop-ups until it is updated", Path.Combine(configDir, NewsCalendar.FileName));
    var alerts = new Alerts(config, news, () => bot.Connection.DownSinceUtc, () => managers.SelectMany(m => m.OpenTrades).ToList());

    bot.Connection.MessageReceived += feed.Handle;
    if (lockStep is not null)
        bot.Connection.MessageReceived += lockStep.Handle;
    bot.Connection.MessageReceived += m =>
    {
        foreach (var manager in managers)
            manager.OnMessage(m);
    };

    bot.Connection.OnReady = async (session, accounts, _) =>
    {
        feed.Reset();
        foreach (var a in config.Accounts.Where(a => accounts.Any(x => x.CtidTraderAccountId == a.AccountId)))
        {
            var log = bot.Log.ForAccount(a.AccountId);
            var catalog = await SymbolCatalog.LoadAsync(session, a.AccountId);
            var symbols = await catalog.GetDetailsAsync(session, a.BrokerSymbolNames);
            foreach (var missing in a.BrokerSymbolNames.Where(n => symbols.All(s => s.Name != n.Key)))
                log.Event("SymbolMissing").Warning("{Broker}: symbol {Symbol} not found; positions on it are left alone", a.Broker, missing.Key);
            if (symbols.Count > 0)
                await session.SubscribeSpotsAsync(a.AccountId, symbols.Select(s => s.SymbolId));
            managers.Single(m => m.AccountId == a.AccountId).SetSession(session, symbols);
            log.Event("Subscribed").Information("{Broker}: watching {Symbols}", a.Broker, string.Join(", ", symbols.Select(s => s.Name)));
            if (lockStep is not null)
            {
                while (registry.RoleOn(a.AccountId) != InstanceRole.Primary)
                    await Task.Delay(100);
                await lockStep.JoinAsync(session, a.AccountId);
            }
        }
    };

    bot.Notify.Info("Started", "TM started", $"Watching {string.Join(", ", config.Accounts.Select(a => a.Broker))}");
    try
    {
        await BotRunner.RunTogetherAsync(ct, [registry.RunAsync, bot.Connection.RunAsync, c => lockStep is null ? alerts.RunAsync(bot.Notify, c) : Task.Delay(Timeout.Infinite, c), .. managers.Select(m => (Func<CancellationToken, Task>)m.RunAsync)]);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
        bot.Notify.Warning("Stopped", "TM stopped", "Positions keep their hedges and stops on the server; nothing is managed until TM runs again.");
        throw;
    }
    catch (Exception ex)
    {
        bot.Notify.Critical("Stopped", "TM stopped with an error", $"{ex.Message}. Positions keep their hedges and stops on the server.");
        throw;
    }
    finally
    {
        registry.Dispose();
        events.Dispose();
        foreach (var w in writers)
            w.Dispose();
    }
}, new BotOptions { AccountIds = config.Accounts.Select(a => a.AccountId).ToList() });
