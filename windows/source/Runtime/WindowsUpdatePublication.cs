using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Yingyu.Update;

internal static class WindowsUpdatePublication
{
    static readonly Regex Heading = new(@"^ {0,3}(#{1,6})\s+(.+?)\s*#*\s*$");
    static readonly Regex Platform = new(@"^(Android|安卓|Windows)(?:\s+v?((?:beta\.)?[0-9.]+))?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Bullet = new(@"^\s*(?:[-+*]|\d+[.)])\s+(.+)$");
    static readonly Regex Link = new(@"!?\[([^\]]+)\]\([^)]*\)");
    static readonly Regex BetaVersion = new(@"^beta\.([0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5})\.(0|[1-9][0-9]*)$");
    static readonly string[] TagPrefixes = ["windows-", "android-"];
    internal sealed record Beta(string Version, Uri Page, string Announcement, WindowsReleaseCheck.Asset? Installer = null);

    internal static string StableBase(string installed)
    {
        var beta = BetaVersion.Match(installed);
        return beta.Success ? beta.Groups[1].Value : installed;
    }

    internal static string DisplayVersion(string version) =>
        version.StartsWith("beta.", StringComparison.OrdinalIgnoreCase) ? version : "v" + version;

    internal static int CompareNumeric(string left, string right) =>
        left.Length != right.Length
            ? left.Length.CompareTo(right.Length)
            : string.CompareOrdinal(left, right);

    internal static bool TryParseBetaTag(string tag, out string version, out Version core, out string sequence)
    {
        version = "";
        core = new Version(0, 0, 0);
        sequence = "";
        var prefix = TagPrefixes.FirstOrDefault(value => tag.StartsWith(value, StringComparison.Ordinal));
        var candidate = tag[(prefix?.Length ?? 0)..];
        var match = BetaVersion.Match(candidate);
        if (!match.Success || WindowsReleaseCheck.ReleaseVersion(match.Groups[1].Value) is not { } parsed)
            return false;
        version = candidate;
        core = parsed;
        sequence = match.Groups[2].Value;
        return true;
    }

    internal static bool IsNewerBeta(Version core, string sequence, Version floorBase, string? floorIteration)
    {
        if (core < floorBase) return false;
        if (core > floorBase) return true;
        return floorIteration is null || CompareNumeric(sequence, floorIteration) > 0;
    }

    internal static (Version Base, string? Iteration)? BetaFloor(string installed)
    {
        if (WindowsReleaseCheck.ReleaseVersion(StableBase(installed)) is not { } latestBase) return null;
        var currentBeta = BetaVersion.Match(installed);
        return (latestBase, currentBeta.Success ? currentBeta.Groups[2].Value : null);
    }

    internal static string Announcement(string markdown, string version)
    {
        Dictionary<string, List<string>> groups = new() { ["新增"] = [], ["改进"] = [], ["修复"] = [] };
        var legacy = new List<string>();
        int? platformLevel = null;
        List<string>? group = null;
        using var reader = new StringReader(markdown);
        while (reader.ReadLine() is { } line)
        {
            var heading = Heading.Match(line);
            if (heading.Success)
            {
                int level = heading.Groups[1].Length;
                string title = heading.Groups[2].Value.Trim();
                var scope = Platform.Match(title);
                if (scope.Success)
                {
                    platformLevel = scope.Groups[1].Value.Equals("Windows", StringComparison.OrdinalIgnoreCase)
                        && (!scope.Groups[2].Success || scope.Groups[2].Value == version) ? level : null;
                    group = platformLevel is null ? null : legacy;
                }
                else if (platformLevel is { } parent)
                {
                    if (level <= parent) { platformLevel = null; group = null; }
                    else group = groups.GetValueOrDefault(title switch { "新功能" => "新增", "优化" => "改进", _ => title });
                }
                continue;
            }
            if (group is null || Bullet.Match(line) is not { Success: true } bullet) continue;
            var item = Link.Replace(bullet.Groups[1].Value, "$1").Replace("**", "").Replace("`", "").Trim();
            if (item.Length > 0) group.Add("• " + item);
        }
        var text = new StringBuilder();
        foreach (var (category, items) in groups)
        {
            if (items.Count == 0) continue;
            if (text.Length > 0) text.Append("\n\n");
            text.Append(category).Append('\n').AppendJoin('\n', items);
        }
        return text.Length > 0 ? text.ToString() : string.Join('\n', legacy);
    }

    internal static Beta? FindBeta(JsonElement releases, string installed)
    {
        if (releases.ValueKind != JsonValueKind.Array ||
            WindowsReleaseCheck.ReleaseVersion(StableBase(installed)) is not { } latestBase) return null;
        var currentBeta = BetaVersion.Match(installed);
        string? latestIteration = currentBeta.Success ? currentBeta.Groups[2].Value : null;
        Beta? best = null;
        foreach (var row in releases.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object ||
                !row.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
                !row.TryGetProperty("prerelease", out var preview) || preview.ValueKind != JsonValueKind.True ||
                ReadString(row, "tag_name") is not { } tag ||
                !row.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                continue;
            if (!TryParseBetaTag(tag, out var version, out var core, out var sequence)
                || !IsNewerBeta(core, sequence, latestBase, latestIteration))
                continue;
            string file = $"Yingyu-Setup-x64-{version}.exe";
            string address = $"{WindowsGitHubReleasePage.Releases}/download/{tag}/{file}";
            JsonElement? matchedAsset = null;
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.ValueKind == JsonValueKind.Object &&
                    ReadString(asset, "name") == file &&
                    ReadString(asset, "state") == "uploaded" &&
                    ReadString(asset, "browser_download_url") == address)
                {
                    matchedAsset = asset;
                    break;
                }
            }
            if (matchedAsset is null) continue;
            WindowsReleaseCheck.Asset? installer = null;
            if (matchedAsset.Value.TryGetProperty("size", out var sizeProp) &&
                sizeProp.ValueKind == JsonValueKind.Number &&
                sizeProp.TryGetInt64(out long length) &&
                length is > 0 and <= WindowsReleaseCheck.MaxInstallerLength &&
                ReadString(matchedAsset.Value, "digest") is { Length: 71 } hash &&
                hash.StartsWith("sha256:", StringComparison.Ordinal) &&
                hash[7..].All(Uri.IsHexDigit))
            {
                installer = new(file, new Uri(address), length, hash[7..].ToLowerInvariant());
            }
            latestBase = core;
            latestIteration = sequence;
            best = new(version, new Uri($"{WindowsGitHubReleasePage.Releases}/tag/{tag}"),
                Announcement(ReadString(row, "body") ?? "", version), installer);
        }
        return best;
    }

    static string? ReadString(JsonElement row, string key) =>
        row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
