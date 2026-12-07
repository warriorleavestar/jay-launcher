using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;

namespace Amber.App.Views;

public sealed partial class MobileLauncherView : UserControl
{
    private const double CompactBelow = 720;
    private readonly Grid _shellGrid;
    private readonly ContentControl _pageHost;
    private readonly Button _resumeGameButton;
    private Action? _resumeGame;

    public MobileLauncherView()
    {
        AvaloniaXamlLoader.Load(this);
        _pageHost = this.FindControl<ContentControl>("PageHost")
            ?? throw new InvalidOperationException("Mobile page host is missing.");
        _shellGrid = this.FindControl<Grid>("ShellGrid")
            ?? throw new InvalidOperationException("Mobile launcher shell grid is missing.");
        _resumeGameButton = this.FindControl<Button>("ResumeGameButton")
            ?? throw new InvalidOperationException("Mobile return-to-game button is missing.");
        // The Android single-view root lives for the process lifetime. Register immediately:
        // Avalonia.Android can install the root without raising the desktop-style visual-tree
        // attach event, which would otherwise leave native Back with no launcher callback.
        App.MobileBackRequested = HandleMobileBack;
        AddHandler(GotFocusEvent, OnElementGotFocus, RoutingStrategies.Bubble, handledEventsToo: true);
        SizeChanged += (_, e) => ApplyResponsiveShell(e.NewSize.Width, e.NewSize.Height);
        AttachedToVisualTree += (_, _) => ApplyResponsiveShell(Bounds.Width, Bounds.Height);
    }

    private bool _openMultiplayerWhenReady;

    internal void OpenLibrary(Func<Task<ViewModels.MainViewModel>> load)
    {
        OpeningLibrary.IsVisible = true;
        RetryOpening.Click += Retry;
        _ = OpenAsync();

        async Task OpenAsync()
        {
            RetryOpening.IsVisible = OpeningError.IsVisible = false;
            OpeningProgress.IsVisible = true;
            try
            {
                DataContext = await load();
                OpeningLibrary.IsVisible = false;
                RetryOpening.Click -= Retry;
                if (_openMultiplayerWhenReady) UpdateGameNavigation(_resumeGame, true);
            }
            catch (Exception ex)
            {
                Amber.Core.Diagnostics.ExitTrail.Exception("Open Android library", ex);
                OpeningProgress.IsVisible = false;
                OpeningError.Text = ex.Message;
                RetryOpening.IsVisible = OpeningError.IsVisible = true;
            }
        }

        void Retry(object? sender, RoutedEventArgs e) => _ = OpenAsync();
    }

    public void UpdateGameNavigation(Action? resumeGame, bool openMultiplayer)
    {
        _openMultiplayerWhenReady = DataContext is null && (openMultiplayer || _openMultiplayerWhenReady);
        _resumeGame = resumeGame;
        _resumeGameButton.IsVisible = resumeGame is not null;
        if (openMultiplayer && DataContext is ViewModels.MainViewModel main)
        {
            if (main.CurrentPage is not ViewModels.MultiplayerViewModel) main.Shell.Navigate("play");
            if (main.Multiplayer.IsIdle) main.Multiplayer.ScanCommand.Execute(null);
        }
    }

    private ViewModels.MainViewModel? _main;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_main is not null) _main.Shell.FieldRequested -= RevealField;
        _main = DataContext as ViewModels.MainViewModel;
        if (_main is not null) _main.Shell.FieldRequested += RevealField;
    }

    private void RevealField(string? field)
    {
        if (string.IsNullOrEmpty(field)) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_main?.Shell.Router.Current.Fragment != field) return;
            _pageHost.UpdateLayout();
            var target = _pageHost.GetVisualDescendants().OfType<Control>()
                .FirstOrDefault(c => c.Name == field || c.Name == field + "Box");
            // A card can be taller than the screen. Reveal its top, where the form starts.
            target?.BringIntoView(new Rect(0, 0, 1, 1));
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void OnResumeGame(object? sender, RoutedEventArgs e) => _resumeGame?.Invoke();

    private void ApplyResponsiveShell(double width, double height)
    {
        if (width <= 0 || height <= 0) return;
        var compact = width < CompactBelow || height > width;
        Classes.Set("compact", compact);
        _shellGrid.ColumnDefinitions = new ColumnDefinitions(compact ? "76,*" : "220,*");
    }

    private static void OnElementGotFocus(object? sender, RoutedEventArgs e)
    {
        var textInput = e.Source is TextBox
            || e.Source is Visual visual && visual.FindAncestorOfType<TextBox>() is not null;
        App.MobileTextInputFocusChanged?.Invoke(textInput);
    }

    private bool HandleMobileBack()
    {
        if (DataContext is not ViewModels.MainViewModel main) return false;
        if (main.Activity.HasUpdatePrompt) return true;
        if (main.Activity.IsOpen)
        {
            main.Activity.Close();
            return true;
        }
        if (main.Help.IsOpen)
        {
            main.Help.Close();
            return true;
        }
        if (main.Palette.IsOpen)
        {
            main.Palette.Close();
            return true;
        }
        // Normal navigation to the new-instance panel adds library/new to history, so pop it.
        // CloseAfterStart navigates to library and would append a new root entry; using it first
        // creates a root -> new -> root cycle where repeated Android Back reopens the panel.
        // Keep the close action only as a fallback for legacy/directly assigned page state.
        if (main.CurrentPage is ViewModels.DownloadViewModel { IsBusy: false } download)
        {
            if (main.Shell.Router.CanGoBack) return main.Shell.Router.Back();
            download.CloseAfterStart?.Invoke();
            return true;
        }
        return main.Shell.Router.Back();
    }
}
