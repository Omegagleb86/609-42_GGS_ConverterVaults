using System.Collections.Concurrent;
using ConverterVaults.Core;
using ConverterVaults.Server;
using Microsoft.Extensions.Hosting;

namespace ConverterVaults.Test;

// Explicit mocks: configured behavior and recorded calls; no network or MAUI runtime.
internal sealed class RatesClientMock : IRatesClient
{
    public Func<DateOnly, CancellationToken, Task<RatesResponse>> Behavior { get; set; } = (d, _) => Task.FromResult(Fixtures.Response(d));
    public ConcurrentQueue<DateOnly> Calls { get; } = new();
    public Task<RatesResponse> GetAsync(DateOnly date, CancellationToken token) { Calls.Enqueue(date); return Behavior(date, token); }
}
internal sealed class DiagnosticsMock : IDiagnostics
{
    public ConcurrentQueue<Exception> Errors { get; } = new();
    public void Error(string operation, Exception exception) => Errors.Enqueue(exception);
}
internal sealed class SourceMock : IRateSource
{
    public Func<DateOnly?, CancellationToken, Task<RateSnapshot?>> Behavior { get; set; } = (d, _) => Task.FromResult<RateSnapshot?>(Fixtures.Snapshot(d ?? Fixtures.Today));
    public ConcurrentQueue<DateOnly?> Calls { get; } = new();
    public Task<RateSnapshot?> FetchAsync(DateOnly? date, CancellationToken token) { Calls.Enqueue(date); return Behavior(date, token); }
}
internal sealed class CacheMock : IRateCache
{
    public Func<DateOnly?, CancellationToken, Task<RateSnapshot?>> Behavior { get; set; } = (d, _) => Task.FromResult<RateSnapshot?>(Fixtures.Snapshot(d ?? Fixtures.Today));
    public ConcurrentQueue<DateOnly?> Calls { get; } = new();
    public Task<RateSnapshot?> GetAsync(DateOnly? date, CancellationToken token) { Calls.Enqueue(date); return Behavior(date, token); }
}
internal sealed class ScannerMock : IArchiveScanner
{
    public ArchiveProgress Progress { get; set; } = new(ArchiveScanner.LowerBound);
    public RateSnapshot? First { get; set; } = Fixtures.Snapshot(new(2001, 1, 3));
    public Task<RateSnapshot?> FindFirstAsync(CancellationToken token) => Task.FromResult(First);
}
internal sealed class LifetimeMock : IHostApplicationLifetime, IDisposable
{
    private readonly CancellationTokenSource stopping = new();
    public CancellationToken ApplicationStarted => CancellationToken.None;
    public CancellationToken ApplicationStopping => stopping.Token;
    public CancellationToken ApplicationStopped => CancellationToken.None;
    public void StopApplication() => stopping.Cancel();
    public void Dispose() => stopping.Dispose();
}
internal sealed class ClockMock : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => new(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);
}
internal static class Fixtures
{
    public static readonly DateOnly Today = new(2026, 11, 26);
    public static CurrencyRate Rub => new("RUB", "Российский рубль", 1, 1m);
    public static CurrencyRate Usd => new("USD", "Доллар США", 1, 100m);
    public static CurrencyRate Jpy => new("JPY", "Иена", 100, 60m);
    public static RateSnapshot Snapshot(DateOnly date) => new(date, [Rub, Usd, Jpy]);
    public static RatesResponse Response(DateOnly date) => new(RateStatus.Ready, date, Snapshot(date));
}
