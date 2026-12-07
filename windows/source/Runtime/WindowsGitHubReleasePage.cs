using System.Net.Http.Headers;
using System.Net;
using System.Text.RegularExpressions;

namespace Yingyu.Update;

internal static class WindowsGitHubReleasePage
{
    const string StableQuery = "prerelease%3Afalse+draft%3Afalse";
    const string BetaQuery = "prerelease%3Atrue+draft%3Afalse";
    const int MaxPages = 3;
    internal const string Releases = "https://github.com/" + WindowsReleaseCheck.Repository + "/releases";
    static readonly Regex Fragment = new(
        """<include-fragment\b[^>]*\ssrc=""" + "\"" + Regex.Escape(Releases) +
        """/expanded_assets/(?<tag>(?:android|windows)-(?:formal-)?v[0-9]+\.[0-9]+\.[0-9]+)"[^>]*>""",
        RegexOptions.NonBacktracking);
    static readonly Regex BetaFragment = new(
        """<include-fragment\b[^>]*\ssrc=""" + "\"" + Regex.Escape(Releases) +
        """/expanded_assets/(?<tag>(?:android|windows)-beta\.[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\.(?:0|[1-9][0-9]*))"[^>]*>""",
        RegexOptions.NonBacktracking);
    static readonly Regex AssetRow = new("""<li\b[^>]*>[\s\S]*?</li>""", RegexOptions.NonBacktracking);
    static readonly Regex InstallerLink = new(
        """<a\b[^>]*\shref="/""" + WindowsReleaseCheck.Repository +
        """/releases/download/(?<tag>[^/"]+)/(?<name>Yingyu-Setup-x64-(?<version>[0-9]+\.[0-9]+\.[0-9]+)\.exe)"[^>]*>""",
        RegexOptions.NonBacktracking);
    static readonly Regex AssetHash = new(
        """<clipboard-copy\b[^>]*\svalue="sha256:(?<hash>[0-9a-fA-F]{64})"[^>]*>""",
        RegexOptions.NonBacktracking);
    static readonly Regex ReleaseBody = new("""<div\b[^>]*\bdata-test-selector="body-content"[^>]*>(.*?)</div>""",
        RegexOptions.Singleline | RegexOptions.NonBacktracking);
    static readonly Regex NoteBlock = new("""<(h[1-6]|li)\b[^>]*>(.*?)</(?:h[1-6]|li)>""",
        RegexOptions.Singleline | RegexOptions.NonBacktracking);
    static readonly Regex Tags = new("<[^>]*>", RegexOptions.NonBacktracking);

    sealed record Candidate(Version Version, string Tag, string Name, string Digest);

    internal static async Task<WindowsReleaseCheck.Release?> Find(HttpClient client, Version installed)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var tags = new HashSet<string>(StringComparer.Ordinal);
        for (int page = 1; page <= MaxPages; page++)
        {
            var suffix = page == 1 ? "" : "&page=" + page;
            var html = await Read(client, $"{Releases}?q={StableQuery}{suffix}", deadline.Token).ConfigureAwait(false);
            var matches = Fragment.Matches(html);
            if (matches.Count == 0) throw new InvalidOperationException("GitHub 正式发布网页格式已变更。");
            foreach (Match found in matches)
            {
                string tag = found.Groups["tag"].Value;
                bool combined = tag.StartsWith(WindowsReleaseCheck.AndroidTagPrefix, StringComparison.Ordinal);
                if (!combined && !tag.StartsWith(WindowsReleaseCheck.WindowsTagPrefix, StringComparison.Ordinal))
                    continue;
                int prefixLength = combined ? WindowsReleaseCheck.AndroidTagPrefix.Length : WindowsReleaseCheck.WindowsTagPrefix.Length;
                var version = WindowsReleaseCheck.ReleaseVersion(tag[prefixLength..]);
                if (version is not null && (combined || version > installed))
                    tags.Add(tag);
            }
            if (!html.Contains($"releases?page={page + 1}&amp;q={StableQuery}", StringComparison.Ordinal)) break;
        }

        // Bound concurrent requests. A failed or malformed page should not be reported as up to date.
        using var slots = new SemaphoreSlim(3);
        var assets = await Task.WhenAll(tags.Select(async tag =>
        {
            await slots.WaitAsync(deadline.Token).ConfigureAwait(false);
            try
            {
                var html = await Read(client, $"{Releases}/expanded_assets/{tag}", deadline.Token).ConfigureAwait(false);
                if (!html.Contains("<ul", StringComparison.Ordinal))
                    throw new InvalidOperationException("GitHub 安装包列表格式已变更。");
                return FindAssets(html, tag, installed).ToArray();
            }
            finally { slots.Release(); }
        })).ConfigureAwait(false);
        var best = assets.SelectMany(x => x).OrderByDescending(x => x.Version)
            .ThenByDescending(x => x.Digest.Length != 0).FirstOrDefault();
        if (best is null) return null;

