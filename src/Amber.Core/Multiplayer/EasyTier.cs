using Amber.Core.Localization;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Amber.Core.Launch;
using Amber.Core.Multiplayer.Public;
using Amber.Core.Net;

namespace Amber.Core.Multiplayer;

/// <summary>
/// 联机用的 EasyTier（开源组网工具，LGPL-3.0，https://github.com/EasyTier/EasyTier）。
/// Jay uses its own hardened build of a pinned upstream tag (https://github.com/Yumao-Feather/jay-easytier, see JAY.md there):
/// ciphers fail closed, the management API is loopback-only, remote config, the VPN portal and http(s) peer lists are refused.
/// 发布包里自带固定版本的安装包；单独拿到主程序时，第一次用联机再从 GitHub 或下载镜像下载。
/// 无论哪种来源，都校验固定的大小和 SHA-256 后才解压到数据目录。
/// </summary>
public static class EasyTierRelease
{
    /// <summary>The upstream EasyTier version the hardened build is based on.</summary>
    public const string Version = "2.6.4";
    /// <summary>Release tag of Jay's hardened build.</summary>
    public const string ReleaseTag = "jay-v2.6.4-3";
    /// <summary>First 12 hex digits of the hardened build's commit; part of every package name.</summary>
    public const string Commit = "9407746b1ce1";
    /// <summary>The hardened build's full commit, as the trustees' signature names it.</summary>
    public const string FullCommit = "9407746b1ce1dc4d977441c47dfdcb303363a62a";
    /// <summary>
    /// Whether this build can give each caller of a local service its own address (<see cref="Public.PublicNetworkArgs.LoopbackSourceVariable"/>,
    /// jay-v2.6.4-5 and later). Set it with the bump. It only does so for callers on secure-mode connections, so callers
    /// are told apart only when the public network also runs in secure mode (<see cref="Public.PublicNetworkArgs.SecureMode"/>).
    /// </summary>
    public const bool MapsCallers = false;
    /// <summary>Signature seq of this build: one more for every hardened release.</summary>
    public const long Seq = 3;
    /// <summary>Component name in the trustees' signature (<see cref="ReleaseStatement.Components"/>).</summary>
    public const string Component = "easytier";
    /// <summary>Install folder name: a new hardened build never reuses files from an older or an upstream install.</summary>
    public const string InstallTag = Version + "-jay-" + Commit;
    public const string SourceUrl = "https://github.com/Yumao-Feather/jay-easytier";
    private const string BaseUrl = SourceUrl + "/releases/download/" + ReleaseTag + "/";
    public const string License = "LGPL-3.0";

    public sealed record Asset(string Platform, string Name, string Sha256, long Size, string CoreName, string CliName)
    {
        public string Url => BaseUrl + Name;

        /// <summary>
        /// The WinDivert driver the Windows package ships (full-LAN broadcast relay): WinDivert64.sys in the x64 and arm64
        /// ones (arm64's is upstream's placeholder). Null elsewhere.
        /// </summary>
        public string? DriverName => Platform.StartsWith("windows-", StringComparison.Ordinal) ? "WinDivert64.sys" : null;
    }

    /// <summary>The package for this system. Hashes and sizes come from SHA256SUMS.txt and SIZES.txt of the ReleaseTag release.</summary>
    public static Asset Current => ForCurrentPlatform();

    internal static Asset For(string os, Architecture arch) => (os, arch) switch
    {
        // The APK carries the same verified, statically linked Linux executables for its ABI.
        ("android", Architecture.Arm64 or Architecture.X64) => For("linux", arch),
        ("windows", Architecture.X64) => A("windows-x86_64", "cdb113651de1f37244f16d405447806a76cd9012780a4e519ed7eba062306888", 11_621_165, true),
        ("windows", Architecture.Arm64) => A("windows-arm64", "a5ce68a4a6f0e458e10ff3dbabadedacc6ddcf621bd5c4338efe613cabfceefa", 10_643_891, true),
        ("macos", Architecture.X64) => A("macos-x86_64", "74e059185ba6cc32e3464cad66eab0ff8c86c5cbbb12b51ffaa41dda38a3724b", 12_104_239),
        ("macos", Architecture.Arm64) => A("macos-aarch64", "57063f611183f30804f3104498859166845eaa7b9e93a8a769cedb9eca66bc79", 10_738_210),
        ("linux", Architecture.X64) => A("linux-x86_64", "6ad63ed07f270f2942387d1257ef0db45a31b2e525c73f8aa981c7c94fbcb300", 13_500_986),
        ("linux", Architecture.Arm64) => A("linux-aarch64", "6c1a99ea81f1e1dd8fc8f13aa6f0df8d9e22925202dda18b4e40ad62ac49f7ac", 12_087_737),
        _ => throw new PlatformNotSupportedException(L.F("core.mp.component.unsupportedplatform", os, arch)),
    };

    /// <summary>
    /// Every package of this build, one per supported system. No 32-bit Windows: every Jay release is 64-bit, so its
    /// package could never be chosen.
    /// </summary>
    public static IReadOnlyList<Asset> All =>
    [
        For("windows", Architecture.X64), For("windows", Architecture.Arm64),
        For("macos", Architecture.X64), For("macos", Architecture.Arm64), For("linux", Architecture.X64), For("linux", Architecture.Arm64),
    ];

    /// <summary>
    /// The trustees' signature over this build (embedded SHA256SUMS.txt and SHA256SUMS.txt.sigs from the release):
    /// valid when enough Jay release keys (JayTrust.ReleaseNeed) signed exactly this tag, seq and commit as an EasyTier build, and every
    /// pinned package hash above is in the signed list. Checked once per run.
    /// </summary>
    public static ReleaseCheck Signature => SignatureCheck.Value;

    // This immutable EasyTier build was signed before the third release key was added. Keep verifying it against the
    // exact 2-of-2 list named by its signed statement; Jay releases and future component builds still use TrustList.Jay
    // (currently 2-of-3). The two keys remain in JayTrust.ReleaseKeys, so this grants no trust to a retired or unknown key.
    internal static TrustList EmbeddedTrust => new(
        [.. JayTrust.ReleaseKeys.Take(2).Select(Convert.FromBase64String)], 2);

    private static readonly Lazy<ReleaseCheck> SignatureCheck = new(() =>
        CheckSignature(Embedded(ReleaseSignature.SignatureFileName) is { } m ? Encoding.UTF8.GetString(m) : null,
            Embedded(ReleaseSignature.SumsFileName) ?? [], EmbeddedTrust, All));

    /// <summary>
    /// Whether a package may be installed: always when this Jay has no release keys built in yet
    /// (<see cref="Amber.Core.Multiplayer.Public.JayTrust.ReleaseKeys"/>; only the pinned hashes protect it then),
    /// otherwise only with a valid <see cref="Signature"/>. Tests make sure no build with
    /// release keys ships without one.
    /// </summary>
    public static bool SignatureAllowsInstall => TrustList.Jay.Keys.Count == 0 || Signature.IsValid;

