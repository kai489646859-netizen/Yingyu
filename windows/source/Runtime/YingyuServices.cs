using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Yingyu.Update;

internal static class YingyuServices
{
    internal const string CnbRepository = "yingyu-player/downloads";
    internal const string DefaultCnbPublicKey =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEMaGrufvtpGJ1TPqAGK03gwpDcbv01lgyjm1c1H9J5VZMsJPFmXrF5H34eiqgl4i04/O0VGEV2/Hhxr8XQ2TMIA==";
    internal static readonly Uri CnbOrigin = new("https://cnb.cool/");
    internal static readonly Uri CnbReleasesPage = new($"https://cnb.cool/{CnbRepository}/-/releases");
    internal static readonly Uri CnbLatestWindowsManifest = new(
        $"https://cnb.cool/{CnbRepository}/-/releases/latest/download/yingyu-windows-update-v1.json");

    static readonly Regex CnbBetaTagPattern = new(
        $"/{Regex.Escape(CnbRepository)}/-/releases/tag/((?:android|windows)-beta\\.[0-9]{{1,5}}\\.[0-9]{{1,5}}\\.[0-9]{{1,5}}\\.(?:0|[1-9][0-9]*))",
        RegexOptions.Compiled);

    static readonly Dictionary<string, string?> Configuration = typeof(YingyuServices).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().ToDictionary(x => x.Key, x => x.Value);

    // Feedback origin remains strictly opt-in via YingyuServiceOrigin (stays null when feedback is disabled).
    internal static readonly Uri? Origin = ReadOrigin("YingyuServiceOrigin");
    static readonly Uri? CustomUpdateOrigin = ReadOrigin("YingyuUpdateOrigin") ?? Origin;
    static readonly string? CustomUpdateKey = Configuration.GetValueOrDefault("YingyuUpdatePublicKey");

    internal static bool UsesCustomMirror => CustomUpdateOrigin is not null && !string.IsNullOrEmpty(CustomUpdateKey);
    internal static Uri UpdateOrigin => UsesCustomMirror ? CustomUpdateOrigin! : CnbOrigin;
    internal static string ActiveUpdateKey => UsesCustomMirror ? CustomUpdateKey! : DefaultCnbPublicKey;
    internal static bool MirrorAvailable => UsesCustomMirror || !string.IsNullOrEmpty(DefaultCnbPublicKey);
    internal static string MirrorDisplayName => UsesCustomMirror ? "映屿镜像源" : "映屿镜像源（CNB 加速）";

