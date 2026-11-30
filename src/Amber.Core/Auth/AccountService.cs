using System.Buffers.Binary;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using Amber.Core.Localization;
using Amber.Core.Net;

namespace Amber.Core.Auth;

/// <summary>启动时要用的身份：会话信息 + 外置登录需要的额外 JVM 参数。</summary>
public sealed record ResolvedSession(GameSession Session, IReadOnlyList<string> ExtraJvmArgs);

/// <summary>把账号变成可启动的会话，必要时刷新令牌并保存。</summary>
public sealed class AccountService(HttpClient http, AccountStore store, string dataDir, Func<string?> clientIdProvider)
{
    public AccountStore Store { get; } = store;

    /// <summary>用户配置里的 Client ID 优先，其次环境变量，都没有时用内置的默认值。</summary>
    public string? MicrosoftClientId
    {
        get
        {
            var configured = clientIdProvider();
            if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
            var env = Environment.GetEnvironmentVariable(MicrosoftAuth.ClientIdEnvironmentVariable);
            return string.IsNullOrWhiteSpace(env) ? MicrosoftAuth.DefaultClientId : env.Trim();
        }
    }

    public MicrosoftAuth CreateMicrosoftAuth() =>
        new(http, MicrosoftClientId ?? throw new InvalidOperationException(L.T("core.auth.microsoft.missingclientid")));

    // 外置登录用自己的 HttpClient：不自动跟随跳转（见 ExternalAuth）。
    public ExternalAuth External { get; } = new(ExternalAuth.CreateHttpClient());

    public Account AddOffline(string name)
    {
        var account = new Account { Kind = AccountKind.Offline, Name = name.Trim(), Uuid = OfflineAccount.OfflineUuid(name.Trim()) };
        Store.AddOrUpdate(account);
        return account;
    }

    public async Task<ResolvedSession> ResolveAsync(Account account, CancellationToken ct = default)
    {
        switch (account.Kind)
        {
            case AccountKind.Offline:
                return new ResolvedSession(OfflineAccount.Create(account.Name) with { LocalSkinFile = LocalSkinFile(account) }, []);

            case AccountKind.Microsoft:
                await CreateMicrosoftAuth().RefreshAsync(account, ct);
                Store.Save();
                return new ResolvedSession(
                    new GameSession(account.Name, account.Uuid, account.AccessToken!, "msa", account.Xuid, MicrosoftClientId ?? ""), []);

            case AccountKind.External:
                // 旧版本存下的 http 服务器：启动时说清楚原因和怎么办（不只在账号页提示）。
                if (ExternalAuth.HasInsecureServer(account)) throw new InvalidOperationException(L.F("core.auth.external.insecure_saved", account.Name));
                await External.EnsureValidAsync(account, ct);
                Store.Save();
                var metadata = await External.GetMetadataAsync(account.ServerUrl!, ct);
                var jar = await new AuthlibInjector(http, Path.Combine(dataDir, "authlib-injector")).EnsureJarAsync(ct);
                return new ResolvedSession(
                    new GameSession(account.Name, account.Uuid, account.AccessToken!, "mojang"),
                    AuthlibInjector.JvmArgs(jar, account.ServerUrl!, metadata));

            default:
                throw new ArgumentOutOfRangeException(nameof(account));
        }
    }

    private const int MaxSkinBytes = 4 * 1024 * 1024;
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static async Task<byte[]> ReadSkinPngAsync(Stream png, bool offline, bool slim, CancellationToken ct = default)
    {
        var bytes = await ReadCappedAsync(png, MaxSkinBytes, SkinStallTimeout, ct);
        ValidateSkin(bytes, offline, slim);
        return bytes;
    }

