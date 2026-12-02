using System.Net;
using ConverterVaults.Core;
using ConverterVaults.Infrastructure;
using ConverterVaults.Server;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;

namespace ConverterVaults.Test;

internal sealed class HttpHandlerMock(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
{
    public string? RequestId { get; private set; }
    public Uri? Uri { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Uri = request.RequestUri;
        RequestId = request.Headers.TryGetValues("X-Request-ID", out var values) ? values.Single() : null;
        return Task.FromResult(response(request));
    }
}

[TestClass]
public sealed class HttpTests
{
    private string directory = null!;
    [TestInitialize] public void Setup() => directory = Path.Combine(Path.GetTempPath(), "http-tests-" + Guid.NewGuid().ToString("N"));
    [TestCleanup] public void Cleanup() { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    private SourceClient Create(HttpClient http) => new(http,
        new SourceThrottleMock(),
        new SourceResilience(NullLogger<SourceResilience>.Instance, TimeSpan.Zero, TimeSpan.FromSeconds(30)),
        NullLogger<SourceClient>.Instance);
    private static HttpClient Client(HttpHandlerMock mock) => new(mock) { BaseAddress = new("https://www.cbr-xml-daily.ru/") };

    [TestMethod]
    public async Task Source404_MeansMissingDate()
    {
        using var http = Client(new(_ => new(HttpStatusCode.NotFound)));
        var result = await Create(http).FetchAsync(Fixtures.Today, default);
        Assert.IsNull(result);
    }
    [TestMethod]
    public async Task Source500_IsNotMissingDate()
    {
        using var http = Client(new(_ => new(HttpStatusCode.InternalServerError)));
        await Assert.ThrowsAsync<HttpRequestException>(() => Create(http).FetchAsync(Fixtures.Today, default));
    }
    [TestMethod]
    public async Task Source429_IsNotMissingDate()
    {
        using var http = Client(new(_ => new(HttpStatusCode.TooManyRequests)));
        await Assert.ThrowsAsync<HttpRequestException>(() => Create(http).FetchAsync(Fixtures.Today, default));
    }
    [TestMethod]
    public async Task ValidSourceResponse_PreservesNominal()
    {
        using var http = Client(new(_ => new(HttpStatusCode.OK) { Content = new StringContent("""
            {"Date":"2026-11-26T11:30:00+03:00","Valute":{"JPY":{"CharCode":"JPY","Name":"Иена","Nominal":100,"Value":60}}}
            """) }));
        var result = await Create(http).FetchAsync(Fixtures.Today, default);
        Assert.AreEqual(100, result!.Currencies.Single(c => c.Code == "JPY").Nominal);
    }
    [TestMethod]
    public async Task InvalidJson_ThrowsInsteadOfReturningMissing()
    {
        using var http = Client(new(_ => new(HttpStatusCode.OK) { Content = new StringContent("<html>error</html>") }));
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => Create(http).FetchAsync(Fixtures.Today, default));
    }
    [TestMethod]
    public async Task ApiClient_AttachesRequestIdentifier()
    {
        var mock = new HttpHandlerMock(_ => new(HttpStatusCode.OK) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(Fixtures.Response(Fixtures.Today))) });
        using var http = new HttpClient(mock) { BaseAddress = new("http://localhost:5080/") };
        var client = new HttpRatesClient(http, NullLogger<HttpRatesClient>.Instance);
        await client.GetAsync(Fixtures.Today, default);
        Assert.IsTrue(Guid.TryParse(mock.RequestId, out _));
    }
    [TestMethod]
    public async Task ApiClient_RequestsOwnServer()
    {
        var mock = new HttpHandlerMock(_ => new(HttpStatusCode.OK) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(Fixtures.Response(Fixtures.Today))) });
        using var http = new HttpClient(mock) { BaseAddress = new("http://localhost:5080/") };
        await new HttpRatesClient(http, NullLogger<HttpRatesClient>.Instance).GetAsync(Fixtures.Today, default);
        Assert.AreEqual("http://localhost:5080/api/rates?date=2026-11-26", mock.Uri?.ToString());
    }

    [TestMethod]
    public async Task RussianCulture_DoesNotChangeArchiveUrl()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        var mock = new HttpHandlerMock(_ => new(HttpStatusCode.NotFound));
        using var http = Client(mock);
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("ru-RU");
            await Create(http).FetchAsync(Fixtures.Today, default);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = previous; }
        Assert.AreEqual("/archive/2026/11/26/daily_json.js", mock.Uri?.AbsolutePath);
    }

    [TestMethod]
    public void UnwritableLogDirectory_DoesNotThrow()
    {
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "not-a-directory"); File.WriteAllText(file, "occupied");
        using var provider = new FileLoggerProvider(file);
        var survived = false;
        provider.CreateLogger("test").LogError(new IOException(), "Test failure");
        survived = true;
        Assert.IsTrue(survived);
    }
}