    internal static ReleaseCheck CheckSignature(string? manifestJson, byte[] sums, TrustList own, IEnumerable<Asset> assets)
    {
        if (own.Keys.Count == 0) return new(ReleaseVerdict.NoTrustedKey, null, 0);
        if (manifestJson is null || sums.Length == 0) return new(ReleaseVerdict.Unsigned, null, 0);
        var check = ReleaseSignature.Verify(manifestJson, sums, null, ReleaseTag, own, 0, Component);
        if (!check.IsValid) return check;
        var statement = ReleaseManifest.Parse(manifestJson)!.Statement;
        if (statement.Commit != FullCommit || statement.Seq != Seq) return check with { Verdict = ReleaseVerdict.WrongTag };
        var listed = ReleaseSignature.ParseSums(Encoding.UTF8.GetString(sums));
        foreach (var asset in assets)
        {
            if (!listed.TryGetValue(asset.Name, out var hash)) return check with { Verdict = ReleaseVerdict.NotListed };
            if (hash != asset.Sha256) return check with { Verdict = ReleaseVerdict.HashMismatch };
        }
        return check;
    }

    private static byte[]? Embedded(string name)
    {
        using var stream = typeof(EasyTierRelease).Assembly.GetManifestResourceStream("easytier-signed/" + name);
        if (stream is null) return null;
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    /// <summary>
    /// GitHub 下载加速镜像：把完整的 GitHub 地址接在前缀后面。它们都是第三方公益服务，只用来搬运文件，
    /// 内容由固定的 SHA-256 把关，被改过的包装不上。
    /// </summary>
    public static readonly IReadOnlyList<(string Name, string Prefix)> Mirrors =
    [
        ("ghfast.top", "https://ghfast.top/"),
        ("gh-proxy.com", "https://gh-proxy.com/"),
        ("ghproxy.net", "https://ghproxy.net/"),
    ];

    /// <summary>下载来源（名称、地址），mirrorsFirst 为真时镜像排在官方前面。</summary>
    public static IReadOnlyList<(string Name, string Url)> Sources(Asset asset, bool mirrorsFirst)
    {
        var official = ("GitHub", asset.Url);
        var mirrors = Mirrors.Select(m => (m.Name, m.Prefix + asset.Url)).ToList();
        var backups = Pins.Get("easytier-" + asset.Platform).Urls
            .Where(url => url != official.Url)
            .Select(url => ("Jay GitHub", url));
        return mirrorsFirst ? [.. mirrors, .. backups, official] : [official, .. backups, .. mirrors];
    }

    private static Asset ForCurrentPlatform()
    {
        var os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsLinux() ? "linux" : "unknown";
        return OperatingSystem.IsAndroid()
            ? For("android", RuntimeInformation.ProcessArchitecture)
            : For(os, RuntimeInformation.OSArchitecture);
    }

    private static Asset A(string platform, string sha256, long size, bool exe = false)
    {
        var suffix = exe ? ".exe" : "";
        return new Asset(platform, $"easytier-{platform}-v{Version}-jay-{Commit}.zip", sha256, size, "easytier-core" + suffix, "easytier-cli" + suffix);
    }

    /// <summary>
    /// 默认节点：EasyTier 官方的公共节点已经失效（public.easytier.top 解析不到），改用 Jay 内置的节点列表（见 <see cref="RelayNodes.BuiltIn"/>）。
    /// 用户也可以自己搭（仓库 node 文件夹的脚本）或导入朋友的节点分享码。
    /// </summary>
    public static IReadOnlyList<string> DefaultPeers => RelayNodes.BuiltIn;
}

/// <summary>一个安装来源失败的原因，用来在界面上逐个说明。</summary>
public sealed record EasyTierSourceFailure(string Source, string Reason);

/// <summary>所有来源都没装上：消息里列出每个来源的失败原因，并提示可以手动导入安装包。</summary>
public sealed class EasyTierInstallException(string message, IReadOnlyList<EasyTierSourceFailure> failures) : IOException(message)
{
    public IReadOnlyList<EasyTierSourceFailure> Failures { get; } = failures;
}

/// <summary>
/// 安装顺序：发布包里自带的安装包 → 官方 GitHub 和几个 GitHub 下载加速镜像（时区为中国时镜像在前）。
/// 不管文件从哪来，都要和固定的大小、SHA-256 完全一致才解压，镜像改不了内容。
/// 下载中断的进度保留在数据目录里，换源或下次再点下载时接着下。
/// </summary>
public sealed class EasyTierInstaller
{
    private readonly Downloader _downloader;
    private readonly string _dataDir;
    private readonly string _bundledDir;
    private readonly EasyTierRelease.Asset? _asset;
    private readonly IReadOnlyList<(string Name, string Url)>? _sources;

    public EasyTierInstaller(Downloader downloader, string dataDir) : this(downloader, dataDir, null, null, null) { }

    /// <summary>测试用：指定自带安装包的目录、安装包和下载来源。</summary>
    internal EasyTierInstaller(Downloader downloader, string dataDir, string? bundledDir, EasyTierRelease.Asset? asset, IReadOnlyList<(string Name, string Url)>? sources)
    {
        _downloader = downloader;
        _dataDir = dataDir;
        _bundledDir = bundledDir ?? DefaultBundledDir();
        _asset = asset;
        _sources = sources;
    }

