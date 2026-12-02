using System.Diagnostics;
using System.Globalization;
using System.Net;
using ConverterVaults.Core;

namespace ConverterVaults.Server;

public interface IRateSource
{
    Task<RateSnapshot?> FetchAsync(DateOnly? date, CancellationToken token);
}

public sealed class SourceClient(HttpClient http, ISourceThrottle throttle, SourceResilience resilience, ILogger<SourceClient> logger) : IRateSource
{
    public async Task<RateSnapshot?> FetchAsync(DateOnly? date, CancellationToken token)
    {
        var path = date is { } d ? $"archive/{d.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture)}/daily_json.js" : "daily_json.js";
        var timer = Stopwatch.StartNew();
        try
        {
            using var response = await resilience.GetAsync(http, path, throttle, token);
            logger.LogInformation("Source {Path}: HTTP {Status}, {ElapsedMs} ms", path, (int)response.StatusCode, timer.ElapsedMilliseconds);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();
            return SourceResponseParser.Parse(await response.Content.ReadAsStringAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Source failure for {Path} after {ElapsedMs} ms", path, timer.ElapsedMilliseconds);
            throw;
        }
    }
}
