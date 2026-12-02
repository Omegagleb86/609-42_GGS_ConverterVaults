using System.Collections.Concurrent;
using ConverterVaults.Core;

namespace ConverterVaults.Server;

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

    public async Task<RatesResponse> GetAsync(DateOnly date, CancellationToken token = default)
    {
        var job = GetOrStartJob(date);
        logger.LogInformation("Request for {Date} uses SearchId={SearchId}", date, job.Id);
        // Быстрый ответ (в том числе из дискового кеша) возвращаем в этом же HTTP-запросе.
        // Долгий поиск по-прежнему отдаёт 202 и не удерживает соединение бесконечно.
        try { await job.Task.WaitAsync(TimeSpan.FromSeconds(1), token); }
        catch (TimeoutException) { }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { jobs.TryRemove(new KeyValuePair<DateOnly, Job>(date, job)); throw; }
        if (job.Task.IsCompleted)
        {
            try { return await job.Task; }
            catch { jobs.TryRemove(new KeyValuePair<DateOnly, Job>(date, job)); throw; }
        }
        var checkedDate = date < ArchiveScanner.LowerBound || job.CheckedDay <= ArchiveScanner.LowerBound.DayNumber
            ? scanner.Progress.NextDate : DateOnly.FromDayNumber(Volatile.Read(ref job.CheckedDay));
        return new(RateStatus.Searching, date, Message: "Поиск курсов продолжается. Первичная проверка архива с 2001 года может занять несколько дней; прогресс сохраняется на сервере.", CheckedDate: checkedDate);
    }

    // Короткая блокировка защищает только реестр, сетевых операций внутри нет.
    private Job GetOrStartJob(DateOnly date)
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
        return job;
    }

}
