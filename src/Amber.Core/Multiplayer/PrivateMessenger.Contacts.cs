using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Amber.Core.Multiplayer.Contacts;

namespace Amber.Core.Multiplayer;

public sealed partial class PrivateMessenger
{
    private readonly ConcurrentDictionary<(string Peer, string Id), TaskCompletionSource<bool>> _contactAcks = new();

    // Return true when the active room accepts the frame for delivery to its contact book.
    public Func<byte[], MailMessage, Task<bool>>? ContactReceiver { get; set; }

    public async Task<bool> SendRoomContactAsync(MailMessage message, CancellationToken ct)
    {
        if (!message.IsContactExchange) return false;
        var peer = MemberIdentity.FingerprintOf(message.To);
        if (_keyOf(peer) is not { } key || !key.AsSpan().SequenceEqual(message.To)) return false;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        var ack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slot = (peer, message.IdHex);
        if (!_contactAcks.TryAdd(slot, ack)) return false;
        try
        {
            var body = new JsonObject { ["t"] = "contact", ["mail"] = Convert.ToBase64String(message.ToBytes()) };
            if (!await SendAsync(peer, body, linked.Token)) return false;
            // Old clients ignore unknown frames. A successful socket write alone would claim a request was delivered.
            return await ack.Task.WaitAsync(TimeSpan.FromSeconds(5), linked.Token);
        }
        catch (TimeoutException) { return false; }
        finally { _contactAcks.TryRemove(slot, out _); }
    }

    private async Task HandleRoomContactAsync(PrivateFrame frame, string type, string? id, JsonObject body)
    {
        if (_keyOf(frame.FromFingerprint) is not { } key || !key.AsSpan().SequenceEqual(frame.FromPublicKey)) return;
        if (type == "contact-ack")
        {
            if (id is { Length: MailMessage.IdLength * 2 } && _contactAcks.TryGetValue((frame.FromFingerprint, id), out var ack))
                ack.TrySetResult(true);
            return;
        }
        if (body["mail"]?.GetValue<string>() is not { Length: > 0 and <= 4096 } encoded) return;
        var mail = MailMessage.FromBytes(Convert.FromBase64String(encoded));
        if (mail is not { IsContactExchange: true } || !mail.To.AsSpan().SequenceEqual(_me.PublicKey)
            || ContactReceiver is not { } receive || !await receive(key, mail)) return;
        await SendAsync(frame.FromFingerprint, new JsonObject { ["t"] = "contact-ack", ["id"] = mail.IdHex }, _cts.Token);
    }
}
