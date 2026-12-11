using Amber.App.Services;
using Amber.App.ViewModels;
using Amber.Core.Activity;
using Amber.Core.Content;
using Amber.Core.Localization;
using Amber.Core.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace Amber.App.Views;

internal static class MacLauncherDialogs
{
    public static void Attach(Window owner, LauncherService service)
    {
        service.SelectManualPackFile = (file, mismatch, ct) =>
            Dispatcher.UIThread.InvokeAsync(() => PickAsync(owner, file, mismatch, ct));
        service.Requests.Posted += OnPosted;
        owner.Closed += (_, _) => service.Requests.Posted -= OnPosted;

        void OnPosted(RequestHandle request)
        {
            if (request.Spec.Kind != UpdateNotifier.RequestKind) return;
            Dispatcher.UIThread.Post(async () =>
            {
                if (request.IsResolved || !owner.IsVisible) return;
                var dialog = Dialog(owner, request.Spec.Title);
                ThemeService.LockToDefault(dialog);
                dialog.Content = new ContentControl { Content = new RequestItem(service.Requests, request), Margin = new Thickness(16) };
                void Resolved(RequestHandle handle)
                {
                    if (handle == request) Dispatcher.UIThread.Post(() => { if (dialog.IsVisible) dialog.Close(); });
                }
                service.Requests.Resolved += Resolved;
                dialog.Closing += (_, e) =>
                {
                    if (request.IsResolved || e.CloseReason != WindowCloseReason.WindowClosing) return;
                    if (request.Spec.Choices.Any(c => c.Id == "later"))
                        service.Requests.Resolve(request, "later", RequestSource.Popup);
                    else e.Cancel = true;
                };
                try { await dialog.ShowDialog(owner); }
                finally { service.Requests.Resolved -= Resolved; }
            });
        }
    }

    private static Window Dialog(Window owner, string title) => new()
    {
        Title = title, Width = Math.Min(500, Math.Max(300, owner.Bounds.Width - 24)),
        SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
        ShowInTaskbar = false
    };

    private static async Task<string?> PickAsync(Window owner, ContentFile file, bool mismatch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var title = L.T("content.curseforge.select_local");
        var dialog = Dialog(owner, title);
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = L.F(mismatch
            ? "content.curseforge.local_mismatch" : "content.curseforge.local_hint", file.FileName) };
        var open = new Button { Content = L.T("content.curseforge.open_manual") };
        var choose = new Button { Content = title };
        var cancel = new Button { Content = L.T("common.cancel") };
        open.IsEnabled = WebLinks.TryGetHttpUrl(file.ManualDownloadPage, out var page);
        open.Click += (_, _) =>
        {
            if (page is not null && ShellOpen.TryOpen(page.AbsoluteUri, createFolder: false) is { } error)
                hint.Text = ErrorText.Describe(error);
        };
        choose.Click += async (_, _) =>
        {
            choose.IsEnabled = false;
            try
            {
                var storage = dialog.StorageProvider;
                var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = title, AllowMultiple = false,
                    SuggestedStartLocation = await storage.TryGetWellKnownFolderAsync(WellKnownFolder.Downloads)
                });
                using var selected = files.FirstOrDefault();
                if (selected?.TryGetLocalPath() is { } path && dialog.IsVisible) dialog.Close(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                hint.Text = ErrorText.Describe(error);
            }
            finally { choose.IsEnabled = true; }
        };
        cancel.Click += (_, _) => dialog.Close();
        dialog.Content = new StackPanel { Margin = new Thickness(18), Spacing = 10, Children =
            { hint, new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { open, choose, cancel } } } };
        using var registration = ct.Register(() => Dispatcher.UIThread.Post(() => { if (dialog.IsVisible) dialog.Close(); }));
        return await dialog.ShowDialog<string?>(owner);
    }
}