    /// <summary>主程序旁边的 easytier 文件夹；macOS 的 .app 里放在 Contents/Resources/easytier。</summary>
    private static string DefaultBundledDir()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "easytier");
        if (OperatingSystem.IsMacOS())
        {
            var resources = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Resources", "easytier"));
            if (Directory.Exists(resources)) return resources;
        }
        return beside;
    }

    private EasyTierRelease.Asset Asset => _asset ?? EasyTierRelease.Current;
    public string InstallDir => Path.Combine(_dataDir, "easytier", EasyTierRelease.InstallTag, Asset.Platform);
    public const string AndroidNativeDirectoryKey = "Jay.AndroidNativeDirectory";
    private string Executable(string name) => OperatingSystem.IsAndroid()
        ? Path.Combine((string?)AppContext.GetData(AndroidNativeDirectoryKey)
            ?? throw new InvalidOperationException(L.T("mobile.game.component_missing")), $"lib{name}.so")
        : Path.Combine(InstallDir, name);

    public string CorePath => Executable(Asset.CoreName);
    public string CliPath => Executable(Asset.CliName);
    /// <summary>发布包里随程序附带的安装包（和 Jay 主程序同目录下的 easytier 文件夹）。</summary>
    public string BundledPath => Path.Combine(_bundledDir, Asset.Name);
    /// <summary>手动导入时需要的文件名。</summary>
    public string ExpectedFileName => Asset.Name;
    /// <summary>
    /// The WinDivert driver (full-LAN broadcast relay on Windows) must be there too; if it's missing, extract again. So must
    /// the package itself on desktops: the elevated guard checks and extracts it again on its own (<see cref="ElevatedCoreStore"/>).
    /// Android runs the executables shipped inside the APK and keeps no package.
    /// </summary>
    public bool IsInstalled => (!OperatingSystem.IsAndroid() || EasyTierRelease.SignatureAllowsInstall)
        && File.Exists(CorePath) && File.Exists(CliPath)
        && (!OperatingSystem.IsWindows() || Asset.DriverName is not { } driver || File.Exists(Path.Combine(InstallDir, driver)))
        && (OperatingSystem.IsAndroid() || File.Exists(PackagePath));

    /// <summary>A copy of the checked package, kept for the elevated guard when it didn't come from the bundled one.</summary>
    public string KeptPackagePath => Path.Combine(_dataDir, "easytier", EasyTierRelease.InstallTag, Asset.Name);

    /// <summary>
    /// The package the elevated guard checks and runs easytier-core from: the kept copy when it is intact, otherwise the
    /// bundled one. A kept copy that is not the pinned package (cut short by a crash, or changed since) is passed over, so
    /// it can't shadow a good bundled package, and without one the component counts as missing and is installed again.
    /// </summary>
    public string PackagePath => KeptPackageIsIntact() ? KeptPackagePath : BundledPath;

    /// <summary>Kept packages already found intact, by path, with the size and write time they had then.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, DateTime Written)> IntactKept = new(PathComparer);

    /// <summary>Whether the kept package is the pinned one; hashed once per change of the file, not on every look.</summary>
    private bool KeptPackageIsIntact()
    {
        try
        {
            var info = new FileInfo(KeptPackagePath);
            if (!info.Exists || info.Length != Asset.Size) return false;
            var stamp = (info.Length, info.LastWriteTimeUtc);
            if (IntactKept.TryGetValue(info.FullName, out var known) && known == stamp) return true;
            using (var stream = File.OpenRead(info.FullName))
                if (Convert.ToHexStringLower(SHA256.HashData(stream)) != Asset.Sha256) return false;
            IntactKept[info.FullName] = stamp;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Copies the checked package to <see cref="KeptPackagePath"/> through a temporary file in the same folder and then
    /// replaces it in one step, so an interrupted copy never leaves a partial package under the kept name.
    /// </summary>
    private void KeepPackage(string checkedZip)
    {
        var temp = KeptPackagePath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.Copy(checkedZip, temp, overwrite: true);
            File.Move(temp, KeptPackagePath, overwrite: true);
        }
        finally { TryDelete(temp); }
    }

    /// <summary>下载来源，按尝试顺序排列。</summary>
    public IReadOnlyList<(string Name, string Url)> Sources => _sources ?? EasyTierRelease.Sources(Asset, SourceChain.PrefersMirrors());

    /// <summary>
    /// One lock per install folder, shared by every installer in this process: installers are created per use, and two
    /// first-time installs would otherwise share the same download file and temporary extract folder.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> InstallLocks = new(PathComparer);

    /// <summary>Paths that differ only in case are the same folder on Windows and (by default) macOS.</summary>
    internal static StringComparer PathComparer => OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    internal SemaphoreSlim InstallLock => InstallLocks.GetOrAdd(Path.TrimEndingDirectorySeparator(Path.GetFullPath(InstallDir)), _ => new SemaphoreSlim(1, 1));

    /// <summary>
    /// Tests only: awaited first thing once <see cref="EnsureAsync"/> or <see cref="ImportAsync"/> holds the install lock,
    /// so a test can hold a real install there and watch the next caller wait. Always null in the app.
    /// </summary>
    internal Func<CancellationToken, Task>? WhileLockedForTests { get; set; }

    private Task WhileLocked(CancellationToken ct) => WhileLockedForTests?.Invoke(ct) ?? Task.CompletedTask;

    /// <summary>progress 的 CurrentFile 是正在尝试的来源名。</summary>
    public async Task EnsureAsync(IProgress<DownloadProgress>? progress = null, CancellationToken ct = default)
    {
        // Checked only under the lock: mid-install the files can already be in place before they are made runnable.
        var gate = InstallLock;
        await gate.WaitAsync(ct);
        try
        {
            await WhileLocked(ct);
            // Another install may have finished while this one waited.
            if (IsInstalled)
            {
                RemoveOldInstalls();
                return;
            }
            if (OperatingSystem.IsAndroid())
                throw new InvalidDataException(L.T("mobile.game.component_missing"));
            await InstallAsync(progress, ct);
        }
        finally { gate.Release(); }
    }

    private async Task InstallAsync(IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        var failures = new List<EasyTierSourceFailure>();

        if (File.Exists(BundledPath))
        {
            progress?.Report(new DownloadProgress(0, 1, 0, L.T("core.mp.component.source.bundled")));
            try
            {
                await InstallFromZipAsync(BundledPath, ct);
                return;
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                failures.Add(new(L.T("core.mp.component.source.bundled"), Describe(e)));
            }
        }

        // 固定的下载位置：中断后 .part 留着，换源、重试或下次打开都能接着下。
        var zip = Path.Combine(_dataDir, "easytier", "download", Asset.Name);
        foreach (var (name, url) in Sources)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new DownloadProgress(0, 1, 0, name));
            try
            {
                await _downloader.DownloadOneAsync(new DownloadItem(url, zip, null, Asset.Size),
                    new Progress<long>(b => progress?.Report(new DownloadProgress(0, 1, b, name))), ct);
                await InstallFromZipAsync(zip, ct);
                TryDelete(zip);
                return;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                failures.Add(new(name, Describe(e)));
                // 内容不对就整个丢掉，不能拿坏数据给下一个源续传。
                if (e is InvalidDataException)
                {
                    TryDelete(zip);
                    TryDelete(zip + ".part");
                    TryDelete(zip + ".part.state");
                }
            }
        }

        var lines = string.Join(Environment.NewLine, failures.Select(f => L.F("core.mp.component.sourcefailed", f.Source, f.Reason)));
        throw new EasyTierInstallException(L.F("core.mp.component.allfailed", lines, Asset.Name), failures);
    }

    /// <summary>用户手动选的安装包：同样要求大小和 SHA-256 与固定值一致。</summary>
    public async Task ImportAsync(string zipPath, CancellationToken ct = default)
    {
        if (OperatingSystem.IsAndroid())
        {
            await EnsureAsync(ct: ct);
            return;
        }
        var gate = InstallLock;
        await gate.WaitAsync(ct);
        try
        {
            await WhileLocked(ct);
            await InstallFromZipAsync(zipPath, ct);
        }
        finally { gate.Release(); }
    }

    private async Task InstallFromZipAsync(string zip, CancellationToken ct)
    {
        var length = new FileInfo(zip).Length;
        if (length != Asset.Size)
            throw new InvalidDataException(L.F("core.mp.component.wrongpackage", Asset.Name, Asset.Size, length));
        await using (var stream = File.OpenRead(zip))
        {
            var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
            if (hash != Asset.Sha256)
                throw new InvalidDataException(L.F("core.mp.component.hashfailed", hash));
        }
        // Once release keys are built in, the pinned build must also carry enough trustee release signatures (JayTrust.ReleaseNeed).
        if (!EasyTierRelease.SignatureAllowsInstall)
            throw new InvalidDataException(L.F("core.mp.component.unsigned", UpdateCheck.Explain(EasyTierRelease.Signature.Verdict)));
        Extract(zip, InstallDir, Asset);
        MakeExecutable(CorePath);
        MakeExecutable(CliPath);
        // Keep the checked package for the elevated guard, unless it is the bundled one (which stays where it is).
        var full = Path.GetFullPath(zip);
        if (full != Path.GetFullPath(BundledPath) && full != Path.GetFullPath(KeptPackagePath)) KeepPackage(full);
        // A kept copy that is no longer intact would only shadow the bundled package once it is fixed; drop it.
        else if (full == Path.GetFullPath(BundledPath) && File.Exists(KeptPackagePath) && !KeptPackageIsIntact()) TryDelete(KeptPackagePath);
        if (!IsInstalled) throw new InvalidDataException(L.T("core.mp.component.missingexecutable"));
        RemoveOldInstalls();
    }

    /// <summary>Install folders of earlier builds: <c>2.4.5</c> (upstream) or <c>2.6.4-jay-0123456789ab</c>.</summary>
    private static readonly System.Text.RegularExpressions.Regex OldInstallName =
        new(@"^\d+\.\d+\.\d+(-jay-[0-9a-f]{12})?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>A partial download is only removed when no Jay has touched it for this long (an older Jay may still be downloading it).</summary>
    internal static readonly TimeSpan StaleDownloadAge = TimeSpan.FromDays(1);

    /// <summary>Tests: the full paths of the running EasyTier programs, or null when one could not be read.</summary>
    internal Func<IReadOnlyList<string>?>? RunningForTest { get; init; }

    /// <summary>Tests: whether another Jay process runs on this computer.</summary>
    internal Func<bool>? OtherJayRunningForTest { get; init; }

    /// <summary>
    /// Once this build is installed: removes the install folders of earlier builds and their downloads, which nothing uses
    /// any more. Skipped while another Jay runs at all: an older Jay may be about to start a build it has just installed
    /// (no EasyTier program runs from it yet, or its core runs from the guard's protected copy), and nothing here can tell.
    /// Also skipped while any EasyTier program runs from an old folder, or when a running one can't be checked. Work
    /// folders under <c>easytier/</c> are never touched: only folders named like a version are.
    /// </summary>
    internal void RemoveOldInstalls()
    {
        try
        {
            var root = Path.Combine(_dataDir, "easytier");
            if (!Directory.Exists(root)) return;
            var old = Directory.EnumerateDirectories(root)
                .Where(d => Path.GetFileName(d) is var name && name != EasyTierRelease.InstallTag && OldInstallName.IsMatch(name)
                    && (File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0)
                .Select(Path.GetFullPath).ToList();
            if (old.Count > 0 && !(OtherJayRunningForTest ?? OtherJayRunning)())
            {
                var running = (RunningForTest ?? RunningEasyTier)();
                if (running is null) return;
                foreach (var dir in old)
                {
                    var prefix = dir + Path.DirectorySeparatorChar;
                    if (running.Any(p => p.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))) continue;
                    try { Directory.Delete(dir, recursive: true); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
            }
            // Temporary copies of the kept package that a crash left behind.
            var current = Path.Combine(root, EasyTierRelease.InstallTag);
            if (Directory.Exists(current))
                foreach (var file in Directory.EnumerateFiles(current, Asset.Name + ".tmp-*"))
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) >= StaleDownloadAge) TryDelete(file);
            var downloads = Path.Combine(root, "download");
            if (!Directory.Exists(downloads)) return;
            foreach (var file in Directory.EnumerateFiles(downloads, "easytier-*"))
            {
                var name = Path.GetFileName(file);
                if (name == Asset.Name || name.StartsWith(Asset.Name + ".", StringComparison.Ordinal)) continue;
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < StaleDownloadAge) continue;
                TryDelete(file);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Whether another process runs the same program as this one (another Jay window, an older Jay, or an elevated guard).
    /// Errors count as yes, so the cleanup waits for a later start.
    /// </summary>
    private static bool OtherJayRunning()
    {
        try
        {
            if (Environment.ProcessPath is not { } self) return true;
            var others = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(self));
            var found = false;
            foreach (var process in others)
            {
                using (process) found |= process.Id != Environment.ProcessId;
            }
            return found;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return true;
        }
    }

    /// <summary>Paths of the running easytier-core and easytier-cli programs; null when any of them can't be read.</summary>
    private static IReadOnlyList<string>? RunningEasyTier()
    {
        var paths = new List<string>();
        foreach (var name in new[] { "easytier-core", "easytier-cli" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    try
                    {
                        if (process.MainModule?.FileName is not { } path) return null;
                        paths.Add(Path.GetFullPath(path));
                    }
                    catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
                    {
                        return null;
                    }
                }
            }
        }
        return paths;
    }

    /// <summary>把异常说成人话：超时不要显示成“操作已取消”。</summary>
    public static string Describe(Exception e) => e switch
    {
        OperationCanceledException or TimeoutException => L.T("common.request_timeout"),
        HttpRequestException { StatusCode: { } status } => L.F("core.mp.component.httpstatus", (int)status),
        HttpRequestException { InnerException: { } inner } => inner.Message,
        IOException { InnerException: OperationCanceledException or TimeoutException } => L.T("common.request_timeout"),
        _ => e.Message,
    };

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>安装包里文件放在一层子文件夹下，拍平到安装目录。</summary>
    internal static void Extract(string zipPath, string target, EasyTierRelease.Asset asset)
    {
        var temp = target + ".tmp";
        if (Directory.Exists(temp)) Directory.Delete(temp, true);
        Directory.CreateDirectory(temp);
        using (var zip = ZipFile.OpenRead(zipPath)) ExtractEntries(zip, temp, asset);
        if (Directory.Exists(target)) Directory.Delete(target, true);
        Directory.Move(temp, target);
    }

    /// <summary>The files Jay uses from a package, flattened into <paramref name="dir"/> (also used by the elevated guard).</summary>
    internal static void ExtractEntries(ZipArchive zip, string dir, EasyTierRelease.Asset asset)
    {
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.EndsWith('/')) continue;
            var name = Path.GetFileName(entry.FullName);
            if (name.Length == 0 || name.Contains("..")) continue;
            // 只要命令行程序、它们用的库和 WinDivert 驱动文件（完整局域网模式转发广播用）；网页控制台用不到。
            if (name != asset.CoreName && name != asset.CliName && name != asset.DriverName
                && !name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                && !name.EndsWith(".so", StringComparison.Ordinal)
                && !name.EndsWith(".dylib", StringComparison.Ordinal)) continue;
            entry.ExtractToFile(Path.Combine(dir, name), true);
        }
    }

    private static void MakeExecutable(string path)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(path)) return;
        File.SetUnixFileMode(path, File.GetUnixFileMode(path)
            | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
    }
}

