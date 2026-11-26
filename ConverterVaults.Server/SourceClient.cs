using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using ConverterVaults.Core;

namespace ConverterVaults.Server;

public interface IRateSource
{
    Task<RateSnapshot?> FetchAsync(DateOnly? date, CancellationToken token);
}

// Reserve start times, not the whole HTTP operation. Cached reads never pass through this gate.
// Nine seconds between requests keeps one server below 30/minute and 10,000/day.
public sealed class SourceThrottle
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private DateTimeOffset next = DateTimeOffset.MinValue;
    private readonly string path;
    private readonly ILogger<SourceThrottle> logger;
    public SourceThrottle(CacheOptions options, ILogger<SourceThrottle> logger)
    {
        this.logger = logger;
        path = Path.Combine(options.Directory, "source-throttle.json");
        try
        {
            if (File.Exists(path)) next = JsonSerializer.Deserialize<DateTimeOffset>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogError(ex, "Cannot restore source throttle; applying startup delay");
            next = DateTimeOffset.UtcNow.AddSeconds(9.1);
        }
    }
    public async Task WaitAsync(CancellationToken token)
    {
        DateTimeOffset slot;
        await gate.WaitAsync(token);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (next < now) next = now;
            slot = next;
            next += TimeSpan.FromSeconds(9.1);
            try { await AtomicFile.WriteAsync(path, next, token); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { logger.LogError(ex, "Cannot persist source throttle"); throw; }
        }
        finally { gate.Release(); }
        var delay = slot - DateTimeOffset.UtcNow;
        if (delay > TimeSpan.Zero) await Task.Delay(delay, token);
    }
}

public sealed class SourceClient(HttpClient http, SourceThrottle throttle, ILogger<SourceClient> logger) : IRateSource
{
    public async Task<RateSnapshot?> FetchAsync(DateOnly? date, CancellationToken token)
    {
        await throttle.WaitAsync(token);
        var path = date is { } d ? $"archive/{d.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture)}/daily_json.js" : "daily_json.js";
        var timer = Stopwatch.StartNew();
        try
        {
            using var response = await http.GetAsync(path, token);
            logger.LogInformation("Source {Path}: HTTP {Status}, {ElapsedMs} ms", path, (int)response.StatusCode, timer.ElapsedMilliseconds);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            var root = document.RootElement;
            var effective = DateOnly.FromDateTime(root.GetProperty("Date").GetDateTimeOffset().Date);
            var currencies = new List<CurrencyRate> { new("RUB", "Российский рубль", 1, 1m) };
            foreach (var property in root.GetProperty("Valute").EnumerateObject())
            {
                var v = property.Value;
                var currency = new CurrencyRate(v.GetProperty("CharCode").GetString()!, v.GetProperty("Name").GetString()!,
                    v.GetProperty("Nominal").GetInt32(), v.GetProperty("Value").GetDecimal());
                if (string.IsNullOrWhiteSpace(currency.Code) || string.IsNullOrWhiteSpace(currency.Name) || currency.Nominal <= 0 || currency.Value <= 0)
                    throw new InvalidDataException("Invalid currency in source response.");
                currencies.Add(currency);
            }
            if (currencies.Count < 2 || currencies.Select(c => c.Code).Distinct().Count() != currencies.Count)
                throw new InvalidDataException("Empty or duplicate source currencies.");
            return new(effective, currencies.ToArray());
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Source failure for {Path} after {ElapsedMs} ms", path, timer.ElapsedMilliseconds);
            throw;
        }
    }
}
