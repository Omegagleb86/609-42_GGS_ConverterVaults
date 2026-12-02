using System.Text.Json;

namespace ConverterVaults.Server;

// Только расчёт бюджета. Ожидание, синхронизация и запись файла — в SourceThrottle.
public sealed class SourceRequestBudget
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(2.1);
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);
    public const int DailyLimit = 10_000;

    public sealed record State(DateTimeOffset NextAllowed, DateTimeOffset[] Requests);
    private readonly Queue<DateTimeOffset> requests;
    private DateTimeOffset nextAllowed;

    public SourceRequestBudget(State state)
    {
        if (state.Requests is null || state.Requests.Length > DailyLimit ||
            !state.Requests.SequenceEqual(state.Requests.Order()))
            throw new InvalidDataException("Invalid source request budget.");
        requests = new(state.Requests);
        nextAllowed = state.NextAllowed;
        // Даже при неполном файле не допускаем вызов сразу после последнего учтённого.
        if (requests.Count > 0 && nextAllowed < requests.Last() + Interval)
            nextAllowed = requests.Last() + Interval;
    }

    public TimeSpan GetDelay(DateTimeOffset now)
    {
        while (requests.TryPeek(out var oldest) && oldest <= now - Window)
            requests.Dequeue();

        var allowed = nextAllowed;
        if (requests.Count >= DailyLimit && requests.Peek() + Window > allowed)
            allowed = requests.Peek() + Window;
        return allowed > now ? allowed - now : TimeSpan.Zero;
    }

    public State RecordRequest(DateTimeOffset now)
    {
        requests.Enqueue(now);
        nextAllowed = now + Interval;
        return new(nextAllowed, requests.ToArray());
    }

    public static SourceRequestBudget Restore(string json, DateTimeOffset now)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.String)
            return new(JsonSerializer.Deserialize<State>(json)
                ?? throw new InvalidDataException("Empty source request budget."));

        // Старый формат хранит только следующий слот, без количества обращений.
        // Восстанавливаем верхнюю оценку по прежнему интервалу 9,1 с,
        // чтобы переход на быстрый режим не обнулял суточный бюджет.
        var legacyNext = document.RootElement.GetDateTimeOffset();
        var last = legacyNext - TimeSpan.FromSeconds(9.1);
        if (last > now) last = now;
        var history = new List<DateTimeOffset>();
        for (var date = last; date > now - Window; date -= TimeSpan.FromSeconds(9.1))
            history.Add(date);
        history.Reverse();
        return new(new State(legacyNext, history.ToArray()));
    }
}
