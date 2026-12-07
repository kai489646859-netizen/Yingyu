using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using EmbyDesktop.Core.Models;
using EmbyDesktop.Core.Services;

namespace Yingyu.Update;

// Every query component must match. Supports exact/substring, Chinese subsequence,
// case-insensitive Pinyin initials (with polyphone awareness), mixed Han+initials,
// and English word initials; punctuation, whitespace, casing and width are normalized.
public static class SearchMatching
{
    static readonly CompareInfo ZhCompare = CultureInfo.GetCultureInfo("zh-CN").CompareInfo;
    static readonly string[] PinyinBounds =
    [
        "阿", "八", "擦", "搭", "俄", "发", "旮", "哈", "丌", "咖", "垃",
        "妈", "拿", "噢", "趴", "七", "然", "撒", "他", "挖", "夕", "丫", "匝",
    ];
    static readonly char[] PinyinLetters = "ABCDEFGHJKLMNOPQRSTWXYZ".ToCharArray();

    // Common polyphone characters in Chinese movie/anime/actor titles (uppercase initials).
    static readonly Dictionary<int, string> Polyphones = new()
    {
        ['重'] = "CZ", ['长'] = "CZ", ['传'] = "CZ", ['乐'] = "LY", ['行'] = "HX",
        ['藏'] = "CZ", ['朝'] = "CZ", ['调'] = "DT", ['角'] = "JQ", ['觉'] = "JX",
        ['校'] = "JX", ['恶'] = "EW", ['秘'] = "BM", ['哪'] = "NE", ['奇'] = "QJ",
        ['单'] = "DS", ['仇'] = "CQ", ['曾'] = "CZ", ['解'] = "JX", ['查'] = "CZ",
        ['翟'] = "DZ", ['区'] = "OQ", ['柏'] = "BP", ['卜'] = "BP", ['盖'] = "GQ",
        ['率'] = "LS", ['嬛'] = "HX", ['阿'] = "AE", ['和'] = "H",  ['还'] = "H",
        ['着'] = "Z",  ['得'] = "D",  ['地'] = "D",  ['了'] = "L",  ['为'] = "W",
        ['干'] = "G",  ['没'] = "M",  ['间'] = "J",  ['看'] = "K",  ['空'] = "K",
        ['落'] = "L",  ['难'] = "N",  ['数'] = "S",  ['说'] = "S",  ['挑'] = "T",
        ['相'] = "X",  ['兴'] = "X",  ['应'] = "Y",  ['与'] = "Y",  ['约'] = "Y",
        ['载'] = "Z",  ['种'] = "Z",  ['转'] = "Z",  ['少'] = "S",  ['参'] = "CS",
        ['差'] = "C",  ['盛'] = "CS", ['弹'] = "DT", ['当'] = "D",  ['倒'] = "D",
        ['度'] = "D",  ['发'] = "F",  ['分'] = "F",  ['佛'] = "F",  ['更'] = "G",
        ['好'] = "H",  ['号'] = "H",  ['会'] = "HK", ['几'] = "J",  ['系'] = "JX",
        ['假'] = "J",  ['将'] = "J",  ['降'] = "JX", ['教'] = "J",  ['结'] = "J",
        ['卡'] = "KQ", ['量'] = "L",  ['露'] = "L",  ['绿'] = "L",  ['蒙'] = "M",
        ['模'] = "M",  ['宁'] = "N",  ['炮'] = "BP", ['漂'] = "P",  ['屏'] = "BP",
        ['切'] = "Q",  ['曲'] = "Q",  ['任'] = "R",  ['散'] = "S",  ['塞'] = "S",
        ['省'] = "SX", ['似'] = "S",  ['宿'] = "SX", ['血'] = "X",  ['咽'] = "Y",
        ['脏'] = "Z",  ['扎'] = "Z",  ['占'] = "Z",  ['折'] = "ZS", ['只'] = "Z",
        ['中'] = "Z",  ['爪'] = "Z",  ['钻'] = "Z",
    };

    static readonly ConcurrentDictionary<int, string> InitialCache = new();

