using Amber.App.Localization;
using System.Collections.ObjectModel;
using System.Diagnostics;
using Amber.App.Services;
using Amber.Core.Auth;
using Amber.Core.Content;
using Amber.Core.Game;
using Amber.Core.Install;
using Amber.Core.Launch;
using Amber.Core.Localization;
using Avalonia.Controls.Notifications;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Amber.App.ViewModels;

public sealed partial class ModItem(LocalMod mod) : LocalizedObservable
{
    public LocalMod Mod { get; private set; } = mod;
    public string Name => Mod.Name;
    public string Meta => string.Join(" · ", new[] { Mod.Version, Mod.Authors, Mod.FileName }.Where(s => !string.IsNullOrWhiteSpace(s)));
    public string? Description => Mod.Description;

    [ObservableProperty]
    public partial bool Enabled { get; set; } = mod.Enabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdate))]
    public partial ModUpdate? Update { get; set; }

    public bool HasUpdate => Update is not null;
    public string UpdateText => Update is null ? "" : L.F("instance.mods.update_available", Update.Latest.FileName);

    [ObservableProperty]
    public partial Bitmap? Icon { get; set; }

    /// <summary>和实例的匹配情况（加载器、游戏版本、前置）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CompatText), nameof(HasCompatProblem), nameof(CanFindMatching))]
    public partial CompatResult? Compat { get; set; }

    public ModRequirements? Requirements => Mod.Requirements;
    public string CompatText => Compat is null || Compat.Level == CompatLevel.Ok && Compat.Text == CompatResult.MatchText ? "" : Compat.Text;
    public bool HasCompatProblem => Compat?.IsProblem == true;

    /// <summary>启用状态改了，实例页要重新检查前置。</summary>
    public Action? EnabledChanged { get; set; }
    public bool CanFindMatching => Compat?.Level is CompatLevel.WrongLoader or CompatLevel.WrongVersion;

    partial void OnEnabledChanged(bool value)
    {
        if (value == Mod.Enabled) return;
        try
        {
            var path = ModManager.SetEnabled(Mod, value);
            Mod = Mod with { Path = path, FileName = Path.GetFileName(path), Enabled = value };
            OnPropertyChanged(nameof(Meta));
            OnPropertyChanged(nameof(FileName));
            OnPropertyChanged(nameof(ToggleLabel));
            EnabledChanged?.Invoke();
        }
        catch (IOException)
        {
            // 游戏运行时文件被占用，改不了就恢复勾选状态。
            Dispatcher.UIThread.Post(() => Enabled = Mod.Enabled);
        }
    }

    partial void OnUpdateChanged(ModUpdate? value)
    {
        OnPropertyChanged(nameof(UpdateText));
        OnPropertyChanged(nameof(UpdateShort));
    }

    /// <summary>Ticked for bulk actions (official design §6.5). Not the same as enabled.</summary>
    [ObservableProperty]
    public partial bool Selected { get; set; }

    public string Version => Mod.Version ?? "";
    public string ToggleLabel => L.T(Enabled ? "instance.mods.disable" : "instance.mods.enable");
    public string FileName => Mod.FileName;
    public string? Authors => Mod.Authors;
    public string AuthorsText => string.IsNullOrWhiteSpace(Mod.Authors) ? "" : L.F("instance.mods.by", Mod.Authors);
    /// <summary>Short compatibility mark for the table: ✓, or ⚠ with the problem.</summary>
    public string CompatShort => Compat is null ? "" : Compat.IsProblem ? "⚠" : "✓";
    public string UpdateShort => Update is null ? "" : "↑";
    public ModFacts Facts => new(Name, Mod.FileName, Mod.ModId, Mod.Authors, Enabled, HasUpdate, HasCompatProblem);

    partial void OnCompatChanged(CompatResult? value) => OnPropertyChanged(nameof(CompatShort));
}

public sealed record WorldItem(WorldInfo World) : LocalizedRecord
{
    public string Name => World.Name;
    public string Meta => $"{World.GameMode} · {World.Version ?? L.T("instance.worlds.unknown_version")} · {World.LastPlayed?.LocalDateTime:yyyy-MM-dd HH:mm} · {World.FolderName}";
}

public sealed partial class DatapackItem(LocalDatapack pack, string worldPath, Action<string> report) : LocalizedObservable
{
    private bool _savedEnabled = pack.Enabled;

    public LocalDatapack Pack { get; } = pack;
    public string Name => Pack.FileName;
    public string Meta => (Pack.IsFolder ? L.T("common.folder") : L.T("common.archive")) + (string.IsNullOrWhiteSpace(Pack.Description) ? "" : " · " + Pack.Description.ReplaceLineEndings(" "));

    [ObservableProperty]
    public partial bool Enabled { get; set; } = pack.Enabled;

    partial void OnEnabledChanged(bool value)
    {
        if (value == _savedEnabled) return;
        try
        {
            DatapackManager.SetEnabled(worldPath, Pack.FileName, value);
            _savedEnabled = value;
            report(L.F("instance.datapacks.toggled", value ? L.T("common.enabled") : L.T("common.disabled"), Pack.FileName));
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            report(L.F("instance.status.change_failed", e.Message));
            // 恢复勾选只更新界面，不再次写入刚刚被拒绝的 NBT。
            Dispatcher.UIThread.Post(() => Enabled = _savedEnabled);
        }
    }
}

public sealed partial class ScreenshotItem(string path) : ObservableObject
{
    public string Path { get; } = path;
    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);

    [ObservableProperty]
    public partial Bitmap? Thumbnail { get; set; }
}

public sealed partial class ServerItem(ServerEntry entry) : LocalizedObservable
{
    public ServerEntry Entry { get; } = entry;
    public string Name => Entry.Name;
    public string Address => Entry.Address;

    private string? _statusText;
    public string StatusText
    {
        get => _statusText ?? L.T("instance.servers.querying");
        set => SetProperty(ref _statusText, value);
    }
}

public sealed partial class ExportOption(string name, bool include) : ObservableObject
{
    public string Name { get; } = name;

    [ObservableProperty]
    public partial bool Include { get; set; } = include;
}

public sealed record JavaChoice(string LabelValue, string? Path) : LocalizedRecord
{
    public string Label => Path is null ? L.T("instance.settings.inherit") : LabelValue;
}

/// <summary>实例页：一个版本自己的设置、模组、世界、截图、资源包、光影、服务器和导出。</summary>
public sealed partial class InstanceViewModel : PageViewModel, ISnapshotDemo
{
    private readonly LauncherService _service;
    private readonly HashSet<int> _loadedTabs = [];
    private CancellationTokenSource? _workCts;
    private CancellationTokenSource? _serverQueriesCts;

    public override string Title => L.T("instance.title");
    public override string Icon => "M4 4h16v5H4zM4 11h16v4H4zM4 17h16v3H4z";

    public ObservableCollection<string> Instances { get; } = [];

