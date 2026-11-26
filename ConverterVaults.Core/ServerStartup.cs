namespace ConverterVaults.Core;

public interface IServerStartup
{
    Task EnsureReadyAsync(CancellationToken token);
}

public sealed class ServerStartupException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class StartingRatesClient(IRatesClient client, IServerStartup server) : IRatesClient
{
    public async Task<RatesResponse> GetAsync(DateOnly date, CancellationToken cancellationToken)
    {
        await server.EnsureReadyAsync(cancellationToken);
        return await client.GetAsync(date, cancellationToken);
    }
}
