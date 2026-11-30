using Amber.App.ViewModels;
using Amber.Core.Localization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace Amber.App.Views;

public partial class AccountsPage : UserControl
{
    /// <summary>主题包可以重新排这一页的区块（docs/themes.md 的“页面布局”）。</summary>
    internal Amber.App.Services.ThemeLayoutHost ThemeLayout { get; }

    public AccountsPage()
    {
        InitializeComponent();
        ThemeLayout = Amber.App.Services.ThemeLayoutHost.Attach(this, "me");
    }

    private async void ImportSkin_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not AccountsViewModel { Current: { CanUploadSkin: true } item } vm
            || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        var slim = item.IsMicrosoft && SlimSkin.IsChecked == true;
        ImportSkin.IsEnabled = false;
        try
        {
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = L.F("accounts.skin.pick", item.Name),
                FileTypeFilter = [new FilePickerFileType("PNG") { Patterns = ["*.png"], MimeTypes = ["image/png"], AppleUniformTypeIdentifiers = ["public.png"] }],
            });
            if (files.Count == 0) return;
            using var file = files[0];
            await using var stream = await file.OpenReadAsync();
            await vm.UploadSkinAsync(item, stream, slim);
        }
        catch (Exception error)
        {
            vm.SetStatus(StatusMessage.Error("accounts.skin.failed", error.Message));
        }
        finally { ImportSkin.IsEnabled = true; }
    }
}
