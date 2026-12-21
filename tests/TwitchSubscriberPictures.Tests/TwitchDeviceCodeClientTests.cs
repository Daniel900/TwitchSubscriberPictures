using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using TwitchSubscriberPictures.Core.Services;

namespace TwitchSubscriberPictures.Tests;

public sealed class TwitchDeviceCodeClientTests
{
    [Fact]
    public async Task RefreshTokenAsync_RejectedToken_ReturnsNull()
    {
        using var http = new HttpClient(new StatusHandler(HttpStatusCode.BadRequest));
        using var client = new TwitchDeviceCodeClient(http);

        Assert.Null(await client.RefreshTokenAsync("client-id", "refresh-token"));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task RefreshTokenAsync_TwitchOutage_ThrowsTransientFailure(HttpStatusCode status)
    {
        using var http = new HttpClient(new StatusHandler(status));
        using var client = new TwitchDeviceCodeClient(http);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.RefreshTokenAsync("client-id", "refresh-token"));
        Assert.True(NetworkFailure.IsTransient(ex));
    }

    private sealed class StatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("{}") });
    }
}