/// <summary>一次联机会话的参数。</summary>
public sealed record EasyTierOptions(
    RoomCode Room,
    bool IsHost,
    IReadOnlyList<string> Peers,
    int RpcPort,
    int? LocalForwardPort = null,
    IReadOnlyList<string>? Listeners = null,
    string? MachineId = null,
    bool Tun = false,
    int? LocalChatPort = null,
    bool AllowExit = false,
    string? ExitNode = null,
    IReadOnlyList<string>? ExtraArgs = null,
    IReadOnlyList<(int Local, int Remote)>? ExtraForwards = null)
{
    /// <summary>封装模式下加入方：本机这个端口经 EasyTier 转发到房主的封装端口（游戏和聊天都走它）。</summary>
    public int? LocalTunnelPort { get; init; }
    /// <summary>
    /// Member of a room that splits: one local port per leg, in leg order, each forwarded over that leg's own EasyTier
    /// network to the host's leg port (<see cref="Transport.SplitSettings.LegPort"/>). Null when the paths aren't set up;
    /// game and chat then use one path (or fail in a Strict room).
    /// </summary>
    public IReadOnlyList<int>? LocalSplitPorts { get; init; }
    /// <summary>
    /// Host of a room that splits: the leg ports, bound by <see cref="EasyTierSession.Start"/> before EasyTier starts.
    /// Null when they couldn't be bound; the leg ports are then not opened to the room and no extra instance starts.
    /// </summary>
    public Transport.SplitLegReservation? HostSplitLegs { get; init; }
    /// <summary>The session found a leg port taken (Auto): the transport then doesn't bind the leg ports either.</summary>
    public bool HostSplitLegsBusy { get; init; }
    /// <summary>邀请房间的加入方：远程控制连房主用的本机端口（不建网卡时经 EasyTier 或封装通道转到房主的 47662）。</summary>
    public int? LocalRemotePort { get; init; }
    /// <summary>允许房间里的人经自己“仅游戏”转发（只开 SOCKS5，不用建网卡）。</summary>
    public bool AllowProxy { get; init; }
    /// <summary>“仅游戏”转发经过的成员（虚拟 IP）。</summary>
    public string? ProxyExit { get; init; }
    /// <summary>本机给游戏用的 SOCKS5 端口。</summary>
    public int? LocalSocksPort { get; init; }
    /// <summary>不建网卡时：本机这个端口经 EasyTier 转发到出口成员的封装 / SOCKS5 端口。</summary>
    public int? LocalExitPort { get; init; }
    /// <summary>直连房间的房主：对加入方提供测速端口。</summary>
    public bool ServesSpeedTest { get; init; }
    /// <summary>直连桥实际使用或正在探测的 IPv4 承载地址；消费出口时须先保护它们的原路由。</summary>
    public IReadOnlyList<string> DirectUnderlayAddresses { get; init; } = [];
    /// <summary>当前有 IPv6 直连承载；现有全局出口门禁只支持明确识别的 IPv4 承载。</summary>
    public bool DirectUnderlayUsesIpv6 { get; init; }

    /// <summary>
    /// The IPv4 addresses a relay named by a domain resolved to when the exit was chosen (see <see cref="ExitRelays"/>);
    /// keyed by host name. The exit's route plan protects these as relay underlay.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> RelayAddresses { get; init; } = new Dictionary<string, IReadOnlyList<string>>();

    /// <summary>The peers as configured, before <see cref="ExitRelays"/> pinned domain relays to addresses.</summary>
    public IReadOnlyList<string>? ConfiguredPeers { get; init; }

    /// <summary>
    /// Carry this member's forwarded TCP streams (game, chat, tunnel) over EasyTier's QUIC proxy instead of its
    /// user-space TCP stack, whose small window caps one connection at roughly 15 KB per round trip without a TUN device.
    /// On by default since the 2026-11-10 real-device test (Korea to New Zealand: about 0.05 → 0.88 MB/s); setting
    /// <see cref="EasyTierArgs.QuicProxyVariable"/> to "0" turns it off. The other side needs nothing (EasyTier accepts
    /// QUIC-proxied streams by default) and the port whitelist still applies.
    /// </summary>
    public bool QuicProxy { get; init; } = EasyTierArgs.QuicProxyRequested;
}

