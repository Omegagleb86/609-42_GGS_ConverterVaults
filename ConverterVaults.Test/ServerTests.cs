using ConverterVaults.Core;
using ConverterVaults.Server;
using Microsoft.Extensions.Logging.Abstractions;

namespace ConverterVaults.Test;

[TestClass]
public sealed class ResolverTests
{
    private static RateResolver Create(CacheMock cache, ScannerMock? scanner = null) => new(cache, scanner ?? new(), new ClockMock(), NullLogger<RateResolver>.Instance);

    [TestMethod]
    public async Task ExactDate_ReturnsExactKind()
    {
        var result = await Create(new()).ResolveAsync(new(2026, 10, 1), _ => { }, default);
        Assert.AreEqual(ResolutionKind.Exact, result.Kind);
    }
    [TestMethod]
    public async Task MissingDate_SearchesMoreThanThirtyDays()
    {
        var requested = new DateOnly(2026, 10, 1); var available = requested.AddDays(-40);
        var cache = new CacheMock { Behavior = (d, _) => Task.FromResult(d == available ? Fixtures.Snapshot(available) : null) };
        var result = await Create(cache).ResolveAsync(requested, _ => { }, default);
        Assert.AreEqual(available, result.Snapshot?.Date);
    }
    [TestMethod]
    public async Task DateBefore2001_ReturnsEarliestRate()
    {
        var result = await Create(new()).ResolveAsync(new(1807, 1, 1), _ => { }, default);
        Assert.AreEqual(new DateOnly(2001, 1, 3), result.Snapshot?.Date);
    }
    [TestMethod]
    public async Task DateBefore2001_DoesNotQueryEarlierArchive()
    {
        var cache = new CacheMock(); await Create(cache).ResolveAsync(new(1807, 1, 1), _ => { }, default);
        Assert.IsEmpty(cache.Calls);
    }
    [TestMethod]
    public async Task FutureDate_ReturnsLatestKind()
    {
        var result = await Create(new()).ResolveAsync(new(2100, 1, 1), _ => { }, default);
        Assert.AreEqual(ResolutionKind.Latest, result.Kind);
    }
    [TestMethod]
    public async Task FutureDate_DoesNotReturnPublishedTomorrowRate()
    {
        var cache = new CacheMock { Behavior = (d, _) => Task.FromResult<RateSnapshot?>(Fixtures.Snapshot(d ?? Fixtures.Today.AddDays(1))) };
        var result = await Create(cache).ResolveAsync(new(2100, 1, 1), _ => { }, default);
        Assert.AreEqual(Fixtures.Today, result.Snapshot?.Date);
    }
    [TestMethod]
    public async Task SourceFailure_DoesNotSearchPreviousDate()
    {
        var cache = new CacheMock { Behavior = (_, _) => Task.FromException<RateSnapshot?>(new HttpRequestException()) };
        try { await Create(cache).ResolveAsync(new(2026, 10, 1), _ => { }, default); } catch (HttpRequestException) { }
        Assert.HasCount(1, cache.Calls);
    }
    [TestMethod]
    public async Task EmptyArchive_ReturnsNotFound()
    {
        var result = await Create(new(), new ScannerMock { First = null }).ResolveAsync(new(1807, 1, 1), _ => { }, default);
        Assert.AreEqual(RateStatus.NotFound, result.Status);
    }
}

[TestClass]
public sealed class CacheTests
{
    private CacheOptions options = null!;
    private LifetimeMock lifetime = null!;
    [TestInitialize]
    public void Setup() { options = new() { Directory = Path.Combine(Path.GetTempPath(), "converter-tests-" + Guid.NewGuid().ToString("N")) }; lifetime = new(); }
    [TestCleanup]
    public void Cleanup() { lifetime.Dispose(); if (Directory.Exists(options.Directory)) Directory.Delete(options.Directory, true); }
    private RateCache Create(SourceMock source) => new(source, options, lifetime, NullLogger<RateCache>.Instance);

