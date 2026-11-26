using System.Text.Json.Serialization;
using ConverterVaults.Core;

namespace ConverterVaults.Infrastructure;

internal sealed record JournalEntry(DateTimeOffset Timestamp, string Level, string Category,
    string Message, string[] Scopes, string? ExceptionType, string? FailureCode, string? StackTrace);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(RatesResponse))]
[JsonSerializable(typeof(JournalEntry))]
internal partial class AppJsonContext : JsonSerializerContext;
