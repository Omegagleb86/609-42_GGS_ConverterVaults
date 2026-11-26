using ConverterVaults.Core;

namespace ConverterVaults;

public partial class App : Application
{
    private readonly MainPage page;
    private readonly ConverterViewModel viewModel;
    public App(MainPage page, ConverterViewModel viewModel)
    {
        InitializeComponent();
        this.page = page;
        this.viewModel = viewModel;
    }
    protected override Window CreateWindow(IActivationState? activationState)
    {
        var window = new Window(page) { Title = "Конвертер валют", Width = 860, Height = 640, MinimumWidth = 620, MinimumHeight = 540 };
        window.Destroying += (_, _) => viewModel.Dispose();
        return window;
    }
}
