using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using TwitchLib.Api.Core.Enums;
using TwitchLib.EventSub.Core.EventArgs.Channel;
using TwitchLib.EventSub.Websockets;
using TwitchLib.EventSub.Websockets.Core.EventArgs;
using TwitchSubscriberPictures.Core.Abstractions;
using TwitchSubscriberPictures.Core.Models;

namespace TwitchSubscriberPictures.Core.Services;

public sealed class TwitchEventSubService : IAsyncDisposable
{
    private const int MaxConnectAttempts = 4;
    private static readonly TimeSpan DisconnectTimeout = TimeSpan.FromSeconds(3);

    private readonly ITwitchApiFactory _apiFactory;
    private readonly IAppLogger _logger;
    private readonly bool _registerSubscriptions;
    private readonly Uri? _webSocketUri;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    private readonly Func<Task<string?>>? _accessTokenProvider;

    // Replaced by a fresh instance for every reconnect; see ReplaceClient.
    private volatile EventSubWebsocketClient _client;
    private volatile bool _reconnectNeeded;
    private int _failedSessions;
    private CancellationTokenSource _stopCts = new();
    private int _reconnectLoopRunning;
    private volatile bool _started;
    private string _clientId = string.Empty;
    private string _clientSecret = string.Empty;
    private volatile string _accessToken = string.Empty;
    private string _broadcasterId = string.Empty;

