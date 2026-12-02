using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Android.Views.InputMethods;
using Avalonia.Android;
using Amber.App.Services;
using Amber.Core.Localization;

namespace Amber.Android;

[Activity(
    Label = "Jay",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@drawable/jay",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTop,
    WindowSoftInputMode = SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public sealed class MainActivity : AvaloniaMainActivity
{
    internal const string MultiplayerAction = "nz.work.minecraft.jay.MULTIPLAYER";
    private const int InstallPermissionRequest = 3821;
    private TaskCompletionSource<bool>? _installPermission;

    private GameConnection? _gameConnection;

    private sealed class GameConnection(Type serviceType) : Java.Lang.Object, IServiceConnection
    {
        public Type ServiceType { get; } = serviceType;
        public void OnServiceConnected(ComponentName? name, IBinder? service) { }
        public void OnServiceDisconnected(ComponentName? name) { }
    }

    private static bool HasRoomSkinClass(Stream agent)
    {
        using var archive = new System.IO.Compression.ZipArchive(agent);
        return archive.GetEntry("jay/skin/RoomSkinAgent.class") is not null;
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        if (Intent?.GetBooleanExtra(GameActivity.TouchSettingsSelfTestExtra, false) == true)
        {
            // Exercise the resource from the installed, linked APK in the emulator smoke test.
            using var agent = typeof(Amber.Core.Launch.GameLauncher).Assembly.GetManifestResourceStream("Amber.Core.RoomSkinAgent");
            if (agent is null || !HasRoomSkinClass(agent))
            {
                global::Android.Util.Log.Error("JayPackageCheck", "Missing room skin agent");
                Finish();
                return;
            }
            var selfTest = new Intent(this, typeof(GameActivity));
            selfTest.PutExtra(GameActivity.TouchSettingsSelfTestExtra, true);
            selfTest.PutExtra(GameActivity.PseudoLocalizationSelfTestExtra,
                Intent.GetBooleanExtra(GameActivity.PseudoLocalizationSelfTestExtra, false));
            StartActivity(selfTest);
            Finish();
            return;
        }
        // Avalonia coordinates predictive Back through AndroidX and exposes the result here.
        // Registering a second platform callback races that dispatcher and can background the
        // Activity before the launcher has a chance to close its current page.
        BackRequested += OnLauncherBackRequested;
    }

    protected override void OnResume()
    {
        base.OnResume();
        Amber.App.App.MobileTextInputFocusChanged = SetLauncherKeyboardVisible;
        LauncherUpdate.AndroidInstall = InstallUpdate;
        UpdateGameNavigation();
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        Intent = intent;
        UpdateGameNavigation();
    }

    private void UpdateGameNavigation()
    {
        var game = FindGameTask(this);
        var serviceType = game?.TaskInfo?.TopActivity?.ClassName switch
        {
            null => null,
            "nz.work.minecraft.jay.JaySdlActivity" => typeof(SdlGameSessionService),
            _ => typeof(GameSessionService)
        };
        if (_gameConnection?.ServiceType != serviceType) ReleaseGameConnection();
        if (serviceType is not null && _gameConnection is null)
        {
            // The visible launcher lends its process priority to the running world. Otherwise
            // Android's cached-app freezer can suspend the integrated server during room setup.
            var connection = new GameConnection(serviceType);
            if (BindService(new Intent(this, serviceType), connection, Bind.AutoCreate))
                _gameConnection = connection;
            else
            {
                UnbindService(connection);
                connection.Dispose();
            }
        }

        if (Avalonia.Application.Current?.ApplicationLifetime is not
            Avalonia.Controls.ApplicationLifetimes.ISingleViewApplicationLifetime
            { MainView: Amber.App.Views.MobileLauncherView launcher }) return;
        var openMultiplayer = Intent?.Action == MultiplayerAction;
        if (openMultiplayer) Intent!.SetAction(null);
        launcher.UpdateGameNavigation(game is null ? null : ResumeGame, openMultiplayer);
    }

    internal static ActivityManager.AppTask? FindGameTask(Context context)
    {
        var manager = (ActivityManager?)context.GetSystemService(ActivityService);
        return manager?.AppTasks?.FirstOrDefault(task =>
            task.TaskInfo?.TopActivity?.ClassName is { } name &&
            (name.EndsWith(".GameActivity", StringComparison.Ordinal) ||
             name.EndsWith(".JaySdlActivity", StringComparison.Ordinal)));
    }

    private void ResumeGame()
    {
        var game = FindGameTask(this);
        if (game is not null)
        {
            try { game.MoveToFront(); return; }
            catch (Java.Lang.IllegalArgumentException) { } // Task finished between lookup and tap.
        }
        UpdateGameNavigation();
    }

    protected override void OnPause()
    {
        LauncherUpdate.AndroidInstall = null;
        Amber.App.App.MobileTextInputFocusChanged = null;
        base.OnPause();
    }

    protected override void OnStop()
    {
        ReleaseGameConnection();
        base.OnStop();
    }

    private void ReleaseGameConnection()
    {
        if (_gameConnection is not { } connection) return;
        _gameConnection = null;
        UnbindService(connection);
        connection.Dispose();
    }

    private static void OnLauncherBackRequested(object? sender, AndroidBackRequestedEventArgs e)
    {
        if (Amber.App.App.MobileBackRequested?.Invoke() == true)
        {
            e.Handled = true;
            return;
        }

        // Avalonia's AndroidX fallback re-enters its own OnBackPressed override on API 33+ and
        // can leave the root page visible. At the launcher root, explicitly perform Android's
        // expected task-to-background action and consume this invocation once.
        if (sender is MainActivity activity)
        {
            activity.MoveTaskToBack(true);
            e.Handled = true;
        }
    }

    protected override void OnDestroy()
    {
        _installPermission?.TrySetCanceled();
        BackRequested -= OnLauncherBackRequested;
        base.OnDestroy();
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == InstallPermissionRequest)
            _installPermission?.TrySetResult(PackageManager!.CanRequestPackageInstalls());
    }

    private async Task InstallUpdate(string path, int? previewBuild, CancellationToken ct)
    {
        if (FindGameTask(this) is not null)
            throw new InvalidOperationException(L.T("tools.update.finish_game"));
        var pm = PackageManager!;
        // Check the installed identity before opening the installer. Android enforces the
        // signing relationship and downgrade policy again when the user confirms.
#pragma warning disable CS0618, CA1422
        var candidate = pm.GetPackageArchiveInfo(path, PackageInfoFlags.Signatures);
        var current = pm.GetPackageInfo(PackageName!, PackageInfoFlags.Signatures);
        var signers = current?.Signatures;
        var candidateCode = OperatingSystem.IsAndroidVersionAtLeast(28) ? candidate?.LongVersionCode : candidate?.VersionCode;
        if (candidate?.PackageName != PackageName || signers is not { Count: > 0 }
            || candidate?.Signatures is not { Count: > 0 } offered
            || !signers.Select(s => s.ToCharsString()).Order().SequenceEqual(offered.Select(s => s.ToCharsString()).Order())
            || (previewBuild.HasValue && candidateCode != previewBuild)
            || candidateCode <= (OperatingSystem.IsAndroidVersionAtLeast(28) ? current!.LongVersionCode : current!.VersionCode))
            throw new InvalidDataException(L.T("tools.update.identity"));
#pragma warning restore CS0618, CA1422
        if (!pm.CanRequestPackageInstalls())
        {
            _installPermission = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                StartActivityForResult(new Intent(global::Android.Provider.Settings.ActionManageUnknownAppSources,
                    global::Android.Net.Uri.Parse("package:" + PackageName)), InstallPermissionRequest);
                if (!await _installPermission.Task.WaitAsync(ct))
                    throw new InvalidOperationException(L.T("tools.update.permission"));
            }
            finally { _installPermission = null; }
        }
        ct.ThrowIfCancellationRequested();
        if (IsFinishing || IsDestroyed)
        {
            throw new InvalidOperationException(L.T("tools.update.foreground"));
        }
        var uri = AndroidX.Core.Content.FileProvider.GetUriForFile(this, PackageName + ".updates", new Java.IO.File(path));
        var intent = new Intent(Intent.ActionView);
        intent.SetDataAndType(uri, "application/vnd.android.package-archive");
        intent.AddFlags(ActivityFlags.GrantReadUriPermission);
        StartActivity(intent);
    }

    private void SetLauncherKeyboardVisible(bool visible)
    {
        var target = CurrentFocus ?? Window?.DecorView;
        if (target is null) return;

        target.PostDelayed(() =>
        {
            if (IsFinishing || IsDestroyed) return;
            var input = (InputMethodManager?)GetSystemService(Context.InputMethodService);
            if (visible)
            {
                // Avalonia's text client already has the caret and composition state. Restarting
                // the native connection makes Android notice it even on tablets/emulators that
                // advertise a hardware keyboard, then Forced honours the explicit screen tap.
                target.RequestFocus();
                input?.RestartInput(target);
                input?.ShowSoftInput(target, ShowFlags.Forced);
            }
            else
            {
                input?.HideSoftInputFromWindow(target.WindowToken, HideSoftInputFlags.None);
            }
        }, 100);
    }
}
