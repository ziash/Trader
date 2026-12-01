using System.Collections.Concurrent;
using System.Diagnostics;
using Google.Protobuf;
using OpenAPI.Net;
using OpenAPI.Net.Helpers;
using Serilog;
using Trader.Core.Config;
using Trader.Core.Logging;
using Trader.Core.MarketData;

namespace Trader.Core.OpenApi;

/// <summary>An error reply from the Open API (ProtoOAErrorRes / ProtoErrorRes).</summary>
public sealed class CTraderApiException(string errorCode, string? description)
    : Exception($"{errorCode}: {description}")
{
    public string ErrorCode { get; } = errorCode;

    /// <summary>The access token is expired or invalid; a token refresh should fix it.</summary>
    public bool IsTokenProblem =>
        ErrorCode is "CH_ACCESS_TOKEN_INVALID" or "OA_AUTH_TOKEN_EXPIRED" or "ACCESS_TOKEN_EXPIRED" ||
        ErrorCode.Contains("TOKEN", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// One TLS connection to the cTrader Open API (demo host, or a replay broker on localhost), on top of Spotware's OpenAPI.Net client.
///
/// - Requests carry a unique clientMsgId; replies with the same ID go to that request, so several
///   requests can be in flight at once. Orders get several replies (accepted, filled, …) under one ID.
/// - Every decoded incoming message (replies and server events such as spots or fills) is also
///   raised on <see cref="MessageReceived"/>.
/// - <see cref="Closed"/> completes once when the connection ends, for any reason.
///
/// A session is used once: after it closes, create a new one (the library disposes itself on errors).
/// </summary>
public sealed class CTraderSession : IAsyncDisposable
{
    // The library sends a heartbeat when nothing was sent for this long, checking at the same interval,
    // so the gap between our messages is at most 2 × 5 = 10 s — Spotware's required rate.
    private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    /// <summary>At most 2 historical-candle requests per second on this connection (Spotware's limit is 5).</summary>
    public static readonly TimeSpan TrendbarSpacing = TimeSpan.FromMilliseconds(500);
    private readonly RequestPacer _trendbars = new(TrendbarSpacing);
    private Func<DateTime> _clock = () => DateTime.UtcNow;
    private bool _paceCandles = true;

    /// <summary>A lock-step replay (<see cref="LockStep"/>): the account status is stamped with the replay's time, and the replay broker's candles need no pacing.</summary>
    internal void UseReplayClock(Func<DateTime> clock) => (_clock, _paceCandles) = (clock, false);

    private readonly IOpenApiClient _client;
    private readonly ILogger _log;
    private readonly IDisposable _subscription;
    // Requests waiting for replies, by clientMsgId. OnMessage returns true when the request needs no more replies.
    private readonly ConcurrentDictionary<string, Pending> _pending = new();

    private sealed record Pending(Func<IMessage, bool> OnMessage, Action<Exception> Fail);
    private readonly TaskCompletionSource<Exception?> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _lastReceivedTicks = DateTime.UtcNow.Ticks;
    private volatile bool _disposing;

    private CTraderSession(IOpenApiClient client, ILogger log)
    {
        _client = client;
        _log = log;
        _subscription = client.Subscribe(OnMessage, OnError, () => Close(null));
    }

    /// <summary>Raised for every decoded incoming message. Handlers run on the receive thread: keep them short.</summary>
    public event Action<IMessage>? MessageReceived;

    /// <summary>Completes when the connection ends: null after a normal close, otherwise the error.</summary>
    public Task<Exception?> Closed => _closed.Task;

    public DateTime LastReceivedUtc => new(Interlocked.Read(ref _lastReceivedTicks), DateTimeKind.Utc);

    public string Host => _client.Host;

    /// <summary>The longest a connect may take when the caller names no limit (open-code-pieces.md §3.1).</summary>
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Connects to the demo host, or for <see cref="ApiEnvironment.Replay"/> to the replay broker named in the secrets
    /// file — localhost only, checked again here (open-code-pieces.md §3). Live is never accepted.
    /// The connect itself is bounded by <paramref name="connectTimeout"/> (open-code-pieces.md §3.1).
    /// </summary>
    public static async Task<CTraderSession> ConnectAsync(
        TraderSecrets secrets, ILogger log, TimeSpan? connectTimeout = null, CancellationToken ct = default)
    {
        var (host, port) = secrets.Environment switch
        {
            ApiEnvironment.Demo => (ApiInfo.DemoHost, ApiInfo.Port),
            ApiEnvironment.Replay when TraderSecrets.IsLocalHost(secrets.Host) && secrets.Port > 0 => (secrets.Host!, secrets.Port),
            _ => throw new InvalidOperationException($"Environment {secrets.Environment} with host {secrets.Host} is not allowed"),
        };

        // A replay broker's own certificate authority, when the secrets file names it, is trusted by our own client;
        // otherwise Spotware's, which trusts what the system trusts. maxRequestPerSecond: Spotware allows 50/s per
        // connection; stay well under it.
        IOpenApiClient client = secrets is { Environment: ApiEnvironment.Replay, CaFile: { } caFile }
            ? new ReplayClient(host, port, caFile, Heartbeat)
            : new SpotwareClient(new OpenClient(host, port, Heartbeat, maxRequestPerSecond: 40, useWebSocket: false));
        var session = new CTraderSession(client, log);
        log.Event("Connecting").Information("Connecting to {Host}:{Port} (TLS{Trust})", host, port,
            client is ReplayClient ? ", replay authority " + secrets.CaFile : "");
        try
        {
            await ConnectWithinAsync(client.Connect, host, port, connectTimeout ?? DefaultConnectTimeout, ct);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
        log.Event("Connected").Information("Connected");
        return session;
    }

    /// <summary>
    /// The connect bounded by a time limit (open-code-pieces.md §3.1, issue-log.md #3). It used to be the one step with
    /// no limit: a TCP/TLS connect that neither finished nor failed parked the whole reconnect loop for good. A timeout
    /// does not stop the underlying attempt, so the caller disposes the client, which closes the socket.
    /// </summary>
    internal static async Task ConnectWithinAsync(Func<Task> connect, string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            await connect().WaitAsync(timeout, ct);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"No connection to {host}:{port} within {timeout.TotalSeconds:0.#} s");
        }
    }

    /// <summary>Authenticates the application (client ID + secret). Must be the first request.</summary>
    public Task AuthenticateApplicationAsync(TraderSecrets secrets) =>
        RequestAsync<ProtoOAApplicationAuthRes>(new ProtoOAApplicationAuthReq
        {
            ClientId = secrets.ClientId,
            ClientSecret = secrets.ClientSecret,
        });

    /// <summary>Lists every trading account the access token was granted for.</summary>
    public async Task<IReadOnlyList<ProtoOACtidTraderAccount>> GetAccountsAsync(TraderSecrets secrets)
    {
        var res = await RequestAsync<ProtoOAGetAccountListByAccessTokenRes>(
            new ProtoOAGetAccountListByAccessTokenReq { AccessToken = secrets.AccessToken });
        return res.CtidTraderAccount;
    }

    /// <summary>Authenticates one trading account on this connection.</summary>
    public Task AuthenticateAccountAsync(long ctidTraderAccountId, TraderSecrets secrets) =>
        RequestAsync<ProtoOAAccountAuthRes>(new ProtoOAAccountAuthReq
        {
            CtidTraderAccountId = ctidTraderAccountId,
            AccessToken = secrets.AccessToken,
        });

    /// <summary>Account details (balance, leverage, hedging/netting). Account must be authenticated.</summary>
    public async Task<ProtoOATrader> GetTraderAsync(long ctidTraderAccountId)
    {
        var res = await RequestAsync<ProtoOATraderRes>(new ProtoOATraderReq { CtidTraderAccountId = ctidTraderAccountId });
        return res.Trader;
    }

    /// <summary>Assets (currencies, metals …) known to the account; used to name the deposit currency.</summary>
    public async Task<IReadOnlyList<ProtoOAAsset>> GetAssetsAsync(long ctidTraderAccountId)
    {
        var res = await RequestAsync<ProtoOAAssetListRes>(new ProtoOAAssetListReq { CtidTraderAccountId = ctidTraderAccountId });
        return res.Asset;
    }

    /// <summary>All symbols of the account, light form (ID, name, assets, enabled).</summary>
    public async Task<IReadOnlyList<ProtoOALightSymbol>> GetSymbolsAsync(long ctidTraderAccountId)
    {
        var res = await RequestAsync<ProtoOASymbolsListRes>(new ProtoOASymbolsListReq { CtidTraderAccountId = ctidTraderAccountId });
        return res.Symbol;
    }

    /// <summary>Full symbol details: digits, pip position, lot size, trading schedule …</summary>
    public async Task<IReadOnlyList<ProtoOASymbol>> GetSymbolDetailsAsync(long ctidTraderAccountId, IEnumerable<long> symbolIds)
    {
        var req = new ProtoOASymbolByIdReq { CtidTraderAccountId = ctidTraderAccountId };
        req.SymbolId.AddRange(symbolIds);
        var res = await RequestAsync<ProtoOASymbolByIdRes>(req);
        return res.Symbol;
    }

    /// <summary>A symbol's leverage tiers (ProtoOASymbol.LeverageId): leverage falls as the position grows. Read-only.</summary>
    public async Task<ProtoOADynamicLeverage> GetDynamicLeverageAsync(long ctidTraderAccountId, long leverageId)
    {
        var res = await RequestAsync<ProtoOAGetDynamicLeverageByIDRes>(new ProtoOAGetDynamicLeverageByIDReq
        {
            CtidTraderAccountId = ctidTraderAccountId,
            LeverageId = leverageId,
        });
        return res.Leverage;
    }

    /// <summary>Stops the spot events of the symbols (e.g. after a short price check).</summary>
    public Task UnsubscribeSpotsAsync(long ctidTraderAccountId, IEnumerable<long> symbolIds)
    {
        var req = new ProtoOAUnsubscribeSpotsReq { CtidTraderAccountId = ctidTraderAccountId };
        req.SymbolId.AddRange(symbolIds);
        return RequestAsync<ProtoOAUnsubscribeSpotsRes>(req);
    }

    /// <summary>Starts ProtoOASpotEvent (bid/ask) messages for the symbols, with server timestamps.</summary>
    public Task SubscribeSpotsAsync(long ctidTraderAccountId, IEnumerable<long> symbolIds)
    {
        var req = new ProtoOASubscribeSpotsReq { CtidTraderAccountId = ctidTraderAccountId, SubscribeToSpotTimestamp = true };
        req.SymbolId.AddRange(symbolIds);
        return RequestAsync<ProtoOASubscribeSpotsRes>(req);
    }

    /// <summary>Adds live candles of <paramref name="period"/> to the spot events of a symbol (spots must be subscribed first).</summary>
    public Task SubscribeLiveTrendbarAsync(long ctidTraderAccountId, long symbolId, ProtoOATrendbarPeriod period) =>
        RequestAsync<ProtoOASubscribeLiveTrendbarRes>(new ProtoOASubscribeLiveTrendbarReq
        {
            CtidTraderAccountId = ctidTraderAccountId,
            SymbolId = symbolId,
            Period = period,
        });

    /// <summary>Exchanges the refresh token for a new token pair. The old refresh token stops working.</summary>
    public async Task<TokenPair> RefreshTokenAsync(string refreshToken)
    {
        var res = await RequestAsync<ProtoOARefreshTokenRes>(new ProtoOARefreshTokenReq { RefreshToken = refreshToken });
        return new TokenPair(res.AccessToken, res.RefreshToken, TimeSpan.FromSeconds(res.ExpiresIn));
    }

    /// <summary>Cheap request used to check that the line is alive.</summary>
    public Task PingAsync(TimeSpan timeout) =>
        RequestAsync<ProtoOAVersionRes>(new ProtoOAVersionReq(), timeout);

    /// <summary>Sends <paramref name="request"/> and waits for its reply, or throws on an error reply / timeout / disconnect.</summary>
    public Task<TRes> RequestAsync<TRes>(IMessage request, TimeSpan? timeout = null)
        where TRes : class, IMessage =>
        SendAsync<TRes>(request, (message, done) =>
        {
            switch (message)
            {
                case TRes res: done.TrySetResult(res); break;
                case ProtoOAErrorRes err: done.TrySetException(new CTraderApiException(err.ErrorCode, err.Description)); break;
                case ProtoErrorRes err: done.TrySetException(new CTraderApiException(err.ErrorCode, err.Description)); break;
                default: done.TrySetException(new InvalidOperationException($"Unexpected reply {message.GetType().Name} to {request.GetType().Name}")); break;
            }
            return true;
        }, timeout);

    /// <summary>
    /// Opens a market order and waits until it is filled (or rejected). Returns the fill: price, position,
    /// commission and latency (request sent → fill message received). Throws <see cref="CTraderApiException"/>
    /// when the broker rejects it.
    /// </summary>
    /// <param name="volume">In Open API units: hundredths of a unit (0.01 lot EURUSD = 1,000 units = 100,000).</param>
    /// <param name="relativeStopLoss">Optional server-side stop-loss distance in 1/100,000 of the price.</param>
    /// <param name="comment">Optional order comment (max 512 characters), shown in cTrader next to the label;
    /// use <see cref="SentComment"/> to record the send time.</param>
    public Task<OrderFill> PlaceMarketOrderAsync(long ctidTraderAccountId, long symbolId, ProtoOATradeSide side, long volume,
        string label, string clientOrderId, long? relativeStopLoss = null, TimeSpan? timeout = null, string? comment = null)
    {
        var req = new ProtoOANewOrderReq
        {
            CtidTraderAccountId = ctidTraderAccountId,
            SymbolId = symbolId,
            OrderType = ProtoOAOrderType.Market,
            TradeSide = side,
            Volume = volume,
            Label = label,
            ClientOrderId = clientOrderId,
        };
        if (relativeStopLoss is { } sl)
            req.RelativeStopLoss = sl;
        if (!string.IsNullOrEmpty(comment))
            req.Comment = comment.Length <= 512 ? comment : comment[..512];
        return ExecuteAsync(req, timeout);
    }

    /// <summary>Order comment with the send time (open-code-pieces.md §4): "sent 2026-10-19 08:00:01.234Z" (UTC, milliseconds).</summary>
    public static string SentComment(DateTime utc) =>
        "sent " + utc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture) + "Z";

    /// <summary>Closes (part of) a position by its ID and waits for the fill. Never closes anything else.</summary>
    public Task<OrderFill> ClosePositionAsync(long ctidTraderAccountId, long positionId, long volume, TimeSpan? timeout = null) =>
        ExecuteAsync(new ProtoOAClosePositionReq { CtidTraderAccountId = ctidTraderAccountId, PositionId = positionId, Volume = volume }, timeout);

    /// <summary>
    /// Places a pending STOP order (a buy-stop above the price or a sell-stop below it) and waits until the server
    /// accepts it. Returns the accepted order (its <c>OrderId</c> is used to move or cancel it).
    /// </summary>
    /// <param name="trigger">Which price fires the order; null = the broker's default (<c>Trade</c>: a buy-stop on the ask,
    /// a sell-stop on the bid). <c>DoubleOpposite</c>: the other side, two prices in a row (tm.md §5.2).</param>
    public Task<ProtoOAOrder> PlaceStopOrderAsync(long ctidTraderAccountId, long symbolId, ProtoOATradeSide side, long volume,
        double stopPrice, string label, string clientOrderId, string? comment = null, TimeSpan? timeout = null, ProtoOAOrderTriggerMethod? trigger = null)
    {
        var req = new ProtoOANewOrderReq
        {
            CtidTraderAccountId = ctidTraderAccountId,
            SymbolId = symbolId,
            OrderType = ProtoOAOrderType.Stop,
            TradeSide = side,
            Volume = volume,
            StopPrice = stopPrice,
            Label = label,
            ClientOrderId = clientOrderId,
        };
        if (trigger is { } method)
            req.StopTriggerMethod = method;
        if (!string.IsNullOrEmpty(comment))
            req.Comment = comment.Length <= 512 ? comment : comment[..512];
        return AcknowledgeAsync(req, timeout);
    }

    /// <summary>
    /// Places a pending STOP or LIMIT order with an optional stop-loss and take-profit (absolute prices) that its position
    /// gets when it fills, and waits until the server accepts it. A stop sits beyond the price (buy above, sell below),
    /// a limit before it (buy below, sell above). Returns the accepted order.
    /// </summary>
    /// <param name="trailingStopLoss">With a stop-loss: true makes the position's stop-loss a trailing stop once it fills.</param>
    /// <param name="expiresUtc">When set, the server cancels the order at this time if it has not filled (good till date).</param>
    public Task<ProtoOAOrder> PlacePendingOrderAsync(long ctidTraderAccountId, long symbolId, ProtoOAOrderType type, ProtoOATradeSide side, long volume,
        double price, double? stopLoss, double? takeProfit, string label, string clientOrderId, string? comment = null, TimeSpan? timeout = null,
        bool trailingStopLoss = false, DateTime? expiresUtc = null)
    {
        var req = new ProtoOANewOrderReq
        {
            CtidTraderAccountId = ctidTraderAccountId,
            SymbolId = symbolId,
            OrderType = type,
            TradeSide = side,
            Volume = volume,
            Label = label,
            ClientOrderId = clientOrderId,
        };
        SetPrice(req, type, price);
        if (stopLoss is { } sl)
            req.StopLoss = sl;
        if (takeProfit is { } tp)
            req.TakeProfit = tp;
        if (stopLoss is not null && trailingStopLoss)
            req.TrailingStopLoss = true;
        if (expiresUtc is { } expires)
        {
            req.TimeInForce = ProtoOATimeInForce.GoodTillDate;
            req.ExpirationTimestamp = new DateTimeOffset(DateTime.SpecifyKind(expires, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        }
        if (!string.IsNullOrEmpty(comment))
            req.Comment = comment.Length <= 512 ? comment : comment[..512];
        return AcknowledgeAsync(req, timeout);
    }

    /// <summary>
    /// Changes a pending STOP or LIMIT order: price, volume, stop-loss and take-profit together (null removes that one);
    /// waits for the server's confirmation.
    /// </summary>
    public Task<ProtoOAOrder> AmendPendingOrderAsync(long ctidTraderAccountId, long orderId, ProtoOAOrderType type, long volume, double price,
        double? stopLoss, double? takeProfit, TimeSpan? timeout = null)
    {
        var req = new ProtoOAAmendOrderReq { CtidTraderAccountId = ctidTraderAccountId, OrderId = orderId, Volume = volume };
        if (type == ProtoOAOrderType.Limit)
            req.LimitPrice = price;
        else
            req.StopPrice = price;
        if (stopLoss is { } sl)
            req.StopLoss = sl;
        if (takeProfit is { } tp)
            req.TakeProfit = tp;
        return AcknowledgeAsync(req, timeout);
    }

    private static void SetPrice(ProtoOANewOrderReq req, ProtoOAOrderType type, double price)
    {
        switch (type)
        {
            case ProtoOAOrderType.Stop: req.StopPrice = price; break;
            case ProtoOAOrderType.Limit: req.LimitPrice = price; break;
            default: throw new ArgumentException($"Not a pending order type: {type}", nameof(type));
        }
    }

    /// <summary>Moves a pending stop order to <paramref name="stopPrice"/>; waits for the server's confirmation.</summary>
    /// <param name="trigger">Also sets which price fires it (see <see cref="PlaceStopOrderAsync"/>); null leaves it.</param>
    public Task<ProtoOAOrder> AmendStopOrderAsync(long ctidTraderAccountId, long orderId, double stopPrice, TimeSpan? timeout = null,
        ProtoOAOrderTriggerMethod? trigger = null)
    {
        var req = new ProtoOAAmendOrderReq { CtidTraderAccountId = ctidTraderAccountId, OrderId = orderId, StopPrice = stopPrice };
        if (trigger is { } method)
            req.StopTriggerMethod = method;
        return AcknowledgeAsync(req, timeout);
    }

    /// <summary>Cancels a pending order; waits for the server's confirmation.</summary>
    public Task<ProtoOAOrder> CancelOrderAsync(long ctidTraderAccountId, long orderId, TimeSpan? timeout = null) =>
        AcknowledgeAsync(new ProtoOACancelOrderReq { CtidTraderAccountId = ctidTraderAccountId, OrderId = orderId }, timeout);

    /// <summary>
    /// Sets a position's server-side stop-loss and take-profit (absolute prices). The request replaces both:
    /// null removes that one, so pass the current take-profit to keep it when changing only the stop-loss.
    /// </summary>
    /// <param name="trailingStopLoss">With a stop-loss: true makes it a trailing stop (the server moves it after the price,
    /// at the distance it has now, only in the position's favour), false a fixed one. Null sends nothing (as before v1.3).</param>
    /// <param name="stopLossTrigger">With a stop-loss: which price fires it (a long's stop on the bid by default, a short's on
    /// the ask; <c>DoubleOpposite</c> = the other side, two prices in a row, tm.md §5.2). Null sends nothing.</param>
    public Task<ProtoOAOrder> AmendPositionProtectionAsync(long ctidTraderAccountId, long positionId, double? stopLoss, double? takeProfit, TimeSpan? timeout = null,
        bool? trailingStopLoss = null, ProtoOAOrderTriggerMethod? stopLossTrigger = null)
    {
        var req = new ProtoOAAmendPositionSLTPReq { CtidTraderAccountId = ctidTraderAccountId, PositionId = positionId };
        if (stopLoss is { } sl)
            req.StopLoss = sl;
        if (takeProfit is { } tp)
            req.TakeProfit = tp;
        if (stopLoss is not null && trailingStopLoss is { } trailing)
            req.TrailingStopLoss = trailing;
        if (stopLoss is not null && stopLossTrigger is { } method)
            req.StopLossTriggerMethod = method;
        return AcknowledgeAsync(req, timeout);
    }

    /// <summary>Historical candles from the broker, oldest first; paced to 2 requests/s (Spotware's limit: 5/s).</summary>
    public async Task<IReadOnlyList<Candle>> GetTrendbarsAsync(long ctidTraderAccountId, long symbolId, ProtoOATrendbarPeriod period, DateTime fromUtc, DateTime toUtc)
    {
        if (_paceCandles)
            await _trendbars.WaitAsync();
        var res = await RequestAsync<ProtoOAGetTrendbarsRes>(new ProtoOAGetTrendbarsReq
        {
            CtidTraderAccountId = ctidTraderAccountId,
            SymbolId = symbolId,
            Period = period,
            FromTimestamp = new DateTimeOffset(fromUtc).ToUnixTimeMilliseconds(),
            ToTimestamp = new DateTimeOffset(toUtc).ToUnixTimeMilliseconds(),
        });
        return res.Trendbar.Select(Candle.From).OrderBy(c => c.OpenUtc).ToList();
    }

    /// <summary>All open positions and pending orders of the account (used to find left-overs after a crash).</summary>
    public Task<ProtoOAReconcileRes> ReconcileAsync(long ctidTraderAccountId) =>
        RequestAsync<ProtoOAReconcileRes>(new ProtoOAReconcileReq { CtidTraderAccountId = ctidTraderAccountId });

    /// <summary>Every open position's unrealized result (gross, and net of commission and swap). Read-only.</summary>
    public Task<ProtoOAGetPositionUnrealizedPnLRes> GetUnrealizedPnLAsync(long ctidTraderAccountId) =>
        RequestAsync<ProtoOAGetPositionUnrealizedPnLRes>(new ProtoOAGetPositionUnrealizedPnLReq { CtidTraderAccountId = ctidTraderAccountId });

    /// <summary>
    /// Balance, equity, used and free margin, margin level (<see cref="AccountStatus"/>). Read-only: three requests, or two
    /// when the caller passes the reconcile it just made.
    /// </summary>
    public async Task<AccountStatus> GetAccountStatusAsync(long ctidTraderAccountId, ProtoOAReconcileRes? reconcile = null)
    {
        var trader = await GetTraderAsync(ctidTraderAccountId);
        reconcile ??= await ReconcileAsync(ctidTraderAccountId);
        var pnl = reconcile.Position.Count > 0 ? await GetUnrealizedPnLAsync(ctidTraderAccountId) : new ProtoOAGetPositionUnrealizedPnLRes();
        return AccountStatus.From(trader, reconcile, pnl, _clock());
    }

    /// <summary>Margin that new positions of these volumes on the symbol would hold, buy and sell, in the account currency. Read-only.</summary>
    public async Task<IReadOnlyList<ExpectedMargin>> GetExpectedMarginAsync(long ctidTraderAccountId, long symbolId, IEnumerable<long> volumes)
    {
        var req = new ProtoOAExpectedMarginReq { CtidTraderAccountId = ctidTraderAccountId, SymbolId = symbolId };
        req.Volume.AddRange(volumes);
        var res = await RequestAsync<ProtoOAExpectedMarginRes>(req);
        var digits = res.HasMoneyDigits ? res.MoneyDigits : 2;
        return res.Margin.Select(m => new ExpectedMargin(m.Volume, AccountStatus.Scale(m.BuyMargin, digits), AccountStatus.Scale(m.SellMargin, digits))).ToList();
    }

    /// <summary>The broker serves deal and order history at most one week per request.</summary>
    public static readonly TimeSpan HistoryWindow = TimeSpan.FromDays(7);

    /// <summary>
    /// Every deal (fill) executed from <paramref name="fromUtc"/> to <paramref name="toUtc"/>, oldest first, each once. Read-only.
    /// Asked one week at a time; a range the server cuts short ("has more") is asked again in halves.
    /// </summary>
    public Task<IReadOnlyList<ProtoOADeal>> GetDealsAsync(long ctidTraderAccountId, DateTime fromUtc, DateTime toUtc) =>
        HistoryAsync<ProtoOADeal>(fromUtc, toUtc, d => d.DealId, d => d.ExecutionTimestamp, async (from, to) =>
        {
            var res = await RequestAsync<ProtoOADealListRes>(new ProtoOADealListReq
            {
                CtidTraderAccountId = ctidTraderAccountId,
                FromTimestamp = from,
                ToTimestamp = to,
            });
            return ((IEnumerable<ProtoOADeal>)res.Deal, res.HasMore);
        });

    /// <summary>Every order last changed from <paramref name="fromUtc"/> to <paramref name="toUtc"/> (filled, cancelled, still pending …), with its label. Read-only.</summary>
    public Task<IReadOnlyList<ProtoOAOrder>> GetOrdersAsync(long ctidTraderAccountId, DateTime fromUtc, DateTime toUtc) =>
        HistoryAsync<ProtoOAOrder>(fromUtc, toUtc, o => o.OrderId, o => o.UtcLastUpdateTimestamp, async (from, to) =>
        {
            var res = await RequestAsync<ProtoOAOrderListRes>(new ProtoOAOrderListReq
            {
                CtidTraderAccountId = ctidTraderAccountId,
                FromTimestamp = from,
                ToTimestamp = to,
            });
            return ((IEnumerable<ProtoOAOrder>)res.Order, res.HasMore);
        });

    private static async Task<IReadOnlyList<T>> HistoryAsync<T>(DateTime fromUtc, DateTime toUtc, Func<T, long> id, Func<T, long> time,
        Func<long, long, Task<(IEnumerable<T> Items, bool HasMore)>> ask)
    {
        var found = new Dictionary<long, T>();
        async Task Range(long from, long to)
        {
            var (items, more) = await ask(from, to);
            foreach (var item in items)
                found.TryAdd(id(item), item);
            if (more && to - from > 60_000)
            {
                var mid = from + (to - from) / 2;
                await Range(from, mid);
                await Range(mid, to);
            }
        }
        var end = new DateTimeOffset(toUtc).ToUnixTimeMilliseconds();
        var week = (long)HistoryWindow.TotalMilliseconds;
        for (var from = new DateTimeOffset(fromUtc).ToUnixTimeMilliseconds(); from < end; from += week)
            await Range(from, Math.Min(end, from + week));
        return found.Values.OrderBy(time).ThenBy(id).ToList();
    }

    // The server answers an order request with several execution events under the request's clientMsgId:
    // ORDER_ACCEPTED, then ORDER_FILLED (with the deal) — or an order error / ORDER_REJECTED. On a close, the
    // position's stop-loss order is also cancelled under the same ID; only events for our own order count.
    private Task<OrderFill> ExecuteAsync(IMessage request, TimeSpan? timeout)
    {
        var clock = Stopwatch.StartNew();
        long? orderId = null;
        return SendAsync<OrderFill>(request, (message, done) =>
        {
            switch (message)
            {
                case ProtoOAExecutionEvent e when e.Order is not null && orderId is not null && e.Order.OrderId != orderId:
                    return false; // another order (e.g. the stop-loss being cancelled)
                case ProtoOAExecutionEvent { ExecutionType: ProtoOAExecutionType.OrderAccepted } e:
                    orderId ??= e.Order?.OrderId;
                    return false;
                case ProtoOAExecutionEvent { ExecutionType: ProtoOAExecutionType.OrderFilled, Deal: not null } e:
                    done.TrySetResult(OrderFill.From(e, clock.Elapsed));
                    return true;
                case ProtoOAExecutionEvent { ExecutionType: ProtoOAExecutionType.OrderRejected or ProtoOAExecutionType.OrderCancelled or ProtoOAExecutionType.OrderExpired } e:
                    done.TrySetException(new CTraderApiException(string.IsNullOrEmpty(e.ErrorCode) ? e.ExecutionType.ToString() : e.ErrorCode, "order not filled"));
                    return true;
                case ProtoOAOrderErrorEvent err:
                    done.TrySetException(new CTraderApiException(err.ErrorCode, err.Description));
                    return true;
                case ProtoOAErrorRes err:
                    done.TrySetException(new CTraderApiException(err.ErrorCode, err.Description));
                    return true;
                case ProtoErrorRes err:
                    done.TrySetException(new CTraderApiException(err.ErrorCode, err.Description));
                    return true;
                default:
                    return false; // e.g. partial fill: keep waiting
            }
        }, timeout);
    }

    // Pending-order and SL/TP requests: the first execution event under our clientMsgId is the answer
    // (ORDER_ACCEPTED, ORDER_REPLACED or ORDER_CANCELLED), or an error / ORDER_REJECTED / ORDER_CANCEL_REJECTED.
    private Task<ProtoOAOrder> AcknowledgeAsync(IMessage request, TimeSpan? timeout) =>
        SendAsync<ProtoOAOrder>(request, (message, done) =>
        {
            switch (message)
            {
                case ProtoOAExecutionEvent { ExecutionType: ProtoOAExecutionType.OrderRejected or ProtoOAExecutionType.OrderCancelRejected } e:
                    done.TrySetException(new CTraderApiException(string.IsNullOrEmpty(e.ErrorCode) ? e.ExecutionType.ToString() : e.ErrorCode, "request rejected"));
                    return true;
                case ProtoOAExecutionEvent e:
                    done.TrySetResult(e.Order ?? new ProtoOAOrder());
                    return true;
                case ProtoOAOrderErrorEvent err:
                    done.TrySetException(new CTraderApiException(err.ErrorCode, err.Description));
                    return true;
                case ProtoOAErrorRes err:
                    done.TrySetException(new CTraderApiException(err.ErrorCode, err.Description));
                    return true;
                case ProtoErrorRes err:
                    done.TrySetException(new CTraderApiException(err.ErrorCode, err.Description));
                    return true;
                default:
                    return false;
            }
        }, timeout);

    /// <summary>Sends a request with a new clientMsgId and feeds every reply with that ID to <paramref name="onReply"/>
    /// until it returns true; the result is whatever <paramref name="onReply"/> puts into the completion source.</summary>
    private async Task<T> SendAsync<T>(IMessage request, Func<IMessage, TaskCompletionSource<T>, bool> onReply, TimeSpan? timeout)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = new Pending(m => onReply(m, done), ex => done.TrySetException(ex));
        var name = request.GetType().Name;
        var wait = timeout ?? DefaultTimeout;
        try
        {
            _log.Debug("→ {Request} {ClientMsgId}", name, id);
            await _client.SendMessage(request, id);
            return await done.Task.WaitAsync(wait);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"No reply to {name} within {wait.TotalSeconds:0} s");
        }
        catch (System.Threading.Channels.ChannelClosedException ex)
        {
            // The connection closed while this request was going out (e.g. the network dropped): an I/O problem the
            // bots retry after the reconnect, not a bug that stops them (scout.md §7, 03-Nov-2026).
            throw new IOException($"Connection closed while sending {name}", ex);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>Diagnostic only: drops the connection as if the network failed.</summary>
    public void SimulateDrop()
    {
        _log.Event("TestDrop").Warning("Simulating a connection drop (test flag)");
        Close(new IOException("Simulated connection drop"));
        _client.Dispose();
    }

    // Must never throw: the library turns an observer exception into a dead connection.
    private void OnMessage(IMessage message)
    {
        try
        {
            Interlocked.Exchange(ref _lastReceivedTicks, DateTime.UtcNow.Ticks);

            // The library delivers a raw envelope for messages with a clientMsgId, and for messages it cannot
            // decode; it then delivers the decoded copy only if it could decode it. The envelope completes the
            // matching request; listeners get the decoded copy — from us when the library has none.
            if (message is ProtoMessage envelope)
            {
                var libraryCannotDecode = PayloadDecoder.LibraryCannotDecode(envelope);
                var decoded = PayloadDecoder.Decode(envelope);
                if (decoded is null)
                {
                    _log.Debug("← unknown payload type {PayloadType}", envelope.PayloadType);
                    return;
                }

                if (envelope.HasClientMsgId && _pending.TryGetValue(envelope.ClientMsgId, out var pending))
                {
                    _log.Debug("← {Response} {ClientMsgId}", decoded.GetType().Name, envelope.ClientMsgId);
                    if (pending.OnMessage(decoded))
                        _pending.TryRemove(envelope.ClientMsgId, out _);
                }
                if (libraryCannotDecode)
                    MessageReceived?.Invoke(decoded);
                return;
            }

            MessageReceived?.Invoke(message);
        }
        catch (Exception ex)
        {
            _log.Event("HandlerError").Error(ex, "Error while handling {Message}", message.GetType().Name);
        }
    }

    private void OnError(Exception error) => Close(error);

    private void Close(Exception? error)
    {
        if (!_closed.TrySetResult(_disposing ? null : error))
            return;

        var reason = _disposing ? null : error ?? new IOException("Connection closed by the server");
        foreach (var (_, pending) in _pending)
            pending.Fail(new IOException("Connection closed", reason));
    }

    public ValueTask DisposeAsync()
    {
        if (_disposing)
            return ValueTask.CompletedTask;

        _disposing = true;
        _subscription.Dispose();
        _client.Dispose();
        Close(null);
        _log.Event("Disconnected").Information("Disconnected");
        return ValueTask.CompletedTask;
    }
}
