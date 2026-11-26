using System.Text.Json.Serialization;

namespace ConverterVaults.Core;

public sealed record CurrencyRate(string Code, string Name, int Nominal, decimal Value)
{
    [JsonIgnore] public string DisplayName => $"{Name} ({Code})";
    [JsonIgnore] public decimal UnitRate => Nominal > 0 && Value > 0
        ? Value / Nominal : throw new InvalidDataException("Некорректный курс валюты.");
}

public sealed record RateSnapshot(DateOnly Date, CurrencyRate[] Currencies);
public enum ResolutionKind { Exact, Previous, Earliest, Latest }
public enum RateStatus { Ready, Searching, NotFound }
public sealed record RatesResponse(
    RateStatus Status, DateOnly RequestedDate, RateSnapshot? Snapshot = null,
    ResolutionKind Kind = ResolutionKind.Exact, string? Message = null,
    DateOnly? CheckedDate = null);

public interface IRatesClient
{
    Task<RatesResponse> GetAsync(DateOnly date, CancellationToken cancellationToken);
}

public interface IDiagnostics
{
    void Error(string operation, Exception exception);
}

public static class CurrencyConverter
{
    public static decimal Convert(decimal amount, CurrencyRate from, CurrencyRate to)
    {
        if (amount < 0) throw new ArgumentOutOfRangeException(nameof(amount));
        return amount * (from.UnitRate / to.UnitRate);
    }
}
