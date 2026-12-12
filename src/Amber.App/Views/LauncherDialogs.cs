using Amber.App.Services;
using Amber.App.ViewModels;
using Amber.Core.Activity;
using Amber.Core.Localization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;

namespace Amber.App.Views;

internal static class LauncherDialogs
{
    public static void Attach(Window owner, LauncherService service)
    {
        service.SelectManualPackFile = (file, mismatch, ct) =>
            Dispatcher.UIThread.InvokeAsync(() => ManualPackPicker.ShowAsync(owner, file, mismatch, ct));
        if (!OperatingSystem.IsMacOS()) return;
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

    internal static Window Dialog(Window owner, string title) => new()
    {
        Title = title, Width = Math.Min(500, Math.Max(300, owner.Bounds.Width - 24)),
        SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
        ShowInTaskbar = false
    };

}