public static class EasyTierArgs
{
    /// <summary>Developer switch for the QUIC proxy: "0" turns it off (it is on by default).</summary>
    public const string QuicProxyVariable = "AMBER_ET_QUIC";

    public static bool QuicProxyRequested => QuicProxyFrom(System.Environment.GetEnvironmentVariable(QuicProxyVariable));

    internal static bool QuicProxyFrom(string? value) => value?.Trim() != "0";

    /// <summary>房主固定用这个虚拟地址，加入方用同网段的随机地址。</summary>
    public const string HostIp = "10.233.144.1";
    public const string Subnet = "10.233.144.";

    /// <summary>
    /// 两边都用不建虚拟网卡的模式（--no-tun），不需要管理员权限，也不装驱动。
    /// 加入方把本机端口转发到房主虚拟地址上的游戏端口；房主那边由 EasyTier 把发往自己虚拟地址的连接交给本机端口。
    /// 默认不监听公网端口（--no-listener），避免弹防火墙；连不通时数据经中继节点转发。
    /// </summary>
    /// <summary>easytier-core 的环境变量名：房间密钥（2.6.4 的 --network-secret 也认这个环境变量）。</summary>
    public const string SecretVariable = "ET_NETWORK_SECRET";

    /// <summary>消费出口使用独立网卡名，守护只信任本次启动后新出现的 Wintun GUID。</summary>
    /// Linux 的网卡名不能有空格、最长 15 个字符，所以用 amberlan；macOS 的 utun 网卡由系统编号，不能自己起名（见 <see cref="DeviceNameArgs"/>）。
    public static string DeviceName(EasyTierOptions options) => OperatingSystem.IsWindows()
        ? options.ExitNode is null ? "Amber LAN" : $"Amber LAN-{options.RpcPort}"
        : options.ExitNode is null ? "amberlan" : $"amberlan-{options.RpcPort}";

    /// <summary>完整局域网模式下给 easytier-core 的网卡参数。广播转发（--enable-udp-broadcast-relay）EasyTier 只在 Windows 上实现，Mac/Linux 由 Jay 的守护自己转发（见 UnixBroadcastRelay）。</summary>
    internal static IEnumerable<string> DeviceNameArgs(EasyTierOptions o)
    {
        if (OperatingSystem.IsMacOS()) return [];
        if (OperatingSystem.IsWindows()) return ["--dev-name", DeviceName(o), "--enable-udp-broadcast-relay"];
        return ["--dev-name", DeviceName(o)];
    }

    /// <summary>经环境变量传给 easytier-core 的值。</summary>
    public static Dictionary<string, string> Environment(EasyTierOptions o) => new() { [SecretVariable] = o.Room.EasyTierSecret };

    /// <summary>
    /// The STUN servers easytier-core asks for this computer's public address (for direct connections): Jay's documented
    /// list (<see cref="Stun.DefaultServers"/>). Without it, EasyTier uses its own built-in list, which includes hosts read
    /// from a DNS TXT record that someone else controls.
    /// The same list goes to --stun-servers-v6, and EasyTier keeps only the IPv6 (AAAA) answers there. Of the three hosts,
    /// only stun.cloudflare.com has an AAAA record (looked up 2026-11-14); the other two have none. Whether
    /// it answers STUN over IPv6 is unverified: the lookup machine had no IPv6 route.
    /// </summary>
    internal static IEnumerable<string> StunArgs()
    {
        var list = string.Join(',', Stun.DefaultServers);
        return ["--stun-servers=" + list, "--stun-servers-v6=" + list];
    }

