using ConverterVaults.Core;
using Microsoft.Extensions.Logging;

namespace ConverterVaults.Infrastructure;

public enum ServerHealth { Offline, Ready, WrongService }

public interface IServerProcess : IDisposable
{
    bool HasExited { get; }
    int ExitCode { get; }
}

public interface ILocalServerHost
{
    Task<ServerHealth> ProbeAsync(CancellationToken token);
    Task<IDisposable> AcquireStartupLockAsync(CancellationToken token);
    IServerProcess Start();
}

public sealed class LocalServerStartup(Uri address, ILocalServerHost host, ILogger<LocalServerStartup> logger,
    TimeSpan? timeout = null) : IServerStartup
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object sync = new();
    private Task? startup;

    public Task EnsureReadyAsync(CancellationToken token)
    {
        // A configured remote backend is managed by its administrator, never by the desktop app.
        if (!address.IsLoopback) return Task.CompletedTask;
        token.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (startup is null || startup.IsCompleted)
            {
                startup = StartCoreAsync(CancellationToken.None);
                _ = startup.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            // Changing the selected date cancels only that caller's wait, not the shared startup.
            return startup.WaitAsync(token);
        }
    }

    private async Task StartCoreAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));
        var entered = false;
        try
        {
            await gate.WaitAsync(deadline.Token);
            entered = true;
            if (Check(await host.ProbeAsync(deadline.Token))) return;
            using var startupLock = await host.AcquireStartupLockAsync(deadline.Token);
            // Another app may have started the server while we were waiting for the lock.
            if (Check(await host.ProbeAsync(deadline.Token))) return;
            logger.LogInformation("Starting local server on port {Port}", address.Port);
            using var process = host.Start();
            while (true)
            {
                if (Check(await host.ProbeAsync(deadline.Token)))
                {
                    logger.LogInformation("Local server is ready on port {Port}", address.Port);
                    return;
                }
                if (process.HasExited)
                    throw new ServerStartupException($"Локальный сервер завершился при запуске (код {process.ExitCode}). Подробности — в журнале сервера.");
                await Task.Delay(200, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException ex)
        {
            logger.LogError(ex, "Local server readiness timed out");
            throw new ServerStartupException("Локальный сервер не успел запуститься. Нажмите «Обновить», чтобы повторить проверку.", ex);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Local server startup failed on port {Port}", address.Port);
            if (ex is ServerStartupException) throw;
            throw new ServerStartupException("Не удалось запустить локальный сервер. Проверьте, что папка server находится вместе с приложением. Подробности сохранены в журнале.", ex);
        }
        finally { if (entered) gate.Release(); }
    }

    private static bool Check(ServerHealth health) => health switch
    {
        ServerHealth.Ready => true,
        ServerHealth.Offline => false,
        _ => throw new ServerStartupException("Адрес локального сервера занят другим сервисом или сервер отвечает некорректно. Проверьте порт сервера и журнал.")
    };
}
