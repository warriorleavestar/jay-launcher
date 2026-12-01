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

    public static string? ResolveEmulatorAngleRoot(
        string runtimeNativeRoot,
        string packagedLibraryRoot,
        bool emulator)
    {
        if (!emulator) return null;
        foreach (var root in new[] { runtimeNativeRoot, packagedLibraryRoot })
        {
            if (File.Exists(Path.Combine(root, "libEGL_angle.so")) &&
                File.Exists(Path.Combine(root, "libGLESv2_angle.so")))
                return root;
        }
        return null;
    }
}
