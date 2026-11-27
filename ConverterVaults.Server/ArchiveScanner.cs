using System.Text.Json;
using ConverterVaults.Core;

namespace ConverterVaults.Server;

public sealed record ArchiveProgress(DateOnly NextDate, RateSnapshot? First = null, DateOnly? ExhaustedThrough = null);

public interface IArchiveScanner
{
    ArchiveProgress Progress { get; }
    Task<RateSnapshot?> FindFirstAsync(CancellationToken token);
}

public sealed class ArchiveScanner : IArchiveScanner
{
    public static readonly DateOnly LowerBound = new(1950, 1, 1);
    private readonly IRateCache cache;
    private readonly IHostApplicationLifetime lifetime;
    private readonly ILogger<ArchiveScanner> logger;
    private readonly TimeProvider clock;
    private readonly string path;
    private readonly object gate = new();
    private Task<RateSnapshot?>? scan;
    private ArchiveProgress progress = new(LowerBound);
    public ArchiveProgress Progress => Volatile.Read(ref progress);

    public ArchiveScanner(IRateCache cache, CacheOptions options, IHostApplicationLifetime lifetime,
        TimeProvider clock, ILogger<ArchiveScanner> logger)
    {
        this.cache = cache; this.lifetime = lifetime; this.logger = logger; this.clock = clock;
        path = Path.Combine(options.Directory, "archive-progress.json");
        try
        {
            if (File.Exists(path))
            {
                var saved = JsonSerializer.Deserialize<ArchiveProgress>(File.ReadAllText(path));
                if (saved is null || saved.NextDate < LowerBound || saved.NextDate > Today().AddDays(1)
                    || (saved.First is { } first && (first.Date < LowerBound || first.Currencies.Length == 0)))
                    throw new InvalidDataException("Invalid archive checkpoint.");
                progress = saved;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        { logger.LogError(ex, "Cannot read archive checkpoint; search will restart at {Boundary}", LowerBound); }
    }

    public Task<RateSnapshot?> FindFirstAsync(CancellationToken token)
    {
        lock (gate)
        {
            if (Progress.First is { } first) return Task.FromResult<RateSnapshot?>(first);
            if (Progress.ExhaustedThrough >= Today()) return Task.FromResult<RateSnapshot?>(null);
            if (scan is null || scan.IsCompleted) scan = Task.Run(ScanAsync, lifetime.ApplicationStopping);
            return scan.WaitAsync(token);
        }
    }

    private DateOnly Today() => DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(TimeSpan.FromHours(3)).DateTime);

    private async Task<RateSnapshot?> ScanAsync()
    {
        var token = lifetime.ApplicationStopping;
        try
        {
            await AtomicFile.WriteAsync(path, Progress, token);
            while (Progress.NextDate <= Today())
            {
                var date = Progress.NextDate;
                logger.LogInformation("Archive boundary search: {Date}", date);
                var snapshot = await cache.GetAsync(date, token);
                // A response effective in the future cannot establish today's boundary.
                if (snapshot is not null && snapshot.Date <= date && snapshot.Date >= LowerBound)
                {
                    var found = new ArchiveProgress(date, snapshot);
                    await AtomicFile.WriteAsync(path, found, token);
                    Volatile.Write(ref progress, found);
                    logger.LogInformation("Earliest available archive rate: {Date}", snapshot.Date);
                    return snapshot;
                }
                var next = new ArchiveProgress(date.AddDays(1), ExhaustedThrough: date);
                // Commit before advancing; failures retry this date instead of silently skipping it.
                await AtomicFile.WriteAsync(path, next, token);
                Volatile.Write(ref progress, next);
            }
            return null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        { logger.LogError(ex, "Archive search paused at {Date}", Progress.NextDate); throw; }
    }
}

// Only resume a search that was previously started by a user; a fresh server does not scan eagerly.
public sealed class ArchiveResumeService(IArchiveScanner scanner, CacheOptions options, ILogger<ArchiveResumeService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!File.Exists(Path.Combine(options.Directory, "archive-progress.json")) || scanner.Progress.First is not null) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await scanner.FindFirstAsync(stoppingToken); return; }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogError(ex, "Cannot resume archive search; retrying in one minute"); }
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
    }
}
