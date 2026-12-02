using System.Text.Json;
using ConverterVaults.Server;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace ConverterVaults.Test;

[TestClass]
public sealed class SourceBudgetTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
    private static SourceRequestBudget Empty() => new(new(DateTimeOffset.MinValue, []));

    [TestMethod]
    public void FirstRequest_HasNoDelay()
    {
        Assert.AreEqual(TimeSpan.Zero, Empty().GetDelay(Now));
    }

    [TestMethod]
    public void NextRequest_WaitsTwoPointOneSeconds()
    {
        var budget = Empty();
        budget.RecordRequest(Now);
        Assert.AreEqual(TimeSpan.FromSeconds(2.1), budget.GetDelay(Now));
    }

    [TestMethod]
    public void TenThousandRecentRequests_WaitUntilOldestExpires()
    {
        var oldest = Now.AddHours(-23);
        var budget = new SourceRequestBudget(new(Now.AddSeconds(-1),
            Enumerable.Repeat(oldest, 10_000).ToArray()));
        Assert.AreEqual(TimeSpan.FromHours(1), budget.GetDelay(Now));
    }

    [TestMethod]
    public void ExpiredRequests_ReleaseDailyBudget()
    {
        var oldest = Now.AddHours(-24);
        var budget = new SourceRequestBudget(new(Now.AddSeconds(-1),
            Enumerable.Repeat(oldest, 10_000).ToArray()));
        Assert.AreEqual(TimeSpan.Zero, budget.GetDelay(Now));
    }

    [TestMethod]
    public void Midnight_DoesNotResetDailyBudget()
    {
        var midnight = new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);
        var budget = new SourceRequestBudget(new(midnight.AddSeconds(-1),
            Enumerable.Repeat(midnight.AddHours(-6), 10_000).ToArray()));
        Assert.AreEqual(TimeSpan.FromHours(18), budget.GetDelay(midnight));
    }

    [TestMethod]
    public void LegacyFile_DoesNotResetRequestHistory()
    {
        var budget = SourceRequestBudget.Restore(JsonSerializer.Serialize(Now), Now);
        var saved = budget.RecordRequest(Now);
        Assert.IsGreaterThan(9_000, saved.Requests.Length);
    }

    [TestMethod]
    public void OldLegacyFile_DoesNotDelayNewRequest()
    {
        var budget = SourceRequestBudget.Restore(JsonSerializer.Serialize(Now.AddDays(-2)), Now);
        Assert.AreEqual(TimeSpan.Zero, budget.GetDelay(Now));
    }
}

[TestClass]
public sealed class SourceThrottleTests
{
    private string directory = null!;
    private FakeTimeProvider clock = null!;
    private string StatePath => Path.Combine(directory, "source-throttle.json");
    private SourceThrottle Create() => new(new CacheOptions { Directory = directory }, clock,
        NullLogger<SourceThrottle>.Instance);

    [TestInitialize]
    public void Setup()
    {
        directory = Path.Combine(Path.GetTempPath(), "source-budget-tests-" + Guid.NewGuid().ToString("N"));
        clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    [TestMethod]
    public async Task Restart_PreservesSpacing()
    {
        await Create().WaitAsync(default);
        var pending = Create().WaitAsync(default);
        var wasWaiting = !pending.IsCompleted;
        clock.Advance(TimeSpan.FromSeconds(2.1));
        await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.IsTrue(wasWaiting);
    }

    [TestMethod]
    public async Task Restart_PreservesDailyQuota()
    {
        var oldest = clock.GetUtcNow().AddHours(-23);
        await AtomicFile.WriteAsync(StatePath, new SourceRequestBudget.State(clock.GetUtcNow().AddSeconds(-1),
            Enumerable.Repeat(oldest, 10_000).ToArray()), default);
        var pending = Create().WaitAsync(default);
        var wasWaiting = !pending.IsCompleted;
        clock.Advance(TimeSpan.FromHours(1));
        await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.IsTrue(wasWaiting);
    }

    [TestMethod]
    public async Task CancelledWait_DoesNotConsumeQuota()
    {
        var throttle = Create();
        await throttle.WaitAsync(default);
        using var cancellation = new CancellationTokenSource();
        var pending = throttle.WaitAsync(cancellation.Token);
        cancellation.Cancel();
        try { await pending; } catch (OperationCanceledException) { }
        var saved = JsonSerializer.Deserialize<SourceRequestBudget.State>(await File.ReadAllTextAsync(StatePath));
        Assert.HasCount(1, saved!.Requests);
    }

    [TestMethod]
    public async Task InteractiveRequest_OvertakesWaitingArchive()
    {
        var throttle = Create();
        await throttle.WaitAsync(default);
        using var cancellation = new CancellationTokenSource();
        Task background;
        using (SourceRequestPriority.BeginBackground())
            background = throttle.WaitAsync(cancellation.Token);
        var interactive = throttle.WaitAsync(default);
        try
        {
            clock.Advance(TimeSpan.FromSeconds(2.1));
            await interactive.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.IsFalse(background.IsCompleted);
        }
        finally
        {
            cancellation.Cancel();
            try { await background; } catch (OperationCanceledException) { }
        }
    }

    [TestMethod]
    public async Task ConcurrentRequests_DoNotStartTogether()
    {
        var throttle = Create();
        await throttle.WaitAsync(default);
        var first = throttle.WaitAsync(default);
        var second = throttle.WaitAsync(default);
        clock.Advance(TimeSpan.FromSeconds(2.1));
        await Task.WhenAny(first, second).WaitAsync(TimeSpan.FromSeconds(3));
        var completed = new[] { first, second }.Count(task => task.IsCompletedSuccessfully);
        clock.Advance(TimeSpan.FromSeconds(2.1));
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.AreEqual(1, completed);
    }

    [TestMethod]
    public void CorruptState_DoesNotSilentlyResetBudget()
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(StatePath, "broken");
        Assert.Throws<JsonException>(() => Create());
    }
}
