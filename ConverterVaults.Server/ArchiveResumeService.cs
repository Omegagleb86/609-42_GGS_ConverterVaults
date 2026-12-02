namespace ConverterVaults.Server;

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
