namespace ConverterVaults.Server;

public interface ISourceThrottle
{
    Task WaitAsync(CancellationToken token);
}

// Кеш не проходит через этот ограничитель. Он регулирует только внешний источник.
public sealed class SourceThrottle
    : ISourceThrottle
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly SourceRequestBudget budget;
    private readonly string path;
    private readonly TimeProvider clock;
    private readonly ILogger<SourceThrottle> logger;
    private int interactiveWaiters;

    public SourceThrottle(CacheOptions options, TimeProvider clock, ILogger<SourceThrottle> logger)
    {
        this.clock = clock;
        this.logger = logger;
        path = Path.Combine(options.Directory, "source-throttle.json");
        try
        {
            budget = File.Exists(path)
                ? SourceRequestBudget.Restore(File.ReadAllText(path), clock.GetUtcNow())
                : new(new SourceRequestBudget.State(DateTimeOffset.MinValue, []));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException or FormatException)
        {
            // Не сбрасываем счётчик молча: иначе повреждение файла позволит превысить лимит.
            logger.LogError(ex, "Cannot restore source request budget from {Path}", path);
            throw;
        }
    }

    public async Task WaitAsync(CancellationToken token)
    {
        var background = SourceRequestPriority.IsBackground;
        if (!background) Interlocked.Increment(ref interactiveWaiters);
        try
        {
            while (true)
            {
                TimeSpan delay;
                await gate.WaitAsync(token);
                try
                {
                    var now = clock.GetUtcNow();
                    delay = budget.GetDelay(now);
                    if (background && Volatile.Read(ref interactiveWaiters) > 0)
                        delay = delay > SourceRequestBudget.Interval ? delay : SourceRequestBudget.Interval;

                    if (delay == TimeSpan.Zero)
                    {
                        // Сначала сохраняем расход, затем разрешаем сетевую попытку.
                        // Отмена во время сохранения может учесть лишнюю попытку, но не потерять реальную.
                        await AtomicFile.WriteAsync(path, budget.RecordRequest(now), token);
                        return;
                    }
                }
                finally { gate.Release(); }

                logger.LogInformation("Source limit: wait {DelayMs} ms; background={Background}",
                    delay.TotalMilliseconds, background);
                // Не резервируем будущие слоты: отменённые запросы не занимают очередь,
                // а после пробуждения бюджет проверяется заново (без всплеска запросов).
                await Task.Delay(delay, clock, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Cannot acquire source request budget");
            throw;
        }
        finally
        {
            if (!background) Interlocked.Decrement(ref interactiveWaiters);
        }
    }
}