    static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(8)
    })
    {
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = 2 * 1024 * 1024
    };

    static Uri? ReadOrigin(string key) =>
        Uri.TryCreate(Configuration.GetValueOrDefault(key), UriKind.Absolute, out var uri)
        && uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Host.Length > 0
        && uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.Fragment.Length == 0 ? uri : null;

    internal static Uri CnbTagManifestUri(string tag) =>
        new($"https://cnb.cool/{CnbRepository}/-/releases/download/{tag}/yingyu-windows-update-v1.json");

    internal static Uri MirrorPackageUri(string version, bool prerelease = false, string? tagName = null)
    {
        string file = $"Yingyu-Setup-x64-{version}.exe";
        if (UsesCustomMirror) return new Uri(CustomUpdateOrigin!, "/packages/" + file);
        string tag = tagName ?? (prerelease ? "android-" + version : WindowsReleaseCheck.AndroidTagPrefix + version);
        return new Uri($"https://cnb.cool/{CnbRepository}/-/releases/download/{tag}/{file}");
    }

    internal static Uri GitHubPackageUri(string version, bool prerelease = false, string? tagName = null)
    {
        string file = $"Yingyu-Setup-x64-{version}.exe";
        string tag = tagName ?? (prerelease ? "android-" + version : WindowsReleaseCheck.AndroidTagPrefix + version);
        return new Uri($"https://github.com/{WindowsReleaseCheck.Repository}/releases/download/{tag}/{file}");
    }

    internal static bool IsCnbAsset(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
        ((uri.IdnHost.Equals("cnb.cool", StringComparison.OrdinalIgnoreCase) &&
            uri.Query.Length == 0 &&
            (uri.AbsolutePath.Equals($"/{CnbRepository}/-/releases", StringComparison.Ordinal) ||
             uri.AbsolutePath.StartsWith($"/{CnbRepository}/-/releases/", StringComparison.Ordinal))) ||
         (uri.IdnHost.Equals("asset.cnb.cool", StringComparison.OrdinalIgnoreCase) &&
            uri.AbsolutePath.StartsWith("/assets/", StringComparison.Ordinal)));

    internal static bool OwnAsset(Uri uri)
    {
        if (UsesCustomMirror)
        {
            return uri.IsAbsoluteUri && uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
                uri.Host == CustomUpdateOrigin!.Host && uri.Segments.Length == 3 && uri.Segments[1] == "packages/" &&
                uri.Query.Length == 0 && uri.Fragment.Length == 0;
        }
        return IsCnbAsset(uri);
    }

    static bool IsAllowedMirrorRedirect(Uri uri) => UsesCustomMirror
        ? uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
            uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
            uri.Host.Equals(CustomUpdateOrigin!.Host, StringComparison.OrdinalIgnoreCase)
        : IsCnbAsset(uri);

    static async Task<string> ReadMirrorStringAsync(Uri start, int maxBytes, TimeSpan timeout)
    {
        using var deadline = new CancellationTokenSource(timeout);
        var current = start;
        for (int redirect = 0; redirect <= 5; redirect++)
        {
            if (!IsAllowedMirrorRedirect(current))
                throw new InvalidOperationException("映屿镜像重定向地址无效。");
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.UserAgent.ParseAdd("Yingyu-Windows");
            request.Headers.AcceptEncoding.ParseAdd("identity");
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                var next = response.Headers.Location ?? throw new InvalidOperationException("映屿镜像重定向缺少地址。");
                current = new Uri(current, next);
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long contentLength && contentLength > maxBytes)
                throw new InvalidOperationException("映屿镜像响应超出大小限制。");
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var memory = new MemoryStream();
            byte[] buffer = new byte[16 * 1024];
            int count;
            while ((count = await stream.ReadAsync(buffer, deadline.Token).ConfigureAwait(false)) > 0)
            {
                if (memory.Length + count > maxBytes)
                    throw new InvalidOperationException("映屿镜像响应超出大小限制。");
                memory.Write(buffer, 0, count);
            }
            return System.Text.Encoding.UTF8.GetString(memory.ToArray());
        }
        throw new InvalidOperationException("映屿镜像重定向次数过多。");
    }

    internal static bool VerifySignature(byte[] payload, byte[] signature, string key)
    {
        byte[] spki = Convert.FromBase64String(key);
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(spki, out int consumed);
            if (spki.Length == consumed)
                return ecdsa.VerifyData(payload, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (CryptographicException) { }

        using var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(spki, out int rsaConsumed);
        return spki.Length == rsaConsumed &&
            rsa.VerifyData(payload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    internal static async Task<WindowsReleaseCheck.Release?> CheckMirror(Version installed)
    {
        Uri manifest = UsesCustomMirror
            ? new Uri(CustomUpdateOrigin!, "/updates/v1/windows.json")
            : CnbLatestWindowsManifest;
        string envelope = await ReadMirrorStringAsync(manifest, 32 * 1024, TimeSpan.FromSeconds(8))
            .ConfigureAwait(false);
        return ReadRelease(envelope, ActiveUpdateKey, UpdateOrigin, installed);
    }

    internal static async Task<WindowsUpdatePublication.Beta?> CheckMirrorBeta(string current)
    {
        if (UsesCustomMirror) return null;
        if (WindowsUpdatePublication.BetaFloor(current) is not { } floor) return null;
        string html = await ReadMirrorStringAsync(CnbReleasesPage, 2 * 1024 * 1024, TimeSpan.FromSeconds(8))
            .ConfigureAwait(false);
        var candidates = new List<(string Tag, string Version, Version Core, string Seq)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in CnbBetaTagPattern.Matches(html))
        {
            string tag = match.Groups[1].Value;
            if (!seen.Add(tag)) continue;
            if (!WindowsUpdatePublication.TryParseBetaTag(tag, out var version, out var core, out var seq))
                continue;
            if (!WindowsUpdatePublication.IsNewerBeta(core, seq, floor.Base, floor.Iteration))
                continue;
            candidates.Add((tag, version, core, seq));
        }
        candidates.Sort((a, b) =>
        {
            int cmp = b.Core.CompareTo(a.Core);
            return cmp != 0 ? cmp : WindowsUpdatePublication.CompareNumeric(b.Seq, a.Seq);
        });
        foreach (var item in candidates)
        {
            try
            {
                string envelope = await ReadMirrorStringAsync(CnbTagManifestUri(item.Tag), 32 * 1024, TimeSpan.FromSeconds(8))
                    .ConfigureAwait(false);
                var beta = ReadBetaRelease(envelope, ActiveUpdateKey, current, item.Tag);
                if (beta is not null) return beta;
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException
                or InvalidOperationException or FormatException or CryptographicException or KeyNotFoundException)
            {
                PlaybackTransport.Write("Warning", "Windows.Update", $"stage=cnb-beta-manifest; tag={item.Tag}; reason={WindowsReleaseCheck.FailureCode(error)}");
            }
        }
        return null;
    }

    internal static WindowsReleaseCheck.Release? ReadRelease(string envelope, string key, Uri origin, Version installed)
    {
        using var json = JsonDocument.Parse(envelope);
        var root = json.RootElement;
        byte[] payload = root.GetProperty("payload").GetBytesFromBase64();
        byte[] signature = root.GetProperty("signature").GetBytesFromBase64();
        if (!VerifySignature(payload, signature, key))
            throw new InvalidOperationException("映屿镜像版本签名校验失败。");

        using var record = JsonDocument.Parse(payload);
        var row = record.RootElement;
        var version = WindowsReleaseCheck.ReleaseVersion(row.GetProperty("version").GetString() ?? "");
        var digest = row.GetProperty("sha256").GetString();
        var size = row.GetProperty("size").GetInt64();
        string notes = row.GetProperty("notes").GetString() ?? "";
        if (row.GetProperty("platform").GetString() != "windows" || version is null ||
            size is <= 0 or > WindowsReleaseCheck.MaxInstallerLength || digest?.Length != 64 ||
            !digest.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') || notes.Length > 8192)
            throw new InvalidOperationException("映屿镜像版本清单格式错误。");
        if (!row.TryGetProperty("channel", out var channel) || channel.ValueKind != JsonValueKind.String ||
            channel.GetString() != "formal" || version <= installed) return null;
        string name = $"Yingyu-Setup-x64-{version}.exe";
        string tag = WindowsReleaseCheck.AndroidTagPrefix + version;
        Uri url = origin == CnbOrigin
            ? new Uri($"https://cnb.cool/{CnbRepository}/-/releases/download/{tag}/{name}")
            : new Uri(origin, "/packages/" + name);
        Uri page = new($"https://github.com/{WindowsReleaseCheck.Repository}/releases/tag/{tag}");
        return new(version, page, new(name, url, size, digest), notes, true);
    }

    internal static WindowsUpdatePublication.Beta? ReadBetaRelease(string envelope, string key, string installed, string? tagName = null)
    {
        if (WindowsUpdatePublication.BetaFloor(installed) is not { } floor) return null;
        using var json = JsonDocument.Parse(envelope);
        var root = json.RootElement;
        byte[] payload = root.GetProperty("payload").GetBytesFromBase64();
        byte[] signature = root.GetProperty("signature").GetBytesFromBase64();
        if (!VerifySignature(payload, signature, key))
            throw new InvalidOperationException("映屿镜像测试版签名校验失败。");

        using var record = JsonDocument.Parse(payload);
        var row = record.RootElement;
        string version = row.GetProperty("version").GetString() ?? "";
        var digest = row.GetProperty("sha256").GetString();
        var size = row.GetProperty("size").GetInt64();
        string notes = row.GetProperty("notes").GetString() ?? "";
        if (row.GetProperty("platform").GetString() != "windows" ||
            !WindowsUpdatePublication.TryParseBetaTag(version, out var parsedVersion, out var core, out var seq) ||
            parsedVersion != version ||
            size is <= 0 or > WindowsReleaseCheck.MaxInstallerLength || digest?.Length != 64 ||
            !digest.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') || notes.Length > 8192)
            throw new InvalidOperationException("映屿镜像测试版清单格式错误。");
        if (!row.TryGetProperty("channel", out var channel) || channel.ValueKind != JsonValueKind.String ||
            channel.GetString() != "beta" ||
            !WindowsUpdatePublication.IsNewerBeta(core, seq, floor.Base, floor.Iteration))
            return null;
        string tag = tagName ?? ("android-" + version);
        string name = $"Yingyu-Setup-x64-{version}.exe";
        Uri url = MirrorPackageUri(version, prerelease: true, tagName: tag);
        Uri page = new($"{WindowsGitHubReleasePage.Releases}/tag/{tag}");
        return new(version, page, WindowsUpdatePublication.Announcement(notes, version), new(name, url, size, digest));
    }

    internal static async Task Submit(string id, string text, string publicDescription, byte[]? screenshot, CancellationToken token)
    {
        using var body = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(
            new { id, platform = "windows", report = text, publicDescription, screenshot }, FeedbackJson.Options));
        body.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Origin!, "/feedback/v2")) { Content = body };
        request.Headers.UserAgent.ParseAdd("Yingyu-Feedback/1.0");
        using var result = await Client.SendAsync(request, token);
        if ((int)result.StatusCode == 429) throw new InvalidOperationException("提交过于频繁，请稍后重试。");
        if (result.StatusCode is not (HttpStatusCode.Created or HttpStatusCode.OK))
            throw new InvalidOperationException("反馈服务暂时不可用，请重试或复制。");
        using var json = JsonDocument.Parse(await result.Content.ReadAsStringAsync(token));
        if (json.RootElement.GetProperty("id").GetString() != id)
            throw new InvalidOperationException("未收到有效反馈回执，请重试或复制。");
    }

    static class FeedbackJson
    {
        internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };
    }
}
