using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ConverterVaults.Core;

namespace ConverterVaults.Infrastructure;

// Best-effort bounded local journal. No request/response bodies or input amounts are logged.
public sealed class FileLoggerProvider(string directory) : ILoggerProvider, ISupportExternalScope
{
    private readonly object gate = new();
    private IExternalScopeProvider scopes = new LoggerExternalScopeProvider();
    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);
    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => scopes = scopeProvider;
    public void Dispose() { }
    private void Write<TState>(string category, LogLevel level, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        try
        {
            var context = new List<string>();
            scopes.ForEachScope((scope, list) => list.Add(scope?.ToString() ?? ""), context);
            var line = JsonSerializer.Serialize(new JournalEntry(DateTimeOffset.UtcNow, level.ToString(), category,
                formatter(state, exception), context.ToArray(), exception?.GetType().FullName,
                exception is System.ComponentModel.Win32Exception nativeError ? $"NativeErrorCode={nativeError.NativeErrorCode}; HResult={nativeError.HResult}"
                    : exception is HttpRequestException httpError ? $"{httpError.HttpRequestError}; HTTP={httpError.StatusCode}; Inner={httpError.InnerException?.GetType().Name}"
                    : exception is OperationCanceledException ? "OperationTimeoutOrCancellation" : exception?.InnerException?.GetType().Name,
                exception?.StackTrace),
                AppJsonContext.Default.JournalEntry);
            lock (gate)
            {
                Directory.CreateDirectory(directory);
                var files = Directory.GetFiles(directory, "*.jsonl").OrderBy(p => p, StringComparer.Ordinal).ToList();
                foreach (var file in files.Where(p => File.GetLastWriteTimeUtc(p) < DateTime.UtcNow.AddDays(-7)))
                    File.Delete(file);
                var path = Path.Combine(directory, $"{DateTime.UtcNow:yyyyMMdd}-current.jsonl");
                if (File.Exists(path) && new FileInfo(path).Length >= 5 * 1024 * 1024)
                    File.Move(path, Path.Combine(directory, $"{DateTime.UtcNow:yyyyMMdd-HHmmssfffffff}.jsonl"));
                File.AppendAllText(path, line + Environment.NewLine);
                foreach (var file in Directory.GetFiles(directory, "*.jsonl")
                    .OrderByDescending(File.GetLastWriteTimeUtc).Skip(14)) File.Delete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Debug.WriteLine($"Logging unavailable: {ex.GetType().Name}");
        }
    }
    private sealed class FileLogger(FileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => owner.scopes.Push(state);
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information && logLevel != LogLevel.None;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        { if (IsEnabled(logLevel)) owner.Write(category, logLevel, state, exception, formatter); }
    }
}

public sealed class Diagnostics(ILogger<Diagnostics> logger) : IDiagnostics
{
    public void Error(string operation, Exception exception) => logger.LogError(exception, "Operation {Operation} failed ({ExceptionType})", operation, exception.GetType().Name);
}
