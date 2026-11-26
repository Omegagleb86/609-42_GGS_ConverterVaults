using System.Diagnostics;
using System.Net.Http.Json;
using ConverterVaults.Core;
using Microsoft.Extensions.Logging;

namespace ConverterVaults.Infrastructure;

public sealed class HttpRatesClient(HttpClient http, ILogger<HttpRatesClient> logger) : IRatesClient
{
    public async Task<RatesResponse> GetAsync(DateOnly date, CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid().ToString("N");
        using var scope = logger.BeginScope("RequestId={RequestId}", requestId);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/rates?date={date:yyyy-MM-dd}");
        request.Headers.Add("X-Request-ID", requestId);
        var watch = Stopwatch.StartNew();
        logger.LogInformation("Requesting rates for {Date}", date);
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            logger.LogInformation("Rates response {Status} in {ElapsedMs} ms", (int)response.StatusCode, watch.ElapsedMilliseconds);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync(AppJsonContext.Default.RatesResponse, cancellationToken)
                ?? throw new InvalidDataException("Empty rates response.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Rates request failed after {ElapsedMs} ms ({ExceptionType})", watch.ElapsedMilliseconds, ex.GetType().Name);
            throw;
        }
    }
}
