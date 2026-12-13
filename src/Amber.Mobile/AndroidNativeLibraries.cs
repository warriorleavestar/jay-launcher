namespace Amber.Mobile;

internal static class AndroidNativeLibraries
{
    public const string Shaderc = "libshaderc.so";
    public const string SpirvCross = "libspirv-cross.so";

    private static readonly string[] Java21 =
    [
        "liblwjgl.so",
        "liblwjgl_opengl.so",
        "liblwjgl_stb.so",
        "libfreetype.so",
        "libopenal.so",
        "libmobileglues.so",
    ];

    private static readonly string[] Java25 =
    [
        .. Java21,
        "liblwjgl_vma.so",
        "libjnidispatch.so",
        Shaderc,
        SpirvCross,
    ];

    public static IReadOnlyList<string> RequiredForJava(int javaMajor) =>
        javaMajor >= 25 ? Java25 : Java21;

    public static string ResolveRoot(string runtimeRoot, string packagedRoot, int javaMajor, bool allowPackagedFallback)
    {
        var runtimeNative = Path.Combine(runtimeRoot, "native");
        if (!allowPackagedFallback || RequiredForJava(javaMajor).All(name => File.Exists(Path.Combine(runtimeNative, name))))
            return runtimeNative;
        return packagedRoot;
    }

    // The APK owns the Android window lifecycle. Keep its bridge on upgrades even if
    // a previously installed Java runtime has an older copy of the same library.
    public static string ResolveWindowLibrary(string packagedRoot, string runtimeRoot, string name)
    {
        var packaged = Path.Combine(packagedRoot, name);
        return File.Exists(packaged) ? packaged : Path.Combine(runtimeRoot, name);
    }

    public static string ResolveTerrainRenderer(string packagedRoot, string nativeRoot, bool java25, bool lwjgl2)
    {
        var renderer = Path.Combine(packagedRoot, "libjayterrain.so");
        return !java25 && !lwjgl2 && File.Exists(renderer)
            ? renderer
            : Path.Combine(nativeRoot, "libmobileglues.so");
    }

    public static string? ResolveModernAngleRoot(string runtimeRoot, string packagedRoot,
        string gameRoot, bool emulator, bool vulkan12)
    {
        var root = FindAngleRoot(runtimeRoot, packagedRoot);
        if (emulator || root is null) return root;
        if (!vulkan12) return null;

        var marker = Path.Combine(gameRoot, ".jay-angle-recovery");
        var options = Path.Combine(gameRoot, "options.txt");
        // Minecraft clears this flag once startup completes. After an interrupted
        // startup, try the other backend. A clean start keeps the previous choice.
        var usedAngle = File.Exists(marker);
        var interrupted = File.Exists(options) && File.ReadLines(options).Contains("startedCleanly:false");
        if (!interrupted) return usedAngle ? root : null;
        if (usedAngle)
        {
            File.Delete(marker);
            return null;
        }
        File.WriteAllText(marker, "1");
        return root;
    }

    private static string? FindAngleRoot(
        string runtimeNativeRoot,
        string packagedLibraryRoot)
    {
        foreach (var root in new[] { runtimeNativeRoot, packagedLibraryRoot })
        {
            if (File.Exists(Path.Combine(root, "libEGL_angle.so")) &&
                File.Exists(Path.Combine(root, "libGLESv2_angle.so")))
                return root;
        }
        return null;
    }
}