    public static List<string> Build(EasyTierOptions o)
    {
        // 房间密钥不放命令行（别的程序能读到进程命令行，开了命令行审计还会记进系统日志），经环境变量 ET_NETWORK_SECRET 传，见 Environment。
        var args = new List<string>
        {
            "--network-name", o.Room.EasyTierNetworkName,
            "--ipv4", o.IsHost ? HostIp : Subnet + JoinerHost(o),
            "--rpc-portal", $"127.0.0.1:{o.RpcPort}",
            "--hostname", o.IsHost ? "amber-host" : "amber-guest",
            "--instance-name", $"amber-{(o.IsHost ? "host" : "guest")}-{o.RpcPort}",
            "--multi-thread",
            "--latency-first",
        };
        args.AddRange(StunArgs());
        // 默认不建虚拟网卡；完整局域网模式才建（要管理员权限和 wintun）。
        if (!o.Tun) args.Add("--no-tun");
        // 完整局域网模式下转发本机游戏发出的 UDP 广播，很多游戏靠广播找局域网房间（EasyTier 的这个功能只在 Windows 上、要管理员权限，正好这个模式已经有；
        // Mac/Linux 上由 root 守护自己转发）。
        else args.AddRange(DeviceNameArgs(o));
        // Only useful without a TUN device; with one the kernel's TCP stack is used anyway.
        if (!o.Tun && o.QuicProxy) args.Add("--enable-quic-proxy");
        // 出口节点：两边都要用户明确打开。允许别人经自己上网的一方加 --enable-exit-node；
        // 要经别人上网的一方把所有流量导进虚拟网卡，所以必须是完整局域网模式。
        if (o.AllowExit) args.Add("--enable-exit-node");
        if (o.ExitNode is { } exit)
        {
            if (!o.Tun) throw new ArgumentException(L.T("core.mp.component.exitrequireslan"));
            if (!System.Net.IPAddress.TryParse(exit, out var ip) || !exit.StartsWith(Subnet, StringComparison.Ordinal)) throw new ArgumentException(L.F("core.mp.component.invalidexit", exit));
            args.AddRange(["--exit-nodes", ip.ToString()]);
            // --exit-nodes 只选择虚拟网内的下一跳，不会接管系统流量。
            // 两条 /1 优先于物理默认路由；提权守护在启动前保护承载，退出时随本次 TUN 释放。
            _ = ExitNetworkPlan.Create(o);
            args.AddRange(["--manual-routes", "0.0.0.0/1", "128.0.0.0/1"]);
            // DNS 由本次出口租约按接口快照恢复，不继承 EasyTier Magic DNS 的全局环境开关。
            args.AddRange(["--accept-dns", "false"]);
            // 回环桥模式不能让 EasyTier 在未保护的公网地址上另建 P2P 连接。
            if (!(o.ExtraArgs?.Contains("--disable-p2p") ?? false))
                args.Add("--disable-p2p");
        }
        if (o.MachineId is { } id) args.AddRange(["--machine-id", id]);
        foreach (var peer in o.Peers.Where(p => !string.IsNullOrWhiteSpace(p))) args.AddRange(["--peers", peer.Trim()]);
        if (o.Listeners is { Count: > 0 } listeners) foreach (var l in listeners) args.AddRange(["--listeners", l]);
        else args.Add("--no-listener");
        // EasyTier 默认把出站连接绑到物理网卡上，连本机回环地址会报 10049；节点在本机时（自测、或者节点和游戏在同一台电脑）关掉绑定。
        if (o.Peers.Concat(o.Listeners ?? []).Any(IsLoopback)) args.AddRange(["--bind-device", "false"]);
        else if (o.ExitNode is not null) args.AddRange(["--bind-device", "true"]);
        if (o.ExtraArgs is { } extra) args.AddRange(extra);
        // 不建网卡时，EasyTier 会把别的成员发到本机虚拟地址的连接交给本机同一端口——不限制的话，
        // 房间里的人（自己改 EasyTier 参数就行）能连到本机回环上的任何服务，包括 EasyTier 自己的管理端口。
        // 所以只放行这台电脑在这次联机里真正提供的端口；UDP 都不需要。完整局域网模式本来就是要互通，不限制。
        if (!o.Tun)
        {
            // 端口用逗号连在一个参数里（EasyTier 2.6.4 的写法）。
            args.AddRange(["--tcp-whitelist", string.Join(',', ServedPorts(o).Select(p => p.ToString(System.Globalization.CultureInfo.InvariantCulture)))]);
            args.AddRange(["--udp-whitelist", "1"]);
            args.AddRange(["--rpc-portal-whitelist", "127.0.0.1/32"]);
        }
        if (!o.IsHost && !o.Tun && o.Room.Tunnel.Wraps)
        {
            // 封装模式：游戏和聊天都由 Amber 先封装，再经这一个转发连到房主的封装端口。
            var tunnel = o.LocalTunnelPort ?? throw new ArgumentException(L.T("core.mp.transport.join_port_required"));
            args.AddRange(["--port-forward", $"tcp://127.0.0.1:{tunnel}/{HostIp}:{Transport.TunnelSettings.Port}"]);
            // Split rooms: leg 0 runs over this network too, to its own host port. The other legs use the extra instances.
            if (SplitsOnThisInstance(o) && o.LocalSplitPorts is { Count: > 0 } legs)
                args.AddRange(["--port-forward", $"tcp://127.0.0.1:{legs[0]}/{HostIp}:{Transport.SplitSettings.LegPort(0)}"]);
        }
        else if (!o.IsHost && !o.Tun)
        {
            var local = o.LocalForwardPort ?? throw new ArgumentException(L.T("core.mp.component.forwardrequired"));
            args.AddRange(["--port-forward", $"tcp://127.0.0.1:{local}/{HostIp}:{o.Room.Port}"]);
            // 房间聊天：本机另一个端口转发到房主的聊天服务。
            if (o.LocalChatPort is { } chat) args.AddRange(["--port-forward", $"tcp://127.0.0.1:{chat}/{HostIp}:{RoomChat.Port}"]);
            // 邀请房间的远程控制：本机另一个端口转发到房主的远程控制服务。
            if (o.LocalRemotePort is { } remote && o.Room.FromInvite) args.AddRange(["--port-forward", $"tcp://127.0.0.1:{remote}/{HostIp}:{RemoteControl.RemoteHub.Port}"]);
        }
        if (!o.Tun && o.ProxyExit is { } proxyExit)
        {
            if (!System.Net.IPAddress.TryParse(proxyExit, out _) || !proxyExit.StartsWith(Subnet, StringComparison.Ordinal)) throw new ArgumentException(L.F("core.mp.exit.invalid_virtual_ip", proxyExit));
            var exitLocal = o.LocalExitPort ?? throw new ArgumentException(L.T("core.mp.transport.exit_port_required"));
            var exitPort = o.Room.Tunnel.Wraps ? Transport.TunnelSettings.Port : Transport.TunnelSettings.PlainSocksPort;
            args.AddRange(["--port-forward", $"tcp://127.0.0.1:{exitLocal}/{proxyExit}:{exitPort}"]);
        }
        if (!o.IsHost)
        {
            foreach (var (local, remote) in o.ExtraForwards ?? []) args.AddRange(["--port-forward", $"tcp://127.0.0.1:{local}/{HostIp}:{remote}"]);
        }
        return args;
    }

    /// <summary>
    /// 这台电脑经 EasyTier 对房间提供的 TCP 端口。房主：封装模式只有封装端口，通用模式是游戏端口和聊天端口；直连房间再加测速端口；
    /// 允许别人借自己转发时加上转发端口。什么都不提供时放一个不会有人听的端口（列表不能空，空的等于不限制）。
    /// </summary>
    public static IReadOnlyList<int> ServedPorts(EasyTierOptions o)
    {
        var ports = new SortedSet<int>();
        if (o.IsHost)
        {
            if (o.Room.Tunnel.Wraps) ports.Add(Transport.TunnelSettings.Port);
            else
            {
                ports.Add(o.Room.Port);
                ports.Add(RoomChat.Port);
                if (o.Room.FromInvite) ports.Add(RemoteControl.RemoteHub.Port);
            }
            // Split rooms: leg 0 of each split connection arrives over this network on its own port, opened only when this
            // machine holds the leg ports (never a port another program is using).
            if (SplitsOnThisInstance(o) && o.HostSplitLegs is not null) ports.Add(Transport.SplitSettings.LegPort(0));
            if (o.ServesSpeedTest) ports.Add(SpeedTestServer.Port);
        }
        if (o.AllowProxy) ports.Add(o.Room.Tunnel.Wraps ? Transport.TunnelSettings.Port : Transport.TunnelSettings.PlainSocksPort);
        if (ports.Count == 0) ports.Add(1);
        return [.. ports];
    }

    /// <summary>The room splits and this session takes part (wrapped invite room, not full-LAN mode).</summary>
    internal static bool SplitsOnThisInstance(EasyTierOptions o) => o.Room.FromInvite && o.Room.Tunnel.Wraps && o.Room.Split.Enabled && !o.Tun;

    /// <summary>这次会话里本机的虚拟 IP。</summary>
    public static string VirtualIp(EasyTierOptions o) => o.IsHost ? HostIp : Subnet + JoinerHost(o);

