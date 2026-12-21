using System;
using System.Threading.Tasks;
using System.Windows;
using TwitchSubscriberPictures.Core.Abstractions;
using TwitchSubscriberPictures.Core.Models;
using TwitchSubscriberPictures.Core.Storage;
using TwitchSubscriberPictures.Core.Services;
using TwitchSubscriberPictures.ViewModels;

namespace TwitchSubscriberPictures;

public partial class App : Application
{
    private MainWindow? _mainWindow;
    private MainViewModel? _viewModel;
    private TrayIconController? _trayIcon;
    private TwitchDeviceCodeClient? _deviceCodeClient;
    private bool _isShuttingDown;

    private async void OnStartup(object sender, StartupEventArgs e)
    {
        var logSink = new UiLogSink();
        var settingsStore = new AppSettingsStore();
        var tokenStore = new TokenFileStore(new DpapiTokenProtector());

        var mockApiBaseUrl = Environment.GetEnvironmentVariable("TSP_MOCK_API_BASE_URL");
        var mockAccessToken = Environment.GetEnvironmentVariable("TSP_MOCK_ACCESS_TOKEN");
        var mockBroadcasterId = Environment.GetEnvironmentVariable("TSP_MOCK_BROADCASTER_ID");
        var isMockMode =
            !string.IsNullOrWhiteSpace(mockApiBaseUrl) &&
            !string.IsNullOrWhiteSpace(mockAccessToken) &&
            !string.IsNullOrWhiteSpace(mockBroadcasterId);

        var apiFactory = isMockMode
            ? new TwitchApiFactory(new MockApiHttpCallHandler(mockApiBaseUrl!))
            : new TwitchApiFactory(logger: logSink);

        var subscriberClient = new TwitchSubscriberClient(apiFactory, logSink);
        _deviceCodeClient = new TwitchDeviceCodeClient(logger: logSink);
        var deviceCodeAuthService = new TwitchDeviceCodeAuthService(
            _deviceCodeClient,
            new DefaultBrowserOpener(),
            logSink);
        var photoSync = new PhotoSyncEngine(logSink);

        Uri? mockWebSocketUri = null;
        var mockWebSocketUrl = Environment.GetEnvironmentVariable("TSP_MOCK_WEBSOCKET_URL");
        if (isMockMode && Uri.TryCreate(mockWebSocketUrl, UriKind.Absolute, out var parsedWebSocketUri))
        {
            mockWebSocketUri = parsedWebSocketUri;
        }

        _viewModel = new MainViewModel(
            settingsStore,
            tokenStore,
            apiFactory,
            subscriberClient,
            deviceCodeAuthService,
            _deviceCodeClient,
            photoSync,
            logSink,
            eventSubWebSocketUri: mockWebSocketUri,
            registerEventSubSubscriptions: !isMockMode);

        _viewModel.ConnectionStateChanged += status => _trayIcon?.SetStatus(status);

        _mainWindow = new MainWindow
        {
            DataContext = _viewModel
        };

        _trayIcon = new TrayIconController(ShowMainWindow, CloseFromTray);
        _trayIcon.Initialize();
        _trayIcon.SetStatus(_viewModel.ConnectionState);

        _mainWindow.Show();

        try
        {
            await InitializeViewModelAsync(isMockMode, mockAccessToken, mockBroadcasterId);
        }
        catch (Exception ex)
        {
            // OnStartup is async void: an unhandled exception here would crash the
            // process. Report it in the in-app log instead, like every other error.
            logSink.Log(AppLogLevel.Error, $"Startup failed: {ex.Message}");
        }
    }

    private async Task InitializeViewModelAsync(bool isMockMode, string? mockAccessToken, string? mockBroadcasterId)
    {
        if (_viewModel is null)
        {
            return;
        }

        if (isMockMode)
        {
            var mockClientId = Environment.GetEnvironmentVariable("TSP_MOCK_CLIENT_ID") ?? "mock-client-id";
            var mockToken = new TwitchToken(
                mockAccessToken!,
                string.Empty,
                DateTimeOffset.UtcNow.AddHours(24),
                new[] { TwitchOAuthConstants.RequiredScope });

            await _viewModel.InitializeMockAsync(mockClientId, mockBroadcasterId!, mockToken);
        }
        else
        {
            await _viewModel.InitializeAsync();
        }
    }

    public async Task ShutdownApplicationAsync()
    {
        if (_isShuttingDown)
        {
            return;
        }

        _isShuttingDown = true;

        if (_viewModel is not null)
        {
            await _viewModel.DisposeAsync();
        }

        _trayIcon?.Dispose();
        _trayIcon = null;

        _deviceCodeClient?.Dispose();
        _deviceCodeClient = null;

        Application.Current.Shutdown();
    }

    private void OnExit(object sender, ExitEventArgs e)
    {
        _trayIcon?.Dispose();
        _deviceCodeClient?.Dispose();
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null || _isShuttingDown)
        {
            return;
        }

        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        _mainWindow.Activate();
    }

    private async void CloseFromTray()
    {
        if (_mainWindow is null || _isShuttingDown)
        {
            return;
        }

        _mainWindow.AllowClose = true;
        await ShutdownApplicationAsync();
    }
}
