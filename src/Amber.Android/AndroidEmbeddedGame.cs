using Android.Content;
using Amber.Core.Auth;
using Amber.Core.Game;
using Amber.Core.Install;
using Amber.Core.Launch;
using Amber.Core.Localization;
using Amber.Core.Net;
using Amber.Mobile;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Amber.Android;

internal readonly record struct AndroidGameInstallProgress(InstallStage Stage, int Completed, int Total, long Bytes, IReadOnlyList<string>? ActiveFiles);

internal sealed record AndroidPreparedGame(
    string RuntimeRoot,
    string WorkingDirectory,
    string NativeRoot,
    bool Sdl,
    string? AngleRoot,
    string? LegacyGraphicsRoot,
    EmbeddedJavaInvocation Invocation);

/// <summary>Installs Mojang files and prepares the same launch command used by desktop Jay for an embedded JVM.</summary>
internal static class AndroidEmbeddedGame
{
    /// <summary>
    /// Fetches the small Mojang version metadata before Android chooses which embedded Java
    /// runtime to install. A fresh profile has no local version JSON yet, so treating a missing
    /// file as Java 21 would install the wrong runtime for Java 25 clients.
    /// </summary>
    public static async Task<int> PrepareVersionMetadataAsync(
        Context context,
        string versionId,
        IProgress<AndroidGameInstallProgress>? progress,
        CancellationToken ct)
    {
        versionId = GameDirectory.CheckId(versionId);
        var gameDirectory = new GameDirectory(Path.Combine(context.FilesDir!.AbsolutePath, "minecraft"));
        using var http = Downloader.CreateHttpClient();
        var downloader = new Downloader(http, SourceChain.Default()) { MaxConcurrency = 8, MaxChunksPerFile = 4 };
        var installer = new VanillaInstaller(downloader, gameDirectory) { Rules = AndroidRules() };
        var forwardedProgress = new Progress<InstallProgress>(value =>
            progress?.Report(new(value.Stage, value.Files.CompletedFiles, value.Files.TotalFiles,
                value.Files.BytesDownloaded, value.Files.ActiveFiles)));
        await installer.PrepareVersionAsync(versionId, forwardedProgress, ct);
        return gameDirectory.ResolveVersion(versionId).JavaVersion?.MajorVersion ?? 8;
    }

    public static bool UsesSdl(Context context, string versionId)
    {
        var directory = new GameDirectory(Path.Combine(context.FilesDir!.AbsolutePath, "minecraft"));
        return directory.ResolveVersion(versionId).Libraries.Any(library =>
            library.Name.StartsWith("org.lwjgl:lwjgl-sdl:", StringComparison.Ordinal));
    }