    public static string Normalize(string? value) =>
        string.Concat((value ?? "").Normalize(NormalizationForm.FormKC).EnumerateRunes().Where(Rune.IsLetterOrDigit).Select(r => r.ToString())).ToUpperInvariant();

    static bool Han(Rune r) => r.Value is >= 0x3400 and <= 0x9fff or >= 0x20000 and <= 0x323af;

    static bool AsciiLetter(Rune r) => r.Value is >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    static bool AsciiLetterOrDigit(Rune r) => AsciiLetter(r) || r.Value is >= '0' and <= '9';

    internal static string HanInitials(Rune rune)
    {
        return InitialCache.GetOrAdd(rune.Value, static cp =>
        {
            if (Polyphones.TryGetValue(cp, out var poly)) return poly;
            string s = new Rune(cp).ToString();
            for (int i = PinyinBounds.Length - 1; i >= 0; i--)
            {
                if (ZhCompare.Compare(s, PinyinBounds[i], CompareOptions.None) >= 0)
                    return PinyinLetters[i].ToString();
            }
            return "A";
        });
    }

    /// <summary>
    /// Returns primary uppercase Pinyin initials for Chinese characters while preserving
    /// ASCII letters and digits (e.g. "流浪地球2" -> "LLDQ2", "周星驰" -> "ZXC").
    /// </summary>
    public static string PinyinInitials(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var sb = new StringBuilder(value.Length);
        foreach (var rune in value.Normalize(NormalizationForm.FormKC).EnumerateRunes())
        {
            if (Han(rune)) sb.Append(HanInitials(rune)[0]);
            else if (Rune.IsLetterOrDigit(rune)) sb.Append(rune.ToString().ToUpperInvariant());
        }
        return sb.ToString();
    }

    static string EnglishWordInitials(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var sb = new StringBuilder();
        bool inAsciiWord = false;
        foreach (var rune in value.Normalize(NormalizationForm.FormKC).EnumerateRunes())
        {
            if (AsciiLetter(rune))
            {
                if (!inAsciiWord) sb.Append(char.ToUpperInvariant((char)rune.Value));
                inAsciiWord = true;
            }
            else if (rune.Value is >= '0' and <= '9')
            {
                sb.Append((char)rune.Value);
                inAsciiWord = false;
            }
            else
            {
                inAsciiWord = false;
            }
        }
        return sb.ToString();
    }

    static bool RuneMatchesQuery(Rune target, Rune query)
    {
        if (target == query) return true;
        if (Han(target) && AsciiLetter(query))
        {
            char q = char.ToUpperInvariant((char)query.Value);
            return HanInitials(target).IndexOf(q) >= 0;
        }
        return false;
    }

    static int MatchPinyinAndMixed(Rune[] targetRunes, Rune[] queryRunes)
    {
        int tLen = targetRunes.Length;
        int qLen = queryRunes.Length;
        if (tLen == 0 || qLen == 0 || qLen > tLen) return 0;

        bool targetHasHan = false;
        for (int i = 0; i < tLen; i++)
        {
            if (Han(targetRunes[i])) { targetHasHan = true; break; }
        }
        if (!targetHasHan) return 0;

        // 1. Contiguous match (exact / prefix / substring) supporting polyphones & mixed Han+initials.
        for (int start = 0; start <= tLen - qLen; start++)
        {
            bool ok = true;
            for (int j = 0; j < qLen; j++)
            {
                if (!RuneMatchesQuery(targetRunes[start + j], queryRunes[j]))
                {
                    ok = false;
                    break;
                }
            }
            if (ok)
            {
                if (start == 0 && qLen == tLen) return 8600;
                if (start == 0) return 8200;
                return 7600;
            }
        }

        // 2. Ordered subsequence match for 2+ char queries (e.g. "zsfll" skipping "的" in "葬送的芙莉莲").
        if (qLen >= 2)
        {
            int qi = 0;
            int firstHit = -1;
            int lastHit = -1;
            for (int ti = 0; ti < tLen && qi < qLen; ti++)
            {
                if (RuneMatchesQuery(targetRunes[ti], queryRunes[qi]))
                {
                    if (firstHit < 0) firstHit = ti;
                    lastHit = ti;
                    qi++;
                }
            }
            if (qi == qLen)
            {
                int spanPenalty = Math.Min(400, (lastHit - firstHit + 1 - qLen) * 40);
                int prefixBonus = firstHit == 0 ? 300 : 0;
                return 6200 + prefixBonus - spanPenalty;
            }
        }
        return 0;
    }