        var pageUri = new Uri($"{Releases}/tag/{best.Tag}");
        var uri = new Uri($"{Releases}/download/{best.Tag}/{best.Name}");
        WindowsReleaseCheck.Asset? installer = null;
        try
        {
            if (best.Digest.Length != 0)
            {
                long size = await WindowsUpdateDownload.ProbeLength(client, uri, deadline.Token).ConfigureAwait(false);
                installer = new(best.Name, uri, size, best.Digest);
            }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
        {
            PlaybackTransport.Write("Warning", "Windows.Update", $"stage=asset-probe; reason={error.GetType().Name}");
        }
        string notes = "";
        try
        {
            using var notesDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            notes = ReleaseMarkdown(await Read(client, pageUri.AbsoluteUri, notesDeadline.Token).ConfigureAwait(false));
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
        {
            PlaybackTransport.Write("Warning", "Windows.Update", $"stage=release-notes-page; reason={error.GetType().Name}");
        }
        return new(best.Version, pageUri, installer, notes);
    }

    internal static async Task<WindowsUpdatePublication.Beta?> FindBeta(HttpClient client, string installed)
    {
        if (WindowsUpdatePublication.BetaFloor(installed) is not { } floor) return null;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var candidates = new List<(string Tag, string Version, Version Core, string Sequence)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int page = 1; page <= 2; page++)
        {
            var suffix = page == 1 ? "" : "&page=" + page;
            var html = await Read(client, $"{Releases}?q={BetaQuery}{suffix}", deadline.Token).ConfigureAwait(false);
            foreach (Match found in BetaFragment.Matches(html))
            {
                string tag = found.Groups["tag"].Value;
                if (!seen.Add(tag)) continue;
                if (WindowsUpdatePublication.TryParseBetaTag(tag, out var version, out var core, out var sequence)
                    && WindowsUpdatePublication.IsNewerBeta(core, sequence, floor.Base, floor.Iteration))
                {
                    candidates.Add((tag, version, core, sequence));
                }
            }
            if (!html.Contains($"releases?page={page + 1}&amp;q={BetaQuery}", StringComparison.Ordinal)) break;
        }
        if (candidates.Count == 0) return null;
        candidates.Sort((a, b) =>
        {
            int cmp = b.Core.CompareTo(a.Core);
            return cmp != 0 ? cmp : WindowsUpdatePublication.CompareNumeric(b.Sequence, a.Sequence);
        });
        foreach (var candidate in candidates)
        {
            var html = await Read(client, $"{Releases}/expanded_assets/{candidate.Tag}", deadline.Token).ConfigureAwait(false);
            string fileName = $"Yingyu-Setup-x64-{candidate.Version}.exe";
            string expectedHref = $"/{WindowsReleaseCheck.Repository}/releases/download/{candidate.Tag}/{fileName}";
            if (!html.Contains($"href=\"{expectedHref}\"", StringComparison.Ordinal)) continue;
            WindowsReleaseCheck.Asset? installer = null;
            string digest = "";
            foreach (Match row in AssetRow.Matches(html))
            {
                if (!row.Value.Contains($"href=\"{expectedHref}\"", StringComparison.Ordinal)) continue;
                var hash = AssetHash.Matches(row.Value);
                if (hash.Count == 1) digest = hash[0].Groups["hash"].Value.ToLowerInvariant();
                break;
            }
            if (digest.Length == 64)
            {
                try
                {
                    var uri = new Uri($"{Releases}/download/{candidate.Tag}/{fileName}");
                    long size = await WindowsUpdateDownload.ProbeLength(client, uri, deadline.Token).ConfigureAwait(false);
                    installer = new(fileName, uri, size, digest);
                }
                catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
                {
                    PlaybackTransport.Write("Warning", "Windows.Update", $"stage=beta-asset-probe; reason={error.GetType().Name}");
                }
            }
            var pageUri = new Uri($"{Releases}/tag/{candidate.Tag}");
            string notes = "";
            try
            {
                using var notesDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                notes = ReleaseMarkdown(await Read(client, pageUri.AbsoluteUri, notesDeadline.Token).ConfigureAwait(false));
            }
            catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
            {
                PlaybackTransport.Write("Warning", "Windows.Update", $"stage=beta-notes-page; reason={error.GetType().Name}");
            }
            return new(candidate.Version, pageUri, WindowsUpdatePublication.Announcement(notes, candidate.Version), installer);
        }
        return null;
    }

    internal static string ReleaseMarkdown(string html)
    {
        if (ReleaseBody.Match(html) is not { Success: true } section) return "";
        return string.Join('\n', NoteBlock.Matches(section.Groups[1].Value).Select(block =>
        {
            var tag = block.Groups[1].Value;
            var text = WebUtility.HtmlDecode(Tags.Replace(block.Groups[2].Value, "")).Trim();
            text = text.Replace('\n', ' ').Replace('\r', ' ');
            return tag == "li" ? "- " + text : new string('#', tag[1] - '0') + " " + text;
        }));
    }

    static IEnumerable<Candidate> FindAssets(string html, string tag, Version installed)
    {
        foreach (Match row in AssetRow.Matches(html))
        {
            var link = InstallerLink.Match(row.Value);
            if (!link.Success || link.Groups["tag"].Value != tag ||
                WindowsReleaseCheck.ReleaseVersion(link.Groups["version"].Value) is not { } version ||
                version <= installed || (tag.StartsWith(WindowsReleaseCheck.WindowsTagPrefix, StringComparison.Ordinal) && tag != WindowsReleaseCheck.WindowsTagPrefix + version))
                continue;
            var hash = AssetHash.Matches(row.Value);
            string digest = hash.Count == 1 ? hash[0].Groups["hash"].Value.ToLowerInvariant() : "";
            yield return new(version, tag, link.Groups["name"].Value, digest);
        }
    }

    static async Task<string> Read(HttpClient client, string address, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.UserAgent.ParseAdd("Yingyu-Windows");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
        request.Headers.AcceptEncoding.ParseAdd("identity");
        using var response = await client.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
    }
}
