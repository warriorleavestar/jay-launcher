using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amber.Core.Localization;

namespace Amber.Core.Launch;

/// <summary>A newer release found by <see cref="UpdateCheck"/>, and whether its signatures held up.</summary>
/// <param name="Info">Version, release page and notes from the feed.</param>
/// <param name="Check">The release signature check. Only <see cref="ReleaseVerdict.Valid"/> may be offered to the user.</param>
/// <param name="Sums">The verified SHA256SUMS.txt (file name → lowercase hex); empty unless the check is valid.</param>
/// <param name="Assets">Download addresses of the release's files, by name.</param>
public sealed record VerifiedUpdate(UpdateInfo Info, ReleaseCheck Check, IReadOnlyDictionary<string, string> Sums, IReadOnlyDictionary<string, Uri> Assets)
{
    public bool IsVerified => Check.IsValid;
    public string? CriticalReason { get; init; }
    public int? AndroidPreviewBuild { get; init; }
    // The fourth component of a signed Android preview tag is the package upgrade code.
    public string DisplayVersion => AndroidPreviewBuild.HasValue && Version.TryParse(Info.Version, out var version) && version.Revision >= 0
        ? version.ToString(3) : Info.Version;
}

/// <summary>
/// The update check with release signatures (privacy plan, item 2). It reads the same feed as <see cref="UpdateChecker"/>
/// (GitHub Releases API: <c>tag_name</c>, <c>html_url</c>, <c>body</c>, <c>assets[].name/browser_download_url</c>). For a
/// newer release it downloads SHA256SUMS.txt, SHA256SUMS.txt.sigs and trust-chain.json from the release's assets and
/// checks them with <see cref="ReleaseSignature.Verify"/> before anything is shown as an update. The highest release seq
/// accepted so far is kept in <c>release-seq.txt</c> in the data directory, so an older release can't be passed off later.
/// <see cref="DownloadAsync"/> fetches a package of a verified release and keeps it only when its SHA-256 matches the list.
/// </summary>
public sealed class UpdateCheck(HttpClient http, string dataDir, TrustList? trust = null)
{
    private long? _installedPreviewBuild;

    public static UpdateCheck ForFeed(HttpClient http, string dataDir, string feed, TrustList? trust = null) =>
        AndroidPreviewChannel.InstalledBuild > 0 && feed == AndroidPreviewChannel.Feed
            ? ForAndroidPreview(http, dataDir, AndroidPreviewChannel.Trust(), AndroidPreviewChannel.InstalledBuild)
            : new UpdateCheck(http, dataDir, trust);

    internal static UpdateCheck ForAndroidPreview(HttpClient http, string dataDir, TrustList trust, long installedBuild) =>
        new(http, AndroidPreviewChannel.StateDirectory(dataDir), trust) { _installedPreviewBuild = installedBuild };

    public const string StateFileName = "release-seq.txt";
    private const int MaxSums = 1024 * 1024;
    private const int MaxSigs = 128 * 1024;
    private const int MaxChain = 1024 * 1024;

    private string StatePath => Path.Combine(dataDir, StateFileName);

    /// <summary>The highest release seq this install has accepted (0 when none).</summary>
    public long HighestSeq
    {
        get
        {
            try
            {
                if (long.TryParse(File.ReadAllText(StatePath).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var seq)) return seq;
                throw new InvalidDataException(L.T("tools.update.verdict.malformed"));
            }
            catch (FileNotFoundException) { return 0; }
            catch (DirectoryNotFoundException) { return 0; }
        }
    }

    public const string ChainStateFileName = "trust-chain-seq.txt";

    private string ChainStatePath => Path.Combine(dataDir, ChainStateFileName);

    private string OwnHash => (trust ?? TrustList.Jay).Hash;

    /// <summary>
    /// The seq of the newest trustee change this install has followed from the list it was built with (0 when none).
    /// Stored with that list's hash: a build with a different list built in starts again from 0.
    /// </summary>
    public long ChainSeq => ReadChainState().Seq;

    /// <summary>The hash of the list the newest followed change introduced (null when none): later chains must pass through it.</summary>
    public string? ChainHash => ReadChainState().Hash;

    /// <summary>The state file holds "own-list-hash seq reached-list-hash".</summary>
    private (long Seq, string? Hash) ReadChainState()
    {
        try
        {
            var parts = File.ReadAllText(ChainStatePath).Trim().Split(' ');
            return parts.Length == 3 && parts[0] == OwnHash
                   && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var seq) && seq > 0
                ? (seq, parts[2])
                : (0, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (0, null); }
    }