    public static async Task<AndroidPreparedGame> PrepareAsync(
        Context context,
        LaunchOptions options,
        IProgress<AndroidGameInstallProgress>? progress,
        CancellationToken ct)
    {
        var versionId = GameDirectory.CheckId(options.VersionId);
        var playerName = options.Session.PlayerName;
        if (playerName.Length is < 1 or > 16 || playerName.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_')))
            throw new ArgumentException("Minecraft names must use 1-16 letters, numbers or underscores.");
        var gameRoot = Path.Combine(context.FilesDir!.AbsolutePath, "minecraft");
        var gameDirectory = new GameDirectory(gameRoot);
        var version = gameDirectory.ResolveVersion(versionId);
        var requiredJava = version.JavaVersion?.MajorVersion ?? 8;
        if (!AndroidRuntimeChoice.IsSupported(requiredJava))
            throw new InvalidOperationException(L.T("mobile.runtime.unsupported"));
        var java25 = AndroidRuntimeStore.RequiresJava25(context, versionId);
        if (!AndroidRuntimeStore.IsInstalled(context, java25)) throw new InvalidOperationException("The Android runtime is not installed.");

        using var http = Downloader.CreateHttpClient();
        var downloader = new Downloader(http, SourceChain.Default()) { MaxConcurrency = 8, MaxChunksPerFile = 4 };
        var rules = AndroidRules();
        var installer = new VanillaInstaller(downloader, gameDirectory) { Rules = rules };
        var forwardedProgress = new Progress<InstallProgress>(value =>
            progress?.Report(new(value.Stage, value.Files.CompletedFiles, value.Files.TotalFiles, value.Files.BytesDownloaded, value.Files.ActiveFiles)));
        var runtimeRoot = AndroidRuntimeStore.Root(context, java25);
        await installer.PrepareVersionAsync(versionId, forwardedProgress, ct);
        var installedJava = JavaRuntimeRelease.ReadMajor(runtimeRoot)
            ?? throw new InvalidOperationException(L.T("mobile.runtime.invalid_release"));
        if (installedJava < requiredJava)
            throw new InvalidOperationException(L.F("mobile.runtime.too_old",
                versionId, requiredJava, installedJava));

        await installer.CompleteAsync(versionId, forwardedProgress, ct);
        var workDir = options.WorkingDirectory ?? gameRoot;
        Directory.CreateDirectory(workDir);
        await CreateMobileOptionsIfMissingAsync(workDir, ct);
        OfflineSkinPack.Prepare(gameDirectory, version, workDir, options.Session);

        var sdl = UsesSdl(context, versionId);
        var packagedNativeRoot = context.ApplicationInfo!.NativeLibraryDir!;
        var nativeRoot = AndroidNativeLibraries.ResolveRoot(runtimeRoot, packagedNativeRoot,
            requiredJava, allowPackagedFallback: java25);
        RequireNativeFiles(nativeRoot, AndroidNativeLibraries.RequiredForJava(requiredJava));
        var sdlLibrary = sdl
            ? AndroidNativeLibraries.ResolveWindowLibrary(packagedNativeRoot, nativeRoot, "libSDL3.so")
            : null;
        if (sdlLibrary is not null && !File.Exists(sdlLibrary))
            throw new FileNotFoundException("The Android SDL bridge is missing.", sdlLibrary);
        var glfw = AndroidNativeLibraries.ResolveWindowLibrary(packagedNativeRoot, nativeRoot, "libglfw.so");
        if (!File.Exists(glfw)) throw new FileNotFoundException("The Android GLFW bridge is missing.", glfw);

        var cache = Path.Combine(context.CacheDir!.AbsolutePath, "game");
        Directory.CreateDirectory(cache);
        var lwjgl2 = version.Libraries.Any(library => library.Name.StartsWith("org.lwjgl.lwjgl:lwjgl:2.", StringComparison.Ordinal));
        var lwjglLibraryRoot = nativeRoot;
        if (lwjgl2)
        {
            var abi = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64-v8a" : "x86_64";
            lwjglLibraryRoot = Path.Combine(cache, "lwjgl2", abi);
            Directory.CreateDirectory(lwjglLibraryRoot);
            // LWJGL 2 resolves OpenAL in org.lwjgl.librarypath alongside its JNI library.
            var openAl = Path.Combine(lwjglLibraryRoot, "libopenal.so");
            if (!File.Exists(openAl))
                File.CreateSymbolicLink(openAl, Path.Combine(nativeRoot, "libopenal.so"));
            foreach (var file in new[] { "liblwjgl64.so", "libGL.so.1", "libEGL.so.1" })
                await CopyAssetAsync(context, $"lwjgl2/{abi}/{file}", Path.Combine(lwjglLibraryRoot, file), ct);
        }
        var extraJvm = new List<string>
        {
            "-Djava.home=" + runtimeRoot,
            "-Djava.io.tmpdir=" + cache,
            "-Duser.home=" + context.FilesDir.AbsolutePath,
            "-Dorg.lwjgl.system.allocator=system",
            "-Dorg.lwjgl.librarypath=" + lwjglLibraryRoot,
            "-Dorg.lwjgl.libname=" + Path.Combine(nativeRoot, "liblwjgl.so"),
            "-Dorg.lwjgl.glfw.libname=" + glfw,
            "-Dorg.lwjgl.freetype.libname=" + Path.Combine(nativeRoot, "libfreetype.so"),
            "-Dorg.lwjgl.openal.libname=" + Path.Combine(nativeRoot, "libopenal.so"),
            "-Djay.gl.library=" + Path.Combine(nativeRoot, "libmobileglues.so"),
            "-Djay.minecraft.version=" + versionId,
            "-Djay.minecraft.baseVersion=" + (version.Jar ?? versionId),
        };

        var jna = version.Libraries.FirstOrDefault(library =>
            library.Name.StartsWith("net.java.dev.jna:jna:", StringComparison.Ordinal) && rules.IsAllowed(library.Rules));
        if (jna?.Name == "net.java.dev.jna:jna:5.12.1")
        {
            extraJvm.Add("-Djna.boot.library.name=jayjna512");
            extraJvm.Add("-Djna.boot.library.path=" + packagedNativeRoot);
            extraJvm.Add("-Djna.nounpack=true");
        }
        else if (java25)
        {
            extraJvm.Add("-Djna.boot.library.path=" + nativeRoot);
            extraJvm.Add("-Djna.nounpack=true");
        }
        if (java25)
        {
            extraJvm.Add("-Dorg.lwjgl.spvc.libname=" + Path.Combine(nativeRoot, AndroidNativeLibraries.SpirvCross));
            extraJvm.Add("-Dorg.lwjgl.shaderc.libname=" + Path.Combine(nativeRoot, AndroidNativeLibraries.Shaderc));
        }
        if (lwjgl2) extraJvm.Add("-Djay.lwjgl2=true");
        if (sdl)
        {
            extraJvm.Add("-Dorg.lwjgl.sdl.libname=" + sdlLibrary);
            extraJvm.Add("-Dorg.lwjgl.vulkan.libname=/system/lib64/libvulkan.so");
            extraJvm.Add("-Dorg.lwjgl.opengl.libname=" + Path.Combine(nativeRoot, "libmobileglues.so"));
        }
        else extraJvm.Add("-Dorg.lwjgl.opengl.explicitInit=true");
        var bootstrap = Path.Combine(cache, "jay-runtime-probe.jar");
        await CopyAssetAsync(context, "jay-runtime-probe.jar", bootstrap, ct);
        await CopyAssetAsync(context, "jay-touch-asm.jar", Path.Combine(cache, "jay-touch-asm.jar"), ct);
        if (await HasExactModAsync(workDir, 3060725, "4ECA7E3BB611C8C8CC47B0E47FF50C84F0F7199EBDF4A8BE4DD421C77DF3ED77", ct))
            extraJvm.Add("-Djay.cc.skipUnusedMonitorShader=true");
        var krunchRoot = await PrepareKrunchAsync(context, workDir, cache, packagedNativeRoot, ct);
        if (krunchRoot is not null)
        {
            extraJvm.Add("-Djay.krunch.apk=" + context.ApplicationInfo!.SourceDir);
            // The Android OS, renderer and child physics VM all need memory outside the Java heap.
            if (options.AutoMemory)
            {
                var budget = Math.Max(1024L, (MemoryPlanner.TotalPhysicalMb() - 2560) / 256 * 256);
                options = options with { MaxMemoryMb = (int)Math.Min(options.MaxMemoryMb, budget) };
            }
        }
        extraJvm.Add("-javaagent:" + bootstrap);
        var launcher = new GameLauncher(gameDirectory) { BaseRules = rules };
        var invocation = launcher.BuildEmbeddedInvocation(options with
        {
            JavaPath = Path.Combine(runtimeRoot, "bin", "java"),
            WorkingDirectory = workDir,
            WindowWidth = 1280,
            WindowHeight = 720,
            Fullscreen = true,
            ExtraJvmArgs = [.. options.ExtraJvmArgs, .. extraJvm],
            LauncherName = "Jay Android",
        });
        var compatibility = "";
        if (lwjgl2)
        {
            var directory = Path.Combine(cache, "lwjgl2");
            Directory.CreateDirectory(directory);
            foreach (var jar in new[] { "lwjgl.jar", "lwjgl_util.jar" })
            {
                var path = Path.Combine(directory, jar);
                await CopyAssetAsync(context, "lwjgl2/" + jar, path, ct);
                compatibility += path + Path.PathSeparator;
            }
        }
        // Allow mods to fall back to the ABI-specific JNI libraries shipped in the APK.
        var vmOptions = invocation.VmOptions.Select(value =>
        {
            if (value.StartsWith("-Djava.library.path=", StringComparison.Ordinal))
                return value + Path.PathSeparator + packagedNativeRoot + (krunchRoot is null ? "" : Path.PathSeparator + krunchRoot);
            if (value.StartsWith("-Djava.class.path=", StringComparison.Ordinal))
                return "-Djava.class.path=" + compatibility + value["-Djava.class.path=".Length..] + Path.PathSeparator + bootstrap
                    + (krunchRoot is null ? "" : Path.PathSeparator + Path.Combine(krunchRoot, "client.jar"));
            return value;
        }).ToArray();
        invocation = new EmbeddedJavaInvocation(
            vmOptions,
            sdl ? "nz.work.minecraft.jay.SdlMenuBootstrap" : "nz.work.minecraft.jay.AndroidGameBootstrap",
            [invocation.MainClass, .. invocation.Arguments],
            invocation.TransientDirectory);
        var angleRoot = java25 ? AndroidNativeLibraries.ResolveModernAngleRoot(
            runtimeRoot: nativeRoot, packagedRoot: packagedNativeRoot, gameRoot: workDir,
            emulator: global::Android.OS.Build.Hardware is "ranchu" or "goldfish",
            vulkan12: context.PackageManager?.HasSystemFeature("android.hardware.vulkan.version", (1 << 22) | (2 << 12)) == true) : null;
        return new AndroidPreparedGame(runtimeRoot, workDir, nativeRoot, sdl, angleRoot, lwjgl2 ? lwjglLibraryRoot : null, invocation);
    }

    public static void Run(AndroidPreparedGame game)
    {
        var nativeRoot = game.NativeRoot;
        var mobileGluesRoot = Path.Combine(game.WorkingDirectory, "mobileglues");
        Directory.CreateDirectory(mobileGluesRoot);
        var mobileGlues = Path.Combine(nativeRoot, "libmobileglues.so");
        var angleRoot = game.AngleRoot;
        var legacyRoot = game.LegacyGraphicsRoot;
        if (legacyRoot is not null)
        {
            // Legacy Minecraft uploads packed BGRA pixels into RGBA textures.
            NativeJvmHost.SetEnvironmentVariable("LIBGL_NOBGRA", "1");
        }
        var gl = legacyRoot is null ? mobileGlues : Path.Combine(legacyRoot, "libGL.so.1");
        var egl = legacyRoot is null ? mobileGlues : Path.Combine(legacyRoot, "libEGL.so.1");
        foreach (var (name, value) in new (string Name, string Value)[]
        {
            ("MG_DIR_PATH", mobileGluesRoot),
            ("MG_ANGLE_DIR", angleRoot ?? ""),
            ("JAY_EMULATOR_ANGLE", angleRoot is null ? "0" : "1"),
            ("JAY_EGL_LIBRARY", egl),
            ("JAY_GL_LIBRARY", gl),
            ("SDL_OPENGL_LIBRARY", mobileGlues),
        })
        {
            Environment.SetEnvironmentVariable(name, value);
            NativeJvmHost.SetEnvironmentVariable(name, value);
        }
        if (game.Sdl)
        {
            // SDL and LWJGL must resolve GL entry points through the very same provider.
            SdlTouchInput.SetHint("SDL_OPENGL_LIBRARY", mobileGlues);
            SdlTouchInput.SetHint("SDL_EGL_LIBRARY", mobileGlues);
        }
        Directory.SetCurrentDirectory(game.WorkingDirectory);

        var cpp = Path.Combine(game.RuntimeRoot, "lib", "libc++_shared.so");
        if (File.Exists(cpp) && NativeJvmHost.Preload(cpp) is { } dependencyError)
            throw new InvalidOperationException($"Could not load libc++_shared.so: {dependencyError}");
        var error = NativeJvmHost.LoadRuntime(Path.Combine(game.RuntimeRoot, "lib", "server", "libjvm.so"));
        if (error is not null) throw new InvalidOperationException(error);
        foreach (var library in new[] { "libjava.so", "libjli.so", "libnet.so", "libnio.so" })
        {
            var path = Path.Combine(game.RuntimeRoot, "lib", library);
            error = NativeJvmHost.Preload(path);
            if (error is not null) throw new InvalidOperationException($"Could not load {library}: {error}");
        }
        if (legacyRoot is not null)
        {
            foreach (var library in new[] { "libawt.so", "libawt_headless.so", "libjawt.so" })
            {
                var path = Path.Combine(game.RuntimeRoot, "lib", library);
                var failure = NativeJvmHost.Preload(path);
                if (failure is not null) throw new InvalidOperationException($"{library}: {failure}");
            }
        }
        error = legacyRoot is null ? NativeJvmHost.PreloadLocal(gl) : NativeJvmHost.Preload(gl);
        if (error is not null) throw new InvalidOperationException($"Could not load {gl}: {error}");
        var (_, environment) = NativeJvmHost.Create(game.Invocation.VmOptions);
        NativeJvmHost.RunMain(environment, game.Invocation.MainClass, game.Invocation.Arguments);
    }

    private static RuleEvaluator AndroidRules() => new()
    {
        OsName = "linux",
        Arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x86_64",
    };

    private static void RequireNativeFiles(string root, IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            var path = Path.Combine(root, name);
            if (!File.Exists(path)) throw new FileNotFoundException("The Android game runtime is incomplete.", path);
        }
    }

