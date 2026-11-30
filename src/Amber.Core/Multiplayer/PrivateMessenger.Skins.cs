using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Amber.Core.Multiplayer;

public sealed partial class PrivateMessenger
{
    public const int SkinBytes = 64 * 64 * 4;
    private const int SkinChunk = 2048;
    private readonly ConcurrentDictionary<string, SkinRequest> _skinRequests = new();
    private readonly Dictionary<string, DateTime> _lastSkinReply = [];
    private sealed class SkinRequest(string name)
    {
        public string Name { get; } = name;
        public string Id { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        public TaskCompletionSource<byte[]?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public byte[] Pixels { get; } = new byte[SkinBytes];
        public int Offset;
    }

    // Only the already decoded pixels of our own selected offline account are offered.
    public Func<(string Name, byte[] Pixels)?>? RoomSkinProvider { get; set; }

    public async Task<byte[]?> RequestRoomSkinAsync(RosterEntry peer, CancellationToken ct)
    {
        if (!SkinPlayerName(peer.Name) || !AllowsFile(SkinBytes)) return null;
        var request = new SkinRequest(peer.Name);
        if (!_skinRequests.TryAdd(peer.Fingerprint, request)) return null;
        try
        {
            if (!await SendAsync(peer.Fingerprint, new JsonObject { ["t"] = "skin?", ["id"] = request.Id }, ct)) return null;
            return await request.Result.Task.WaitAsync(TimeSpan.FromSeconds(12), ct);
        }
        catch (TimeoutException) { return null; }
        finally { _skinRequests.TryRemove(peer.Fingerprint, out _); }
    }

    private static bool SkinPlayerName(string name) => name.Length is >= 1 and <= 16 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    private async Task HandleSkinAsync(PrivateFrame frame, string type, string id, JsonObject body)
    {
        if (!AllowsFile(SkinBytes)) return;
        var from = frame.FromFingerprint;
        if (type == "skin?")
        {
            if (_lastSkinReply.TryGetValue(from, out var last) && Clock() - last < TimeSpan.FromSeconds(4)) return;
            _lastSkinReply[from] = Clock();
            if (RoomSkinProvider?.Invoke() is not { Pixels.Length: SkinBytes } skin) return;
            for (var offset = 0; offset < SkinBytes; offset += SkinChunk)
            {
                var part = new JsonObject { ["t"] = "skin", ["id"] = id, ["name"] = skin.Name, ["offset"] = offset,
                    ["pixels"] = Convert.ToBase64String(skin.Pixels, offset, SkinChunk) };
                if (!await SendAsync(from, part, _cts.Token)) return;
            }
            return;
        }
        if (!_skinRequests.TryGetValue(from, out var req) || id != req.Id || req.Name != frame.FromName
            || body["name"]?.GetValue<string>() != req.Name || body["offset"]?.GetValue<int>() != req.Offset
            || req.Offset >= SkinBytes || body["pixels"]?.GetValue<string>() is not { Length: 2732 } encoded) return;
        if (!Convert.TryFromBase64String(encoded, req.Pixels.AsSpan(req.Offset, SkinChunk), out var count) || count != SkinChunk) return;
        req.Offset += count;
        if (req.Offset == SkinBytes) req.Result.TrySetResult(req.Pixels);
    }
}