    public static string[] Queries(string text)
    {
        var values = new List<string>();
        string whole = Normalize(text);
        if (whole.Length == 0) return [];
        values.Add(whole);
        var word = new StringBuilder();
        void Flush() { if (word.Length > 0) { values.Add(word.ToString()); word.Clear(); } }
        foreach (var rune in text.Normalize(NormalizationForm.FormKC).EnumerateRunes())
        {
            if (Han(rune)) { Flush(); values.Add(rune.ToString()); }
            else if (Rune.IsLetterOrDigit(rune)) word.Append(rune.ToString().ToUpperInvariant());
            else Flush();
        }
        Flush();
        return values.Distinct(StringComparer.Ordinal).ToArray();
    }

    public static int Score(string? name, string query)
    {
        string value = Normalize(name), whole = Normalize(query);
        if (value.Length == 0 || whole.Length == 0) return 0;
        if (value == whole) return 10000;
        if (value.Contains(whole, StringComparison.Ordinal)) return 9000;

        int best = 0;

        // Case-insensitive Pinyin initials & mixed Han+initials matching (e.g. lldq / LLDQ / 哪吒2 / nz2 / zsfll).
        var targetRunes = value.EnumerateRunes().ToArray();
        var queryRunes = whole.EnumerateRunes().ToArray();
        best = Math.Max(best, MatchPinyinAndMixed(targetRunes, queryRunes));

        // Case-insensitive English word initials (e.g. tdk / TDK -> The Dark Knight).
        if (queryRunes.Length >= 2 && queryRunes.All(AsciiLetterOrDigit))
        {
            string engInit = EnglishWordInitials(name);
            if (engInit.Length >= queryRunes.Length)
            {
                if (engInit == whole) best = Math.Max(best, 7800);
                else if (engInit.StartsWith(whole, StringComparison.Ordinal)) best = Math.Max(best, 7400);
                else if (engInit.Contains(whole, StringComparison.Ordinal)) best = Math.Max(best, 7000);
            }
        }

        if (best > 0) return best;

        var terms = Queries(query).Skip(1).ToArray();
        int hits = terms.Count(t => value.Contains(t, StringComparison.Ordinal));
        if (terms.Length == 0 || hits != terms.Length) return 0;
        if (whole.EnumerateRunes().Any(Han))
        {
            var required = whole.EnumerateRunes().ToArray();
            int at = 0;
            foreach (var rune in value.EnumerateRunes())
                if (at < required.Length && rune == required[at]) at++;
            if (at != required.Length) return 0;
        }
        return 1000 + hits * 100;
    }

    public static IReadOnlyList<EmbyItem> Search(
        IEnumerable<LocalSearchIndexEntry> entries,
        string searchTerm,
        string? libraryId,
        int limit,
        bool favoritesOnly,
        int offset,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (Normalize(searchTerm).Length == 0) return Array.Empty<EmbyItem>();
        return entries
            .Where(e => string.IsNullOrWhiteSpace(libraryId) || string.Equals(e.LibraryId, libraryId, StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Item)
            .Where(i => !favoritesOnly || i.UserData?.IsFavorite == true)
            .Select(i =>
            {
                token.ThrowIfCancellationRequested();
                int score = Math.Max(Score(i.Name, searchTerm), Math.Max(Score(i.OriginalTitle, searchTerm), Score(i.SeriesName, searchTerm)));
                return (Item: i, Score: score);
            })
            .Where(x => x.Score > 0)
            .GroupBy(x => x.Item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.Score).First())
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Item.Name, StringComparer.CurrentCultureIgnoreCase)
            .Skip(Math.Max(0, offset))
            .Take(Math.Max(1, limit))
            .Select(x => x.Item)
            .ToArray();
    }
}