    private static bool IsLoopback(string url) =>
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) && (u.IsLoopback || u.Host == "localhost");

    /// <summary>
    /// The last part of a joiner's address: the one the host handed out with the knock approval, so members don't clash;
    /// otherwise derived from the machine id the caller passes (callers make a new one for every session).
    /// </summary>
    internal static int JoinerHost(EasyTierOptions o) => o.Room.MemberHost ?? JoinerHost(o.MachineId);

    /// <summary>
    /// 2–254 from the given machine id (or the computer's name when there is none). Callers pass a fresh id per session,
    /// so this is random per session, not stable per machine, and two members can land on the same value.
    /// </summary>
    internal static int JoinerHost(string? machineId)
    {
        var seed = machineId ?? System.Environment.MachineName;
        var hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(seed));
        return 2 + hash[0] % 253;
    }

    public static int FreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

/// <summary>对端信息（easytier-cli peer 的输出）。</summary>
public sealed record PeerInfo(string Hostname, string Ip, string Cost, double? LatencyMs, string? Tunnel);

/// <summary>一次运行中的联机会话（普通模式或完整局域网模式）。</summary>
public interface IEasyTierSession : IDisposable
{
    EasyTierOptions Options { get; }
    bool HasExited { get; }
    IReadOnlyList<string> RecentOutput { get; }
    Task<List<PeerInfo>> PeersAsync(CancellationToken ct = default);
}

/// <summary>运行中的 easytier-core。Dispose 时结束进程；Windows 上用作业对象保证 Amber 崩溃时它也会被关掉。</summary>
public sealed class EasyTierSession : IEasyTierSession
{
    private readonly Process _process;
    private readonly string _cliPath;
    private readonly int _rpcPort;
    private readonly IDisposable? _job;
    private readonly Queue<string> _output = new();

    public EasyTierOptions Options { get; }
    public bool HasExited => _process.HasExited;
    public event Action<string>? Output;

    /// <summary>The extra instances of a room that splits (null when this session doesn't split).</summary>
    public SplitPathGroup? SplitPaths { get; private set; }

    private EasyTierSession(Process process, string cliPath, EasyTierOptions options, ProcessJob? job)
    {
        _process = process;
        _cliPath = cliPath;
        _rpcPort = options.RpcPort;
        _job = job;
        Options = options;
    }

    public IReadOnlyList<string> RecentOutput { get { lock (_output) return _output.ToList(); } }

    public static EasyTierSession Start(EasyTierInstaller installer, EasyTierOptions options, string workDir)
    {
        options = WithSplitLegs(options, out var legsBusy);
        EasyTierSession session;
        try
        {
            var (process, job) = Launch(installer.CorePath, EasyTierArgs.Build(options), EasyTierArgs.Environment(options), workDir);
            session = new EasyTierSession(process, installer.CliPath, options, job);
            process.OutputDataReceived += (_, e) => session.OnLine(e.Data);
            process.ErrorDataReceived += (_, e) => session.OnLine(e.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch
        {
            options.HostSplitLegs?.Dispose();
            throw;
        }
        if (legsBusy) session.OnLine(L.T("core.mp.split.ports_busy"));
        try
        {
            session.SplitPaths = SplitPathGroup.Start(installer, options, workDir, session.PeersAsync, session.OnLine);
        }
        catch
        {
            session.Dispose();
            throw;
        }
        return session;
    }

    /// <summary>
    /// A host of a room that splits binds its leg ports first, so EasyTier opens them to the room only when this machine
    /// holds them. A taken port: Auto goes on without splitting (<paramref name="busy"/>), Strict doesn't start.
    /// Options carried over from an earlier session never keep that session's ports.
    /// </summary>
    internal static EasyTierOptions WithSplitLegs(EasyTierOptions options, out bool busy, IReadOnlyList<int>? ports = null)
    {
        busy = false;
        options = options with { HostSplitLegs = null, HostSplitLegsBusy = false };
        if (!options.IsHost || !EasyTierArgs.SplitsOnThisInstance(options)) return options;
        var split = options.Room.Split;
        var legs = Transport.SplitLegReservation.TryReserve(split.Paths, ports: ports);
        if (legs is null)
        {
            if (Transport.SplitLegReservation.NeedsLegs(split)) throw Transport.SplitLegReservation.Busy(split);
            busy = true;
            return options with { HostSplitLegsBusy = true };
        }
        return options with { HostSplitLegs = legs };
    }

    /// <summary>启动 easytier-core（密钥经环境变量传）；Windows 上放进作业对象。输出要调用方开始读。</summary>
    internal static (Process Process, ProcessJob? Job) Launch(string corePath, IEnumerable<string> args, IReadOnlyDictionary<string, string> environment, string workDir)
    {
        Directory.CreateDirectory(workDir);
        EasyTierProcessTracker.Cleanup(workDir, corePath, EasyTierProcessGuard.WatcherExecutable);
        var info = new ProcessStartInfo(corePath)
        {
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) info.ArgumentList.Add(a);
        ApplyEnvironment(info, environment);
        // Mac/Linux：经看门脚本启动，Jay 崩溃或被 kill -9 后一两秒内 easytier-core 跟着结束（不用等下次开房间时清理）。
        EasyTierProcessGuard.Wrap(info);
        var process = Process.Start(info) ?? throw new InvalidOperationException(L.T("core.mp.component.startfailed"));
        // 记录的是实际启动的程序（套了看门脚本时是 sh），清理时按它核对，结束整棵进程树。
        EasyTierProcessTracker.Track(process, workDir, EasyTierProcessGuard.TrackedExecutable(info));
        Amber.Core.Diagnostics.ExitTrail.TrackProcess($"easytier ({Path.GetFileName(Path.TrimEndingDirectorySeparator(workDir))})", process);
        ProcessJob? job = null;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                job = new ProcessJob();
                job.Add(process);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                if (OperatingSystem.IsWindows()) job?.Dispose();
                job = null;
            }
        }
        return (process, job);
    }

