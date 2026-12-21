using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using TwitchLib.Api.Core.Exceptions;
using TwitchSubscriberPictures.Core.Abstractions;
using TwitchSubscriberPictures.Core.Models;
using TwitchSubscriberPictures.Core.Services;
using TwitchSubscriberPictures.Core.Storage;

namespace TwitchSubscriberPictures.ViewModels;

public sealed class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly AppSettingsStore _settingsStore;
    private readonly ITokenStore _tokenStore;
    private readonly ITwitchApiFactory _apiFactory;
    private readonly TwitchSubscriberClient _subscriberClient;
    private readonly TwitchDeviceCodeAuthService _deviceCodeAuthService;
    private readonly ITwitchDeviceCodeClient _deviceCodeClient;
    private readonly PhotoSyncEngine _photoSync;
    private readonly UiLogSink _logSink;

    // Serializes everything that reads or writes the subscriber list or the
    // folders. Reconciliations (UI, poll timer) and EventSub notifications arrive
    // on different threads; without this they raced on _activeSubscribers and
    // EventSub changes that arrived during a sync were silently dropped.
    private readonly SemaphoreSlim _syncGate = new(1, 1);

    // Twitch requires apps to validate their token at least once an hour.
    private static readonly TimeSpan TokenValidationInterval = TimeSpan.FromMinutes(50);

    private AppSettings _settings = new();
    private TwitchToken? _activeToken;
    private string? _broadcasterId;
    private List<ActiveSubscriber> _activeSubscribers = new();
    private TwitchEventSubService? _eventSubService;
    private CancellationTokenSource? _pollCts;
    private int _pollLoopIntervalMinutes;
    private CancellationTokenSource? _authCts;

    // Cancelled on shutdown and when a new authorization makes the retry obsolete.
    private readonly CancellationTokenSource _startupRetryCts = new();
    private DateTimeOffset _lastTokenValidationUtc = DateTimeOffset.MinValue;
    private bool _skipTokenValidation;

    // Set when Twitch rejected the token for good; cleared by a new authorization.
    private volatile bool _tokenRejected;

    // False until Helix returned the full list once. Applying an EventSub change to
    // the initial empty list would remove everyone else's photo from ActivePhotos.
    private bool _subscriberListLoaded;
    private readonly ConcurrentQueue<Action> _pendingChanges = new();
    private readonly SemaphoreSlim _eventSubGate = new(1, 1);
    private volatile bool _eventSubStartFailed;
    private Uri? _eventSubWebSocketUri;
    private bool _registerEventSubSubscriptions;
    private bool _isBusy;
    private bool _isDisposed;

    private string _allPhotosPath = string.Empty;
    private string _activePhotosPath = string.Empty;
    private string _twitchClientId = string.Empty;
    private int _pollIntervalMinutes = AppSettings.DefaultPollIntervalMinutes;
    private string _connectionStatusText = "Disconnected";
    private Brush _connectionStatusBrush = Brushes.Gray;
    private TwitchConnectionStatus _connectionState = TwitchConnectionStatus.Disconnected;

    public MainViewModel(
        AppSettingsStore settingsStore,
        ITokenStore tokenStore,
        ITwitchApiFactory apiFactory,
        TwitchSubscriberClient subscriberClient,
        TwitchDeviceCodeAuthService deviceCodeAuthService,
        ITwitchDeviceCodeClient deviceCodeClient,
        PhotoSyncEngine photoSync,
        UiLogSink logSink,
        Uri? eventSubWebSocketUri = null,
        bool registerEventSubSubscriptions = true)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _tokenStore = tokenStore ?? throw new ArgumentNullException(nameof(tokenStore));
        _apiFactory = apiFactory ?? throw new ArgumentNullException(nameof(apiFactory));
        _subscriberClient = subscriberClient ?? throw new ArgumentNullException(nameof(subscriberClient));
        _deviceCodeAuthService = deviceCodeAuthService ?? throw new ArgumentNullException(nameof(deviceCodeAuthService));
        _deviceCodeClient = deviceCodeClient ?? throw new ArgumentNullException(nameof(deviceCodeClient));
        _photoSync = photoSync ?? throw new ArgumentNullException(nameof(photoSync));
        _logSink = logSink ?? throw new ArgumentNullException(nameof(logSink));
        _eventSubWebSocketUri = eventSubWebSocketUri;
        _registerEventSubSubscriptions = registerEventSubSubscriptions;

        BrowseAllPhotosCommand = new AsyncRelayCommand(BrowseAllPhotosAsync);
        BrowseActivePhotosCommand = new AsyncRelayCommand(BrowseActivePhotosAsync);
        ConnectTwitchCommand = new AsyncRelayCommand(ConnectTwitchAsync);
        UpdateNowCommand = new AsyncRelayCommand(UpdateNowAsync);
        SaveSettingsCommand = new AsyncRelayCommand(SaveSettingsAsync);
    }

    public event Action<TwitchConnectionStatus>? ConnectionStateChanged;

    public ObservableCollection<SubscriberPhotoStatus> Subscribers { get; } = new();

    public ObservableCollection<LogEntryViewModel> LogEntries => _logSink.Entries;

    public ICommand BrowseAllPhotosCommand { get; }

    public ICommand BrowseActivePhotosCommand { get; }

    public ICommand ConnectTwitchCommand { get; }

    public ICommand UpdateNowCommand { get; }

    public ICommand SaveSettingsCommand { get; }

    public string AllPhotosPath
    {
        get => _allPhotosPath;
        set => SetProperty(ref _allPhotosPath, value);
    }

    public string ActivePhotosPath
    {
        get => _activePhotosPath;
        set => SetProperty(ref _activePhotosPath, value);
    }

    public string TwitchClientId
    {
        get => _twitchClientId;
        set => SetProperty(ref _twitchClientId, value);
    }

    public int PollIntervalMinutes
    {
        get => _pollIntervalMinutes;
        set => SetProperty(ref _pollIntervalMinutes, value);
    }

    public string ConnectionStatusText
    {
        get => _connectionStatusText;
        private set => SetProperty(ref _connectionStatusText, value);
    }

    public Brush ConnectionStatusBrush
    {
        get => _connectionStatusBrush;
        private set => SetProperty(ref _connectionStatusBrush, value);
    }

    public TwitchConnectionStatus ConnectionState
    {
        get => _connectionState;
        private set => SetProperty(ref _connectionState, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    public async Task InitializeAsync()
    {
        _settings = await _settingsStore.LoadAsync();
        AllPhotosPath = _settings.AllPhotosPath;
        ActivePhotosPath = _settings.ActivePhotosPath;
        TwitchClientId = AppSettings.DefaultTwitchClientId;
        PollIntervalMinutes = _settings.PollIntervalMinutes;

        _logSink.Log(AppLogLevel.Info, "Settings loaded.");

        _activeToken = await _tokenStore.LoadAsync();
        if (_activeToken is null)
        {
            SetStatus(TwitchConnectionStatus.TokenInvalid, "Token invalid");

            if (!string.IsNullOrWhiteSpace(TwitchClientId))
            {
                _logSink.Log(AppLogLevel.Info, "No stored Twitch token found. Starting authorization.");
                await StartAuthorizationAsync();
            }
            else
            {
                _logSink.Log(AppLogLevel.Info, "No stored Twitch token found. Enter your Client ID and click Connect Twitch.");
            }

            return;
        }

        await StartWithStoredTokenAsync();
    }

    public async Task InitializeMockAsync(
        string clientId,
        string broadcasterId,
        TwitchToken token)
    {
        TwitchClientId = clientId;
        _activeToken = token;
        _broadcasterId = broadcasterId;

        // The mock API does not serve id.twitch.tv/oauth2/validate.
        _skipTokenValidation = true;
        _logSink.Log(AppLogLevel.Info, "Starting in Twitch CLI mock API mode.");
        await StartConnectedAsync();
    }

    public async Task ShutdownAsync()
    {
        _isDisposed = true;
        _startupRetryCts.Cancel();
        _authCts?.Cancel();

        if (_pollCts is not null)
        {
            _pollCts.Cancel();
            _pollCts.Dispose();
            _pollCts = null;
        }

        if (_eventSubService is not null)
        {
            await _eventSubService.DisposeAsync().ConfigureAwait(false);
            _eventSubService = null;
        }

        await SaveSettingsAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        await ShutdownAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Connects with the stored token. If Twitch cannot be reached (for example
    /// because the PC started before its network), keeps trying until it can.
    /// </summary>
    private async Task StartWithStoredTokenAsync()
    {
        var cancellationToken = _startupRetryCts.Token;
        var delay = TimeSpan.FromSeconds(5);

        try
        {
            while (!await TryStartWithStoredTokenAsync(cancellationToken))
            {
                _logSink.Log(AppLogLevel.Info, $"Trying to connect again in {delay.TotalSeconds:0} s.");
                await Task.Delay(delay, cancellationToken);
                delay = TimeSpan.FromSeconds(Math.Min(60, delay.TotalSeconds * 2));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down, or connected through a new authorization.
        }
    }

    /// <returns>False if Twitch could not be reached and a later attempt may succeed.</returns>
    private async Task<bool> TryStartWithStoredTokenAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(TwitchClientId))
        {
            SetStatus(TwitchConnectionStatus.TokenInvalid, "Token invalid");
            _logSink.Log(AppLogLevel.Warning, "Twitch Client ID is missing. Enter it and click Connect Twitch.");
            return true;
        }

        try
        {
            if (await PrepareStoredTokenAsync(cancellationToken))
            {
                await StartConnectedAsync();
            }
            else if (Volatile.Read(ref _authCts) is null)
            {
                // Do not replace an authorization the user already started.
                await StartAuthorizationAsync();
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (NetworkFailure.IsTransient(ex))
        {
            _logSink.Log(
                AppLogLevel.Error,
                $"Could not connect to Twitch on startup: {NetworkFailure.Describe(ex)}");

            if (Volatile.Read(ref _authCts) is null)
            {
                SetStatus(TwitchConnectionStatus.Disconnected, "No connection to Twitch - retrying");
            }

            return false;
        }
        catch (Exception ex)
        {
            _logSink.Log(
                AppLogLevel.Error,
                $"Could not start with stored Twitch token: {NetworkFailure.Describe(ex)}");
            SetStatus(TwitchConnectionStatus.TokenInvalid, "Token invalid");
            return true;
        }
    }

    /// <summary>
    /// Validates the stored token, refreshes it if needed and reads the broadcaster ID.
    /// </summary>
    /// <returns>False if the token is unusable and a new authorization is needed.</returns>
    private async Task<bool> PrepareStoredTokenAsync(CancellationToken cancellationToken)
    {
        // A new authorization replaces the token under the same gate and cancels
        // this attempt, so an old token can never overwrite the new one.
        await _syncGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var token = _activeToken!;
            var validation = token.IsExpired()
                ? null
                : await _subscriberClient.ValidateTokenAsync(TwitchClientId, string.Empty, token.AccessToken);

            if (validation is null)
            {
                _logSink.Log(AppLogLevel.Info, "Stored Twitch token is invalid or expired. Attempting refresh.");
                var refreshed = await _deviceCodeClient.RefreshTokenAsync(TwitchClientId, token.RefreshToken);
                if (refreshed is null)
                {
                    return false;
                }

                _activeToken = refreshed;
                await SaveTokenAsync(refreshed);
                validation = await _subscriberClient.ValidateTokenAsync(
                    TwitchClientId,
                    string.Empty,
                    refreshed.AccessToken);
            }

            if (string.IsNullOrWhiteSpace(validation?.UserId))
            {
                return false;
            }

            _broadcasterId = validation.UserId;
            _lastTokenValidationUtc = DateTimeOffset.UtcNow;
            return true;
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private async Task ConnectTwitchAsync()
    {
        await SaveSettingsAsync();
        await StartAuthorizationAsync();
    }

    private async Task StartAuthorizationAsync()
    {
        if (string.IsNullOrWhiteSpace(TwitchClientId))
        {
            SetStatus(TwitchConnectionStatus.TokenInvalid, "Token invalid");
            _logSink.Log(AppLogLevel.Error, "Enter your Twitch Client ID before connecting.");
            return;
        }

        // Only one device-code flow may run at a time. Clicking Connect Twitch
        // while the startup authorization is still waiting replaces it.
        var authCts = new CancellationTokenSource();
        var previousAuthCts = Interlocked.Exchange(ref _authCts, authCts);
        previousAuthCts?.Cancel();

        try
        {
            SetStatus(TwitchConnectionStatus.TokenInvalid, "Waiting for Twitch authorization...");
            var token = await _deviceCodeAuthService.StartAsync(TwitchClientId, authCts.Token);

            // Save first: the device code is spent, so a failed validation request
            // must not lose the token.
            authCts.Token.ThrowIfCancellationRequested();
            await SaveTokenAsync(token);

            var broadcasterId = await _subscriberClient.GetBroadcasterIdFromTokenAsync(
                TwitchClientId,
                string.Empty,
                token.AccessToken,
                authCts.Token);
            authCts.Token.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(broadcasterId))
            {
                SetStatus(TwitchConnectionStatus.TokenInvalid, "Token invalid");
                _logSink.Log(AppLogLevel.Error, "Twitch authorization succeeded, but the token could not be validated.");
                return;
            }

            // A sync that is still running may refresh the previous token; wait for
            // it so that it cannot overwrite the new one.
            await _syncGate.WaitAsync(authCts.Token);
            try
            {
                if (!string.Equals(_broadcasterId, broadcasterId, StringComparison.Ordinal))
                {
                    _activeSubscribers = new List<ActiveSubscriber>();
                    _subscriberListLoaded = false;
                }

                _activeToken = token;
                _broadcasterId = broadcasterId;
                _lastTokenValidationUtc = DateTimeOffset.UtcNow;
                _tokenRejected = false;
                _startupRetryCts.Cancel();
                await SaveTokenAsync(token);
            }
            finally
            {
                _syncGate.Release();
            }

            await StartConnectedAsync();
        }
        catch (OperationCanceledException)
        {
            // A cancelled flow that was replaced by a newer one must not overwrite
            // the newer flow's status.
            if (ReferenceEquals(Volatile.Read(ref _authCts), authCts))
            {
                SetStatus(TwitchConnectionStatus.TokenInvalid, "Token invalid");
                _logSink.Log(AppLogLevel.Warning, "Twitch authorization was cancelled.");
            }
        }
        catch (Exception ex)
        {
            SetStatus(TwitchConnectionStatus.TokenInvalid, "Token invalid");
            _logSink.Log(AppLogLevel.Error, $"Twitch authorization failed: {NetworkFailure.Describe(ex)}");
        }
        finally
        {
            Interlocked.CompareExchange(ref _authCts, null, authCts);
            authCts.Dispose();
        }
    }

    private async Task SaveTokenAsync(TwitchToken token)
    {
        try
        {
            await _tokenStore.SaveAsync(token);
        }
        catch (Exception ex)
        {
            // The token still works for this session.
            _logSink.Log(AppLogLevel.Error, $"Could not save the Twitch token: {ex.Message}");
        }
    }

    private async Task StartConnectedAsync()
    {
        if (_activeToken is null)
        {
            return;
        }

        SetStatus(TwitchConnectionStatus.Connected, "Connected");
        await RunReconciliationAsync();
        await StartEventSubAsync();
        StartPollLoop();
    }

    private async Task StartEventSubAsync()
    {
        // Called from the UI and from the poll loop; two overlapping starts would
        // leave a second, orphaned connection behind.
        await _eventSubGate.WaitAsync();
        try
        {
            await StartEventSubCoreAsync();
        }
        finally
        {
            _eventSubGate.Release();
        }
    }

    private async Task StartEventSubCoreAsync()
    {
        if (_eventSubService is { } previous)
        {
            _eventSubService = null;
            previous.LiveStatusChanged -= OnEventSubLiveStatusChanged;
            previous.ConnectionError -= OnEventSubConnectionError;
            await previous.DisposeAsync();
        }

        _eventSubStartFailed = false;
        if (_isDisposed || _tokenRejected || _activeToken is null || string.IsNullOrWhiteSpace(_broadcasterId))
        {
            return;
        }

        var service = new TwitchEventSubService(
            _apiFactory,
            _logSink,
            webSocketUri: _eventSubWebSocketUri,
            registerSubscriptions: _registerEventSubSubscriptions,
            accessTokenProvider: GetEventSubAccessTokenAsync);
        service.SubscriberListChanged += OnSubscriberListChanged;
        service.ConnectionError += OnEventSubConnectionError;
        service.LiveStatusChanged += OnEventSubLiveStatusChanged;
        _eventSubService = service;

        try
        {
            // "EventSub live" is set by LiveStatusChanged, once the subscriptions
            // are registered and not merely when the socket is open.
            await service.StartAsync(
                TwitchClientId,
                string.Empty,
                _activeToken.AccessToken,
                _broadcasterId);
        }
        catch (Exception ex)
        {
            if (_isDisposed || _tokenRejected)
            {
                return;
            }

            _eventSubStartFailed = true;
            SetStatus(TwitchConnectionStatus.Connected, "Connected");
            _logSink.Log(
                AppLogLevel.Error,
                $"Could not start EventSub connection: {NetworkFailure.Describe(ex)}. " +
                "It will be retried with the next scheduled reconciliation.");
        }
    }

    private async Task<string?> GetEventSubAccessTokenAsync()
    {
        await _syncGate.WaitAsync();
        try
        {
            return await EnsureValidTokenAsync(force: true) ? _activeToken?.AccessToken : null;
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private Task OnEventSubConnectionError(string message)
    {
        if (!_tokenRejected && ConnectionState != TwitchConnectionStatus.TokenInvalid)
        {
            SetStatus(TwitchConnectionStatus.Connected, "Connected - EventSub unavailable");
        }

        return Task.CompletedTask;
    }

    private Task OnEventSubLiveStatusChanged(bool isLive)
    {
        if (_tokenRejected || ConnectionState == TwitchConnectionStatus.TokenInvalid)
        {
            return Task.CompletedTask;
        }

        if (isLive)
        {
            SetStatus(TwitchConnectionStatus.EventSubLive, "Connected — EventSub live");
        }
        else
        {
            SetStatus(TwitchConnectionStatus.Connected, "Connected - EventSub reconnecting");
        }

        return Task.CompletedTask;
    }

    private async Task OnSubscriberListChanged(SubscriberChangedEventArgs e)
    {
        switch (e.ChangeType)
        {
            case SubscriberChangeType.Subscribed:
            case SubscriberChangeType.Resubscribed:
                await RunFileSyncAsync(() => UpsertActiveSubscriber(e.Subscriber));
                break;

            case SubscriberChangeType.Unsubscribed:
                await RunFileSyncAsync(() => RemoveActiveSubscriber(e.Subscriber));
                break;

            case SubscriberChangeType.Gifted:
                // A channel.subscription.gift event identifies the gifter but not
                // the individual recipients, so a full Helix refresh is required here.
                await RunReconciliationAsync();
                break;
        }
    }

    private void UpsertActiveSubscriber(ActiveSubscriber subscriber)
    {
        var existingIndex = _activeSubscribers.FindIndex(existing =>
            string.Equals(existing.UserId, subscriber.UserId, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(existing.UserId));

        if (existingIndex < 0)
        {
            existingIndex = _activeSubscribers.FindIndex(existing =>
                string.Equals(existing.UserLogin, subscriber.UserLogin, StringComparison.OrdinalIgnoreCase));
        }

        if (existingIndex >= 0)
        {
            _activeSubscribers[existingIndex] = subscriber;
        }
        else
        {
            _activeSubscribers.Add(subscriber);
        }
    }

    private void RemoveActiveSubscriber(ActiveSubscriber subscriber)
    {
        _activeSubscribers.RemoveAll(existing =>
            (!string.IsNullOrWhiteSpace(existing.UserId) &&
             string.Equals(existing.UserId, subscriber.UserId, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(existing.UserLogin) &&
             string.Equals(existing.UserLogin, subscriber.UserLogin, StringComparison.OrdinalIgnoreCase)));
    }

    private void StartPollLoop()
    {
        _pollCts?.Cancel();
        _pollCts?.Dispose();
        _pollCts = new CancellationTokenSource();

        var token = _pollCts.Token;
        _pollLoopIntervalMinutes = Math.Max(AppSettings.MinimumPollIntervalMinutes, PollIntervalMinutes);
        var interval = TimeSpan.FromMinutes(_pollLoopIntervalMinutes);
        _ = Task.Run(async () =>
        {
            // Tick at least once per validation interval, so that the hourly token
            // check also happens when a longer polling interval is configured.
            using var timer = new PeriodicTimer(
                interval < TokenValidationInterval ? interval : TokenValidationInterval);
            var nextReconciliation = DateTimeOffset.UtcNow + interval;

            try
            {
                while (await timer.WaitForNextTickAsync(token))
                {
                    if (_tokenRejected)
                    {
                        continue;
                    }

                    // One second of slack, so timer jitter never skips a full tick.
                    if (DateTimeOffset.UtcNow + TimeSpan.FromSeconds(1) >= nextReconciliation)
                    {
                        nextReconciliation = DateTimeOffset.UtcNow + interval;
                        _logSink.Log(AppLogLevel.Info, "Scheduled reconciliation started.");
                        await RunReconciliationAsync();
                    }
                    else
                    {
                        await CheckTokenAsync();
                    }

                    if (_eventSubStartFailed && !token.IsCancellationRequested)
                    {
                        _logSink.Log(AppLogLevel.Info, "Retrying EventSub connection.");
                        await StartEventSubAsync();
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logSink.Log(AppLogLevel.Error, $"Scheduled reconciliation stopped: {ex.Message}");
            }
        }, token);
    }

    private async Task CheckTokenAsync()
    {
        await _syncGate.WaitAsync();
        try
        {
            await EnsureValidTokenAsync(force: true);
        }
        catch (Exception ex)
        {
            _logSink.Log(AppLogLevel.Warning, $"Token check failed: {NetworkFailure.Describe(ex)}");
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private async Task UpdateNowAsync()
    {
        await RunReconciliationAsync();
    }

    private async Task RunReconciliationAsync()
    {
        if (_tokenRejected || _activeToken is null || string.IsNullOrWhiteSpace(_broadcasterId))
        {
            _logSink.Log(AppLogLevel.Warning, "Twitch is not connected, so reconciliation cannot run.");
            return;
        }

        if (string.IsNullOrWhiteSpace(AllPhotosPath) || string.IsNullOrWhiteSpace(ActivePhotosPath))
        {
            _logSink.Log(AppLogLevel.Error, "Both AllPhotos and ActivePhotos folders must be selected.");
            return;
        }

        await _syncGate.WaitAsync();
        IsBusy = true;

        try
        {
            await ReconcileAsync();
        }
        catch (Exception ex)
        {
            _logSink.Log(AppLogLevel.Error, $"Reconciliation failed: {NetworkFailure.Describe(ex)}");
        }
        finally
        {
            IsBusy = false;
            _syncGate.Release();
        }
    }

    // Must be called while holding _syncGate.
    private async Task ReconcileAsync()
    {
        if (!await EnsureValidTokenAsync(force: false))
        {
            return;
        }

        IReadOnlyList<ActiveSubscriber> subscribers;
        try
        {
            subscribers = await FetchSubscribersAsync();
        }
        catch (Exception ex) when (
            !_skipTokenValidation && (ex is BadScopeException or TokenExpiredException))
        {
            // Twitch answered 401 although the last validation succeeded: the token
            // was revoked in the meantime. Validate or refresh it and try once more.
            if (!await EnsureValidTokenAsync(force: true))
            {
                return;
            }

            subscribers = await FetchSubscribersAsync();
        }

        _activeSubscribers = subscribers.ToList();
        _subscriberListLoaded = true;
        await SyncActiveSubscribersAsync(_activeSubscribers);
    }

    private Task<IReadOnlyList<ActiveSubscriber>> FetchSubscribersAsync()
        => _subscriberClient.GetActiveSubscribersAsync(
            TwitchClientId,
            string.Empty,
            _activeToken!.AccessToken,
            _broadcasterId!);

    /// <summary>
    /// Validates the access token at most once per <see cref="TokenValidationInterval"/>
    /// (always with <paramref name="force"/>)
    /// and refreshes it when it has expired. Access tokens only live a few hours,
    /// so without this a long-running session stopped working after expiry.
    /// Must be called while holding <see cref="_syncGate"/>.
    /// </summary>
    private async Task<bool> EnsureValidTokenAsync(bool force)
    {
        var token = _activeToken;
        if (token is null || _tokenRejected)
        {
            return false;
        }

        if (_skipTokenValidation)
        {
            return true;
        }

        var now = DateTimeOffset.UtcNow;
        if (!force && !token.IsExpired(now) && now - _lastTokenValidationUtc < TokenValidationInterval)
        {
            return true;
        }

        if (!token.IsExpired(now))
        {
            var validation = await _subscriberClient.ValidateTokenAsync(
                TwitchClientId,
                string.Empty,
                token.AccessToken);

            if (validation is not null)
            {
                _lastTokenValidationUtc = now;
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(token.RefreshToken))
        {
            _logSink.Log(AppLogLevel.Info, "Twitch access token expired or was revoked. Refreshing it.");
            var refreshed = await _deviceCodeClient.RefreshTokenAsync(TwitchClientId, token.RefreshToken);
            if (refreshed is not null)
            {
                _activeToken = refreshed;
                _lastTokenValidationUtc = now;
                await SaveTokenAsync(refreshed);
                _logSink.Log(AppLogLevel.Info, "Twitch access token refreshed.");
                return true;
            }
        }

        _tokenRejected = true;
        SetStatus(TwitchConnectionStatus.TokenInvalid, "Token invalid");

        // Without a token EventSub would only reconnect and fail in a loop.
        if (_eventSubService is { } eventSub)
        {
            _ = eventSub.StopAsync();
        }

        _logSink.Log(
            AppLogLevel.Error,
            "The Twitch token is no longer valid and could not be refreshed. Click Connect Twitch to authorize again.");
        return false;
    }

    private async Task RunFileSyncAsync(Action applyChange)
    {
        // A gift bomb raises one event per recipient. Whoever gets the gate first
        // applies everything queued so far, so a burst needs only a few syncs.
        _pendingChanges.Enqueue(applyChange);
        await _syncGate.WaitAsync();
        IsBusy = true;

        try
        {
            if (_pendingChanges.IsEmpty)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(AllPhotosPath) || string.IsNullOrWhiteSpace(ActivePhotosPath))
            {
                _logSink.Log(AppLogLevel.Error, "Both AllPhotos and ActivePhotos folders must be selected.");
                _pendingChanges.Clear();
                return;
            }

            if (!_subscriberListLoaded)
            {
                await ReconcileAsync();
                if (!_subscriberListLoaded)
                {
                    // The next successful reconciliation fetches the full list.
                    _pendingChanges.Clear();
                    return;
                }
            }

            while (_pendingChanges.TryDequeue(out var change))
            {
                change();
            }

            await SyncActiveSubscribersAsync(_activeSubscribers);
        }
        catch (Exception ex)
        {
            if (!_subscriberListLoaded)
            {
                // The next successful reconciliation fetches the full list.
                _pendingChanges.Clear();
            }

            _logSink.Log(AppLogLevel.Error, $"File sync failed: {NetworkFailure.Describe(ex)}");
        }
        finally
        {
            IsBusy = false;
            _syncGate.Release();
        }
    }

    private async Task SyncActiveSubscribersAsync(IReadOnlyCollection<ActiveSubscriber> subscribers)
    {
        var result = await _photoSync.ReconcileAsync(subscribers, AllPhotosPath, ActivePhotosPath);

        UpdateSubscribers(result.Subscribers);
        _logSink.Log(AppLogLevel.Info, $"Photo sync complete: {subscribers.Count} active subscriber(s).");

        foreach (var error in result.Errors)
        {
            _logSink.Log(AppLogLevel.Error, error);
        }
    }

    private void UpdateSubscribers(IReadOnlyList<SubscriberPhotoStatus> statuses)
    {
        RunOnUi(() =>
        {
            Subscribers.Clear();
            foreach (var status in statuses)
            {
                Subscribers.Add(status);
            }
        });
    }

    private async Task BrowseAllPhotosAsync()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select the AllPhotos folder",
            InitialDirectory = GetInitialDirectory(AllPhotosPath)
        };

        if (dialog.ShowDialog() == true)
        {
            if (PhotoSyncEngine.IsSameDirectory(dialog.FolderName, ActivePhotosPath))
            {
                _logSink.Log(AppLogLevel.Error, "AllPhotos must be a different folder than ActivePhotos.");
                return;
            }

            AllPhotosPath = dialog.FolderName;
            await SaveSettingsAsync();
            await TryRunImmediateSyncAsync();
        }
    }

    private async Task BrowseActivePhotosAsync()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select the ActivePhotos folder",
            InitialDirectory = GetInitialDirectory(ActivePhotosPath)
        };

        if (dialog.ShowDialog() == true)
        {
            if (PhotoSyncEngine.IsSameDirectory(dialog.FolderName, AllPhotosPath))
            {
                _logSink.Log(AppLogLevel.Error, "ActivePhotos must be a different folder than AllPhotos.");
                return;
            }

            ActivePhotosPath = dialog.FolderName;
            await SaveSettingsAsync();
            await TryRunImmediateSyncAsync();
        }
    }

    private async Task TryRunImmediateSyncAsync()
    {
        if (string.IsNullOrWhiteSpace(AllPhotosPath) ||
            string.IsNullOrWhiteSpace(ActivePhotosPath) ||
            _activeToken is null ||
            string.IsNullOrWhiteSpace(_broadcasterId))
        {
            return;
        }

        await RunReconciliationAsync();
    }

    private static string GetInitialDirectory(string currentPath)
    {
        if (!string.IsNullOrWhiteSpace(currentPath) && Directory.Exists(currentPath))
        {
            return currentPath;
        }

        return Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
    }

    private async Task SaveSettingsAsync()
    {
        _settings.AllPhotosPath = AllPhotosPath;
        _settings.ActivePhotosPath = ActivePhotosPath;
        _settings.TwitchClientId = TwitchClientId;
        _settings.PollIntervalMinutes = Math.Max(AppSettings.MinimumPollIntervalMinutes, PollIntervalMinutes);
        _settings.Normalize();

        PollIntervalMinutes = _settings.PollIntervalMinutes;

        if (PhotoSyncEngine.IsSameDirectory(AllPhotosPath, ActivePhotosPath))
        {
            _logSink.Log(
                AppLogLevel.Warning,
                "AllPhotos and ActivePhotos point to the same folder. Photo sync stays disabled until they differ.");
        }

        try
        {
            await _settingsStore.SaveAsync(_settings);
            _logSink.Log(AppLogLevel.Info, "Settings saved.");
        }
        catch (Exception ex)
        {
            _logSink.Log(AppLogLevel.Error, $"Could not save settings: {ex.Message}");
        }

        // Apply a changed polling interval right away instead of after a restart.
        if (_pollCts is not null &&
            !_isDisposed &&
            _pollLoopIntervalMinutes != _settings.PollIntervalMinutes)
        {
            StartPollLoop();
            _logSink.Log(AppLogLevel.Info, $"Polling interval set to {_settings.PollIntervalMinutes} minute(s).");
        }
    }

    private void SetStatus(TwitchConnectionStatus status, string text)
    {
        RunOnUi(() =>
        {
            ConnectionState = status;
            ConnectionStatusText = text;
            ConnectionStatusBrush = status switch
            {
                TwitchConnectionStatus.EventSubLive => Brushes.Green,
                TwitchConnectionStatus.Connected => Brushes.YellowGreen,
                TwitchConnectionStatus.TokenInvalid => Brushes.OrangeRed,
                _ => Brushes.Gray
            };

            ConnectionStateChanged?.Invoke(status);
        });
    }

    private void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.InvokeAsync(action);
        }
    }
}
