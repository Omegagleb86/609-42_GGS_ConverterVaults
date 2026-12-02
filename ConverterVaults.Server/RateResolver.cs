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