    [TestMethod]
    public async Task SameDateConcurrentRequests_LoadSourceOnce()
    {
        var response = new TaskCompletionSource<RateSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new SourceMock { Behavior = (_, _) => response.Task }; var cache = Create(source);
        var first = cache.GetAsync(Fixtures.Today, default); var second = cache.GetAsync(Fixtures.Today, default);
        response.SetResult(Fixtures.Snapshot(Fixtures.Today)); await Task.WhenAll(first, second);
        Assert.HasCount(1, source.Calls);
    }
    [TestMethod]
    public async Task DifferentDate_DoesNotWaitForFirstRequest()
    {
        var response = new TaskCompletionSource<RateSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new SourceMock { Behavior = (d, _) => d == Fixtures.Today ? response.Task : Task.FromResult<RateSnapshot?>(Fixtures.Snapshot(d!.Value)) };
        var cache = Create(source); var first = cache.GetAsync(Fixtures.Today, default);
        try
        {
            var second = await cache.GetAsync(Fixtures.Today.AddDays(-1), default).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.AreEqual(Fixtures.Today.AddDays(-1), second?.Date);
        }
        finally { response.SetResult(Fixtures.Snapshot(Fixtures.Today)); await first; }
    }
    [TestMethod]
    public async Task CancelledWaiter_DoesNotCancelOtherWaiter()
    {
        var response = new TaskCompletionSource<RateSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new SourceMock { Behavior = (_, _) => response.Task }; var cache = Create(source);
        using var cancellation = new CancellationTokenSource();
        var first = cache.GetAsync(Fixtures.Today, cancellation.Token); var second = cache.GetAsync(Fixtures.Today, default);
        cancellation.Cancel(); try { await first; } catch (OperationCanceledException) { }
        response.SetResult(Fixtures.Snapshot(Fixtures.Today)); var result = await second;
        Assert.AreEqual(Fixtures.Today, result?.Date);
    }
    [TestMethod]
    public async Task NewCacheInstance_ReadsPersistedResult()
    {
        var source = new SourceMock(); await Create(source).GetAsync(Fixtures.Today, default);
        await Create(source).GetAsync(Fixtures.Today, default);
        Assert.HasCount(1, source.Calls);
    }
    [TestMethod]
    public async Task NetworkFailure_IsNotCachedAsMissing()
    {
        var source = new SourceMock { Behavior = (_, _) => Task.FromException<RateSnapshot?>(new HttpRequestException()) }; var cache = Create(source);
        try { await cache.GetAsync(Fixtures.Today, default); } catch (HttpRequestException) { }
        source.Behavior = (d, _) => Task.FromResult<RateSnapshot?>(Fixtures.Snapshot(d!.Value));
        var result = await cache.GetAsync(Fixtures.Today, default);
        Assert.IsNotNull(result);
    }
    [TestMethod]
    public async Task CorruptCache_ReloadsFromSource()
    {
        Directory.CreateDirectory(Path.Combine(options.Directory, "rates"));
        await File.WriteAllTextAsync(Path.Combine(options.Directory, "rates", $"{Fixtures.Today:yyyy-MM-dd}.json"), "broken");
        var source = new SourceMock(); await Create(source).GetAsync(Fixtures.Today, default);
        Assert.HasCount(1, source.Calls);
    }
    [TestMethod]
    public async Task MissingDate_IsCached()
    {
        var source = new SourceMock { Behavior = (_, _) => Task.FromResult<RateSnapshot?>(null) }; var cache = Create(source);
        await cache.GetAsync(Fixtures.Today, default); await cache.GetAsync(Fixtures.Today, default);
        Assert.HasCount(1, source.Calls);
    }

    [TestMethod]
    public async Task SemanticallyInvalidCache_ReloadsFromSource()
    {
        var invalid = new RateSnapshot(Fixtures.Today, [new("USD", "USD", 0, 100)]);
        await AtomicFile.WriteAsync(Path.Combine(options.Directory, "rates", $"{Fixtures.Today:yyyy-MM-dd}.json"),
            new RateCache.Entry(DateTimeOffset.UtcNow.AddHours(1), invalid), default);
        var source = new SourceMock(); await Create(source).GetAsync(Fixtures.Today, default);
        Assert.HasCount(1, source.Calls);
    }

