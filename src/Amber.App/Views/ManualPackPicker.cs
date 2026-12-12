using Amber.App.Services;
using Amber.App.ViewModels;
using Amber.Core.Content;
using Amber.Core.Localization;
using Amber.Core.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace Amber.App.Views;

internal static class ManualPackPicker
{
    internal static async Task<PackSelection?> ShowAsync(Window owner, ContentFile file, bool mismatch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var dialog = LauncherDialogs.Dialog(owner, L.T("content.curseforge.select_local"));
        ThemeService.LockToDefault(dialog);
        dialog.Content = Controls(dialog, file, mismatch, selection =>
        {
            if (dialog.IsVisible) dialog.Close(selection);
            else selection?.Dispose();
        });
        using var registration = ct.Register(() => Dispatcher.UIThread.Post(() => { if (dialog.IsVisible) dialog.Close(); }));
        return await dialog.ShowDialog<PackSelection?>(owner);
    }

    internal static Control Controls(TopLevel owner, ContentFile file, bool mismatch, Action<PackSelection?> finish)
    {
        var title = L.T("content.curseforge.select_local");
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = L.F(mismatch
            ? "content.curseforge.local_mismatch" : "content.curseforge.local_hint", file.FileName) };
        var open = new Button { Content = L.T("content.curseforge.open_manual") };
        var choose = new Button { Content = title };
        var cancel = new Button { Content = L.T("common.cancel") };
        open.IsEnabled = WebLinks.TryGetHttpUrl(file.ManualDownloadPage, out var page);
        open.Click += async (_, _) =>
        {
            if (page is null) return;
            try
            {
                if (!await owner.Launcher.LaunchUriAsync(page)) hint.Text = page.AbsoluteUri;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
            {
                hint.Text = ErrorText.Describe(error) + Environment.NewLine + page.AbsoluteUri;
            }
        };
        choose.Click += async (_, _) =>
        {
            choose.IsEnabled = false;
            try
            {
                var storage = owner.StorageProvider;
                var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = title, AllowMultiple = false,
                    SuggestedStartLocation = owner is Window
                        ? await storage.TryGetWellKnownFolderAsync(WellKnownFolder.Downloads) : null
                });
                if (files.FirstOrDefault() is { } selected) finish(new PackSelection(selected));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
            {
                hint.Text = ErrorText.Describe(error);
            }
            finally { choose.IsEnabled = true; }
        };
        cancel.Click += (_, _) => finish(null);
        return new StackPanel { Margin = new Thickness(18), Spacing = 10, Children =
            { hint, new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { cancel, open, choose } } } };
    }
}