    /// <summary>Null when no feed is set or there is nothing newer; otherwise the newer release with its signature verdict.</summary>
    public async Task<VerifiedUpdate?> CheckAsync(string? feedUrl, string currentVersion, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(feedUrl)) return null;
        using var scope = Net.NetworkPolicy.Scope(Net.NetworkCategory.UpdateCheck);
        // The feed address is typed by the user and the reply comes from the network: neither may throw anything but
        // the exceptions callers already report (a bad address or a reply of the wrong shape is InvalidDataException).
        if (!Uri.TryCreate(feedUrl.Trim(), UriKind.Absolute, out var feed) || (feed.Scheme != Uri.UriSchemeHttps && feed.Scheme != Uri.UriSchemeHttp))
            throw new InvalidDataException(L.T("tools.download.invalid_url"));
        using var doc = JsonDocument.Parse(await http.GetStringAsync(feed, ct));
        var root = doc.RootElement;
        if (AutoUpdateCheck.IsOfficial(feedUrl) && !IsLauncherTag(root))
        {
            // A runtime/component release can occupy GitHub's "latest" slot.
            // Only the release metadata is selected here; normal trustee verification follows.
            var launcher = await FindPublishedLauncherAsync(ct);
            if (launcher is null) return null;
            root = launcher.Value;
        }
        var tag = Text(root, "tag_name") ?? throw new InvalidDataException(L.T("core.launch.update.missingversion"));
        int? previewBuild = null;
        if (_installedPreviewBuild is { } installed)
        {
            if (feed.AbsoluteUri != AndroidPreviewChannel.Feed) throw new InvalidDataException(L.T("tools.download.invalid_url"));
            previewBuild = AndroidPreviewChannel.BuildOf(tag);
            if (previewBuild <= installed) return null;
        }
        else if (!UpdateChecker.IsNewer(tag, currentVersion)) return null;
        string? page = null;
        if (Text(root, "html_url") is { } url)
        {
            if (!UpdateChecker.TryGetSafeUpdateUrl(url, out var validated)) throw new InvalidDataException(L.T("tools.download.invalid_url"));
            page = validated!.AbsoluteUri;
        }
        var info = new UpdateInfo(tag.TrimStart('v', 'V'), page, Text(root, "body"));

        var assets = new Dictionary<string, Uri>(StringComparer.Ordinal);
        if (root.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var a in list.EnumerateArray())
                if (Text(a, "name") is { Length: > 0 } name && name == Path.GetFileName(name)
                    && UpdateChecker.TryGetSafeUpdateUrl(Text(a, "browser_download_url"), out var link)
                    && link!.Scheme == Uri.UriSchemeHttps)
                    assets.TryAdd(name, link);

        var empty = new Dictionary<string, string>();
        if (!assets.TryGetValue(ReleaseSignature.SumsFileName, out var sumsUrl) || !assets.TryGetValue(ReleaseSignature.SignatureFileName, out var sigsUrl))
            return new(info, new(ReleaseVerdict.Unsigned, null, 0), empty, assets);
        var sums = await GetAsync(sumsUrl, MaxSums, ct);
        var sigs = Encoding.UTF8.GetString(await GetAsync(sigsUrl, MaxSigs, ct));
        var chain = assets.TryGetValue(ReleaseSignature.ChainFileName, out var chainUrl) ? Encoding.UTF8.GetString(await GetAsync(chainUrl, MaxChain, ct)) : null;