    public TwitchEventSubService(
        ITwitchApiFactory apiFactory,
        IAppLogger logger,
        EventSubWebsocketClient? client = null,
        Uri? webSocketUri = null,
        bool registerSubscriptions = true,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<Task<string?>>? accessTokenProvider = null)
    {
        _apiFactory = apiFactory ?? throw new ArgumentNullException(nameof(apiFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _webSocketUri = webSocketUri;
        _registerSubscriptions = registerSubscriptions;
        _delay = delay ?? Task.Delay;
        _accessTokenProvider = accessTokenProvider;
        _client = client ?? new EventSubWebsocketClient(NullLoggerFactory.Instance);
        AttachHandlers(_client);
    }

    public event Func<SubscriberChangedEventArgs, Task>? SubscriberListChanged;

    public event Func<string, Task>? ConnectionError;

    /// <summary>
    /// Raised with <c>true</c> once a WebSocket session is established (and its
    /// subscriptions registered) and with <c>false</c> when the session drops.
    /// </summary>
    public event Func<bool, Task>? LiveStatusChanged;

    public string? SessionId => _client.SessionId;

    public async Task StartAsync(
        string clientId,
        string clientSecret,
        string accessToken,
        string broadcasterId,
        CancellationToken cancellationToken = default)
    {
        if (_started)
        {
            return;
        }

        _clientId = clientId;
        _clientSecret = clientSecret;
        _accessToken = accessToken;
        _broadcasterId = broadcasterId;
        _stopCts.Dispose();
        _stopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _started = true;

        _logger.Log(AppLogLevel.Info, "Connecting to Twitch EventSub WebSocket.");

        try
        {
            await ConnectWithRetryAsync().ConfigureAwait(false);
        }
        catch
        {
            // Leave the service restartable: a failed start must not make a later
            // StartAsync call return early without connecting.
            _started = false;
            throw;
        }
    }

    private async Task ConnectWithRetryAsync()
    {
        Exception? lastFailure = null;
        var stopToken = _stopCts.Token;

        for (var attempt = 1; attempt <= MaxConnectAttempts; attempt++)
        {
            var connected = false;

            try
            {
                connected = _webSocketUri is null
                    ? await _client.ConnectAsync().ConfigureAwait(false)
                    : await _client.ConnectAsync(_webSocketUri).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (!NetworkFailure.IsTransient(ex))
                {
                    throw;
                }

                lastFailure = ex;
            }

            if (connected)
            {
                if (stopToken.IsCancellationRequested)
                {
                    await DisconnectAsync(_client).ConfigureAwait(false);
                    stopToken.ThrowIfCancellationRequested();
                }

                if (attempt > 1)
                {
                    _logger.Log(AppLogLevel.Info, $"EventSub WebSocket connected on attempt {attempt}.");
                }

                return;
            }

            if (attempt == MaxConnectAttempts)
            {
                break;
            }

            var delay = TimeSpan.FromSeconds(attempt);
            var detail = lastFailure is null
                ? string.Empty
                : $" ({NetworkFailure.Describe(lastFailure)})";

            // TwitchLib reports a failed websocket handshake by returning false
            // (and raising ErrorOccurred) rather than by throwing, so the result
            // has to be checked explicitly to make the retry actually happen.
            _logger.Log(
                AppLogLevel.Warning,
                $"EventSub connection attempt {attempt}/{MaxConnectAttempts} failed{detail}. " +
                $"Retrying in {delay.TotalSeconds:0} s.");

            await _delay(delay, stopToken).ConfigureAwait(false);
        }

        throw new InvalidOperationException(
            lastFailure is null
                ? $"The EventSub WebSocket connection failed after {MaxConnectAttempts} attempts."
                : $"The EventSub WebSocket connection failed after {MaxConnectAttempts} attempts: " +
                  NetworkFailure.Describe(lastFailure),
            lastFailure);
    }

    public async Task StopAsync()
    {
        if (!_started)
        {
            return;
        }

        _started = false;
        _stopCts.Cancel();

        await DisconnectAsync(_client).ConfigureAwait(false);
    }

    // TwitchLib waits without a limit for the server to answer the close. On a dead
    // connection that answer never comes, which would block shutdown and reconnects.
    private async Task DisconnectAsync(EventSubWebsocketClient client)
    {
        try
        {
            await client.DisconnectAsync().WaitAsync(DisconnectTimeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Log(AppLogLevel.Warning, $"EventSub disconnect failed: {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);

        DetachHandlers(_client);

        _stopCts.Dispose();
    }

    private void AttachHandlers(EventSubWebsocketClient client)
    {
        client.WebsocketConnected += OnWebsocketConnected;
        client.WebsocketDisconnected += OnWebsocketDisconnected;
        client.WebsocketReconnected += OnWebsocketReconnected;
        client.ErrorOccurred += OnErrorOccurred;
        client.ChannelSubscribe += OnChannelSubscribe;
        client.ChannelSubscriptionEnd += OnChannelSubscriptionEnd;
        client.ChannelSubscriptionGift += OnChannelSubscriptionGift;
        client.ChannelSubscriptionMessage += OnChannelSubscriptionMessage;
    }

    private void DetachHandlers(EventSubWebsocketClient client)
    {
        client.WebsocketConnected -= OnWebsocketConnected;
        client.WebsocketDisconnected -= OnWebsocketDisconnected;
        client.WebsocketReconnected -= OnWebsocketReconnected;
        client.ErrorOccurred -= OnErrorOccurred;
        client.ChannelSubscribe -= OnChannelSubscribe;
        client.ChannelSubscriptionEnd -= OnChannelSubscriptionEnd;
        client.ChannelSubscriptionGift -= OnChannelSubscriptionGift;
        client.ChannelSubscriptionMessage -= OnChannelSubscriptionMessage;
    }

    private async Task OnWebsocketConnected(object? sender, WebsocketConnectedArgs e)
    {
        _logger.Log(AppLogLevel.Info, $"EventSub WebSocket connected ({_client.SessionId}).");

        // A reconnect requested by Twitch keeps the existing subscriptions.
        if (!e.IsRequestedReconnect && !await RegisterSubscriptionsAsync().ConfigureAwait(false))
        {
            // Twitch closes a session without subscriptions after about 10 s,
            // which starts the reconnect loop. Do not report it as live.
            _logger.Log(AppLogLevel.Error, "No EventSub subscription could be registered.");
            return;
        }

        if (!_started || !ReferenceEquals(sender, _client))
        {
            return;
        }

        _failedSessions = 0;
        await RaiseLiveStatusChangedAsync(true).ConfigureAwait(false);
    }

    private async Task<bool> RegisterSubscriptionsAsync()
    {
        if (!_registerSubscriptions)
        {
            return true;
        }

        // A reconnect can happen hours after StartAsync, when the token it was
        // given has expired, so ask for a current one.
        if (_accessTokenProvider is not null)
        {
            try
            {
                var current = await _accessTokenProvider().ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(current))
                {
                    return false;
                }

                _accessToken = current;
            }
            catch (Exception ex)
            {
                _logger.Log(
                    AppLogLevel.Error,
                    $"Could not get a token for EventSub: {NetworkFailure.Describe(ex)}");
                return false;
            }
        }

        var api = _apiFactory.Create(_clientId, _clientSecret, _accessToken);
        var broadcasterCondition = new Dictionary<string, string>
        {
            ["broadcaster_user_id"] = _broadcasterId
        };

        var registered = false;
        registered |= await TryCreateSubscriptionAsync(api, "channel.subscribe", "1", broadcasterCondition).ConfigureAwait(false);
        registered |= await TryCreateSubscriptionAsync(api, "channel.subscription.end", "1", broadcasterCondition).ConfigureAwait(false);
        registered |= await TryCreateSubscriptionAsync(api, "channel.subscription.gift", "1", broadcasterCondition).ConfigureAwait(false);
        registered |= await TryCreateSubscriptionAsync(api, "channel.subscription.message", "1", broadcasterCondition).ConfigureAwait(false);
        return registered;
    }

    private async Task<bool> TryCreateSubscriptionAsync(
        TwitchLib.Api.TwitchAPI api,
        string type,
        string version,
        IReadOnlyDictionary<string, string> condition)
    {
        try
        {
            await api.Helix.EventSub.CreateEventSubSubscriptionAsync(
                type,
                version,
                new Dictionary<string, string>(condition),
                EventSubTransportMethod.Websocket,
                _client.SessionId).ConfigureAwait(false);

            _logger.Log(AppLogLevel.Info, $"Registered EventSub subscription: {type}.");
            return true;
        }
        catch (Exception ex)
        {
            _logger.Log(AppLogLevel.Error, $"Could not register EventSub subscription {type}: {ex.Message}");
            return false;
        }
    }

    private async Task OnWebsocketDisconnected(object? sender, WebsocketDisconnectedArgs e)
    {
        if (!_started || !ReferenceEquals(sender, _client))
        {
            // Raised by our own StopAsync or by a client that was already
            // replaced; nothing to recover.
            return;
        }

        _logger.Log(AppLogLevel.Warning, "EventSub WebSocket disconnected.");
        _reconnectNeeded = true;
        await RaiseLiveStatusChangedAsync(false).ConfigureAwait(false);
        StartReconnectLoop();
    }

    private async Task RaiseLiveStatusChangedAsync(bool isLive)
    {
        var handler = LiveStatusChanged;
        if (handler is null)
        {
            return;
        }

        foreach (var invocation in handler.GetInvocationList())
        {
            if (invocation is Func<bool, Task> asyncInvocation)
            {
                try
                {
                    await asyncInvocation(isLive).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Log(AppLogLevel.Error, $"EventSub status handler failed: {ex.Message}");
                }
            }
        }
    }

    private Task OnWebsocketReconnected(object? sender, WebsocketReconnectedArgs e)
    {
        _logger.Log(AppLogLevel.Info, "EventSub WebSocket reconnected.");
        return Task.CompletedTask;
    }

    private Task OnErrorOccurred(object? sender, ErrorOccuredArgs e)
    {
        var message = e.Exception is not null
            ? NetworkFailure.Describe(e.Exception)
            : string.IsNullOrWhiteSpace(e.Message) ? null : e.Message;
        var effectiveMessage = message ?? "unknown error";
        _logger.Log(AppLogLevel.Error, $"EventSub error: {effectiveMessage}");
        return RaiseConnectionErrorAsync(effectiveMessage);
    }

    private async Task RaiseConnectionErrorAsync(string message)
    {
        var handler = ConnectionError;
        if (handler is null)
        {
            return;
        }

        foreach (var invocation in handler.GetInvocationList())
        {
            if (invocation is Func<string, Task> asyncInvocation)
            {
                await asyncInvocation(message).ConfigureAwait(false);
            }
        }
    }

    private Task OnChannelSubscribe(object? sender, ChannelSubscribeArgs e)
    {
        var subscriber = MapSubscriber(
            e.Payload.Event.UserId,
            e.Payload.Event.UserLogin,
            e.Payload.Event.UserName,
            e.Payload.Event.Tier,
            e.Payload.Event.IsGift);

        _logger.Log(AppLogLevel.Info, $"EventSub: {subscriber.UserLogin} subscribed.");
        return RaiseSubscriberListChangedAsync(SubscriberChangeType.Subscribed, subscriber);
    }

    private Task OnChannelSubscriptionEnd(object? sender, ChannelSubscriptionEndArgs e)
    {
        var subscriber = MapSubscriber(
            e.Payload.Event.UserId,
            e.Payload.Event.UserLogin,
            e.Payload.Event.UserName,
            e.Payload.Event.Tier,
            e.Payload.Event.IsGift);

        _logger.Log(AppLogLevel.Info, $"EventSub: {subscriber.UserLogin} subscription ended.");
        return RaiseSubscriberListChangedAsync(SubscriberChangeType.Unsubscribed, subscriber);
    }

    private Task OnChannelSubscriptionGift(object? sender, ChannelSubscriptionGiftArgs e)
    {
        var subscriber = MapSubscriber(
            e.Payload.Event.UserId,
            e.Payload.Event.UserLogin,
            e.Payload.Event.UserName,
            e.Payload.Event.Tier,
            isGift: true);

        _logger.Log(AppLogLevel.Info, $"EventSub: {subscriber.UserLogin} gifted {e.Payload.Event.Total} subscription(s).");
        return RaiseSubscriberListChangedAsync(SubscriberChangeType.Gifted, subscriber);
    }

    private Task OnChannelSubscriptionMessage(object? sender, ChannelSubscriptionMessageArgs e)
    {
        var subscriber = MapSubscriber(
            e.Payload.Event.UserId,
            e.Payload.Event.UserLogin,
            e.Payload.Event.UserName,
            e.Payload.Event.Tier,
            isGift: false);

        _logger.Log(AppLogLevel.Info, $"EventSub: subscription message from {subscriber.UserLogin}.");
        return RaiseSubscriberListChangedAsync(SubscriberChangeType.Resubscribed, subscriber);
    }

    private async Task RaiseSubscriberListChangedAsync(
        SubscriberChangeType changeType,
        ActiveSubscriber subscriber)
    {
        var handler = SubscriberListChanged;
        if (handler is null)
        {
            return;
        }

        foreach (var invocation in handler.GetInvocationList())
        {
            if (invocation is Func<SubscriberChangedEventArgs, Task> asyncInvocation)
            {
                await asyncInvocation(new SubscriberChangedEventArgs(changeType, subscriber))
                    .ConfigureAwait(false);
            }
        }
    }

    private static ActiveSubscriber MapSubscriber(
        string? userId,
        string? userLogin,
        string? userName,
        string? tier,
        bool isGift)
    {
        return new ActiveSubscriber(
            userId ?? string.Empty,
            userLogin ?? string.Empty,
            string.IsNullOrWhiteSpace(userName) ? userLogin ?? string.Empty : userName,
            tier ?? string.Empty,
            isGift);
    }

    private void StartReconnectLoop()
    {
        // Twitch can report one drop twice (session_disconnect and the keepalive
        // check), so only one reconnect loop may run at a time.
        if (Interlocked.CompareExchange(ref _reconnectLoopRunning, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(ReconnectLoopAsync);
    }

    // EventSub WebSockets can drop for reasons outside our control. Reconnect with
    // bounded exponential backoff and keep the loop alive until StopAsync cancels it.
    private async Task ReconnectLoopAsync()
    {
        try
        {
            await ReconnectUntilConnectedAsync(_stopCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // The service was stopped.
        }
        finally
        {
            // Reset on every exit path, including success; otherwise the next
            // disconnect would never start a new reconnect loop.
            Interlocked.Exchange(ref _reconnectLoopRunning, 0);
        }

        // The new session may have dropped again before the guard was released.
        if (_reconnectNeeded && _started)
        {
            StartReconnectLoop();
        }
    }

    private async Task ReconnectUntilConnectedAsync(CancellationToken stopToken)
    {
        while (_started)
        {
            // _failedSessions is only reset once a session is live. A session that
            // connects but cannot register (for example with a revoked token) is
            // closed by Twitch again and must not be retried without a delay.
            if (_failedSessions > 0)
            {
                var delaySeconds = Math.Min(30, Math.Pow(2, Math.Min(_failedSessions, 5)));
                await _delay(TimeSpan.FromSeconds(delaySeconds), stopToken).ConfigureAwait(false);
            }

            stopToken.ThrowIfCancellationRequested();
            _failedSessions++;

            var client = await ReplaceClientAsync().ConfigureAwait(false);
            try
            {
                if (await client.ConnectAsync(_webSocketUri).ConfigureAwait(false))
                {
                    if (stopToken.IsCancellationRequested)
                    {
                        await DisconnectAsync(client).ConfigureAwait(false);
                        return;
                    }

                    _logger.Log(AppLogLevel.Info, "EventSub WebSocket reconnect succeeded.");
                    return;
                }
            }
            catch (Exception ex)
            {
                _logger.Log(
                    AppLogLevel.Warning,
                    $"EventSub reconnect attempt failed: {NetworkFailure.Describe(ex)}");
            }
        }
    }

    // TwitchLib's own ReconnectAsync() always connects to the production URL, and
    // after a failed Twitch-requested reconnect it reports the new session as
    // "requested", so its subscriptions would never be registered. A new client
    // has no such leftover state.
    private async Task<EventSubWebsocketClient> ReplaceClientAsync()
    {
        var previous = _client;
        DetachHandlers(previous);
        await DisconnectAsync(previous).ConfigureAwait(false);

        var client = new EventSubWebsocketClient(NullLoggerFactory.Instance);
        AttachHandlers(client);
        _reconnectNeeded = false;
        _client = client;
        return client;
    }
}
