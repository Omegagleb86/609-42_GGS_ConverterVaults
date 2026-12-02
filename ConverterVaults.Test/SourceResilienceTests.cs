using System.Net;
using ConverterVaults.Server;
using Microsoft.Extensions.Logging.Abstractions;
using Polly.Timeout;

namespace ConverterVaults.Test;

internal sealed class SourceThrottleMock : ISourceThrottle
{
    public int Calls { get; private set; }
    public Task WaitAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Calls++;
        return Task.CompletedTask;
    }
}

[TestClass]
public sealed class SourceResilienceTests
{
    private static SourceResilience Policy(TimeSpan? timeout = null) => new(
        NullLogger<SourceResilience>.Instance, TimeSpan.Zero, timeout ?? TimeSpan.FromSeconds(30));

    [TestMethod]
    public async Task ServerErrorThenSuccess_ReturnsSuccessfulResponse()
    {
        var attempts = 0;
        using var http = new HttpClient(new HttpHandlerMock(_ =>
            new(++attempts == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)));
        using var response = await Policy().GetAsync(http, "https://source.test/", new SourceThrottleMock(), default);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    public async Task RepeatedServerError_StopsAfterThreeAttempts()
    {
        var attempts = 0;
        using var http = new HttpClient(new HttpHandlerMock(_ =>
        {
            attempts++;
            return new(HttpStatusCode.ServiceUnavailable);
        }));
        using var response = await Policy().GetAsync(http, "https://source.test/", new SourceThrottleMock(), default);
        Assert.AreEqual(3, attempts);
    }

    [TestMethod]
    public async Task MissingDate_DoesNotRetry()
    {
        var attempts = 0;
        using var http = new HttpClient(new HttpHandlerMock(_ =>
        {
            attempts++;
            return new(HttpStatusCode.NotFound);
        }));
        using var response = await Policy().GetAsync(http, "https://source.test/", new SourceThrottleMock(), default);
        Assert.AreEqual(1, attempts);
    }

    [TestMethod]
    public async Task InvalidRequest_DoesNotRetry()
    {
        var attempts = 0;
        using var http = new HttpClient(new HttpHandlerMock(_ =>
        {
            attempts++;
            return new(HttpStatusCode.BadRequest);
        }));
        using var response = await Policy().GetAsync(http, "https://source.test/", new SourceThrottleMock(), default);
        Assert.AreEqual(1, attempts);
    }

    [TestMethod]
    public async Task Retries_PassThroughSourceLimitEveryTime()
    {
        var throttle = new SourceThrottleMock();
        using var http = new HttpClient(new HttpHandlerMock(_ => new(HttpStatusCode.TooManyRequests)));
        using var response = await Policy().GetAsync(http, "https://source.test/", throttle, default);
        Assert.AreEqual(3, throttle.Calls);
    }

    [TestMethod]
    public async Task NetworkFailureThenSuccess_RetriesRequest()
    {
        var attempts = 0;
        using var http = new HttpClient(new HttpHandlerMock(_ =>
            ++attempts == 1 ? throw new HttpRequestException("Connection reset") : new(HttpStatusCode.OK)));
        using var response = await Policy().GetAsync(http, "https://source.test/", new SourceThrottleMock(), default);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    public async Task CallerCancellation_DoesNotRetry()
    {
        using var cancellation = new CancellationTokenSource();
        var attempts = 0;
        using var http = new HttpClient(new HttpHandlerMock(_ =>
        {
            attempts++;
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        }));
        try { await Policy().GetAsync(http, "https://source.test/", new SourceThrottleMock(), cancellation.Token); }
        catch (OperationCanceledException) { }
        Assert.AreEqual(1, attempts);
    }

    [TestMethod]
    public async Task StalledNetwork_ThrowsTimeoutAfterRetries()
    {
        using var http = new HttpClient(new StalledHandlerMock());
        await Assert.ThrowsAsync<TimeoutRejectedException>(() => Policy(TimeSpan.FromMilliseconds(20))
            .GetAsync(http, "https://source.test/", new SourceThrottleMock(), default));
    }

    private sealed class StalledHandlerMock : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new(HttpStatusCode.OK);
        }
    }
}