    private static async Task<string?> PrepareKrunchAsync(Context context, string workDir, string cache,
        string nativeRoot, CancellationToken ct)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.Arm64) return null;
        if (!await HasExactModAsync(workDir, 13825774, "3E32913A84BF7094E2D28903F5EA0D2B4B885D9E25286ED72ECF477A289AE5CA", ct))
            return null;
        var bridge = Path.Combine(nativeRoot, "libjaykrunchbridge.so");
        if (!File.Exists(bridge)) throw new FileNotFoundException("Missing Android Krunch bridge.", bridge);
        var directory = Path.Combine(cache, "krunch-7db6a103f1");
        Directory.CreateDirectory(directory);
        var link = Path.Combine(directory, "libKrunchJni.so");
        if (new FileInfo(link).LinkTarget != bridge)
        {
            var temp = link + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.CreateSymbolicLink(temp, bridge);
                File.Move(temp, link, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
        await CopyAssetAsync(context, "krunch/client.jar", Path.Combine(directory, "client.jar"), ct);
        return directory;
    }

    private static async Task<bool> HasExactModAsync(string workDir, long size, string expected, CancellationToken ct)
    {
        var mods = Path.Combine(workDir, "mods");
        if (!Directory.Exists(mods)) return false;
        foreach (var mod in Directory.EnumerateFiles(mods, "*.jar"))
        {
            if (new FileInfo(mod).Length != size) continue;
            await using var stream = File.OpenRead(mod);
            if (Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)) == expected) return true;
        }
        return false;
    }

    private static async Task CopyAssetAsync(Context context, string asset, string destination, CancellationToken ct)
    {
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using var input = context.Assets!.Open(asset);
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 32 * 1024, true))
                await input.CopyToAsync(output, ct);
            File.SetUnixFileMode(temporary, UnixFileMode.UserRead);
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static async Task CreateMobileOptionsIfMissingAsync(string gameRoot, CancellationToken ct)
    {
        var path = Path.Combine(gameRoot, "options.txt");
        var marker = Path.Combine(gameRoot, MobileGameOptions.MigrationMarkerName);
        var existing = File.Exists(path) ? await File.ReadAllTextAsync(path, ct) : null;
        var defaultLanguage = L.MinecraftCodes.TryGetValue(L.Language, out var minecraftLanguage)
            ? minecraftLanguage
            : "zh_cn";
        var prepared = MobileGameOptions.Prepare(
            existing,
            migrateLegacyScale: !File.Exists(marker),
            defaultLanguage);
        if (!string.Equals(existing, prepared, StringComparison.Ordinal))
            await File.WriteAllTextAsync(path, prepared, ct);
        if (!File.Exists(marker))
            await File.WriteAllTextAsync(marker, "2" + Environment.NewLine, ct);
    }
}
