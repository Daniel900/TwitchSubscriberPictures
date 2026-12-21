using System;
using System.Threading;
using System.Threading.Tasks;
using TwitchSubscriberPictures.Core.Services;

namespace TwitchSubscriberPictures.Tests;

public sealed class TwitchEventSubServiceTests
{
    [Fact]
    public async Task StartAsync_RetriesFailedWebsocketConnectAndThrowsAfterMaxAttempts()
    {
        var logger = new ListAppLogger();
        var service = new TwitchEventSubService(
            new TwitchApiFactory(),
            logger,
            webSocketUri: new Uri("wss://127.0.0.1:1/ws"),
            registerSubscriptions: false,
            delay: (_, _) => Task.CompletedTask);

        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.StartAsync("client-id", string.Empty, "access-token", "broadcaster-id"));

            var retryMessages = logger.Messages
                .Where(message => message.Contains("EventSub connection attempt"))
                .ToList();

            Assert.Equal(3, retryMessages.Count);
            Assert.Contains(retryMessages, message => message.Contains("attempt 1/4 failed"));
            Assert.Contains(retryMessages, message => message.Contains("attempt 3/4 failed"));
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task StartAsync_AfterFailedStart_TriesToConnectAgain()
    {
        var logger = new ListAppLogger();
        var service = new TwitchEventSubService(
            new TwitchApiFactory(),
            logger,
            webSocketUri: new Uri("wss://127.0.0.1:1/ws"),
            registerSubscriptions: false,
            delay: (_, _) => Task.CompletedTask);

        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.StartAsync("client-id", string.Empty, "access-token", "broadcaster-id"));

            // A failed start used to leave the service marked as started, so the
            // second call returned immediately without connecting at all.
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.StartAsync("client-id", string.Empty, "access-token", "broadcaster-id"));

            Assert.Equal(2, logger.Messages.Count(message => message.Contains("Connecting to Twitch EventSub WebSocket")));
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task DroppedConnection_ReconnectsEveryTime()
    {
        using var server = new FakeEventSubServer();
        var liveCount = 0;
        var service = new TwitchEventSubService(
            new TwitchApiFactory(),
            new ListAppLogger(),
            webSocketUri: server.Uri,
            registerSubscriptions: false,
            delay: (_, _) => Task.CompletedTask);
        service.LiveStatusChanged += isLive =>
        {
            if (isLive)
            {
                Interlocked.Increment(ref liveCount);
            }

            return Task.CompletedTask;
        };

        try
        {
            await service.StartAsync("client-id", string.Empty, "access-token", "broadcaster-id");
            await WaitUntilAsync(() => Volatile.Read(ref liveCount) == 1);

            await server.DropCurrentAsync();
            await WaitUntilAsync(() => Volatile.Read(ref liveCount) == 2);

            // The second drop is the one that used to be ignored.
            await server.DropCurrentAsync();
            await WaitUntilAsync(() => Volatile.Read(ref liveCount) == 3);

            Assert.Equal(3, server.ConnectionCount);
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task FailedRegistration_IsNotLive_AndBacksOff()
    {
        using var server = new FakeEventSubServer();
        var tokenRequests = 0;
        var live = false;
        var delays = new List<double>();
        var service = new TwitchEventSubService(
            new TwitchApiFactory(),
            new ListAppLogger(),
            webSocketUri: server.Uri,
            delay: (delay, _) =>
            {
                delays.Add(delay.TotalSeconds);
                return Task.CompletedTask;
            },
            accessTokenProvider: () =>
            {
                Interlocked.Increment(ref tokenRequests);
                return Task.FromResult<string?>(null);
            });
        service.LiveStatusChanged += isLive =>
        {
            live |= isLive;
            return Task.CompletedTask;
        };

        try
        {
            await service.StartAsync("client-id", string.Empty, "access-token", "broadcaster-id");
            for (var session = 1; session <= 3; session++)
            {
                await WaitUntilAsync(() => Volatile.Read(ref tokenRequests) == session);
                await server.DropCurrentAsync();
            }

            await WaitUntilAsync(() => Volatile.Read(ref tokenRequests) == 4);
            Assert.False(live);
            Assert.Equal(new double[] { 2, 4 }, delays);
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisposeAsync_ServerNeverAnswersClose_DoesNotHang()
    {
        using var server = new FakeEventSubServer { AnswersClose = false };
        var service = new TwitchEventSubService(
            new TwitchApiFactory(),
            new ListAppLogger(),
            webSocketUri: server.Uri,
            registerSubscriptions: false);
        await service.StartAsync("client-id", string.Empty, "access-token", "broadcaster-id");

        await service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200; i++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("The expected state was not reached.");
    }
}
