using ConverterVaults.Core;
using ConverterVaults.Infrastructure;
using Microsoft.Extensions.Logging;

namespace ConverterVaults;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>().ConfigureFonts(fonts =>
        {
            fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
            fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
        });
        builder.Logging.AddProvider(new FileLoggerProvider(Path.Combine(FileSystem.AppDataDirectory, "logs")));
#if DEBUG
        builder.Logging.AddDebug();
#endif
        var address = Environment.GetEnvironmentVariable("CONVERTERVAULTS_SERVER_URL") ?? "http://localhost:5080/";
        var serverUri = new Uri(address.TrimEnd('/') + "/");
        if (serverUri.Scheme != "https" && !(serverUri.Scheme == "http" && serverUri.IsLoopback))
            throw new InvalidOperationException("Для удалённого сервера требуется HTTPS.");
        builder.Services.AddSingleton(new HttpClient { BaseAddress = serverUri, Timeout = TimeSpan.FromSeconds(30) });
        var serverDirectory = Path.Combine(AppContext.BaseDirectory, "server");
#if MACCATALYST
        serverDirectory = Path.Combine(Foundation.NSBundle.MainBundle.ResourcePath!, "server");
#endif
        var serverData = Path.Combine(FileSystem.AppDataDirectory, "server");
#if WINDOWS
        serverData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ConverterVaults", "server");
#endif
        builder.Services.AddSingleton<ILocalServerHost>(services => new LocalServerHost(serverUri, serverDirectory, serverData,
            new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) },
            services.GetRequiredService<ILogger<LocalServerHost>>()));
        builder.Services.AddSingleton<IServerStartup>(services => new LocalServerStartup(serverUri,
            services.GetRequiredService<ILocalServerHost>(), services.GetRequiredService<ILogger<LocalServerStartup>>()));
        builder.Services.AddSingleton<HttpRatesClient>();
        builder.Services.AddSingleton<IRatesClient>(services => new StartingRatesClient(
            services.GetRequiredService<HttpRatesClient>(), services.GetRequiredService<IServerStartup>()));
        builder.Services.AddSingleton<IDiagnostics, Diagnostics>();
        builder.Services.AddSingleton<ConverterViewModel>();
        builder.Services.AddSingleton<MainPage>();
        return builder.Build();
    }
}
