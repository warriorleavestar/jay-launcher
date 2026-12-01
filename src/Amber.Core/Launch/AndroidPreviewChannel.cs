namespace Amber.Core.Launch;

/// <summary>Only Android preview APKs enroll in this channel. Its signer cannot authorize a stable update.</summary>
public static class AndroidPreviewChannel
{
    public const string Feed = "https://api.github.com/repos/Frison-Krison/jay-android-preview/releases/latest";
    public static long InstalledBuild { get; private set; }
    public static string? DisplayVersion { get; private set; }

    public static void Configure(long build, string displayVersion)
    {
        if (build <= 0 || !Version.TryParse(displayVersion, out _))
            throw new ArgumentException("Invalid Android package version.");
        InstalledBuild = build;
        DisplayVersion = displayVersion;
    }

    internal static TrustList Trust()
    {
        using var stream = typeof(AndroidPreviewChannel).Assembly.GetManifestResourceStream("Jay.AndroidPreview.PublicKey")!;
        using var reader = new StreamReader(stream);
        return new TrustList([Convert.FromBase64String(reader.ReadToEnd().Trim())], 1);
    }

    internal static int BuildOf(string tag) =>
        tag.StartsWith('v') && Version.TryParse(tag[1..], out var version) && tag == $"v{version}"
            ? Math.Max(0, version.Revision) : 0;

    public static string StateDirectory(string dataDir) => Path.Combine(dataDir, "android-preview-updates");
}
