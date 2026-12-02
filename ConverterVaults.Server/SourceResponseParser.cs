using System.Text.Json;
using ConverterVaults.Core;

namespace ConverterVaults.Server;

// Проверка ответа отделена от сети: повреждённые данные не нужно запрашивать повторно.
public static class SourceResponseParser
{
    public static RateSnapshot Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var effective = DateOnly.FromDateTime(root.GetProperty("Date").GetDateTimeOffset().Date);
        var currencies = new List<CurrencyRate> { new("RUB", "Российский рубль", 1, 1m) };
        foreach (var property in root.GetProperty("Valute").EnumerateObject())
        {
            var v = property.Value;
            var currency = new CurrencyRate(v.GetProperty("CharCode").GetString()!, v.GetProperty("Name").GetString()!,
                v.GetProperty("Nominal").GetInt32(), v.GetProperty("Value").GetDecimal());
            if (string.IsNullOrWhiteSpace(currency.Code) || string.IsNullOrWhiteSpace(currency.Name) || currency.Nominal <= 0 || currency.Value <= 0)
                throw new InvalidDataException("Invalid currency in source response.");
            currencies.Add(currency);
        }
        if (currencies.Count < 2 || currencies.Select(c => c.Code).Distinct().Count() != currencies.Count)
            throw new InvalidDataException("Empty or duplicate source currencies.");
        return new(effective, currencies.ToArray());
    }
}