    [TestMethod]
    public async Task SharedSourceFailure_CompletesBothWaiters()
    {
        var response = new TaskCompletionSource<RateSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new SourceMock { Behavior = (_, _) => response.Task }; var cache = Create(source);
        var first = cache.GetAsync(Fixtures.Today, default); var second = cache.GetAsync(Fixtures.Today, default);
        response.SetException(new HttpRequestException());
        try { await Task.WhenAll(first, second); } catch (HttpRequestException) { }
        Assert.IsTrue(first.IsFaulted && second.IsFaulted);
    }
}

[TestClass]
public sealed class ArchiveTests
{
    private CacheOptions options = null!;
    private LifetimeMock lifetime = null!;
    [TestInitialize]
    public void Setup() { options = new() { Directory = Path.Combine(Path.GetTempPath(), "archive-tests-" + Guid.NewGuid().ToString("N")) }; lifetime = new(); }
    [TestCleanup]
    public void Cleanup() { lifetime.Dispose(); if (Directory.Exists(options.Directory)) Directory.Delete(options.Directory, true); }
    private ArchiveScanner Create(CacheMock cache) => new(cache, options, lifetime, new ClockMock(), NullLogger<ArchiveScanner>.Instance);

    [TestMethod]
    public async Task FirstSearch_StartsAt2001()
    {
        var cache = new CacheMock(); await Create(cache).FindFirstAsync(default);
        Assert.AreEqual(ArchiveScanner.LowerBound, cache.Calls.First());
    }
    [TestMethod]
    public async Task LegacyCheckpointBefore2001_RestartsAtNewBoundary()
    {
        await AtomicFile.WriteAsync(Path.Combine(options.Directory, "archive-progress.json"),
            new ArchiveProgress(new DateOnly(1950, 2, 1)), default);
        var cache = new CacheMock();
        await Create(cache).FindFirstAsync(default);
        Assert.AreEqual(new DateOnly(2001, 1, 1), cache.Calls.First());
    }

    [TestMethod]
    public async Task LegacyFirstRateBefore2001_IsNotReused()
    {
        await AtomicFile.WriteAsync(Path.Combine(options.Directory, "archive-progress.json"),
            new ArchiveProgress(new DateOnly(1950, 2, 1), Fixtures.Snapshot(new(1950, 2, 1))), default);
        var result = await Create(new CacheMock()).FindFirstAsync(default);
        Assert.AreEqual(new DateOnly(2001, 1, 1), result?.Date);
    }

    [TestMethod]
    public async Task CheckpointAfter2001_ContinuesFromSavedDate()
    {
        var savedDate = new DateOnly(2005, 6, 1);
        await AtomicFile.WriteAsync(Path.Combine(options.Directory, "archive-progress.json"),
            new ArchiveProgress(savedDate, ExhaustedThrough: savedDate.AddDays(-1)), default);
        var cache = new CacheMock();

        await Create(cache).FindFirstAsync(default);

        Assert.AreEqual(savedDate, cache.Calls.First());
    }

    [TestMethod]
    public async Task MissingDates_AreSearchedForward()
    {
        var expected = ArchiveScanner.LowerBound.AddDays(2);
        var cache = new CacheMock { Behavior = (d, _) => Task.FromResult(d == expected ? Fixtures.Snapshot(expected) : null) };
        var result = await Create(cache).FindFirstAsync(default);
        Assert.AreEqual(expected, result?.Date);
    }
    [TestMethod]
    public async Task Restart_UsesSavedFirstDate()
    {
        var cache = new CacheMock(); await Create(cache).FindFirstAsync(default); await Create(cache).FindFirstAsync(default);
        Assert.HasCount(1, cache.Calls);
    }
    [TestMethod]
    public async Task Failure_DoesNotAdvanceCheckpoint()
    {
        var failedDate = ArchiveScanner.LowerBound.AddDays(1);
        var cache = new CacheMock { Behavior = (d, _) => d == failedDate ? Task.FromException<RateSnapshot?>(new HttpRequestException()) : Task.FromResult<RateSnapshot?>(null) };
        try { await Create(cache).FindFirstAsync(default); } catch (HttpRequestException) { }
        Assert.AreEqual(failedDate, Create(cache).Progress.NextDate);
    }
}
