using ConverterVaults.Core;
using ConverterVaults.Server;
using Microsoft.Extensions.Logging.Abstractions;

namespace ConverterVaults.Test;

[TestClass]
public sealed class SearchJobTests
{
    [TestMethod]
    public async Task CachedDate_ReturnsReadyWithoutClientPolling()
    {
        var date = new DateOnly(2026, 10, 1);
        var cache = new CacheMock
        {
            Behavior = (_, _) => Task.FromResult<RateSnapshot?>(new(date,
                [new("RUB", "Российский рубль", 1, 1m), new("USD", "Доллар США", 1, 90m)]))
        };
        using var lifetime = new LifetimeMock();
        var scanner = new ScannerMock();
        var resolver = new RateResolver(cache, scanner, new ClockMock(), NullLogger<RateResolver>.Instance);
        var jobs = new SearchJobs(resolver, scanner, lifetime, NullLogger<SearchJobs>.Instance);

        var response = await jobs.GetAsync(date);

        Assert.AreEqual(RateStatus.Ready, response.Status);
    }

    [TestMethod]
    public async Task CancelledCaller_DoesNotCancelSharedSearch()
    {
        var date = new DateOnly(2026, 10, 1);
        var sourceResult = new TaskCompletionSource<RateSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cache = new CacheMock { Behavior = (_, _) => sourceResult.Task };
        using var lifetime = new LifetimeMock();
        var scanner = new ScannerMock();
        var resolver = new RateResolver(cache, scanner, new ClockMock(), NullLogger<RateResolver>.Instance);
        var jobs = new SearchJobs(resolver, scanner, lifetime, NullLogger<SearchJobs>.Instance);
        using var cancellation = new CancellationTokenSource();

        var first = jobs.GetAsync(date, cancellation.Token);
        cancellation.Cancel();
        try { await first; } catch (OperationCanceledException) { }
        sourceResult.SetResult(new(date,
            [new("RUB", "Российский рубль", 1, 1m), new("USD", "Доллар США", 1, 90m)]));
        var second = await jobs.GetAsync(date);

        Assert.AreEqual(RateStatus.Ready, second.Status);
    }
}