    [ObservableProperty]
    public partial string? SelectedId { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasInstance), nameof(SupportsQuickPlay), nameof(IsSharedDir), nameof(IsVanilla))]
    public partial GameInstance? Current { get; set; }

    /// <summary>版本隔离关闭：模组、资源包、光影都在 .minecraft 下，所有实例共用（改版规格 2.3）。</summary>
    public bool IsSharedDir => Current is { } c && _service.UsesSharedDir(c.Id);

    /// <summary>共享目录提示上的【去开启】：切到设置 Tab。</summary>
    [RelayCommand]
    private void GoToIsolationSetting() => TabIndex = (int)InstanceTab.Settings;

    public bool HasInstance => Current is not null;

    [ObservableProperty]
    public partial string InfoText { get; set; } = "";

    [ObservableProperty]
    public partial int TabIndex { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial double Progress { get; set; }

    /// <summary>The progress line of the work in hand: percent, speed, time left.</summary>
    public WorkProgress Work { get; } = new();

    partial void OnProgressChanged(double value) => Work.Report(value);

    partial void OnIsBusyChanged(bool value) => Work.Reset();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasManualDownload))]
    public partial string? ManualDownloadUrl { get; set; }

    public bool HasManualDownload => !string.IsNullOrWhiteSpace(ManualDownloadUrl);

    public InstanceViewModel(LauncherService service)
    {
        _service = service;
        HookMods();
        // PageViewModel 只有进入回调；离开时通过已有属性通知撤销服务器查询。
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(IsCurrent) || IsCurrent) return;
            CancelServerQueries();
            _loadedTabs.Remove((int)InstanceTab.Servers);
        };
        service.InstalledVersionsChanged += () => Dispatcher.UIThread.Post(RefreshInstances);
        // 别处（启动页、后台装完的安装）换了当前实例：这一页正在用、或者正在做事（导出、导入世界、改设置）时不跟着换，
        // 免得操作落到别的实例上；下次打开这一页再跟上。
        service.CurrentInstanceChanged += () => Dispatcher.UIThread.Post(() =>
        {
            if (_active && !IsCurrent && !IsBusy && _service.CurrentInstance is { } id && Instances.Contains(id)) SelectedId = id;
        });
        service.InstanceStateChanged += id => Dispatcher.UIThread.Post(() =>
        {
            if (Current?.Id == id) UpdateInfoText();
        });
        service.ContentChanged += () => Dispatcher.UIThread.Post(() => { _loadedTabs.Clear(); LoadTab(TabIndex); });
    }

    private bool _active;

    protected override void OnFirstActivated()
    {
        _active = true;
        RefreshInstances();
    }

    private void RefreshInstances()
    {
        if (!_active) return;
        // 列表变了（比如后台装完一个新实例）：正在看、正在做事时留在原来的实例上。
        var keep = IsCurrent || IsBusy ? SelectedId : null;
        Instances.Clear();
        foreach (var v in _service.InstalledVersions()) Instances.Add(v);
        var next = keep is not null && Instances.Contains(keep) ? keep : _service.CurrentOr(Instances, Instances.FirstOrDefault());
        if (next is not null && next == SelectedId && Current is null)
            LoadSelectedInstance(next);
        else
            SelectedId = next;
    }

    protected override void OnBecameCurrent()
    {
        // 回到这一页：跟上别处换的当前实例。
        if (_active && !IsBusy && _service.CurrentInstance is { } id && Instances.Contains(id) && id != SelectedId) SelectedId = id;
        if (TabIndex == (int)InstanceTab.Servers) LoadTab((int)InstanceTab.Servers);
    }

    partial void OnCurrentChanged(GameInstance? value)
    {
        LoadBisect();
        CancelServerQueries();
        _loadedTabs.Remove((int)InstanceTab.Servers);
    }

    /// <summary>每个实例上次打开的 Tab（只在这次运行里记着）。</summary>
    private readonly Dictionary<string, int> _lastTab = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>An instance not opened before in this run starts on the overview (official design §6.4).</summary>
    internal static InstanceTab DefaultTab(GameInstance instance) => InstanceTab.Overview;

    partial void OnSelectedIdChanged(string? oldValue, string? newValue)
    {
        if (oldValue is not null && Current?.Id == oldValue) _lastTab[oldValue] = TabIndex;
        LoadSelectedInstance(newValue);
    }

    private void LoadSelectedInstance(string? value)
    {
        _service.SetCurrentInstance(value);
        _loadedTabs.Clear();
        Current = null;
        InfoText = "";
        if (value is null) return;
        try
        {
            Current = _service.GetInstance(value);
            UpdateInfoText();
            var tab = _lastTab.TryGetValue(value, out var last) ? last : (int)DefaultTab(Current);
            if (TabIndex != tab) TabIndex = tab; // OnTabIndexChanged 会加载这个 Tab
            LoadTab(TabIndex);
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException or InvalidDataException)
        {
            InfoText = L.F("home.version.read_failed", e.Message);
        }
    }

    partial void OnTabIndexChanged(int value)
    {
        if (value != (int)InstanceTab.Servers)
        {
            CancelServerQueries();
            _loadedTabs.Remove((int)InstanceTab.Servers);
        }
        // Logs: read the run list again each time (a run may have started or ended meanwhile).
        if (value == (int)InstanceTab.Logs) _loadedTabs.Remove(value);
        LoadTab(value);
        UpdateLiveTimer();
    }

    private void LoadTab(int tab)
    {
        if (Current is null || !_loadedTabs.Add(tab)) return;
        if (tab == (int)InstanceTab.Mods && !IsVanilla) Services.TutorialService.Request(Amber.Core.Tutorial.Tips.ModsToggle);
        switch ((InstanceTab)tab)
        {
            case InstanceTab.Overview: LoadOverview(); break;
            case InstanceTab.Settings: LoadSettings(); break;
            case InstanceTab.Mods: LoadMods(); break;
            case InstanceTab.Worlds: LoadWorlds(); break;
            case InstanceTab.Screenshots: LoadScreenshots(); break;
            case InstanceTab.ResourcePacks: LoadResourcePacks(); break;
            case InstanceTab.ShaderPacks: LoadShaderPacks(); UpdateShaderState(); break;
            case InstanceTab.Servers: LoadServers(); break;
            case InstanceTab.Logs: LoadLogs(); break;
        }
    }

    private void OpenPath(string path)
    {
        if (ShellOpen.TryOpen(path) is { } e) SetStatus(StatusMessage.Failure("common.open_failed", e, path, ErrorText.Of(e)));
    }

    /// <summary>
    /// 删除：移进回收目录（TrashService），弹“已删除 X【撤销】”。afterRestore 在撤销恢复后调用（刷新列表）。
    /// 失败时写状态并返回 false，原文件不动。
    /// </summary>
    private bool Trash(string path, Action afterRestore, bool toast = true)
    {
        try
        {
            var entry = TrashService.MoveToTrash(path, _service.Directory.Root);
            if (toast) Toasts.Deleted(entry, restored =>
            {
                afterRestore();
                SetStatus(StatusMessage.Success("trash.restored", Path.GetFileName(restored)));
            });
            SetStatus(StatusMessage.Success("trash.deleted", entry.Name));
            return true;
        }
        catch (TrashException e)
        {
            SetStatus(StatusMessage.Failure("instance.status.delete_failed", e, Toasts.Reason(e)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            SetStatus(StatusMessage.Failure("instance.status.delete_failed", e, ErrorText.Of(e)));
        }
        return false;
    }

    [RelayCommand]
    private void OpenFolder()
    {
        if (Current is { } c) OpenPath(c.WorkDir);
    }

    [RelayCommand]
    private async Task CompleteFilesAsync()
    {
        if (Current is not { } c) return;
        // 补全全程用开始时的游戏目录：中途换了目录也只补这个实例所在的目录。
        var ctx = _service.Context;
        await RunWorkAsync(async ct =>
        {
            await ctx.Installer.CompleteAsync(c.Id, new Progress<InstallProgress>(p =>
            {
                if (p.Stage == InstallStage.Files && p.Files.TotalFiles > 0)
                {
                    Work.Bytes(p.Files.BytesDownloaded);
                    Progress = 100.0 * p.Files.CompletedFiles / p.Files.TotalFiles;
                    SetStatus(StatusMessage.Info("instance.files.progress", p.Files.CompletedFiles, p.Files.TotalFiles));
                }
            }), ct);
            await Ui.FlushAsync();
            // 补全完了，上次没装完的实例也就装完了。
            _service.MarkInstallFinished(ctx, c.Id);
            if (_service.IsCurrentDirectory(ctx)) UpdateInfoText();
            SetStatus(StatusMessage.Success("instance.files.complete_status"));
        });
    }

    /// <summary>
    /// 删除实例：弹对话框写明实例名和占用空间，确认后直接删除实例文件夹（不进回收目录，对话框里写明无法撤销，规格 3.9）。
    /// </summary>
    [RelayCommand]
    private async Task DeleteVersionAsync()
    {
        if (Current is not { } c) return;
        var dir = _service.Directory.VersionDir(c.Id);
        if (Avalonia.Application.Current?.ApplicationLifetime is not Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime { MainWindow: { } owner })
            return;
        var ok = await Views.ConfirmDialog.AskAsync(owner, L.T("instance.version.delete"),
            L.F("instance.delete.body", c.Id, L.T("instance.delete.computing")), L.T("common.confirm_delete"),
            () => Task.Run(() => L.F("instance.delete.body", c.Id, Fmt.Size(TrashService.SizeOf(dir)))));
        if (!ok) return;
        // 游戏还在用这个实例的文件：不删（删到一半会留下半个实例）。
        if (_service.IsRunningIn(_service.WorkDirFor(c.Id)) || _service.IsRunningIn(dir))
        {
            SetStatus(StatusMessage.Warning("instance.delete.running", c.Id));
            return;
        }
        try
        {
            // 整个文件夹改名进回收目录（同卷改名，有文件被占用时整体失败、原样不动），可以撤销。
            var entry = await Task.Run(() => TrashService.MoveToTrash(dir, _service.Directory.Root));
            SetStatus(StatusMessage.Success("instance.delete.done", c.Id));
            _service.NotifyInstalledChanged();
            // Baked instances: their cache files are no longer used by anything (a restore simply bakes again).
            _service.CleanBakeCacheInBackground();
            // 同名实例已经存在（比如删完又装了一个）时不恢复，免得多出一个打不开的“A (1)”；记录留着，删掉或改名新的以后还能撤销。
            Toasts.Deleted(entry, _ => _service.NotifyInstalledChanged(), keepName: true);
        }
        catch (TrashException e)
        {
            SetStatus(StatusMessage.Failure("instance.status.delete_failed", e, Toasts.Reason(e)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            SetStatus(StatusMessage.Failure("instance.status.delete_failed", e, ErrorText.Of(e)));
        }
    }

    /// <summary>离线身份的启动参数（预处理和导出脚本用），其余和正式启动一样。</summary>
    private async Task<LaunchOptions> OfflineLaunchOptionsAsync(GameInstance c, CancellationToken ct)
    {
        var settings = _service.EffectiveSettings(c.Id);
        settings.ThrowIfUnreadable(c.Id);
        var version = _service.Directory.ResolveVersion(c.Id);
        var java = !string.IsNullOrEmpty(settings.JavaPath) && File.Exists(settings.JavaPath) ? settings.JavaPath : await _service.Java.ForVersionAsync(version, ct);
        var account = _service.Accounts.Store.Selected;
        var session = account is { Kind: AccountKind.Offline } ? OfflineAccount.Create(account.Name) : OfflineAccount.Create("Player");
        return _service.BaseLaunchOptions(c.Id, java, session, []);
    }

    [ObservableProperty] public partial string ConnectorPendingText { get; set; } = "";
    [ObservableProperty] public partial bool HasConnectorPending { get; set; }

    private void RecheckConnectorPending(bool connectorInstalled)
    {
        if (Current is not { } c) return;
        if (!connectorInstalled)
        {
            // 还没装 Connector 时由“安装 Sinytra Connector”那一行提示，这里不用算。
            HasConnectorPending = false;
            ConnectorPendingText = "";
            return;
        }
        // 连续勾选时只认最后一次的结果：旧的还在算的作废，算完也不会盖掉新的。
        _pendingCheck?.Cancel();
        var cts = _pendingCheck = new CancellationTokenSource();
        var mods = Mods.Select(m => m.Mod).ToList();
        _ = UpdateAsync();

        async Task UpdateAsync()
        {
            List<LocalMod> pending;
            try
            {
                pending = await Task.Run(() => ConnectorWarmup.Pending(c.WorkDir, mods, c.Loader), cts.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or UnauthorizedAccessException)
            {
                return;
            }
            // await 之后回到界面线程。
            if (cts.IsCancellationRequested || Current != c) return;
            HasConnectorPending = pending.Count > 0;
            ConnectorPendingText = pending.Count == 0 ? "" :
                L.P("instance.connector.pending", pending.Count, pending.Count, string.Join(L.T("common.list_separator"), pending.Take(3).Select(m => m.Name)), pending.Count > 3 ? L.T("common.ellipsis") : "");
        }
    }

    private CancellationTokenSource? _pendingCheck;

    /// <summary>预先处理：启动一次游戏，等 Connector 转换完就结束，下次正式启动就快了。</summary>
    [RelayCommand]
    private async Task PrewarmConnectorAsync()
    {
        if (Current is not { } c) return;
        if (_service.IsRunningIn(c.WorkDir))
        {
            // 同一个目录同时跑两个游戏，两边的 Connector 会一起写缓存。
            SetStatus(StatusMessage.Info("instance.connector.running"));
            return;
        }
        await RunWorkAsync(async ct =>
        {
            using var running = _service.MarkRunning(c.WorkDir);
            SetStatus(StatusMessage.Info("home.status.checking_game_files"));
            await _service.Installer.CompleteAsync(c.Id, null, ct);
            SetStatus(StatusMessage.Info("instance.connector.starting"));
            var options = await OfflineLaunchOptionsAsync(c, ct);
            var result = await ConnectorWarmup.RunAsync(new GameLauncher(_service.Directory), options,
                new Progress<string>(p => Status = p), TimeSpan.FromMinutes(15), ct);
            SetStatus(result.Done ? StatusMessage.Success("instance.connector.done", result.Detail) : StatusMessage.Warning("instance.connector.incomplete", result.Detail));
        });
        RecheckCompat();
    }

    /// <summary>实验功能“烘焙”开着时显示“立即烘焙”。</summary>
    public bool BakeEnabled => _service.Settings.ExperimentalBake;

    /// <summary>立即烘焙：不启动游戏，只把模组和实例预先处理好，下次启动直接用。</summary>
    [RelayCommand]
    private async Task BakeNowAsync()
    {
        if (Current is not { } c) return;
        var ctx = _service.Context;
        await RunWorkAsync(async ct =>
        {
            SetStatus(StatusMessage.Info("home.status.checking_game_files"));
            await ctx.Installer.CompleteAsync(c.Id, null, ct);
            var settings = _service.EffectiveSettings(ctx, c.Id);
            settings.ThrowIfUnreadable(c.Id);
            var version = ctx.Directory.ResolveVersion(c.Id);
            var java = !string.IsNullOrEmpty(settings.JavaPath) && File.Exists(settings.JavaPath) ? settings.JavaPath : await ctx.Java.ForVersionAsync(version, ct);
            SetStatus(StatusMessage.Info("home.status.baking"));
            try
            {
                var (baked, reason, _) = await _service.PrepareBakeAsync(ctx, c.Id, java, new Progress<Amber.Core.Bake.BakeEvent>(e => Status = e.Message), ct, warm: true);
                SetStatus(baked is null ? StatusMessage.Warning("instance.bake.skipped", reason) : StatusMessage.Success("instance.bake.done", reason));
            }
            catch (Amber.Core.Bake.BakeException e)
            {
                // Dependency problems, an incompatible loader, a platform install that is not complete: say what, in the status line and the bake notice.
                SetStatus(StatusMessage.Warning("instance.bake.failed", e.Message));
                Toasts.BakeProblem(L.F("instance.bake.failed", e.Message));
            }
        });
    }

    public async Task ExportLaunchScriptAsync(string path)
    {
        if (Current is not { } c) return;
        await RunWorkAsync(async ct =>
        {
            // 导出时同时保存无痕配置；路径和正式启动一样经过当前系统语言的兼容处理。
            new GameLauncher(_service.Directory).WriteLaunchScript(path, await OfflineLaunchOptionsAsync(c, ct));
            SetStatus(StatusMessage.Success("instance.export.script_saved", path));
        });
    }

    private async Task RunWorkAsync(Func<CancellationToken, Task> work)
    {
        if (IsBusy) return;
        ManualDownloadUrl = null;
        IsBusy = true;
        _workCts = new CancellationTokenSource();
        try
        {
            await work(_workCts.Token);
        }
        catch (ManualDownloadRequiredException e)
        {
            ManualDownloadUrl = e.File.ManualDownloadPage;
            SetStatus(StatusMessage.Warning("core.content.curseforge.manual_download", e.File.DisplayName, ManualDownloadUrl ?? ""));
        }
        catch (OperationCanceledException) when (_workCts.IsCancellationRequested)
        {
            SetStatus(StatusMessage.Warning("common.cancelled"));
        }
        catch (OperationCanceledException)
        {
            SetStatus(StatusMessage.Error("instance.status.timeout"));
        }
        catch (Exception e)
        {
            SetStatus(StatusMessage.Failure("instance.status.failed", e, ErrorText.Of(e)));
        }
        finally
        {
            IsBusy = false;
            Progress = 0;
        }
    }

    [RelayCommand]
    private void CancelWork() => _workCts?.Cancel();

    [RelayCommand]
    private void OpenManualDownload()
    {
        try
        {
            if (!ContentViewModel.TryOpenProjectPage(ManualDownloadUrl, start => Process.Start(start)))
                SetStatus(StatusMessage.Error("tools.download.invalid_url"));
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            SetStatus(StatusMessage.Failure("content.project.open_failed", e, ErrorText.Of(e)));
        }
    }

    // ---- 设置 ----

    /// <summary>两个下拉框各用一份（共用同一个列表时选中状态会互相影响）。</summary>
    public OptionItem[] IsolateChoices { get; } = OptionItem.Keys("instance.settings.inherit", "common.on", "common.off");
    public OptionItem[] FullscreenChoices { get; } = OptionItem.Keys("instance.settings.inherit", "common.on", "common.off");
    public OptionItem[] MemoryModes { get; } = OptionItem.Keys("instance.settings.inherit", "common.automatic", "common.manual");
    public ObservableCollection<JavaChoice> JavaChoices { get; } = [];

    [ObservableProperty] public partial int IsolateIndex { get; set; }
    [ObservableProperty] public partial int MemoryModeIndex { get; set; }
    [ObservableProperty] public partial string MemoryText { get; set; } = "";
    [ObservableProperty] public partial JavaChoice? SelectedJava { get; set; }
    [ObservableProperty] public partial string JvmArgs { get; set; } = "";
    [ObservableProperty] public partial string GameArgs { get; set; } = "";
    [ObservableProperty] public partial string WidthText { get; set; } = "";
    [ObservableProperty] public partial string HeightText { get; set; } = "";
    [ObservableProperty] public partial int FullscreenIndex { get; set; }
    [ObservableProperty] public partial string PreLaunch { get; set; } = "";
    [ObservableProperty] public partial string PostExit { get; set; } = "";
    [ObservableProperty] public partial string JoinServer { get; set; } = "";

    /// <summary>正在把实例设置填进界面：这期间的改动不保存。</summary>
    private bool _loadingSettings;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasMemoryError))] public partial string? MemoryError { get; set; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasSizeError))] public partial string? SizeError { get; set; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasArgsError))] public partial string? ArgsError { get; set; }
    public bool HasMemoryError => MemoryError is not null;
    public bool HasSizeError => SizeError is not null;
    public bool HasArgsError => ArgsError is not null;

    // 即改即存（改版规格 3.10）：下拉框改了就存，文本框失焦才写回，校验通过才存。
    partial void OnIsolateIndexChanged(int value) => Edited(SettingsField.Isolate);
    partial void OnMemoryModeIndexChanged(int value) => Edited(SettingsField.MemoryMode);
    partial void OnMemoryTextChanged(string value) => Edited(SettingsField.Memory);
    partial void OnSelectedJavaChanged(JavaChoice? value)
    {
        if (!_loadingSettings && Current is not null) _javaPath = value?.Path;
        Edited(SettingsField.Java);
    }

    /// <summary>
    /// The Java path the page holds. The choices fill in only after a scan, so until then the selection doesn't show it;
    /// saves use this, not the selection, so a save during the scan keeps the path the file had.
    /// </summary>
    private string? _javaPath;
    partial void OnJvmArgsChanged(string value) => Edited(SettingsField.JvmArgs);
    partial void OnGameArgsChanged(string value) => Edited(SettingsField.GameArgs);
    partial void OnWidthTextChanged(string value) => Edited(SettingsField.Width);
    partial void OnHeightTextChanged(string value) => Edited(SettingsField.Height);
    partial void OnFullscreenIndexChanged(int value) => Edited(SettingsField.Fullscreen);
    partial void OnPreLaunchChanged(string value) => Edited(SettingsField.PreLaunch);
    partial void OnPostExitChanged(string value) => Edited(SettingsField.PostExit);
    partial void OnJoinServerChanged(string value) => Edited(SettingsField.JoinServer);

    private enum SettingsField { Isolate, MemoryMode, Memory, Java, JvmArgs, GameArgs, Width, Height, Fullscreen, PreLaunch, PostExit, JoinServer }

    /// <summary>
    /// Fields the player changed whose value is not in the file yet: the save failed or was refused, or the value was
    /// not valid (the file keeps the old one). "Try again" leaves them as they are.
    /// </summary>
    private readonly HashSet<SettingsField> _unsavedFields = [];

    /// <summary>
    /// The settings file could not be read at the last load, so the page shows no values from it. Nothing is saved over
    /// it until it reads again; the next save tries that first.
    /// </summary>
    private bool _settingsUnreadable;

    private void Edited(SettingsField field)
    {
        if (_loadingSettings || Current is null) return;
        _unsavedFields.Add(field);
        SaveSettings();
    }

    private void LoadSettings()
    {
        _loadingSettings = true;
        try
        {
            LoadSettingsCore();
        }
        finally
        {
            _loadingSettings = false;
        }
    }

    private void LoadSettingsCore()
    {
        MemoryError = SizeError = ArgsError = null;
        _unsavedFields.Clear();
        var s = InstanceSettings.Load(_service.Directory, Current!.Id);
        _settingsUnreadable = s.ReadFailure is not null;
        ShowSettings(s, _ => true);
        ShowLeftOutSettings(s, Current!.Id);
    }

    /// <summary>Fills the page from <paramref name="s"/>, only the fields <paramref name="take"/> picks.</summary>
    private void ShowSettings(InstanceSettings s, Func<SettingsField, bool> take)
    {
        if (take(SettingsField.Isolate)) IsolateIndex = s.Isolate switch { true => 1, false => 2, _ => 0 };
        if (take(SettingsField.MemoryMode)) MemoryModeIndex = s.AutoMemory switch { true => 1, false => 2, _ => 0 };
        if (take(SettingsField.Memory)) MemoryText = s.MaxMemoryMb?.ToString() ?? "";
        if (take(SettingsField.JvmArgs)) JvmArgs = s.JvmArgs ?? "";
        if (take(SettingsField.GameArgs)) GameArgs = s.GameArgs ?? "";
        if (take(SettingsField.Width)) WidthText = s.WindowWidth?.ToString() ?? "";
        if (take(SettingsField.Height)) HeightText = s.WindowHeight?.ToString() ?? "";
        if (take(SettingsField.Fullscreen)) FullscreenIndex = s.Fullscreen switch { true => 1, false => 2, _ => 0 };
        if (take(SettingsField.PreLaunch)) PreLaunch = s.PreLaunchCommand ?? "";
        if (take(SettingsField.PostExit)) PostExit = s.PostExitCommand ?? "";
        if (take(SettingsField.JoinServer)) JoinServer = s.JoinServer ?? "";
        if (take(SettingsField.Java)) _javaPath = s.JavaPath;
        _ = LoadJavaChoicesAsync(_javaPath);
    }

    /// <summary>
    /// "Try again" after Jay could not read the settings file or check its values: reads it again and shows what it
    /// holds, except in fields the player changed that are not saved yet (see <see cref="_unsavedFields"/>), which keep
    /// what the player entered.
    /// </summary>
    internal void RetryLoadSettings(string id)
    {
        if (Current?.Id != id) return;
        var wasLoading = _loadingSettings;
        _loadingSettings = true;
        try
        {
            Reread(tell: true);
        }
        finally
        {
            _loadingSettings = wasLoading;
        }
    }

    /// <summary>Reads the settings again into the fields the player has not changed. Returns false when the file still can't be read.</summary>
    private bool Reread(bool tell)
    {
        var id = Current!.Id;
        var s = InstanceSettings.Load(_service.Directory, id);
        _settingsUnreadable = s.ReadFailure is not null;
        if (!_settingsUnreadable)
        {
            bool Take(SettingsField f) => !_unsavedFields.Contains(f);
            if (Take(SettingsField.Memory)) MemoryError = null;
            if (Take(SettingsField.Width) && Take(SettingsField.Height)) SizeError = null;
            if (Take(SettingsField.JvmArgs) && Take(SettingsField.GameArgs)) ArgsError = null;
            ShowSettings(s, Take);
            if (s.DropReason == InstanceSettingsDrop.None) SetStatus(null);
        }
        if (tell) ShowLeftOutSettings(s, id);
        else if (s.ReadFailure is { } e) SetStatus(StatusMessage.Warning("instance.settings.unreadable", id, ErrorText.Of(e)));
        return !_settingsUnreadable;
    }

    /// <summary>The instances whose kept copies the player has already been told about this session.</summary>
    private readonly HashSet<string> _toldAboutKeptCopies = new(StringComparer.Ordinal);

    /// <summary>
    /// Says when Load left out commands, the Java path or arguments (see <see cref="InstanceSettings.DropReason"/>),
    /// and where the copies of settings Jay kept aside are. Nothing is restored from a copy with one click: the player
    /// opens it and enters again what they recognise, so values a game wrote are never taken in unseen.
    /// </summary>
    private void ShowLeftOutSettings(InstanceSettings s, string id)
    {
        if (s.ReadFailure is { } failure)
        {
            // Nothing from the file is on the page: say so, and offer to read it again once it's free.
            SetStatus(StatusMessage.Warning("instance.settings.unreadable", id, ErrorText.Of(failure)));
            Toasts.WithAction(L.F("instance.settings.unreadable", id, ErrorText.Describe(failure)), L.T("instance.settings.retry"),
                () => RetryLoadSettings(id), NotificationType.Warning);
        }
        switch (s.DropReason)
        {
            case InstanceSettingsDrop.NotSavedByJay:
                SetStatus(StatusMessage.Warning("instance.settings.dropped_not_saved"));
                break;
            case InstanceSettingsDrop.RecordUnavailable:
                SetStatus(StatusMessage.Warning("instance.settings.dropped_unchecked"));
                Toasts.WithAction(L.T("instance.settings.dropped_unchecked"), L.T("instance.settings.retry"),
                    () => RetryLoadSettings(id), NotificationType.Warning);
                break;
        }
        if (s.HasUnconfirmedValues && _toldAboutKeptCopies.Add(id))
        {
            var folder = InstanceSettings.UnconfirmedFolder(_service.Directory, id);
            Toasts.WithAction(L.F("instance.settings.kept_copies", id), L.T("instance.settings.open_kept"), () => OpenPath(folder), NotificationType.Warning);
        }
    }

    private async Task LoadJavaChoicesAsync(string? current)
    {
        // 扫描要一会儿，这期间下拉框不留空。
        if (JavaChoices.Count == 0)
        {
            JavaChoices.Add(new JavaChoice("", null));
            SelectedJava = JavaChoices[0];
        }
        var found = await _service.Java.ScanAsync();
        // A later load (or a change) may have set another path while this scan ran: show the one the page holds now.
        current = _javaPath;
        var wasLoading = _loadingSettings;
        _loadingSettings = true;
        JavaChoices.Clear();
        JavaChoices.Add(new JavaChoice("", null));
        foreach (var j in found) JavaChoices.Add(new JavaChoice(j.ToString(), j.JavaPath));
        if (current is not null && !found.Any(j => j.JavaPath == current)) JavaChoices.Add(new JavaChoice(current, current));
        SelectedJava = JavaChoices.FirstOrDefault(c => c.Path == current) ?? JavaChoices[0];
        _loadingSettings = wasLoading;
    }

    /// <summary>
    /// 把实例设置写回文件。认不出来的字段（内存、窗口大小、引号没配对的参数）保留文件里的旧值，提示写在字段下面。
    /// 只有版本隔离变了才重新读实例（工作目录、各个 Tab 跟着变）。
    /// </summary>
    [RelayCommand]
    private void SaveSettings()
    {
        if (Current is not { } c) return;
        if (_settingsUnreadable)
        {
            // The page shows no values from the file: read it first, so only what the player changed replaces them.
            var wasLoading = _loadingSettings;
            _loadingSettings = true;
            try
            {
                if (!Reread(tell: false)) return;
            }
            finally
            {
                _loadingSettings = wasLoading;
            }
        }
        var old = InstanceSettings.Load(_service.Directory, c.Id);
        if (old.ReadFailure is { } readFailure)
        {
            // Saving now would replace values nobody has seen with the ones on the page. Keep the page as it is.
            _settingsUnreadable = true;
            SetStatus(StatusMessage.Warning("instance.settings.unreadable", c.Id, ErrorText.Of(readFailure)));
            return;
        }
        int? mb = old.MaxMemoryMb, w = old.WindowWidth, h = old.WindowHeight;
        if (SettingInput.TryParseMemoryMb(MemoryText, out var parsedMb)) { mb = parsedMb; MemoryError = null; }
        else MemoryError = L.T("instance.settings.error.memory");
        if (SettingInput.TryParsePositiveInt(WidthText, out var pw, 16384) && SettingInput.TryParsePositiveInt(HeightText, out var ph, 16384)) { w = pw; h = ph; SizeError = null; }
        else SizeError = L.T("settings.error.window");
        var argsOk = SettingInput.QuotesBalanced(JvmArgs) && SettingInput.QuotesBalanced(GameArgs);
        ArgsError = argsOk ? null : L.T("settings.error.quotes");
        var s = new InstanceSettings
        {
            Isolate = IsolateIndex switch { 1 => true, 2 => false, _ => null },
            AutoMemory = MemoryModeIndex switch { 1 => true, 2 => false, _ => null },
            MaxMemoryMb = mb,
            JavaPath = _javaPath,
            JvmArgs = SettingInput.QuotesBalanced(JvmArgs) ? NullIfBlank(JvmArgs) : old.JvmArgs,
            GameArgs = SettingInput.QuotesBalanced(GameArgs) ? NullIfBlank(GameArgs) : old.GameArgs,
            WindowWidth = w,
            WindowHeight = h,
            Fullscreen = FullscreenIndex switch { 1 => true, 2 => false, _ => null },
            PreLaunchCommand = NullIfBlank(PreLaunch),
            PostExitCommand = NullIfBlank(PostExit),
            JoinServer = NullIfBlank(JoinServer),
        };
        try
        {
            s.Save(_service.Directory, c.Id);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Another Jay window holds the record, or a file can't be written: the file stays as it was and the page
            // keeps what the player entered, so the next change (or leaving a field) saves it again.
            SetStatus(StatusMessage.Failure("instance.settings.save_failed", e, c.Id, ErrorText.Of(e)));
            return;
        }
        // What is in the file now is no longer unsaved, except values that were not valid (the file kept the old ones).
        _unsavedFields.RemoveWhere(f => f switch
        {
            SettingsField.Memory => HasMemoryError,
            SettingsField.Width or SettingsField.Height => HasSizeError,
            SettingsField.JvmArgs or SettingsField.GameArgs => HasArgsError,
            _ => false,
        } is false);
        var id = c.Id;
        if (s.Isolate != old.Isolate)
        {
            // 只实现了两个参数的 OnSelectedIdChanged，单参数的分部方法没有实现，调用它什么也不做。
            OnSelectedIdChanged(id, id);
        }
        if (HasMemoryError || HasSizeError || HasArgsError)
            SetStatus(StatusMessage.Warning("settings.saved_with_errors"));
        else if (_service.IsRunningIn(_service.WorkDirFor(id)))
            SetStatus(StatusMessage.Success("instance.settings.saved_next_launch", id));
        else
            SetStatus(StatusMessage.Success("instance.settings.saved", id));
    }

    private static string? NullIfBlank(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    // ---- 模组 ----

    public ObservableCollection<ModItem> Mods { get; } = [];

    [ObservableProperty] public partial string ModSummary { get; set; } = "";
    [ObservableProperty] public partial bool NeedsConnector { get; set; }
    [ObservableProperty] public partial string CompatSummary { get; set; } = "";

    private void LoadMods() => _ = LoadModsAsync();

    private int _modsGeneration;

    private async Task LoadModsAsync()
    {
        if (Current is not { } c) return;
        // 快速切换实例或连续刷新时，只用最后一次读的结果；旧的读完不再往列表里加（否则会混进别的实例的模组、重复显示）。
        var generation = ++_modsGeneration;
        Mods.Clear();
        _modsLoadedFor = null;
        var list = await Task.Run(() => new ModManager(c.ModsDir).List());
        if (generation != _modsGeneration || Current != c) return;
        foreach (var mod in list)
        {
            var item = new ModItem(mod) { EnabledChanged = RecheckCompat };
            Mods.Add(item);
            if (mod.Icon is { } icon) _ = DecodeIconAsync(item, icon);
        }
        ModSummary = L.P("instance.mods.summary", list.Count, list.Count, list.Count(m => m.Enabled));
        _modsLoadedFor = c;
        RecheckCompat();
    }

    /// <summary>Mods 列表现在装的是哪个实例的模组（加载完才设；加载中或者换了实例时为 null）。</summary>
    private GameInstance? _modsLoadedFor;

    /// <summary>按当前启用的模组重新算一遍每个模组的匹配情况（启用、禁用、删除之后也要重算）。</summary>
    private void UpdateInfoText()
    {
        if (Current is { } c)
            InfoText = _service.WithStateNote(c.Id, L.F("instance.version.info", c.McVersion, c.Loader is null ? L.T("home.version.vanilla") : $"{c.Loader} {c.LoaderVersion}", c.WorkDir));
    }

    protected override void OnLanguageChanged()
    {
        UpdateInfoText();
        // 只在模组页已经加载完、而且是当前实例的模组时重算（加载中或者刚换实例时列表可能还是上一个实例的）。
        if (_modsLoadedFor is { } loaded && ReferenceEquals(loaded, Current))
        {
            ModSummary = L.P("instance.mods.summary", Mods.Count, Mods.Count, Mods.Count(m => m.Enabled));
            // 兼容提示是检查时按当时的语言写的，重新检查一遍（只读已经扫描好的信息，很快）。
            RecheckCompat();
        }
    }

    private void RecheckCompat()
    {
        if (Current is not { } c) return;
        var enabled = Mods.Where(m => m.Enabled).ToList();
        var ids = new HashSet<string>(enabled.SelectMany(m => m.Requirements?.Ids ?? []), StringComparer.OrdinalIgnoreCase);
        // Forgified Fabric API 提供 fabric-api。
        if (ids.Contains("fabric_api") || enabled.Any(m => m.Mod.FileName.Contains("forgified-fabric-api", StringComparison.OrdinalIgnoreCase))) ids.Add("fabric-api");
        var connector = ConnectorInstaller.IsInstalled(enabled.Select(m => m.Requirements));
        foreach (var m in Mods) m.Compat = m.Enabled ? ModCompat.Check(m.Requirements, c.Loader, c.McVersion, ids, connector) : null;
        var problems = Mods.Count(m => m.HasCompatProblem);
        NeedsConnector = !connector && Mods.Any(m => m.Compat?.Level == CompatLevel.NeedsConnector);
        CompatSummary = problems == 0 ? (Mods.Count > 0 ? L.T("instance.mods.all_matching") : "") : L.P("instance.mods.mismatched", problems, problems);
        RecheckConnectorPending(connector);
    }

    [RelayCommand]
    private async Task InstallConnectorAsync()
    {
        if (Current is not { } c) return;
        await RunWorkAsync(async ct =>
        {
            SetStatus(StatusMessage.Info("instance.connector.searching"));
            var plan = await ConnectorInstaller.PlanAsync(c, _service.Modrinth, _service.ContentInstaller, null, ct)
                       ?? throw new InvalidOperationException(L.F("instance.connector.not_found", c.McVersion, c.Loader));
            await _service.ContentInstaller.InstallAsync(plan, c.ModsDir, null, ct);
            SetStatus(StatusMessage.Success("instance.connector.installed", string.Join(L.T("common.list_separator"), plan.Files.Select(f => f.DisplayName))));
        });
        await LoadModsAsync();
    }

    [RelayCommand]
    private async Task FindMatchingAsync(ModItem? item)
    {
        if (Current is not { } c || item is null) return;
        await RunWorkAsync(async ct =>
        {
            SetStatus(StatusMessage.Info("instance.mods.finding_matching", item.Name));
            var file = await ConnectorInstaller.FindMatchingVersionAsync(item.Mod.Path, c, _service.Modrinth, ct);
            if (file is null)
            {
                Status = L.F(c.Loader is "fabric" or "quilt" && item.Requirements?.Loaders.Contains("fabric") != true
                    ? "instance.mods.match_not_found_forge_unsupported" : "instance.mods.match_not_found",
                    item.Name, c.McVersion, c.Loader ?? L.T("home.version.vanilla"));
                return;
            }
            await _service.ContentInstaller.InstallAsync(new InstallPlan([file], []), c.ModsDir, null, ct);
            // 换下来的旧文件也进回收目录（不弹撤销），以后能在“最近删除”里找回。
            if (Trash(item.Mod.Path, () => { }, toast: false))
                SetStatus(StatusMessage.Success("instance.mods.replaced", item.Name, file.FileName));
        });
        await LoadModsAsync();
    }

    private static async Task DecodeIconAsync(ModItem item, byte[] bytes)
    {
        try
        {
            item.Icon = await Task.Run(() =>
            {
                using var memory = new MemoryStream(bytes);
                return Bitmap.DecodeToWidth(memory, 48);
            });
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or NullReferenceException) { /* 图标格式不对就不显示 */ }
    }

    [RelayCommand]
    private void OpenModsFolder()
    {
        if (Current is { } c) OpenPath(c.ModsDir);
    }

    [RelayCommand]
    private void DeleteMod(ModItem? item)
    {
        if (item is null || !Trash(item.Mod.Path, () => _ = LoadModsAsync())) return;
        Mods.Remove(item);
        ModSummary = L.P("instance.mods.summary", Mods.Count, Mods.Count, Mods.Count(m => m.Enabled));
        RecheckCompat();
    }

    [RelayCommand]
    private async Task CheckModUpdatesAsync()
    {
        if (Current is not { } c) return;
        await RunWorkAsync(async ct =>
        {
            SetStatus(StatusMessage.Info("instance.mods.checking_updates"));
            var mods = Mods.Select(m => m.Mod).ToList();
            var updates = await ModManager.CheckUpdatesAsync(mods, _service.Modrinth, _service.CurseForgeIfConfigured, c.McVersion, c.Loader, ct);
            foreach (var item in Mods) item.Update = updates.FirstOrDefault(u => u.LocalPath == item.Mod.Path);
            SetStatus(updates.Count == 0 ? StatusMessage.Success("instance.mods.up_to_date") : new StatusMessage("instance.mods.updates_available", [updates.Count]) { Count = updates.Count });
        });
    }

    [RelayCommand]
    private async Task UpdateAllModsAsync()
    {
        await RunWorkAsync(async ct =>
        {
            var pending = Mods.Where(m => m.Update is not null).ToList();
            var done = 0;
            foreach (var item in pending)
            {
                SetStatus(StatusMessage.Info("instance.mods.updating", item.Name));
                await ModManager.ApplyUpdateAsync(item.Update!, _service.Downloader, ct);
                Progress = 100.0 * ++done / pending.Count;
            }
            SetStatus(pending.Count == 0 ? StatusMessage.Info("instance.mods.check_first") : new StatusMessage("instance.mods.updated_count", [done], StatusKind.Success) { Count = done });
        });
        await LoadModsAsync();
    }

    [RelayCommand]
    private async Task UpdateModAsync(ModItem? item)
    {
        if (item?.Update is not { } update) return;
        await RunWorkAsync(async ct =>
        {
            await ModManager.ApplyUpdateAsync(update, _service.Downloader, ct);
            SetStatus(StatusMessage.Success("instance.mods.updated", item.Name));
        });
        await LoadModsAsync();
    }

    public void AddFiles(IEnumerable<string> paths, string targetDir)
    {
        var count = 0;
        StatusMessage? failure = null;
        foreach (var path in paths)
        {
            var target = Path.Combine(targetDir, Path.GetFileName(path));
            // Picked from the target folder itself: it is already there (copying a file onto itself throws).
            if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(target), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                continue;
            try
            {
                System.IO.Directory.CreateDirectory(targetDir);
                File.Copy(path, target, true);
                count++;
            }
            // A running game keeps its mods open on Windows; one locked or unreadable file must not stop the rest.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                failure ??= StatusMessage.Failure("instance.files.add_failed", e, Path.GetFileName(path), ErrorText.Of(e));
            }
        }
        if (failure is not null) SetStatus(failure);
        else Status = L.P("instance.files.added", count, count);
        _loadedTabs.Clear();
        LoadTab(TabIndex);
    }

    public string? ModsDir => Current?.ModsDir;
    public string? ResourcePacksDir => Current?.ResourcePacksDir;
    public string? ShaderPacksDir => Current?.ShaderPacksDir;
    public string? SavesDir => Current?.SavesDir;

    // ---- 世界 ----

    public ObservableCollection<WorldItem> Worlds { get; } = [];

    /// <summary>1.20 以上才能启动时直接进存档，版本 JSON 里有对应参数就算支持。</summary>
    public bool SupportsQuickPlay
    {
        get
        {
            if (Current is not { } c) return false;
            try
            {
                return _service.Directory.ResolveVersion(c.Id).Arguments?.Game.Any(e => e.ToString().Contains("quickPlaySingleplayer", StringComparison.Ordinal)) == true;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException)
            {
                return false;
            }
        }
    }

    private void LoadWorlds()
    {
        DatapackWorld = null;
        Worlds.Clear();
        // 撤销删除世界时实例可能已经被删了、或者选中的是读不了的实例。
        if (Current is not { } c) return;
        foreach (var w in WorldManager.List(c.SavesDir)) Worlds.Add(new WorldItem(w));
    }

    [RelayCommand]
    private void JoinWorld(WorldItem? item)
    {
        if (Current is not { } c || item is null) return;
        _service.RequestLaunch(new LaunchRequest(c.Id, JoinWorld: item.World.FolderName));
        NavigateHome?.Invoke();
    }

    [RelayCommand]
    private void OpenWorld(WorldItem? item)
    {
        if (item is not null) OpenPath(item.World.Path);
    }

    [RelayCommand]
    private void DeleteWorld(WorldItem? item)
    {
        // 界面上是两步确认（ConfirmButton），到这里已经确认过了。
        if (item is null || !Trash(item.World.Path, LoadWorlds)) return;
        if (DatapackWorld == item) DatapackWorld = null;
        Worlds.Remove(item);
    }

    public void ImportWorld(string zipPath)
    {
        if (Current is not { } c) return;
        try
        {
            System.IO.Directory.CreateDirectory(c.SavesDir);
            var folder = WorldManager.Import(zipPath, c.SavesDir);
            SetStatus(StatusMessage.Success("instance.worlds.imported", folder));
            LoadWorlds();
        }
        catch (Exception e) when (e is IOException or InvalidDataException)
        {
            SetStatus(StatusMessage.Failure("instance.worlds.import_failed", e, ErrorText.Of(e)));
        }
    }

    // ---- 数据包（属于某个世界）----

    public ObservableCollection<DatapackItem> Datapacks { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDatapackWorld), nameof(DatapackTitle))]
    public partial WorldItem? DatapackWorld { get; set; }

    public bool HasDatapackWorld => DatapackWorld is not null;
    public string DatapackTitle => DatapackWorld?.Name ?? "";
    public string? DatapacksDir => DatapackWorld is { } w ? DatapackManager.DirectoryOf(w.World.Path) : null;

    /// <summary>主窗口设置：去资源页搜索数据包（版本 id，世界文件夹名）。</summary>
    public Action<string, string>? NavigateToDatapacks { get; set; }

    [RelayCommand]
    private void ShowDatapacks(WorldItem? item)
    {
        DatapackWorld = item;
        LoadDatapacks();
        LoadBackups();
    }

    [RelayCommand]
    private void CloseDatapacks() => DatapackWorld = null;

    private void LoadDatapacks()
    {
        Datapacks.Clear();
        if (DatapackWorld is not { } w) return;
        foreach (var pack in DatapackManager.List(w.World.Path)) Datapacks.Add(new DatapackItem(pack, w.World.Path, s => Status = s));
    }

    [RelayCommand]
    private void DeleteDatapack(DatapackItem? item)
    {
        if (item is null || !Trash(item.Pack.Path, LoadDatapacks)) return;
        Datapacks.Remove(item);
    }

    [RelayCommand]
    private void OpenDatapacksFolder()
    {
        if (DatapacksDir is not { } dir) return;
        // A world without data packs has no datapacks folder yet; create it so the file manager has something to open.
        try { Directory.CreateDirectory(dir); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        OpenPath(dir);
    }

    [RelayCommand]
    private void BrowseDatapacks()
    {
        if (Current is { } c && DatapackWorld is { } w) NavigateToDatapacks?.Invoke(c.Id, w.World.FolderName);
    }

    public void AddDatapacks(IEnumerable<string> paths)
    {
        if (DatapackWorld is not { } w) return;
        var added = 0;
        var errors = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                DatapackManager.Add(w.World.Path, path);
                added++;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                errors.Add(e.Message);
            }
        }
        Status = errors.Count > 0
            ? L.F("instance.datapacks.added_with_errors", L.P("instance.datapacks.added", added, added), string.Join(L.T("common.error_separator"), errors))
            : L.P("instance.datapacks.added", added, added);
        LoadDatapacks();
    }

    // ---- 截图 ----

    public ObservableCollection<ScreenshotItem> Screenshots { get; } = [];

    private void LoadScreenshots() => _ = LoadScreenshotsAsync();

    private async Task LoadScreenshotsAsync()
    {
        if (Current is not { } c) return;
        Screenshots.Clear();
        if (!System.IO.Directory.Exists(c.ScreenshotsDir)) return;
        var files = System.IO.Directory.EnumerateFiles(c.ScreenshotsDir, "*.png").OrderByDescending(File.GetLastWriteTimeUtc).Take(200).ToList();
        foreach (var file in files) Screenshots.Add(new ScreenshotItem(file));
        foreach (var item in Screenshots.ToList())
        {
            try
            {
                item.Thumbnail = await Task.Run(() =>
                {
                    using var stream = File.OpenRead(item.Path);
                    return Bitmap.DecodeToWidth(stream, 240);
                });
            }
            catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException or NullReferenceException) { }
        }
    }

    [RelayCommand]
    private void OpenScreenshot(ScreenshotItem? item)
    {
        if (item is not null) OpenPath(item.Path);
    }

    [RelayCommand]
    private void OpenScreenshotsFolder()
    {
        if (Current is { } c) OpenPath(c.ScreenshotsDir);
    }

    [RelayCommand]
    private void DeleteScreenshot(ScreenshotItem? item)
    {
        if (item is null || !Trash(item.Path, LoadScreenshots)) return;
        Screenshots.Remove(item);
    }

    // ---- 服务器 ----

    public ObservableCollection<ServerItem> Servers { get; } = [];

    [ObservableProperty] public partial string NewServerName { get; set; } = "";
    [ObservableProperty] public partial string NewServerAddress { get; set; } = "";

    private void LoadServers()
    {
        CancelServerQueries();
        if (Current is not { } current || !IsCurrent || TabIndex != (int)InstanceTab.Servers)
        {
            _loadedTabs.Remove((int)InstanceTab.Servers);
            return;
        }
        Servers.Clear();
        _serverQueriesCts = new CancellationTokenSource();
        var ct = _serverQueriesCts.Token;
        foreach (var s in ServerList.Read(current.WorkDir))
        {
            var item = new ServerItem(s);
            Servers.Add(item);
            _ = PingAsync(item, ct);
        }
    }

    private void CancelServerQueries()
    {
        var previous = _serverQueriesCts;
        _serverQueriesCts = null;
        previous?.Cancel();
        previous?.Dispose();
    }

    private static async Task PingAsync(ServerItem item, CancellationToken ct)
    {
        try
        {
            var status = await ServerList.PingAsync(item.Address, ct: ct).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                // 结果排到界面线程之前，也可能已经刷新、切实例或离开页面。
                if (ct.IsCancellationRequested) return;
                item.StatusText = status.Online
                    ? L.F("instance.servers.online", status.Players, status.MaxPlayers, status.VersionName, status.PingMs is { } ms ? $" · {ms} ms" : "")
                    : L.F("instance.servers.offline", status.Error);
            });
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Core 在取消时也可能重抛正在进行的套接字/读取错误；旧批次不再更新状态。
        }
    }

    [RelayCommand]
    private void AddServer()
    {
        if (Current is not { } c || string.IsNullOrWhiteSpace(NewServerAddress)) return;
        var address = NewServerAddress.Trim();
        var name = string.IsNullOrWhiteSpace(NewServerName) ? address : NewServerName.Trim();
        try
        {
            System.IO.Directory.CreateDirectory(c.WorkDir);
            ServerList.Add(c.WorkDir, new ServerEntry(name, address));
            NewServerName = "";
            NewServerAddress = "";
            LoadServers();
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            SetStatus(StatusMessage.Failure("instance.status.change_failed", e, ErrorText.Of(e)));
        }
    }

    [RelayCommand]
    private void RemoveServer(ServerItem? item)
    {
        if (Current is not { } c || item is null) return;
        try
        {
            var index = Servers.IndexOf(item);
            var removed = ServerList.Remove(c.WorkDir, item.Address, item.Name, index);
            Servers.Remove(item);
            SetStatus(StatusMessage.Success("trash.deleted", item.Name));
            if (removed is null) return;
            var workDir = c.WorkDir;
            Toasts.Removed(item.Name, () =>
            {
                ServerList.Restore(workDir, removed);
                // 还在看同一个实例时把这一项放回列表原来的位置。
                if (Current?.WorkDir == workDir && !Servers.Contains(item)) Servers.Insert(Math.Clamp(index, 0, Servers.Count), item);
                SetStatus(StatusMessage.Success("trash.restored", item.Name));
            });
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            SetStatus(StatusMessage.Failure("instance.status.delete_failed", e, ErrorText.Of(e)));
        }
    }

    [RelayCommand]
    private void JoinServerNow(ServerItem? item)
    {
        if (Current is not { } c || item is null) return;
        _service.RequestLaunch(new LaunchRequest(c.Id, JoinServer: item.Address));
        NavigateHome?.Invoke();
    }

    [RelayCommand]
    private void RefreshServers()
    {
        if (Current is not null) LoadServers();
    }

    /// <summary>主窗口设置：启动请求发出后切回启动页。</summary>
    public Action? NavigateHome { get; set; }

    /// <summary>主窗口设置：右上角【+ 新建实例】。</summary>
    public Action? NavigateToNewInstance { get; set; }

    /// <summary>主窗口设置：【在线浏览…】跳到资源页，参数是实例和内容类型。</summary>
    public Action<string, ContentType, string?>? NavigateToContent { get; set; }

    /// <summary>顶部【▶ 启动】：启动当前实例，切回启动页看进度。</summary>
    [RelayCommand]
    private void Launch()
    {
        if (Current is not { } c) return;
        _service.RequestLaunch(new LaunchRequest(c.Id));
        NavigateHome?.Invoke();
    }

    [RelayCommand]
    private void NewInstance() => NavigateToNewInstance?.Invoke();

    /// <summary>模组、资源包、光影 Tab 的【在线浏览…】：到资源页给这个实例找对应的内容。</summary>
    [RelayCommand]
    private void BrowseOnline(ContentType type)
    {
        if (Current is { } c) NavigateToContent?.Invoke(c.Id, type, null);
    }

    // ---- 导出 ----

    public OptionItem[] ExportFormats { get; } = OptionItem.Keys("instance.export.modrinth", "instance.export.curseforge");
    public ObservableCollection<ExportOption> ExportOptions { get; } = [];

    [ObservableProperty] public partial int ExportFormatIndex { get; set; }
    [ObservableProperty] public partial string ExportName { get; set; } = "";
    [ObservableProperty] public partial string ExportVersion { get; set; } = "1.0.0";

    /// <summary>打开“导出整合包”对话框前调用：按当前实例填好名字和可选内容。</summary>
    public void PrepareExport()
    {
        if (Current is not { } c) return;
        ExportName = c.Id;
        ExportOptions.Clear();
        foreach (var name in ModpackService.ExportCandidates(c.WorkDir))
        {
            // 默认带上玩家会想分享的内容。
            var defaultOn = name is "mods" or "config" or "resourcepacks" or "shaderpacks" or "options.txt" or "defaultconfigs" or "kubejs";
            ExportOptions.Add(new ExportOption(name, defaultOn));
        }
    }

    public string ExportExtension => ExportFormatIndex == 0 ? "mrpack" : "zip";

    public async Task ExportPackAsync(string path)
    {
        if (Current is not { } c) return;
        await RunWorkAsync(async ct =>
        {
            var include = ExportOptions.Where(o => o.Include).Select(o => o.Name).ToList();
            SetStatus(StatusMessage.Info("instance.export.packing"));
            if (ExportFormatIndex == 0)
                await _service.Modpacks.ExportMrpackAsync(c, path, ExportName, ExportVersion, include, ct);
            else
                // The author field stays empty: the pack is shared, and the computer's login name is not for other people.
                await _service.Modpacks.ExportCurseForgeAsync(c, path, ExportName, ExportVersion, include, ct);
            SetStatus(StatusMessage.Success("instance.export.saved", path, new FileInfo(path).Length / 1024));
        });
    }

    public async Task RunSnapshotDemoAsync()
    {
        TabIndex = (int)InstanceTab.Mods;
        await Task.Delay(1500);
    }
}

/// <summary>实例页的 Tab，顺序就是界面上的顺序（官方设计 §6.3）。“导出整合包”移进了【⋯ 更多】菜单。</summary>
public enum InstanceTab
{
    Overview,
    Mods,
    Worlds,
    ResourcePacks,
    ShaderPacks,
    Servers,
    Screenshots,
    Logs,
    Settings,
}
