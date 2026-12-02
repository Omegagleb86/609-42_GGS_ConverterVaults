using ConverterVaults.Core;

namespace ConverterVaults.Test;

[TestClass]
public sealed class ViewModelTests
{
    private static ConverterViewModel Create(RatesClientMock? client = null, DiagnosticsMock? log = null) => new(client ?? new(), log ?? new(), Fixtures.Today.ToDateTime(TimeOnly.MinValue));

    [TestMethod]
    public async Task Loading_SelectsRubInitially()
    {
        using var vm = Create(); await vm.RefreshAsync();
        Assert.AreEqual("RUB", vm.LeftCurrency?.Code);
    }
    [TestMethod]
    public async Task Loading_SelectsUsdInitially()
    {
        using var vm = Create(); await vm.RefreshAsync();
        Assert.AreEqual("USD", vm.RightCurrency?.Code);
    }
    [TestMethod]
    public async Task LeftInput_ConvertsToRight()
    {
        using var vm = Create(); await vm.RefreshAsync(); vm.LeftAmount = "200";
        Assert.AreEqual("2", vm.RightAmount);
    }
    [TestMethod]
    public async Task RightInput_ConvertsToLeft()
    {
        using var vm = Create(); await vm.RefreshAsync(); vm.RightAmount = "3";
        Assert.AreEqual("300", vm.LeftAmount);
    }
    [TestMethod]
    public async Task CommaInput_IsAccepted()
    {
        using var vm = Create(); await vm.RefreshAsync(); vm.LeftAmount = "150,5";
        Assert.AreEqual("1,505", vm.RightAmount);
    }
    [TestMethod]
    public async Task DotInput_IsAccepted()
    {
        using var vm = Create(); await vm.RefreshAsync(); vm.LeftAmount = "150.5";
        Assert.AreEqual("1,505", vm.RightAmount);
    }
    [TestMethod]
    public async Task EmptyInput_ClearsResult()
    {
        using var vm = Create(); await vm.RefreshAsync(); vm.LeftAmount = "";
        Assert.AreEqual("", vm.RightAmount);
    }
    [TestMethod]
    public async Task NegativeInput_ShowsValidationMessage()
    {
        using var vm = Create(); await vm.RefreshAsync(); vm.LeftAmount = "-1";
        StringAssert.Contains(vm.Message, "неотрицательное");
    }
    [TestMethod]
    public async Task InvalidInput_ClearsOldResult()
    {
        using var vm = Create(); await vm.RefreshAsync(); vm.LeftAmount = "abc";
        Assert.AreEqual("", vm.RightAmount);
    }
    [TestMethod]
    public async Task CurrencyChange_UsesNominal()
    {
        using var vm = Create(); await vm.RefreshAsync(); vm.LeftAmount = "60"; vm.RightCurrency = Fixtures.Jpy;
        Assert.AreEqual("100", vm.RightAmount);
    }
    [TestMethod]
    public async Task CurrencyChange_PreservesLastEditedRightAmount()
    {
        using var vm = Create(); await vm.RefreshAsync(); vm.RightAmount = "100"; vm.RightCurrency = Fixtures.Jpy;
        Assert.AreEqual("100", vm.RightAmount);
    }
    [TestMethod]
    public async Task CurrencyChange_RecalculatesFromRight()
    {
        using var vm = Create(); await vm.RefreshAsync(); vm.RightAmount = "100"; vm.RightCurrency = Fixtures.Jpy;
        Assert.AreEqual("60", vm.LeftAmount);
    }
    [TestMethod]
    public async Task EditingAmount_DoesNotRequestServer()
    {
        var client = new RatesClientMock(); using var vm = Create(client); await vm.RefreshAsync(); vm.LeftAmount = "200";
        Assert.HasCount(1, client.Calls);
    }
    [TestMethod]
    public async Task SwitchingCurrency_DoesNotRequestServer()
    {
        var client = new RatesClientMock(); using var vm = Create(client); await vm.RefreshAsync(); vm.RightCurrency = Fixtures.Jpy;
        Assert.HasCount(1, client.Calls);
    }
    [TestMethod]
    public async Task Reload_PreservesUserPrecision()
    {
        using var vm = Create(); await vm.RefreshAsync(); vm.LeftAmount = "1.23456789"; await vm.RefreshAsync();
        Assert.AreEqual("1.23456789", vm.LeftAmount);
    }
    [TestMethod]
    public async Task DateChange_RequestsSelectedDate()
    {
        var client = new RatesClientMock(); using var vm = Create(client);
        vm.SelectedDate = new(1807, 1, 1); await vm.CurrentLoad;
        Assert.AreEqual(new DateOnly(1807, 1, 1), client.Calls.Single());
    }
    [TestMethod]
    public async Task EarliestResult_KeepsSelectedDate()
    {
        var client = new RatesClientMock { Behavior = (d, _) => Task.FromResult(new RatesResponse(RateStatus.Ready, d, Fixtures.Snapshot(new(2001, 1, 3)), ResolutionKind.Earliest)) };
        using var vm = Create(client); vm.SelectedDate = new(1807, 1, 1); await vm.CurrentLoad;
        Assert.AreEqual(new DateTime(1807, 1, 1), vm.SelectedDate);
    }
    [TestMethod]
    public async Task EarliestResult_DisplaysActualDate()
    {
        var client = new RatesClientMock { Behavior = (d, _) => Task.FromResult(new RatesResponse(RateStatus.Ready, d, Fixtures.Snapshot(new(2001, 1, 3)), ResolutionKind.Earliest)) };
        using var vm = Create(client); vm.SelectedDate = new(1807, 1, 1); await vm.CurrentLoad;
        StringAssert.Contains(vm.RateDescription, "03.01.2001");
    }
    [TestMethod]
    public async Task FutureResult_ExplainsFallback()
    {
        var client = new RatesClientMock { Behavior = (d, _) => Task.FromResult(new RatesResponse(RateStatus.Ready, d, Fixtures.Snapshot(Fixtures.Today), ResolutionKind.Latest)) };
        using var vm = Create(client); vm.SelectedDate = new(2030, 1, 1); await vm.CurrentLoad;
        StringAssert.Contains(vm.RateDescription, "будущая дата");
    }
    [TestMethod]
    public async Task NetworkFailure_IsLogged()
    {
        var error = new HttpRequestException("Network down");
        var client = new RatesClientMock { Behavior = (_, _) => Task.FromException<RatesResponse>(error) };
        var log = new DiagnosticsMock(); using var vm = Create(client, log); await vm.RefreshAsync();
        Assert.AreSame(error, log.Errors.Single());
    }
    [TestMethod]
    public async Task NetworkFailure_ShowsRetryMessage()
    {
        var client = new RatesClientMock { Behavior = (_, _) => Task.FromException<RatesResponse>(new HttpRequestException()) };
        using var vm = Create(client); await vm.RefreshAsync();
        StringAssert.Contains(vm.Message, "повторите попытку");
    }
    [TestMethod]
    public async Task Timeout_StopsLoadingIndicator()
    {
        var client = new RatesClientMock { Behavior = (_, _) => Task.FromException<RatesResponse>(new TaskCanceledException()) };
        using var vm = Create(client); await vm.RefreshAsync();
        Assert.IsFalse(vm.IsBusy);
    }
    [TestMethod]
    public async Task FailureAfterSuccess_DisablesStaleConversion()
    {
        var client = new RatesClientMock(); using var vm = Create(client); await vm.RefreshAsync();
        client.Behavior = (_, _) => Task.FromException<RatesResponse>(new HttpRequestException()); await vm.RefreshAsync();
        Assert.IsFalse(vm.HasRates);
    }
    [TestMethod]
    public async Task OldResponse_CannotOverwriteNewSelection()
    {
        var pending = new TaskCompletionSource<RatesResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new RatesClientMock { Behavior = (d, _) => d == Fixtures.Today ? pending.Task : Task.FromResult(Fixtures.Response(d)) };
        using var vm = Create(client); var old = vm.RefreshAsync();
        vm.SelectedDate = new(2026, 11, 25); await vm.CurrentLoad;
        pending.SetResult(Fixtures.Response(Fixtures.Today)); await old;
        StringAssert.Contains(vm.RateDescription, "25.11.2026");
    }
    [TestMethod]
    public async Task MissingCurrencies_ProducesNoUsableRates()
    {
        var client = new RatesClientMock { Behavior = (d, _) => Task.FromResult(new RatesResponse(RateStatus.Ready, d, new(d, []))) };
        using var vm = Create(client); await vm.RefreshAsync();
        Assert.IsFalse(vm.HasRates);
    }
    [TestMethod]
    public async Task Searching_ShowsProgress()
    {
        var client = new RatesClientMock { Behavior = (d, _) => Task.FromResult(new RatesResponse(RateStatus.Searching, d, CheckedDate: new(2001, 2, 3))) };
        var vm = Create(client); var load = vm.RefreshAsync();
        var message = vm.Message; vm.Dispose(); await load;
        StringAssert.Contains(message, "03.02.2001");
    }
}
