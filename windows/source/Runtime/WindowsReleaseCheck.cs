using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;

namespace Yingyu.Update;

internal static class WindowsReleaseCheck
{
    internal const string Repository = "kai489646859-netizen/Yingyu";
    internal const string WindowsTagPrefix = "windows-formal-v";
    internal const string AndroidTagPrefix = "android-formal-v";
    internal const string InstallerPrefix = "Yingyu-Setup-x64-";
    internal const string InstallerSuffix = ".exe";
    internal const long MaxInstallerLength = 2L * 1024 * 1024 * 1024;
    static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 2 * 1024 * 1024
    };
    internal sealed record Asset(string Name, Uri Address, long Length, string Sha256);
    internal sealed record Release(Version Version, Uri Page, Asset? Installer, string Notes = "", bool IsMirror = false, string? DisplayVersionName = null)
    {
        internal string Label => DisplayVersionName ?? Version.ToString();
        internal string Announcement => DisplayVersionName is not null
            ? Notes
            : WindowsUpdatePublication.Announcement(Notes, Version.ToString());
    }

    internal static string InstalledVersion => typeof(WindowsReleaseCheck).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    internal static async Task<Release?> Check(bool githubFirst = false, Action<WindowsUpdatePublication.Beta?>? showBeta = null)
    {
        var installed = Version.Parse(WindowsUpdatePublication.StableBase(InstalledVersion));
        Task<JsonElement>? request = null;
        Task<JsonElement> Feed() => request ??= ReadGitHubApi(Client);
        async Task<Release?> GitHub()
        {
            return await CheckGitHubCore(Client, installed, async () =>
            {
                var rows = await Feed().ConfigureAwait(false);
                var formal = FindNewer(rows, installed);
                showBeta?.Invoke(WindowsUpdatePublication.FindBeta(rows, formal?.Version.ToString() ?? InstalledVersion));
                return formal;
            }, showBeta).ConfigureAwait(false);
        }
        async Task<Release?> Mirror()
        {
            var offer = await YingyuServices.CheckMirror(installed).ConfigureAwait(false);
            if (showBeta is not null)
            {
                string betaFloor = offer?.Version.ToString() ?? InstalledVersion;
                if (!YingyuServices.UsesCustomMirror)
                {
                    try
                    {
                        showBeta(await YingyuServices.CheckMirrorBeta(betaFloor).ConfigureAwait(false));
                        return offer;
                    }
                    catch (Exception betaError) when (betaError is HttpRequestException or OperationCanceledException or JsonException
                        or InvalidOperationException or FormatException or System.Security.Cryptography.CryptographicException or KeyNotFoundException)
                    {
                        PlaybackTransport.Write("Warning", "Windows.Update", $"stage=cnb-beta; fallback=github; reason={FailureCode(betaError)}");
                    }
                }
                try
                {
                    var rows = await Feed().ConfigureAwait(false);
                    showBeta(WindowsUpdatePublication.FindBeta(rows, betaFloor));
                    if (YingyuServices.UsesCustomMirror && offer is not null &&
                        FindStable(rows, installed, offer.Version) is { Installer: { } asset } official &&
                        asset.Sha256 == offer.Installer?.Sha256 && asset.Length == offer.Installer.Length)
                        offer = offer with { Notes = official.Notes };
                }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
                {
                    PlaybackTransport.Write("Warning", "Windows.Update", $"stage=github-notes; reason={FailureCode(error)}");
                    try
                    {
                        showBeta(await WindowsGitHubReleasePage.FindBeta(Client, betaFloor).ConfigureAwait(false));
                    }
                    catch (Exception betaError) when (betaError is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException)
                    {
                        PlaybackTransport.Write("Warning", "Windows.Update", $"stage=github-beta-page; reason={FailureCode(betaError)}");
                    }
                }
            }
            return offer;
        }
        if (!YingyuServices.MirrorAvailable) return await GitHub().ConfigureAwait(false);
        try
        {
            return githubFirst ? await GitHub().ConfigureAwait(false) : await Mirror().ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException
                                      or InvalidOperationException or FormatException or System.Security.Cryptography.CryptographicException
                                      or KeyNotFoundException)
        {
            PlaybackTransport.Write("Warning", "Windows.Update",
                $"stage={(githubFirst ? "github" : "cnb-mirror")}; fallback={(githubFirst ? "cnb-mirror" : "github")}; reason={FailureCode(error)}");
            return githubFirst ? await Mirror().ConfigureAwait(false) : await GitHub().ConfigureAwait(false);
        }
    }

    internal static async Task<Release?> CheckGitHub(Version installed, HttpClient? transport = null)
    {
        var client = transport ?? Client;
        return await CheckGitHubCore(client, installed, async () =>
            FindNewer(await ReadGitHubApi(client).ConfigureAwait(false), installed)).ConfigureAwait(false);
    }

    static async Task<Release?> CheckGitHubCore(HttpClient client, Version installed, Func<Task<Release?>> api,
        Action<WindowsUpdatePublication.Beta?>? showBeta = null)
    {
        try { return await api().ConfigureAwait(false); }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            PlaybackTransport.Write("Warning", "Windows.Update", $"stage=github-api; reason={FailureCode(error)}");
            try
            {
                var formal = await WindowsGitHubReleasePage.Find(client, installed).ConfigureAwait(false);
                if (showBeta is not null)
                {
                    try
                    {
                        var beta = await WindowsGitHubReleasePage.FindBeta(
                            client, formal?.Version.ToString() ?? InstalledVersion).ConfigureAwait(false);
                        showBeta(beta);
                    }
                    catch (Exception betaError) when (betaError is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException)
                    {
                        PlaybackTransport.Write("Warning", "Windows.Update", $"stage=github-beta-page; reason={FailureCode(betaError)}");
                    }
                }
                return formal;
            }
            catch (Exception page) when (page is HttpRequestException or OperationCanceledException or InvalidOperationException)
            {
                PlaybackTransport.Write("Warning", "Windows.Update", $"stage=github-page; reason={FailureCode(page)}");
                throw new InvalidOperationException("GitHub 版本查询与发布网页均暂不可用。可重试或打开发布页。", page);
            }
        }
    }

    internal static string FailureCode(Exception error) => error switch
    {
        HttpRequestException { StatusCode: { } status } => $"HTTP-{(int)status}",
        HttpRequestException http => http.HttpRequestError.ToString(),
        HttpIOException io => io.HttpRequestError.ToString(),
        System.ComponentModel.Win32Exception win32 => $"Win32-{win32.NativeErrorCode}",
        _ => error.GetType().Name
    };

    static async Task<JsonElement> ReadGitHubApi(HttpClient client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.github.com/repos/{Repository}/releases?per_page=30");
        request.Headers.UserAgent.ParseAdd("Yingyu-Windows");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.AcceptEncoding.ParseAdd("identity");
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false));
        return json.RootElement.Clone();
    }

    internal static async Task<Asset?> Backup(Asset asset, CancellationToken token)
    {
        if (!YingyuServices.MirrorAvailable) return null;
        bool hasNameFormat = asset.Name.StartsWith(InstallerPrefix, StringComparison.Ordinal) &&
            asset.Name.EndsWith(InstallerSuffix, StringComparison.Ordinal) &&
            asset.Name.Length > InstallerPrefix.Length + InstallerSuffix.Length;
        string? label = hasNameFormat ? asset.Name[InstallerPrefix.Length..^InstallerSuffix.Length] : null;
        bool isBeta = label is not null && label.StartsWith("beta.", StringComparison.Ordinal);

        if (!YingyuServices.OwnAsset(asset.Address))
        {
            if (isBeta && YingyuServices.UsesCustomMirror) return null;
            if (label is not null)
                return asset with { Address = YingyuServices.MirrorPackageUri(label, prerelease: isBeta) };
            return YingyuServices.UsesCustomMirror
                ? asset with { Address = new Uri(YingyuServices.UpdateOrigin, "/packages/" + asset.Name) }
                : null;
        }
        token.ThrowIfCancellationRequested();
        if (label is not null)
            return asset with { Address = YingyuServices.GitHubPackageUri(label, prerelease: isBeta) };
        var found = await CheckGitHub(new Version(0, 0, 0)).WaitAsync(token).ConfigureAwait(false);
        return found?.Installer is { } candidate && candidate.Name == asset.Name &&
            candidate.Sha256 == asset.Sha256 && candidate.Length == asset.Length ? candidate : null;
    }

    internal static Release? FindNewer(JsonElement releases, Version installed) => FindStable(releases, installed);

    static Release? FindStable(JsonElement releases, Version installed, Version? expected = null)
    {
        if (releases.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Windows 更新列表格式不正确。");

        Release? best = null;
        foreach (var release in releases.EnumerateArray())
        {
            if (release.ValueKind != JsonValueKind.Object
                || !release.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False
                || !release.TryGetProperty("prerelease", out var preview) || preview.ValueKind != JsonValueKind.False
                || !release.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String
                || tag.GetString() is not {} name
                || !release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                continue;

            Version? windowsTagVersion = null;
            if (name.StartsWith(WindowsTagPrefix, StringComparison.Ordinal))
                windowsTagVersion = ReleaseVersion(name[WindowsTagPrefix.Length..]);
            bool combined = name.StartsWith(AndroidTagPrefix, StringComparison.Ordinal)
                && ReleaseVersion(name[AndroidTagPrefix.Length..]) is not null;
            if (windowsTagVersion is null && !combined) continue;

            string releasePath = $"https://github.com/{Repository}/releases";
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object
                    || !asset.TryGetProperty("name", out var file) || file.ValueKind != JsonValueKind.String
                    || file.GetString() is not {} installer
                    || !installer.StartsWith(InstallerPrefix, StringComparison.Ordinal)
                    || !installer.EndsWith(InstallerSuffix, StringComparison.Ordinal)
                    || installer.Length <= InstallerPrefix.Length + InstallerSuffix.Length
                    || ReleaseVersion(installer[InstallerPrefix.Length..^InstallerSuffix.Length]) is not {} version
                    || (windowsTagVersion is not null && version != windowsTagVersion)
                    || (expected is not null && version != expected)
                    || version <= installed
                    || (best is not null && (version < best.Version
                        || (version == best.Version && best.Installer is not null))))
                    continue;

                var address = new Uri($"{releasePath}/download/{name}/{installer}");
                Asset? verified = null;
                if (asset.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.String
                    && state.GetString() == "uploaded" && asset.TryGetProperty("size", out var size)
                    && size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out long length)
                    && length is > 0 and <= MaxInstallerLength
                    && asset.TryGetProperty("digest", out var digest) && digest.ValueKind == JsonValueKind.String
                    && digest.GetString() is { Length: 71 } hash && hash.StartsWith("sha256:", StringComparison.Ordinal)
                    && hash[7..].All(Uri.IsHexDigit)
                    && asset.TryGetProperty("browser_download_url", out var url) && url.ValueKind == JsonValueKind.String
                    && url.GetString() == address.AbsoluteUri)
                    verified = new(installer, address, length, hash[7..].ToLowerInvariant());
                string notes = release.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.String
                    ? body.GetString()! : "";
                best = new(version, new Uri($"{releasePath}/tag/{name}"), verified, notes);
            }
        }
        return best;
    }

    internal static Version? ReleaseVersion(string value) =>
        Version.TryParse(value, out var version) && version.Build >= 0 && version.Revision < 0
        && version.ToString() == value ? version : null;
}