        var (chainSeq, chainHash) = ReadChainState();
        var check = ReleaseSignature.Verify(sigs, sums, chain, tag, trust, HighestSeq, chainSeq: chainSeq, chainHash: chainHash);
        if (!check.IsValid) return new(info, check, empty, assets);
        if (previewBuild is { } code && check.Seq != code)
            return new(info, new(ReleaseVerdict.Malformed, tag, check.Seq), empty, assets);
        if (!Remember(check.Seq)) return new(info, new(ReleaseVerdict.Rollback, tag, check.Seq), empty, assets);
        RememberChain(check.ChainSeq, check.ChainHash);
        var hashes = ReleaseSignature.ParseSums(Encoding.UTF8.GetString(sums));
        const string notice = "critical-update.txt";
        string? reason = null;
        if (hashes.TryGetValue(notice, out var digest))
        {
            if (!assets.TryGetValue(notice, out var reasonUrl)) throw new InvalidDataException(L.T("tools.update.verdict.notlisted"));
            var bytes = await GetAsync(reasonUrl, 2048, ct);
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != digest)
                throw new InvalidDataException(L.T("tools.update.verdict.hashmismatch"));
            reason = Encoding.UTF8.GetString(bytes).Trim();
            if (reason.Length is 0 or > 400 || reason.Any(char.IsControl))
                throw new InvalidDataException(L.T("tools.update.verdict.malformed"));
        }
        return new(info, check, hashes, assets) { AndroidPreviewBuild = previewBuild, CriticalReason = reason };
    }

    /// <summary>
    /// Downloads <paramref name="name"/> from a verified release into <paramref name="destinationDir"/>. The file appears
    /// there only when its SHA-256 equals the one in the signed list; otherwise nothing is kept and this throws.
    /// </summary>
    public async Task<string> DownloadAsync(VerifiedUpdate update, string name, string destinationDir, CancellationToken ct = default,
        Action<long, long?>? progress = null)
    {
        if (!update.IsVerified || update.Check.Seq < HighestSeq)
            throw new InvalidOperationException(L.T("tools.update.verdict.rollback"));
        if (!update.Sums.TryGetValue(name, out var expected) || !update.Assets.TryGetValue(name, out var url))
            throw new InvalidDataException(L.T("tools.update.verdict.notlisted"));
        Directory.CreateDirectory(destinationDir);
        var target = Path.Combine(destinationDir, name);
        var partial = target + "." + Guid.NewGuid().ToString("N") + ".part";
        if (File.Exists(target))
        {
            await using var cached = File.OpenRead(target);
            if (Convert.ToHexStringLower(await SHA256.HashDataAsync(cached, ct)) == expected) return target;
        }
        try
        {
            using var scope = Net.NetworkPolicy.Scope(Net.NetworkCategory.UpdateCheck);
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            const long limit = 1024L * 1024 * 1024;
            var size = response.Content.Headers.ContentLength;
            if (size > limit) throw new InvalidDataException(L.T("tools.update.size"));
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long bytes = 0;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var buffer = new byte[128 * 1024];
            await using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                int n;
                while ((n = await source.ReadAsync(buffer, ct)) > 0)
                {
                    bytes += n;
                    if (bytes > limit) throw new InvalidDataException(L.T("tools.update.size"));
                    hash.AppendData(buffer, 0, n);
                    await file.WriteAsync(buffer.AsMemory(0, n), ct);
                    if (clock.ElapsedMilliseconds >= 200)
                    {
                        progress?.Invoke(bytes, size);
                        clock.Restart();
                    }
                }
            }
            if (Convert.ToHexStringLower(hash.GetHashAndReset()) != expected)
                throw new InvalidDataException(L.T("tools.update.verdict.hashmismatch"));
            ct.ThrowIfCancellationRequested();
            File.Move(partial, target, overwrite: true);
            progress?.Invoke(bytes, size);
            return target;
        }
        finally { File.Delete(partial); }
    }

    /// <summary>Why a release was not offered, in the user's language.</summary>
    public static string Explain(ReleaseVerdict verdict) => L.T(verdict switch
    {
        ReleaseVerdict.Unsigned => "tools.update.verdict.unsigned",
        ReleaseVerdict.NoTrustedKey => "tools.update.verdict.notrustedkey",
        ReleaseVerdict.SumsMismatch => "tools.update.verdict.sumsmismatch",
        ReleaseVerdict.Rollback => "tools.update.verdict.rollback",
        ReleaseVerdict.BrokenChain => "tools.update.verdict.brokenchain",
        ReleaseVerdict.NotEnoughSignatures => "tools.update.verdict.notenoughsignatures",
        ReleaseVerdict.WrongTag => "tools.update.verdict.wrongtag",
        ReleaseVerdict.NotListed => "tools.update.verdict.notlisted",
        ReleaseVerdict.HashMismatch => "tools.update.verdict.hashmismatch",
        ReleaseVerdict.WrongComponent => "tools.update.verdict.wrongcomponent",
        _ => "tools.update.verdict.malformed",
    });

    /// <summary>The string value of <paramref name="name"/>, or null when the element is not an object or the value is not a string.</summary>
    private static bool IsLauncherTag(JsonElement release) =>
        Text(release, "tag_name") is { Length: > 1 } tag && tag[0] == 'v'
        && Version.TryParse(tag[1..], out var version) && version.Build >= 0 && version.Revision < 0;

    private async Task<JsonElement?> FindPublishedLauncherAsync(CancellationToken ct)
    {
        var releases = AutoUpdateCheck.OfficialFeed[..^"/latest".Length];
        for (int page = 1; ; page++)
        {
            using var doc = JsonDocument.Parse(await http.GetStringAsync($"{releases}?per_page=100&page={page}", ct));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException(L.T("core.launch.update.missingversion"));
            foreach (var release in doc.RootElement.EnumerateArray())
                if (IsLauncherTag(release) && release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.False
                    && release.TryGetProperty("prerelease", out var preview) && preview.ValueKind == JsonValueKind.False)
                    return release.Clone();
            if (doc.RootElement.GetArrayLength() < 100) return null;
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private bool Remember(long seq)
    {
        Directory.CreateDirectory(dataDir);
        using var stateLock = new FileStream(StatePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var highest = HighestSeq;
        if (seq <= highest) return seq == highest;
        var temp = StatePath + ".tmp";
        File.WriteAllText(temp, seq.ToString(CultureInfo.InvariantCulture) + "\n");
        File.Move(temp, StatePath, overwrite: true);
        return true;
    }

    private void RememberChain(long seq, string? hash)
    {
        if (seq <= ChainSeq || hash is null) return;
        Directory.CreateDirectory(dataDir);
        var temp = ChainStatePath + ".tmp";
        File.WriteAllText(temp, OwnHash + " " + seq.ToString(CultureInfo.InvariantCulture) + " " + hash + "\n");
        File.Move(temp, ChainStatePath, overwrite: true);
    }

    private async Task<byte[]> GetAsync(Uri url, int max, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > max) throw new InvalidDataException($"{url.AbsolutePath} is too large");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > max) throw new InvalidDataException($"{url.AbsolutePath} is too large");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
