using System.Collections.Concurrent;
using System.Text.Json;
using ConverterVaults.Core;

namespace ConverterVaults.Server;

public sealed class CacheOptions
{
    public string Directory { get; set; } = "data";
}

public interface IRateCache
{
    Task<RateSnapshot?> GetAsync(DateOnly? date, CancellationToken token);
}

public sealed class RateCache(IRateSource source, CacheOptions options, IHostApplicationLifetime lifetime, ILogger<RateCache> logger) : IRateCache
{
    public sealed record Entry(DateTimeOffset ExpiresAt, RateSnapshot? Snapshot);
    private readonly ConcurrentDictionary<string, Lazy<Task<RateSnapshot?>>> flights = new();

    public Task<RateSnapshot?> GetAsync(DateOnly? date, CancellationToken token)
    {
        var key = date?.ToString("yyyy-MM-dd") ?? "latest";
        var flight = flights.GetOrAdd(key, _ => new Lazy<Task<RateSnapshot?>>(() => LoadAsync(key, date)));
        var task = flight.Value;
        _ = task.ContinueWith(_ => flights.TryRemove(new KeyValuePair<string, Lazy<Task<RateSnapshot?>>>(key, flight)),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        // The caller only cancels its wait. Shared I/O belongs to the server lifetime.
        return task.WaitAsync(token);
    }

    private async Task<RateSnapshot?> LoadAsync(string key, DateOnly? date)
    {
        var token = lifetime.ApplicationStopping;
        var path = Path.Combine(options.Directory, "rates", key + ".json");
        try
        {
            if (File.Exists(path))
            {
                var entry = JsonSerializer.Deserialize<Entry>(await File.ReadAllTextAsync(path, token));
                if (entry is not null && entry.ExpiresAt > DateTimeOffset.UtcNow)
                {
                    if (entry.Snapshot is { } snapshot && (snapshot.Currencies is null || snapshot.Currencies.Length == 0 || snapshot.Currencies.Any(c => c.Nominal <= 0 || c.Value <= 0)))
                        throw new InvalidDataException("Invalid cached rates.");
                    logger.LogInformation("Cache hit {Key}", key);
                    return entry.Snapshot;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        { logger.LogError(ex, "Cache read failed for {Key}", key); }
        logger.LogInformation("Cache miss {Key}", key);
        var value = await source.FetchAsync(date, token);
        var ttl = value is null || date is null || date >= DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1))
            ? TimeSpan.FromHours(1) : TimeSpan.FromDays(30);
        try { await AtomicFile.WriteAsync(path, new Entry(DateTimeOffset.UtcNow + ttl, value), token); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { logger.LogError(ex, "Cache write failed for {Key}", key); }
        return value;
    }
}

public static class AtomicFile
{
    public static async Task WriteAsync<T>(string path, T value, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(value), token);
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
