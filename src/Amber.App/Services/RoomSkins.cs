using Amber.Core.Auth;
using Amber.Core.Launch;
using Amber.Core.Multiplayer;
using SkiaSharp;

namespace Amber.App.Services;

/// <summary>Per-launcher projection of room cosmetics, readable by the JVM. No account credentials live here.</summary>
public sealed class RoomSkins
{
    private readonly Lazy<string> _root = new(() => Directory.CreateTempSubdirectory("jay-room-skin-").FullName);
    private string Pixels => Path.Combine(_root.Value, "players");

    public LaunchOptions Enable(LaunchOptions options)
    {
        var jar = Path.Combine(_root.Value, "room-skin.jar");
        if (!File.Exists(jar))
        {
            using var input = typeof(GameLauncher).Assembly.GetManifestResourceStream("Amber.Core.room-skin.jar")!;
            using var output = File.Create(jar);
            input.CopyTo(output);
        }
        var sandbox = options.Sandbox;
        if (options.Session.LocalSkinFile is { } local && Decode(local) is { } self)
        {
            var own = Path.Combine(_root.Value, "own");
            Directory.CreateDirectory(own);
            File.WriteAllBytes(Path.Combine(own, options.Session.Uuid + ".rgba"), self);
        }
        return options with
        {
            Session = options.Session with { LocalSkinFile = null },
            ExtraJvmArgs = [.. options.ExtraJvmArgs, "-javaagent:" + jar + "=" + Pixels],
            Sandbox = sandbox with { ExtraReadOnly = [.. sandbox.ExtraReadOnly, _root.Value] },
        };
    }

    public static byte[]? Decode(string path)
    {
        using var input = File.OpenRead(path);
        using var codec = SKCodec.Create(input);
        if (codec is null || codec.Info.Width != 64 || codec.Info.Height != 64) return null;
        using var image = new SKBitmap(new SKImageInfo(64,64,SKColorType.Rgba8888,SKAlphaType.Unpremul));
        return codec.GetPixels(image.Info,image.GetPixels()) == SKCodecResult.Success ? image.GetPixelSpan().ToArray() : null;
    }

    public void Put(string name, byte[] pixels)
    {
        if (pixels.Length != PrivateMessenger.SkinBytes) return;
        Directory.CreateDirectory(Pixels);
        var path = Path.Combine(Pixels, OfflineAccount.OfflineUuid(name) + ".rgba");
        var temp = path + ".tmp";
        try { File.WriteAllBytes(temp, pixels); File.Move(temp, path, true); }
        finally { File.Delete(temp); }
    }

    public void Remove(string name)
    {
        if (_root.IsValueCreated && Directory.Exists(Pixels)) File.Delete(Path.Combine(Pixels, OfflineAccount.OfflineUuid(name) + ".rgba"));
    }

    public void Clear()
    {
        if (_root.IsValueCreated && Directory.Exists(Pixels))
            foreach (var file in Directory.GetFiles(Pixels, "*.rgba")) File.Delete(file);
    }
}
