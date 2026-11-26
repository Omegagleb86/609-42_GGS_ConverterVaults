using ConverterVaults.Core;
using ConverterVaults.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace ConverterVaults.Test;

internal sealed class ServerProcessMock : IServerProcess
{
    public bool HasExited { get; set; }
    public int ExitCode => 7;
    public void Dispose() { }
}

internal sealed class ServerHostMock : ILocalServerHost
{
    public Func<CancellationToken, Task<ServerHealth>> Probe { get; set; } = _ => Task.FromResult(ServerHealth.Ready);
    public ServerProcessMock Process { get; } = new();
    public int Starts { get; private set; }
    public int Probes { get; private set; }
    public Task<ServerHealth> ProbeAsync(CancellationToken token) { Probes++; return Probe(token); }
    public Task<IDisposable> AcquireStartupLockAsync(CancellationToken token) => Task.FromResult<IDisposable>(new MemoryStream());
    public IServerProcess Start() { Starts++; return Process; }
}

internal sealed class ServerStartupMock : IServerStartup
{
    public Func<CancellationToken, Task> Behavior { get; set; } = _ => Task.CompletedTask;
    public Task EnsureReadyAsync(CancellationToken token) => Behavior(token);
}

[TestClass]
public sealed class StartupTests
{
    private static LocalServerStartup Create(ServerHostMock host, string url = "http://localhost:5080/", TimeSpan? timeout = null)
        => new(new Uri(url), host, NullLogger<LocalServerStartup>.Instance, timeout);

    [TestMethod]
    public async Task AlreadyRunningServer_IsNotStartedAgain()
    {
        var host = new ServerHostMock(); await Create(host).EnsureReadyAsync(default);
        Assert.AreEqual(0, host.Starts);
    }

    [TestMethod]
    public async Task RemoteServer_IsNotProbedForLocalStartup()
    {
        var host = new ServerHostMock(); await Create(host, "https://example.com/").EnsureReadyAsync(default);
        Assert.AreEqual(0, host.Probes);
    }

    [TestMethod]
    public async Task OfflineServer_IsStartedOnce()
    {
        var host = new ServerHostMock();
        host.Probe = _ => Task.FromResult(host.Starts == 0 ? ServerHealth.Offline : ServerHealth.Ready);
        await Create(host).EnsureReadyAsync(default);
        Assert.AreEqual(1, host.Starts);
    }

    [TestMethod]
    public async Task ServerStartedByAnotherAppWhileWaiting_IsReused()
    {
        var host = new ServerHostMock(); host.Probe = _ => Task.FromResult(host.Probes == 1 ? ServerHealth.Offline : ServerHealth.Ready);
        await Create(host).EnsureReadyAsync(default);
        Assert.AreEqual(0, host.Starts);
    }

    [TestMethod]
    public async Task WrongService_ReturnsMeaningfulError()
    {
        var host = new ServerHostMock { Probe = _ => Task.FromResult(ServerHealth.WrongService) };
        await Assert.ThrowsAsync<ServerStartupException>(() => Create(host).EnsureReadyAsync(default));
    }

    [TestMethod]
    public async Task ExitedChild_ReturnsStartupError()
    {
        var host = new ServerHostMock { Probe = _ => Task.FromResult(ServerHealth.Offline) }; host.Process.HasExited = true;
        await Assert.ThrowsAsync<ServerStartupException>(() => Create(host).EnsureReadyAsync(default));
    }

    [TestMethod]
    public async Task ReadinessTimeout_ReturnsStartupError()
    {
        var host = new ServerHostMock { Probe = async token => { await Task.Delay(Timeout.Infinite, token); return ServerHealth.Ready; } };
        await Assert.ThrowsAsync<ServerStartupException>(() => Create(host, timeout: TimeSpan.FromMilliseconds(30)).EnsureReadyAsync(default));
    }

    [TestMethod]
    public async Task CancellingOneWaiter_DoesNotStartDuplicateProcess()
    {
        var ready = new TaskCompletionSource<ServerHealth>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new ServerHostMock();
        host.Probe = _ => host.Starts == 0 ? Task.FromResult(ServerHealth.Offline) : ready.Task;
        var startup = Create(host); using var cancel = new CancellationTokenSource();
        var first = startup.EnsureReadyAsync(cancel.Token); var second = startup.EnsureReadyAsync(default);
        cancel.Cancel(); try { await first; } catch (OperationCanceledException) { }
        ready.SetResult(ServerHealth.Ready); await second;
        Assert.AreEqual(1, host.Starts);
    }

    [TestMethod]
    public async Task RatesRequest_WaitsForReadiness()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new RatesClientMock();
        var pending = new StartingRatesClient(client, new ServerStartupMock { Behavior = _ => ready.Task }).GetAsync(Fixtures.Today, default);
        var countBeforeReady = client.Calls.Count;
        ready.SetResult(); await pending;
        Assert.AreEqual(0, countBeforeReady);
    }

    [TestMethod]
    public async Task ViewModel_ShowsStartupFailureExplanation()
    {
        var client = new StartingRatesClient(new RatesClientMock(), new ServerStartupMock
        { Behavior = _ => Task.FromException(new ServerStartupException("Сервер не найден в поставке.")) });
        using var vm = new ConverterViewModel(client, new DiagnosticsMock()); await vm.RefreshAsync();
        Assert.AreEqual("Сервер не найден в поставке.", vm.Message);
    }

    [TestMethod]
    public void MissingServerFiles_ProduceClearError()
    {
        Assert.Throws<ServerStartupException>(() => LocalServerHost.CreateStartInfo(new("http://localhost:5080/"),
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), Path.GetTempPath()));
    }

    [TestMethod]
    public void PackagedServer_StartsWithoutConsoleWindow()
    {
        var directory = Path.Combine(Path.GetTempPath(), "server package " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, OperatingSystem.IsWindows() ? "ConverterVaults.Server.exe" : "ConverterVaults.Server"), "");
            var info = LocalServerHost.CreateStartInfo(new("http://localhost:5080/"), directory, Path.Combine(directory, "user data"));
            Assert.IsTrue(info.CreateNoWindow);
        }
        finally { Directory.Delete(directory, true); }
    }

    [TestMethod]
    public void DataDirectoryWithSpaces_IsOneArgument()
    {
        var directory = Path.Combine(Path.GetTempPath(), "server package " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "ConverterVaults.Server.dll"), "");
            var data = Path.Combine(directory, "user data");
            var info = LocalServerHost.CreateStartInfo(new("http://localhost:5080/"), directory, data);
            Assert.AreEqual(data, info.ArgumentList.Last());
        }
        finally { Directory.Delete(directory, true); }
    }
}
