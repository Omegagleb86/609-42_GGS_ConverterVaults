using System.Diagnostics;
using System.Text.Json;
using ConverterVaults.Core;
using Microsoft.Extensions.Logging;

namespace ConverterVaults.Infrastructure;

public sealed class LocalServerHost(Uri address, string serverDirectory, string dataDirectory,
    HttpClient healthClient, ILogger<LocalServerHost> logger) : ILocalServerHost
{
    public async Task<ServerHealth> ProbeAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            using var response = await healthClient.GetAsync(new Uri(address, "health"), timeout.Token);
            if (!response.IsSuccessStatusCode) return ServerHealth.WrongService;
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("status", out var status)
                || status.ValueKind != JsonValueKind.String || status.GetString() != "ok") return ServerHealth.WrongService;
            // Accept the earlier server's {status:ok} health contract as well.
            if (root.TryGetProperty("service", out var service)
                && (service.ValueKind != JsonValueKind.String || service.GetString() != "ConverterVaults.Server")) return ServerHealth.WrongService;
            return ServerHealth.Ready;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return ServerHealth.Offline; }
        catch (HttpRequestException) { return ServerHealth.Offline; }
        catch (JsonException) { return ServerHealth.WrongService; }
    }

    public async Task<IDisposable> AcquireStartupLockAsync(CancellationToken token)
    {
        Directory.CreateDirectory(dataDirectory);
        var lockPath = Path.Combine(dataDirectory, $"startup-{address.Port}.lock");
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { await Task.Delay(200, token); }
        }
    }

    public IServerProcess Start()
    {
        var start = CreateStartInfo(address, serverDirectory, dataDirectory);
        logger.LogInformation("Launching bundled server from {Directory}; data in {DataDirectory}", serverDirectory, dataDirectory);
        var process = Process.Start(start) ?? throw new ServerStartupException("Операционная система не запустила сервер.");
        return new ServerProcess(process);
    }

    public static ProcessStartInfo CreateStartInfo(Uri address, string serverDirectory, string dataDirectory)
    {
        if (!address.IsLoopback || address.Scheme != "http" || address.AbsolutePath != "/")
            throw new ServerStartupException("Автозапуск поддерживает локальный HTTP-адрес без дополнительного пути. Для HTTPS запустите сервер отдельно.");
        var executable = Path.Combine(serverDirectory, OperatingSystem.IsWindows() ? "ConverterVaults.Server.exe" : "ConverterVaults.Server");
        var dll = Path.Combine(serverDirectory, "ConverterVaults.Server.dll");
        var start = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = serverDirectory };
        if (File.Exists(executable)) start.FileName = executable;
        else if (File.Exists(dll))
        {
            // Debug builds use the installed SDK; distributed Release builds have a self-contained executable.
            start.FileName = FindDotnetHost();
            start.ArgumentList.Add(dll);
        }
        else throw new ServerStartupException("В поставке отсутствует локальный сервер. Распакуйте весь архив приложения вместе с папкой server или пересоберите проект.");
        start.ArgumentList.Add("--urls");
        start.ArgumentList.Add(address.GetLeftPart(UriPartial.Authority));
        start.ArgumentList.Add("--Cache:Directory");
        start.ArgumentList.Add(dataDirectory);
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["DOTNET_ENVIRONMENT"] = "Production";
        start.Environment["Logging__Console__LogLevel__Default"] = "None";
        return start;
    }

    private static string FindDotnetHost()
    {
        var name = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        string?[] candidates = [Environment.GetEnvironmentVariable("DOTNET_HOST_PATH"),
            Path.Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? "", name),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", name),
            "/usr/local/share/dotnet/dotnet", "/opt/homebrew/bin/dotnet"];
        return candidates.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && Path.IsPathFullyQualified(p) && File.Exists(p)) ?? name;
    }

    // Dispose releases our process handle; it deliberately does NOT terminate a shared server.
    private sealed class ServerProcess(Process process) : IServerProcess
    {
        public bool HasExited => process.HasExited;
        public int ExitCode => process.ExitCode;
        public void Dispose() => process.Dispose();
    }
}
