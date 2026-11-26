using System.Collections.Concurrent;
using ConverterVaults.Core;

namespace ConverterVaults.Server;

public sealed class RateResolver(IRateCache cache, IArchiveScanner scanner, TimeProvider clock, ILogger<RateResolver> logger)
{
    public async Task<RatesResponse> ResolveAsync(DateOnly requested, Action<DateOnly> progress, CancellationToken token)
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(TimeSpan.FromHours(3)).DateTime);
        var target = requested > today ? today : requested;
        if (target < ArchiveScanner.LowerBound || (scanner.Progress.First is { } known && target < known.Date))
            return await FirstAsync(requested, token);

        if (target == today)
        {
            var current = await cache.GetAsync(null, token);
            if (current is not null && current.Date <= today)
                return Ready(requested, current, requested > today ? ResolutionKind.Latest : current.Date == target ? ResolutionKind.Exact : ResolutionKind.Previous);
        }

        var date = target;
        while (date >= ArchiveScanner.LowerBound)
        {
            token.ThrowIfCancellationRequested();
            if (scanner.Progress.First is { } first && date < first.Date)
                return Ready(requested, first, ResolutionKind.Earliest);
            if (scanner.Progress.ExhaustedThrough is { } exhausted && date <= exhausted && scanner.Progress.First is null)
                return await FirstAsync(requested, token);
            progress(date);
            var snapshot = await cache.GetAsync(date, token);
            if (snapshot is not null && snapshot.Date <= target && snapshot.Date >= ArchiveScanner.LowerBound)
                return Ready(requested, snapshot, requested > today ? ResolutionKind.Latest : snapshot.Date == requested ? ResolutionKind.Exact : ResolutionKind.Previous);
            logger.LogInformation("No applicable rate on {Date}; continuing backwards", date);
            date = date.AddDays(-1);
        }
        return await FirstAsync(requested, token);
    }

    private async Task<RatesResponse> FirstAsync(DateOnly requested, CancellationToken token)
    {
        var first = await scanner.FindFirstAsync(token);
        return first is null ? new(RateStatus.NotFound, requested) : Ready(requested, first, ResolutionKind.Earliest);
    }
    private static RatesResponse Ready(DateOnly requested, RateSnapshot snapshot, ResolutionKind kind) => new(RateStatus.Ready, requested, snapshot, kind);
}

public sealed class SearchJobs(RateResolver resolver, IArchiveScanner scanner, IHostApplicationLifetime lifetime, ILogger<SearchJobs> logger)
{
    private sealed class Job
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public required Task<RatesResponse> Task { get; init; }
        public DateTimeOffset Created { get; } = DateTimeOffset.UtcNow;
        public int CheckedDay;
    }
    private readonly ConcurrentDictionary<DateOnly, Job> jobs = new();
    private readonly object gate = new();

    public async Task<RatesResponse> GetAsync(DateOnly date)
    {
        Job job;
        lock (gate)
        {
            foreach (var old in jobs.Where(p => p.Value.Task.IsCompleted && p.Value.Created < DateTimeOffset.UtcNow.AddHours(-1)))
                jobs.TryRemove(old.Key, out _);
            if (!jobs.TryGetValue(date, out job!))
            {
                if (jobs.Count >= 128)
                {
                    var completed = jobs.Where(p => p.Value.Task.IsCompleted).OrderBy(p => p.Value.Created).FirstOrDefault();
                    if (completed.Value is not null) jobs.TryRemove(completed.Key, out _);
                }
                if (jobs.Count >= 128)
                    throw new InvalidOperationException("Too many simultaneous archive searches. Retry later.");
                var completion = new TaskCompletionSource<RatesResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
                job = new Job { Task = completion.Task, CheckedDay = Math.Max(date.DayNumber, ArchiveScanner.LowerBound.DayNumber) };
                jobs[date] = job;
                var active = job;
                _ = Task.Run(async () =>
                {
                    using var scope = logger.BeginScope("SearchId={SearchId}", active.Id);
                    try { completion.SetResult(await resolver.ResolveAsync(date, d => Volatile.Write(ref active.CheckedDay, d.DayNumber), lifetime.ApplicationStopping)); }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Rate search failed for {Date}", date);
                        completion.TrySetException(ex);
                        // Observe even when every client has left.
                        _ = completion.Task.Exception;
                    }
                });
            }
        }
        logger.LogInformation("Request for {Date} uses SearchId={SearchId}", date, job.Id);
        if (job.Task.IsCompleted)
        {
            try { return await job.Task; }
            catch { jobs.TryRemove(new KeyValuePair<DateOnly, Job>(date, job)); throw; }
        }
        var checkedDate = date < ArchiveScanner.LowerBound || job.CheckedDay <= ArchiveScanner.LowerBound.DayNumber
            ? scanner.Progress.NextDate : DateOnly.FromDayNumber(Volatile.Read(ref job.CheckedDay));
        return new(RateStatus.Searching, date, Message: "Поиск курсов продолжается. Первичная проверка архива с 1901 года может занять несколько дней; прогресс сохраняется на сервере.", CheckedDate: checkedDate);
    }
}
