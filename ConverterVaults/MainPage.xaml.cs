using ConverterVaults.Core;

namespace ConverterVaults;

public partial class MainPage : ContentPage
{
    private readonly ConverterViewModel viewModel;
    private bool initialized;
    public MainPage(ConverterViewModel viewModel)
    {
        InitializeComponent();
        this.viewModel = viewModel;
        BindingContext = viewModel;
    }
    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (initialized) return;
        initialized = true;
        await viewModel.RefreshAsync();
    }
    private async void OnSourceClicked(object? sender, EventArgs e)
    {
        try { await Launcher.Default.OpenAsync("https://www.cbr-xml-daily.ru/"); }
        catch { await DisplayAlertAsync("Источник", "https://www.cbr-xml-daily.ru/", "ОК"); }
    }
}