    private static void ValidateSkin(byte[] bytes, bool offline, bool slim)
    {
        var height = bytes.Length >= 24 ? BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20)) : 0;
        if (bytes.Length is < 45 or > MaxSkinBytes || !bytes.AsSpan().StartsWith(PngSignature)
            || !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8) || !bytes.AsSpan()[^8..^4].SequenceEqual("IEND"u8)
            || BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16)) != 64
            || (height != 64 && (height != 32 || slim || offline)))
            throw new InvalidDataException(L.T(offline ? "accounts.skin.offline_invalid" : "accounts.skin.invalid"));
    }

    public async Task ImportSkinAsync(Account account, byte[] bytes, bool slim, CancellationToken ct = default)
    {
        if (account.Kind is not (AccountKind.Microsoft or AccountKind.Offline)) throw new ArgumentException(nameof(account));
        var offline = account.Kind == AccountKind.Offline;
        ValidateSkin(bytes, offline, slim);
        if (offline)
        {
            var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var folder = Path.Combine(dataDir, "skins", "local");
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, digest + ".png");
            await CacheFile.SaveAsync(file, bytes, saved => saved.AsSpan().SequenceEqual(bytes), MaxSkinBytes, ct);
            account.LocalSkinDigest = digest;
            Store.Save();
            return;
        }

        using var login = NetworkPolicy.Scope(NetworkCategory.Login);
        await ResolveAsync(account, ct);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(slim ? "slim" : "classic"), "variant");
        var image = new ByteArrayContent(bytes);
        image.Headers.ContentType = new("image/png");
        form.Add(image, "file", "skin.png");
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.minecraftservices.com/minecraft/profile/skins") { Content = form };
        request.Headers.Authorization = new("Bearer", account.AccessToken);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var active = ActiveSkin(await response.Content.ReadAsStringAsync(ct));
        if (active is null)
        {
            using var lookup = new HttpRequestMessage(HttpMethod.Get, "https://api.minecraftservices.com/minecraft/profile");
            lookup.Headers.Authorization = new("Bearer", account.AccessToken);
            using var current = await http.SendAsync(lookup, ct);
            current.EnsureSuccessStatusCode();
            active = ActiveSkin(await current.Content.ReadAsStringAsync(ct));
        }
        if (active?["url"]?.GetValue<string>() is not { Length: > 0 } url)
            throw new InvalidDataException(L.T("accounts.skin.unconfirmed"));
        account.SkinUrl = url;
        account.SlimSkin = string.Equals(active["variant"]?.GetValue<string>(), "SLIM", StringComparison.OrdinalIgnoreCase);
        Store.Save();
    }

    private static JsonNode? ActiveSkin(string body) => string.IsNullOrWhiteSpace(body) ? null
        : (JsonNode.Parse(body)?["skins"] as JsonArray)?.FirstOrDefault(s => s?["state"]?.GetValue<string>() == "ACTIVE");

    public string? LocalSkinFile(Account account)
    {
        if (account.Kind != AccountKind.Offline || account.LocalSkinDigest is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit)) return null;
        var path = Path.Combine(dataDir, "skins", "local", hash + ".png");
        return File.Exists(path) ? path : null;
    }

    public async Task<string?> GetSkinFileAsync(Account account, CancellationToken ct = default)
    {
        try
        {
            if (account.Kind == AccountKind.Offline) return LocalSkinFile(account);
            if (account is { Kind: AccountKind.External, SkinUrl: null }) await External.LoadSkinAsync(account, ct);
            if (account.SkinUrl is not { } url) return null;
            // A third-party login server names the skin address: only plain web addresses, a capped size, and a real PNG.
            if (!WebLinks.TryGetHttpUrl(url, out var uri)) return null;
            var folder = Path.Combine(dataDir, "skins");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(url))) + ".png");
            if (File.Exists(path)) return path;
            byte[] bytes;
            using (NetworkPolicy.Scope(NetworkCategory.Login))
            {
                // A slow or silent skin server must not hold the preview (or anything awaiting it) for long.
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(SkinTotalTimeout);
                using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
                bytes = await ReadCappedAsync(stream, MaxSkinBytes, SkinStallTimeout, deadline.Token);
            }
            if (!bytes.AsSpan().StartsWith(PngSignature)) return null;
            // Two fetches of the same skin at once: the first one saved is kept and used by both.
            await CacheFile.SaveAsync(path, bytes, saved => saved.AsSpan().StartsWith(PngSignature), MaxSkinBytes, ct);
            return path;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException or InvalidOperationException
                                       or FormatException or InvalidDataException or System.Text.Json.JsonException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static readonly TimeSpan SkinTotalTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SkinStallTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Reads <paramref name="stream"/> to the end without blocking a thread. Throws <see cref="InvalidDataException"/> past
    /// <paramref name="max"/> bytes and <see cref="OperationCanceledException"/> when no byte arrives for
    /// <paramref name="stall"/> or <paramref name="ct"/> is cancelled.
    /// </summary>
    internal static async Task<byte[]> ReadCappedAsync(Stream stream, int max, TimeSpan stall, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
            quiet.CancelAfter(stall);
            var n = await stream.ReadAsync(chunk, quiet.Token);
            if (n == 0) return buffer.ToArray();
            if (buffer.Length + n > max) throw new InvalidDataException("too large");
            buffer.Write(chunk, 0, n);
        }
    }
}
