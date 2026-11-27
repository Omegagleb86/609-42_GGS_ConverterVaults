using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace ConverterVaults.Core;

public sealed class ConverterViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly IRatesClient client;
    private readonly IDiagnostics diagnostics;
    private CancellationTokenSource? loading;
    private long version;
    private bool disposed;
    private DateTime selectedDate;
    private string leftAmount = "1", rightAmount = "", message = "", rateDescription = "";
    private CurrencyRate? leftCurrency, rightCurrency;
    private IReadOnlyList<CurrencyRate> currencies = [];
    private bool isBusy, hasRates, sourceIsLeft = true;
    public event PropertyChangedEventHandler? PropertyChanged;

    public ConverterViewModel(IRatesClient client, IDiagnostics diagnostics, DateTime? today = null)
    {
        this.client = client;
        this.diagnostics = diagnostics;
        selectedDate = (today ?? DateTime.Today).Date;
        RefreshCommand = new AsyncCommand(RefreshAsync);
    }

    public ICommand RefreshCommand { get; }
    // Exposed task makes date-driven loading awaitable in unit tests.
    public Task CurrentLoad { get; private set; } = Task.CompletedTask;
    public DateTime SelectedDate
    {
        get => selectedDate;
        set { if (Set(ref selectedDate, value.Date)) CurrentLoad = RefreshAsync(); }
    }
    public IReadOnlyList<CurrencyRate> Currencies { get => currencies; private set => Set(ref currencies, value); }
    public CurrencyRate? LeftCurrency
    {
        get => leftCurrency;
        set { if (Set(ref leftCurrency, value)) Recalculate(); }
    }
    public CurrencyRate? RightCurrency
    {
        get => rightCurrency;
        set { if (Set(ref rightCurrency, value)) Recalculate(); }
    }
    public string LeftAmount
    {
        get => leftAmount;
        set { if (Set(ref leftAmount, value ?? "")) { sourceIsLeft = true; Recalculate(); } }
    }
    public string RightAmount
    {
        get => rightAmount;
        set { if (Set(ref rightAmount, value ?? "")) { sourceIsLeft = false; Recalculate(); } }
    }
    public bool IsBusy { get => isBusy; private set => Set(ref isBusy, value); }
    public bool HasRates { get => hasRates; private set => Set(ref hasRates, value); }
    public string Message { get => message; private set => Set(ref message, value); }
    public string RateDescription { get => rateDescription; private set => Set(ref rateDescription, value); }

    public async Task RefreshAsync()
    {
        if (disposed) return;
        var requestVersion = ++version;
        loading?.Cancel();
        using var cts = new CancellationTokenSource();
        loading = cts;
        var date = DateOnly.FromDateTime(SelectedDate);
        var leftCode = LeftCurrency?.Code ?? "RUB";
        var rightCode = RightCurrency?.Code ?? "USD";
        IsBusy = true;
        HasRates = false;
        SetResult("");
        Message = "Загрузка курсов…";
        RateDescription = "";
        try
        {
            while (true)
            {
                var response = await client.GetAsync(date, cts.Token);
                if (requestVersion != version) return;
                if (response.RequestedDate != date)
                    throw new InvalidDataException("Сервер вернул ответ для другой даты.");
                if (response.Status == RateStatus.Searching)
                {
                    Message = response.Message ?? "Поиск курсов продолжается…";
                    if (response.CheckedDate is { } checkedDate)
                        Message += $" Проверяется {checkedDate:dd.MM.yyyy}.";
                    await Task.Delay(TimeSpan.FromSeconds(3), cts.Token);
                    continue;
                }
                if (response.Status == RateStatus.NotFound)
                {
                    Message = "Доступные курсы не найдены.";
                    return;
                }
                var snapshot = response.Snapshot ?? throw new InvalidDataException("В ответе отсутствуют курсы.");
                if (snapshot.Currencies.Length == 0 || snapshot.Currencies.Any(c => c.Value <= 0 || c.Nominal <= 0)
                    || snapshot.Currencies.Select(c => c.Code).Distinct().Count() != snapshot.Currencies.Length)
                    throw new InvalidDataException("Сервер вернул некорректные курсы.");
                Currencies = snapshot.Currencies;
                // Restore both selections before recalculating; never convert against mixed snapshots.
                leftCurrency = Currencies.FirstOrDefault(c => c.Code == leftCode) ?? Currencies[0];
                rightCurrency = Currencies.FirstOrDefault(c => c.Code == rightCode) ?? Currencies.FirstOrDefault(c => c.Code != leftCurrency.Code) ?? leftCurrency;
                Changed(nameof(LeftCurrency)); Changed(nameof(RightCurrency));
                RateDescription = response.Kind switch
                {
                    ResolutionKind.Earliest => $"На {date:dd.MM.yyyy} данных нет. Самый ранний доступный курс на {snapshot.Date:dd.MM.yyyy} (поиск с 1950 года).",
                    ResolutionKind.Latest => $"Выбрана будущая дата. Последний доступный курс на {snapshot.Date:dd.MM.yyyy}.",
                    ResolutionKind.Previous => $"На {date:dd.MM.yyyy} курса нет. Использован курс на {snapshot.Date:dd.MM.yyyy}.",
                    _ => $"Курс на {snapshot.Date:dd.MM.yyyy}"
                };
                HasRates = true;
                Message = "";
                Recalculate();
                return;
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            diagnostics.Error("LoadRates", ex);
            if (requestVersion == version)
                Message = ex is ServerStartupException ? ex.Message
                    : "Не удалось получить курсы. Проверьте подключение и повторите попытку. Подробности сохранены в журнале.";
        }
        finally
        {
            if (requestVersion == version) { IsBusy = false; loading = null; }
        }
    }

    private void Recalculate()
    {
        if (!HasRates || LeftCurrency is null || RightCurrency is null) return;
        var input = (sourceIsLeft ? leftAmount : rightAmount).Trim();
        if (input.Length == 0) { Message = ""; SetResult(""); return; }
        if (!decimal.TryParse(input.Replace(',', '.'), NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var amount))
        {
            Message = "Введите неотрицательное число, используя точку или запятую.";
            SetResult(""); return;
        }
        try
        {
            var result = CurrencyConverter.Convert(amount, sourceIsLeft ? LeftCurrency : RightCurrency,
                sourceIsLeft ? RightCurrency : LeftCurrency);
            SetResult(result.ToString("0.####", CultureInfo.GetCultureInfo("ru-RU")));
            Message = "";
        }
        catch (OverflowException) { SetResult(""); Message = "Сумма слишком велика."; }
        catch (Exception ex) when (ex is InvalidDataException or DivideByZeroException)
        {
            diagnostics.Error("ConvertRates", ex);
            HasRates = false;
            SetResult("");
            Message = "Не удалось выполнить пересчёт: некорректные курсы. Обновите данные.";
        }
    }

    private void SetResult(string value)
    {
        // Set backing field directly: a computed result must not become user input.
        if (sourceIsLeft) Set(ref rightAmount, value, nameof(RightAmount));
        else Set(ref leftAmount, value, nameof(LeftAmount));
    }
    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value; Changed(name); return true;
    }
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    public void Dispose() { disposed = true; ++version; loading?.Cancel(); }

    private sealed class AsyncCommand(Func<Task> execute) : ICommand
    {
        private bool running;
        public event EventHandler? CanExecuteChanged;
        public bool CanExecute(object? parameter) => !running;
        public async void Execute(object? parameter)
        {
            if (running) return;
            running = true; CanExecuteChanged?.Invoke(this, EventArgs.Empty);
            try { await execute(); }
            finally { running = false; CanExecuteChanged?.Invoke(this, EventArgs.Empty); }
        }
    }
}
