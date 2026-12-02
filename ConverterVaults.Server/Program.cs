using System.Diagnostics;
using System.Globalization;
using ConverterVaults.Core;
using ConverterVaults.Infrastructure;
using ConverterVaults.Server;

var builder = WebApplication.CreateBuilder(args);
var cacheOptions = new CacheOptions();
builder.Configuration.GetSection("Cache").Bind(cacheOptions);
cacheOptions.Directory = Path.GetFullPath(cacheOptions.Directory, builder.Environment.ContentRootPath);
builder.Logging.AddProvider(new FileLoggerProvider(Path.Combine(cacheOptions.Directory, "logs")));
builder.Services.AddSingleton(cacheOptions);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ISourceThrottle, SourceThrottle>();
builder.Services.AddSingleton<SourceResilience>();
builder.Services.AddHttpClient<IRateSource, SourceClient>(http =>
{
  http.BaseAddress = new Uri("https://www.cbr-xml-daily.ru/");
  // Тайм-аут каждой сетевой попытки задаётся в Polly.
  http.Timeout = Timeout.InfiniteTimeSpan;
  http.DefaultRequestHeaders.UserAgent.ParseAdd("ConverterVaults/1.0");
});
builder.Services.AddSingleton<IRateCache, RateCache>();
builder.Services.AddSingleton<IArchiveScanner, ArchiveScanner>();
builder.Services.AddHostedService<ArchiveResumeService>();
builder.Services.AddSingleton<RateResolver>();
builder.Services.AddSingleton<SearchJobs>();
var app = builder.Build();

app.Use(async (context, next) =>
{
  var supplied = context.Request.Headers["X-Request-ID"].ToString();
  var requestId = Guid.TryParse(supplied, out var parsed) ? parsed.ToString("N") : Guid.NewGuid().ToString("N");
  context.Response.Headers["X-Request-ID"] = requestId;
  using var scope = app.Logger.BeginScope("RequestId={RequestId}", requestId);
  var watch = Stopwatch.StartNew();
  try { await next(context); }
  catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
  catch (Exception ex)
  {
    app.Logger.LogError(ex, "Server operation failed");
    if (!context.Response.HasStarted)
    {
      context.Response.StatusCode = 503;
      await context.Response.WriteAsJsonAsync(new { message = "Не удалось получить курсы. Повторите попытку позже.", requestId });
    }
  }
  finally
  {
    if (context.Response.StatusCode >= 500)
      app.Logger.LogError("HTTP {Status} in {ElapsedMs} ms", context.Response.StatusCode, watch.ElapsedMilliseconds);
    else app.Logger.LogInformation("HTTP {Status} in {ElapsedMs} ms", context.Response.StatusCode, watch.ElapsedMilliseconds);
  }
});

app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "ConverterVaults.Server" }));
app.MapGet("/api/rates", async (string? date, SearchJobs jobs, CancellationToken cancellationToken) =>
{
  if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var selected))
    return Results.BadRequest(new { message = "Укажите date в формате yyyy-MM-dd." });
  var response = await jobs.GetAsync(selected, cancellationToken);
  return Results.Json(response, statusCode: response.Status == RateStatus.Searching ? 202 : 200);
});
app.Run();