    /// <summary>
    /// Drops every inherited ET_* variable (easytier-core reads its options from them) and then adds only the given ones,
    /// matching the elevated hosts, which pass nothing but the room secret.
    /// </summary>
    internal static void ApplyEnvironment(ProcessStartInfo info, IReadOnlyDictionary<string, string> environment)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var name in info.Environment.Keys.Where(k => k.StartsWith("ET_", comparison)).ToList())
            info.Environment.Remove(name);
        foreach (var (name, value) in environment) info.Environment[name] = value;
    }

    private void OnLine(string? line)
    {
        if (line is null) return;
        lock (_output)
        {
            _output.Enqueue(line);
            if (_output.Count > 200) _output.Dequeue();
        }
        Output?.Invoke(line);
    }

    /// <summary>用 easytier-cli 查对端列表。查询失败返回空列表。</summary>
    public Task<List<PeerInfo>> PeersAsync(CancellationToken ct = default) => QueryPeersAsync(_cliPath, _rpcPort, ct);

    internal static async Task<List<PeerInfo>> QueryPeersAsync(string cliPath, int rpcPort, CancellationToken ct)
    {
        var text = await RunCliAsync(cliPath, ["-p", $"127.0.0.1:{rpcPort}", "-o", "json", "peer"], ct);
        return text is null ? [] : ParsePeers(text);
    }

    internal static Task<string?> NodeInfoAsync(string cliPath, int rpcPort, CancellationToken ct) =>
        RunCliAsync(cliPath, ["-p", $"127.0.0.1:{rpcPort}", "-o", "json", "node"], ct);

    internal static async Task<bool> AddConnectorAsync(string cliPath, int rpcPort, string url, CancellationToken ct) =>
        await RunCliAsync(cliPath, ["-p", $"127.0.0.1:{rpcPort}", "connector", "add", url], ct) is not null;

    internal static List<PeerInfo> ParsePeers(string json)
    {
        var result = new List<PeerInfo>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var array = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement
                : doc.RootElement.TryGetProperty("peers", out var p) ? p : default;
            if (array.ValueKind != JsonValueKind.Array) return result;
            foreach (var e in array.EnumerateArray())
            {
                var latency = Str(e, "lat_ms") ?? Str(e, "latency_ms");
                result.Add(new PeerInfo(
                    Str(e, "hostname") ?? "",
                    Str(e, "ipv4") ?? Str(e, "ip") ?? "",
                    Str(e, "cost") ?? "",
                    double.TryParse(latency, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ms) ? ms : null,
                    Str(e, "tunnel_proto") ?? Str(e, "tunnel")));
            }
        }
        catch (JsonException)
        {
            // 格式不认识就当没有对端。
        }
        return result;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        } : null;

    private static async Task<string?> RunCliAsync(string cliPath, IEnumerable<string> args, CancellationToken ct)
    {
        var info = new ProcessStartInfo(cliPath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        Process? process = null;
        try
        {
            process = Process.Start(info);
            if (process is null) return null;
            // Drain stderr too: a full stderr pipe would block the CLI until the timeout.
            _ = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var text = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode == 0 ? text : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or OperationCanceledException or IOException)
        {
            // Timed out or cancelled: end the CLI. The multiplayer page polls every 2 s, so a hung RPC would otherwise leave
            // a growing pile of stuck easytier-cli processes behind.
            try { if (process is { HasExited: false }) process.Kill(); }
            catch (Exception killError) when (killError is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            if (ct.IsCancellationRequested) throw;
            return null;
        }
        finally
        {
            process?.Dispose();
        }
    }

    public void Dispose()
    {
        SplitPaths?.Dispose();
        SplitPaths = null;
        // Leg ports the transport never took over.
        Options.HostSplitLegs?.Dispose();
        try
        {
            EasyTierProcessGuard.Stop(_process);
            _process.WaitForExit(3000);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        _process.Dispose();
        _job?.Dispose();
    }
}

/// <summary>大厅的参数：只为敲门存在的第二个 EasyTier 网络（名字和密钥从邀请码里的大厅密钥派生）。</summary>
/// <param name="ListenUdpPort">房主：在本机回环的这个 UDP 端口上监听（直连桥把还没批准的加入方转发到这里）。不设时不监听。</param>
public sealed record LobbyOptions(string Name, string Secret, bool IsHost, IReadOnlyList<string> Peers, int RpcPort, int? LocalKnockPort = null, int? ListenUdpPort = null)
{
    public override string ToString() => "LobbyOptions";
}

/// <summary>
/// 大厅的 easytier-core 参数。和房间的实例完全分开：另一个网段（10.234.0.0/24，房主固定 .1）、另一个管理端口，不建网卡、不监听公网端口。
/// 房主只放行敲门端口 47660（不建网卡时 EasyTier 把发往房主大厅地址的连接交给本机 127.0.0.1:47660）；加入方什么都不放行，只把本机一个端口转发到房主的敲门端口。
/// </summary>
public static class LobbyArgs
{
    public const string HostIp = "10.234.0.1";
    public const string Subnet = "10.234.0.";

    public static Dictionary<string, string> Environment(LobbyOptions o) => new() { [EasyTierArgs.SecretVariable] = o.Secret };

    public static List<string> Build(LobbyOptions o)
    {
        var args = new List<string>
        {
            "--network-name", o.Name,
            "--ipv4", o.IsHost ? HostIp : Subnet + RandomNumberGenerator.GetInt32(2, 255),
            "--rpc-portal", $"127.0.0.1:{o.RpcPort}",
            "--hostname", o.IsHost ? "jay-lobby-host" : "jay-lobby-guest",
            "--instance-name", $"jay-lobby-{(o.IsHost ? "host" : "guest")}-{o.RpcPort}",
            // 和房间的实例用不同的机器标识，免得在节点上互相顶掉。
            "--machine-id", Guid.NewGuid().ToString(),
            "--no-tun",
            "--latency-first",
        };
        args.AddRange(EasyTierArgs.StunArgs());
        // 直连房间的房主：只在本机回环上监听，给直连桥用；其他情况不监听。
        if (o.IsHost && o.ListenUdpPort is { } listen) args.AddRange(["--listeners", $"udp://127.0.0.1:{listen.ToString(System.Globalization.CultureInfo.InvariantCulture)}"]);
        else args.Add("--no-listener");
        foreach (var peer in o.Peers.Where(p => !string.IsNullOrWhiteSpace(p))) args.AddRange(["--peers", peer.Trim()]);
        if ((o.IsHost && o.ListenUdpPort is not null) || o.Peers.Any(p => Uri.TryCreate(p.Trim(), UriKind.Absolute, out var u) && (u.IsLoopback || u.Host == "localhost")))
            args.AddRange(["--bind-device", "false"]);
        args.AddRange(["--tcp-whitelist", o.IsHost ? KnockProtocol.Port.ToString(System.Globalization.CultureInfo.InvariantCulture) : "1"]);
        args.AddRange(["--udp-whitelist", "1"]);
        args.AddRange(["--rpc-portal-whitelist", "127.0.0.1/32"]);
        if (!o.IsHost)
        {
            var local = o.LocalKnockPort ?? throw new ArgumentException(L.T("core.mp.component.forwardrequired"));
            args.AddRange(["--port-forward", $"tcp://127.0.0.1:{local}/{HostIp}:{KnockProtocol.Port}"]);
        }
        return args;
    }
}

/// <summary>运行中的大厅 easytier-core。</summary>
public sealed class EasyTierLobby : IDisposable
{
    private readonly Process _process;
    private readonly IDisposable? _job;
    private readonly string _cliPath;
    private readonly Queue<string> _output = new();

    public LobbyOptions Options { get; }
    public bool HasExited => _process.HasExited;
    public event Action<string>? Output;

    private EasyTierLobby(Process process, ProcessJob? job, string cliPath, LobbyOptions options)
    {
        _process = process;
        _job = job;
        _cliPath = cliPath;
        Options = options;
    }

    public IReadOnlyList<string> RecentOutput { get { lock (_output) return _output.ToList(); } }

    public static EasyTierLobby Start(EasyTierInstaller installer, LobbyOptions options, string workDir)
    {
        var (process, job) = EasyTierSession.Launch(installer.CorePath, LobbyArgs.Build(options), LobbyArgs.Environment(options), workDir);
        var lobby = new EasyTierLobby(process, job, installer.CliPath, options);
        process.OutputDataReceived += (_, e) => lobby.OnLine(e.Data);
        process.ErrorDataReceived += (_, e) => lobby.OnLine(e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return lobby;
    }

    private void OnLine(string? line)
    {
        if (line is null) return;
        lock (_output)
        {
            _output.Enqueue(line);
            if (_output.Count > 200) _output.Dequeue();
        }
        Output?.Invoke(line);
    }

    public Task<List<PeerInfo>> PeersAsync(CancellationToken ct = default) => EasyTierSession.QueryPeersAsync(_cliPath, Options.RpcPort, ct);

    public void Dispose()
    {
        try
        {
            EasyTierProcessGuard.Stop(_process);
            _process.WaitForExit(3000);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        _process.Dispose();
        _job?.Dispose();
    }
}
