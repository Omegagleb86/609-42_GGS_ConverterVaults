using System.Diagnostics;
using System.Net;
using Polly;
using Polly.Retry;
using Polly.Timeout;

namespace ConverterVaults.Server;

// Polly отвечает только за временные сетевые сбои. Кеш и поиск даты находятся выше.
public sealed class SourceResilience
{
    private readonly ResiliencePipeline<HttpResponseMessage> retry;
    private readonly ResiliencePipeline timeout;
    private readonly ILogger<SourceResilience> logger;

    public SourceResilience(ILogger<SourceResilience> logger)
        : this(logger, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30)) { }

    public SourceResilience(ILogger<SourceResilience> logger, TimeSpan retryDelay, TimeSpan attemptTimeout)
    {
        this.logger = logger;
        retry = new ResiliencePipelineBuilder<HttpResponseMessage>()
            .AddRetry(new RetryStrategyOptions<HttpResponseMessage>
            {
                MaxRetryAttempts = 2,
                Delay = retryDelay,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
                    .Handle<HttpRequestException>()
                    .Handle<TimeoutRejectedException>()
                    .HandleResult(response => IsTransient(response.StatusCode)),
                DelayGenerator = args => ValueTask.FromResult(GetRetryDelay(args.Outcome.Result)),
                OnRetry = args =>
                {
                    logger.LogWarning(args.Outcome.Exception,
                        "Source retry {Attempt}: HTTP {Status}; delay {DelayMs} ms",
                        args.AttemptNumber + 1, (int?)args.Outcome.Result?.StatusCode,
                        args.RetryDelay.TotalMilliseconds);
                    // Ответ предыдущей попытки больше не нужен; освобождаем соединение.
                    args.Outcome.Result?.Dispose();
                    return default;
                }
            })
            .Build();
        timeout = new ResiliencePipelineBuilder().AddTimeout(attemptTimeout).Build();
    }

    public async Task<HttpResponseMessage> GetAsync(
        HttpClient http, string path, ISourceThrottle throttle, CancellationToken token)
    {
        using var scope = logger.BeginScope("SourcePath={SourcePath}", path);
        return await retry.ExecuteAsync(async attemptToken =>
        {
            // Каждая повторная попытка также соблюдает ограничения источника.
            // Ожидание своей очереди не расходует сетевой тайм-аут.
            var waiting = Stopwatch.StartNew();
            await throttle.WaitAsync(attemptToken);
            logger.LogInformation("Source queue wait: {ElapsedMs} ms", waiting.ElapsedMilliseconds);

            var network = Stopwatch.StartNew();
            try
            {
                var response = await timeout.ExecuteAsync(
                    async networkToken => await http.GetAsync(path, networkToken), attemptToken);
                if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests)
                    logger.LogError("Source HTTP {Status} in {ElapsedMs} ms",
                        (int)response.StatusCode, network.ElapsedMilliseconds);
                else
                    logger.LogInformation("Source HTTP {Status} in {ElapsedMs} ms",
                        (int)response.StatusCode, network.ElapsedMilliseconds);
                return response;
            }
            catch (OperationCanceledException) when (attemptToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Source attempt failed after {ElapsedMs} ms", network.ElapsedMilliseconds);
                throw;
            }
        }, token);
    }

    private static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500;

    private static TimeSpan? GetRetryDelay(HttpResponseMessage? response)
    {
        var header = response?.Headers.RetryAfter;
        var delay = header?.Delta ?? (header?.Date - DateTimeOffset.UtcNow);
        return delay is { } value && value < TimeSpan.Zero ? TimeSpan.Zero : delay;
    }
}
