using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Amber.Core.Auth;
using Amber.Core.Content;
using Amber.Core.Game;

namespace Amber.Core.Launch;

/// <summary>A local resource pack for the vanilla default texture chosen for this offline UUID.</summary>
public static class OfflineSkinPack
{
    private static readonly string[] Skins = ["alex", "ari", "efe", "kai", "makena", "noor", "steve", "sunny", "zuri"];
    private const string Prefix = "jay-local-skin-";
    private const string Marker = "jay-local-skin-v1";

    public static void Prepare(GameDirectory directory, VersionJson version, string workDir, GameSession session)
    {
        var packs = Path.Combine(workDir, "resourcepacks");
        if (session.LocalSkinFile is null && !Directory.Exists(packs)) return;
        string? selected = null;
        if (session is { UserType: "legacy", LocalSkinFile: { } skin })
        {
            var jarId = version.Jar ?? version.Id;
            using var jar = ZipFile.OpenRead(directory.VersionJarPath(jarId));
            var key = Texture(jar, session.Uuid);
            if (key is not null)
            {
                var format = Format(jar, jarId);
                var bytes = File.ReadAllBytes(skin);
                var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
                var name = $"{Prefix}{session.Uuid:N}-{format.Major}-{format.Minor}-{digest}.zip";
                Directory.CreateDirectory(packs);
                WritePack(Path.Combine(packs, name), key, bytes, format);
                selected = format.Major < 4 ? name : "file/" + name;
            }
        }
        ResourcePackOptions.SelectLocalSkin(workDir, selected, entry => IsOurs(packs, entry));
    }

    private static bool IsOurs(string packs, string entry)
    {
        var name = entry.StartsWith("file/", StringComparison.Ordinal) ? entry[5..] : entry;
        if (!name.StartsWith(Prefix, StringComparison.Ordinal) || !name.EndsWith(".zip", StringComparison.Ordinal)
            || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.'))) return false;
        try
        {
            using var archive = ZipFile.OpenRead(Path.Combine(packs, name));
            return archive.Comment == Marker;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }

    private static string? Texture(ZipArchive jar, Guid uuid)
    {
        Span<byte> bytes = stackalloc byte[16];
        uuid.TryWriteBytes(bytes, bigEndian: true, out _);
        int hash = 0;
        for (int i = 0; i < 16; i += 4) hash ^= BinaryPrimitives.ReadInt32BigEndian(bytes[i..]);
        var slot = (hash % 18 + 18) % 18;
        const string root = "assets/minecraft/textures/entity/";
        var modern = root + $"player/{(slot < 9 ? "slim" : "wide")}/{Skins[slot % 9]}.png";
        if (jar.GetEntry(modern) != null) return modern;
        var classic = root + ((hash & 1) != 0 && jar.GetEntry(root + "alex.png") != null ? "alex.png" : "steve.png");
        return jar.GetEntry(classic) != null ? classic : null;
    }

    private static (int Major, int Minor) Format(ZipArchive jar, string version)
    {
        if (jar.GetEntry("version.json") is { } entry)
        {
            using var reader = entry.Open();
            var pack = JsonNode.Parse(reader)?["pack_version"] as JsonObject;
            if (pack?["resource_major"] is JsonValue major)
                return (major.GetValue<int>(), pack["resource_minor"]?.GetValue<int>() ?? 0);
            if (pack?["resource"] is JsonValue value) return (value.GetValue<int>(), 0);
        }
        return (PackFormat.Expected(version) ?? 1, 0);
    }

    private static void WritePack(string path, string texture, byte[] bytes, (int Major, int Minor) format)
    {
        if (File.Exists(path))
        {
            if (IsOurs(Path.GetDirectoryName(path)!, Path.GetFileName(path))) return;
            throw new IOException("Resource pack filename already in use.");
        }
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var archive = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                archive.Comment = Marker;
                using (var image = archive.CreateEntry(texture).Open()) image.Write(bytes);
                using var metadata = new StreamWriter(archive.CreateEntry("pack.mcmeta").Open());
                var pack = new JsonObject { ["description"] = "Jay · Local skin" };
                if (format.Major >= 65)
                {
                    pack["min_format"] = new JsonArray(format.Major, format.Minor);
                    pack["max_format"] = new JsonArray(format.Major, format.Minor);
                }
                else pack["pack_format"] = format.Major;
                metadata.Write(new JsonObject { ["pack"] = pack }.ToJsonString());
            }
            try { File.Move(temp, path); }
            catch (IOException) when (IsOurs(Path.GetDirectoryName(path)!, Path.GetFileName(path))) { }
        }
        finally { File.Delete(temp); }
    }
}
