namespace ConverterVaults.Server;

// Приоритет передаётся вместе с асинхронной операцией, в том числе через кеш и Polly.
public static class SourceRequestPriority
{
    private static readonly AsyncLocal<bool> background = new();
    public static bool IsBackground => background.Value;

    public static IDisposable BeginBackground()
    {
        var previous = background.Value;
        background.Value = true;
        return new Scope(previous);
    }

    private sealed class Scope(bool previous) : IDisposable
    {
        public void Dispose() => background.Value = previous;
    }
}
