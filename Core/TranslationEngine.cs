using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PROChineseOverlay.Core;

public sealed class PatternRule
{
    public string Pattern { get; set; } = string.Empty;
    public string Replacement { get; set; } = string.Empty;
    public bool IgnoreCase { get; set; } = true;
}

public sealed record SearchHit(string Domain, string Chinese, string English)
{
    public string DisplayText => $"[{Domain}] {Chinese} → {English}";
}

public sealed class DictionaryStats
{
    public int Menus { get; init; }
    public int Pokemon { get; init; }
    public int Moves { get; init; }
    public int Items { get; init; }
    public int Patterns { get; init; }
    public int Total => Menus + Pokemon + Moves + Items + Patterns;
}

public sealed class TranslationEngine
{
    private const int MaxCacheSize = 20000;
    private static readonly Regex MultiSpaceRegex = new(@"\s{2,}", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly ConcurrentDictionary<string, string> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _seenUntranslated = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _fileLock = new();

    private Dictionary<string, string> _exactMenus = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _exactTerms = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _noSpaceMenus = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _noSpaceTerms = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, List<(string English, string Domain)>> _reverseIndex = new(StringComparer.OrdinalIgnoreCase);
    private List<(string LowerKey, string Value)> _fuzzyCandidates = new();
    private List<(Regex Regex, string Replacement)> _compiledPatterns = new();
    private Regex? _termBoundaryRegex;
    private string _untranslatedPath = string.Empty;

    private static readonly string[] NatureKeys =
    {
        "Hardy", "Lonely", "Brave", "Adamant", "Naughty",
        "Bold", "Docile", "Relaxed", "Impish", "Lax",
        "Timid", "Hasty", "Serious", "Jolly", "Naive",
        "Modest", "Mild", "Quiet", "Bashful", "Rash",
        "Calm", "Gentle", "Sassy", "Careful", "Quirky"
    };

    private static readonly char[] OcrNoiseChars =
    {
        ' ', '\t', '\r', '\n', ':', '：', ',', '，', '.', '。', ';', '；',
        '!', '！', '?', '？', '\'', '"', '“', '”', '‘', '’', '`', '~',
        '《', '》', '「', '」', '[', ']', '(', ')', '{', '}', '|', '\\',
        '/', '*', '•', '·', '-', '_', '+', '='
    };

    public bool DumpUntranslated { get; set; } = true;
    public DictionaryStats Stats { get; private set; } = new();

    public DictionaryStats Reload(string dictionaryRoot)
    {
        var menus = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pokemon = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var moves = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var items = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var abilities = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var terms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var patterns = new List<PatternRule>();

        if (Directory.Exists(dictionaryRoot))
        {
            LoadMapFile(Path.Combine(dictionaryRoot, "menus.json"), menus);
            LoadMapFile(Path.Combine(dictionaryRoot, "pokemon.json"), pokemon);
            LoadMapFile(Path.Combine(dictionaryRoot, "moves.json"), moves);
            LoadMapFile(Path.Combine(dictionaryRoot, "items.json"), items);
            LoadMapFile(Path.Combine(dictionaryRoot, "abilities.json"), abilities);

            var customPath = Path.Combine(dictionaryRoot, "custom.json");
            if (File.Exists(customPath))
            {
                LoadMapFile(customPath, menus);
            }

            MergeInto(pokemon, terms);
            MergeInto(moves, terms);
            MergeInto(items, terms);
            MergeInto(abilities, terms);
            // 将 25 种性格也加入词边界术语表，避免与相邻的 "XP" 拼在同一行时漏译
            foreach (var nature in NatureKeys)
            {
                if (menus.TryGetValue(nature, out var zh))
                    terms[nature] = zh;
            }
            LoadPatternsFile(Path.Combine(dictionaryRoot, "patterns.json"), patterns);
        }

        var compiledPatterns = new List<(Regex, string)>();
        foreach (var rule in patterns)
        {
            try
            {
                var opt = RegexOptions.Compiled | (rule.IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
                compiledPatterns.Add((new Regex(rule.Pattern, opt), rule.Replacement));
            }
            catch
            {
                // 忽略单条无效正则
            }
        }

        Regex? boundaryRegex = null;
        try
        {
            var keys = terms.Keys
                .Where(k => k.Length >= 3)
                .OrderByDescending(k => k.Length)
                .Select(Regex.Escape)
                .ToArray();

            if (keys.Length > 0)
            {
                boundaryRegex = new Regex(
                    $@"(?<![A-Za-z0-9_])(?:{string.Join("|", keys)})(?![A-Za-z0-9_])",
                    RegexOptions.Compiled | RegexOptions.IgnoreCase);
            }
        }
        catch
        {
            // 忽略
        }

        var noSpaceMenus = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var noSpaceTerms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var fuzzyCandidates = new List<(string LowerKey, string Value)>(menus.Count + terms.Count);

        foreach (var kv in menus)
        {
            var compact = RemoveSpaces(kv.Key);
            if (!string.IsNullOrEmpty(compact)) noSpaceMenus[compact] = kv.Value;
            if (kv.Key.Length >= 4)
                fuzzyCandidates.Add((kv.Key.ToLowerInvariant(), kv.Value));
        }
        foreach (var kv in terms)
        {
            var compact = RemoveSpaces(kv.Key);
            if (!string.IsNullOrEmpty(compact)) noSpaceTerms[compact] = kv.Value;
            if (kv.Key.Length >= 4 && !menus.ContainsKey(kv.Key))
                fuzzyCandidates.Add((kv.Key.ToLowerInvariant(), kv.Value));
        }

        var reverseIndex = new Dictionary<string, List<(string English, string Domain)>>(StringComparer.OrdinalIgnoreCase);
        AddToReverseIndex(pokemon, "pokemon", reverseIndex);
        AddToReverseIndex(moves, "moves", reverseIndex);
        AddToReverseIndex(items, "items", reverseIndex);
        AddToReverseIndex(abilities, "abilities", reverseIndex);
        AddToReverseIndex(menus, "menus", reverseIndex);

        _exactMenus = menus;
        _exactTerms = terms;
        _noSpaceMenus = noSpaceMenus;
        _noSpaceTerms = noSpaceTerms;
        _reverseIndex = reverseIndex;
        _fuzzyCandidates = fuzzyCandidates;
        _compiledPatterns = compiledPatterns;
        _termBoundaryRegex = boundaryRegex;
        _untranslatedPath = Path.Combine(dictionaryRoot, "untranslated.txt");
        _cache.Clear();

        LoadExistingUntranslated();

        Stats = new DictionaryStats
        {
            Menus = menus.Count,
            Pokemon = pokemon.Count,
            Moves = moves.Count,
            Items = items.Count + abilities.Count,
            Patterns = compiledPatterns.Count
        };
        return Stats;
    }

    public IReadOnlyList<SearchHit> SearchChinese(string? query, int maxResults = 20)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Array.Empty<SearchHit>();

        var q = query.Trim();
        var startsWithHits = new List<SearchHit>();
        var containsHits = new List<SearchHit>();

        foreach (var kv in _reverseIndex)
        {
            var zh = kv.Key;
            if (zh.StartsWith(q, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var (en, domain) in kv.Value)
                    startsWithHits.Add(new SearchHit(domain, zh, en));
            }
            else if (zh.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var (en, domain) in kv.Value)
                    containsHits.Add(new SearchHit(domain, zh, en));
            }
        }

        startsWithHits.Sort((a, b) => a.Chinese.Length.CompareTo(b.Chinese.Length));
        containsHits.Sort((a, b) => a.Chinese.Length.CompareTo(b.Chinese.Length));

        var results = new List<SearchHit>(Math.Min(maxResults, startsWithHits.Count + containsHits.Count));
        foreach (var hit in startsWithHits)
        {
            if (results.Count >= maxResults) return results;
            results.Add(hit);
        }
        foreach (var hit in containsHits)
        {
            if (results.Count >= maxResults) return results;
            results.Add(hit);
        }
        return results;
    }

    private static void AddToReverseIndex(
        Dictionary<string, string> source,
        string domain,
        Dictionary<string, List<(string English, string Domain)>> target)
    {
        foreach (var kv in source)
        {
            var en = kv.Key?.Trim();
            var zh = kv.Value?.Trim();
            if (string.IsNullOrEmpty(en) || string.IsNullOrEmpty(zh)) continue;
            if (!target.TryGetValue(zh, out var list))
            {
                list = new List<(string, string)>();
                target[zh] = list;
            }
            if (!list.Any(x => string.Equals(x.English, en, StringComparison.OrdinalIgnoreCase) && x.Domain == domain))
            {
                list.Add((en, domain));
            }
        }
    }

    public bool TryTranslate(string? input, out string translated)
    {
        translated = input ?? string.Empty;
        if (string.IsNullOrWhiteSpace(input)) return false;

        var normalized = MultiSpaceRegex.Replace(input.Trim(), " ");
        if (!ContainsAsciiLetter(normalized)) return false;

        if (_cache.TryGetValue(normalized, out var cached))
        {
            translated = cached;
            return !string.Equals(cached, normalized, StringComparison.Ordinal);
        }

        var result = TranslateCore(normalized);

        if (_cache.Count >= MaxCacheSize)
        {
            _cache.Clear();
        }
        _cache[normalized] = result;

        bool hit = !string.Equals(result, normalized, StringComparison.Ordinal);
        if (!hit)
        {
            RecordUntranslated(normalized);
        }

        translated = result;
        return hit;
    }

    private string TranslateCore(string rawCore)
    {
        // 先去除 OCR 容易在首尾带出的噪点标点（如 "： Nurse JOY ，" -> "Nurse JOY"）
        var core = rawCore.Trim(OcrNoiseChars);
        if (string.IsNullOrEmpty(core) || !ContainsAsciiLetter(core))
            return rawCore;

        // 1. 精确匹配菜单（含去空格容错，例如 "NurseJoy" / "PressEnter tochat"）
        if (_exactMenus.TryGetValue(core, out var menuHit))
            return menuHit;
        var compactCore = RemoveSpaces(core);
        if (_noSpaceMenus.TryGetValue(compactCore, out var compactMenuHit))
            return compactMenuHit;

        // 2. 精确匹配精灵 / 技能 / 道具（含去空格容错）
        if (_exactTerms.TryGetValue(core, out var termHit))
            return termHit;
        if (_noSpaceTerms.TryGetValue(compactCore, out var compactTermHit))
            return compactTermHit;

        // 3. 常见 "词: 数值" 结构（如 "HP: 120/120" / "LocalTime:15:45" / "PokeTime:14:47"）
        int colonIdx = core.IndexOf(':');
        if (colonIdx > 1 && colonIdx < core.Length - 1)
        {
            var left = core[..colonIdx].Trim(OcrNoiseChars);
            var leftCompact = RemoveSpaces(left);
            var right = core[(colonIdx + 1)..].Trim();
            if (_exactMenus.TryGetValue(left, out var leftZh) ||
                _noSpaceMenus.TryGetValue(leftCompact, out leftZh) ||
                _exactTerms.TryGetValue(left, out leftZh) ||
                _noSpaceTerms.TryGetValue(leftCompact, out leftZh))
            {
                var rightZh = TryTranslateRightValue(right);
                return $"{leftZh}：{rightZh}";
            }
        }

        // 4. 正则句式匹配
        string working = core;
        bool patternMatched = false;
        foreach (var (regex, replacement) in _compiledPatterns)
        {
            if (regex.IsMatch(working))
            {
                working = regex.Replace(working, replacement);
                patternMatched = true;
            }
        }

        if (patternMatched)
        {
            if (_termBoundaryRegex != null)
            {
                working = _termBoundaryRegex.Replace(working, m =>
                    _exactTerms.TryGetValue(m.Value, out var zh) ? zh : m.Value);
            }
            return working;
        }

        // 5. OCR 模糊容错匹配（解决小分辨率下 1~2 个字母误识，例如 "Retnember Passnord" -> "记住密码"）
        if (TryFuzzyMatch(core, out var fuzzyHit))
            return fuzzyHit;

        // 6. 词边界术语替换（如 "Lv. 15 Pikachu"、"Potion x5"）
        if (_termBoundaryRegex != null && working.Length <= 48)
        {
            var replaced = _termBoundaryRegex.Replace(working, m =>
                _exactTerms.TryGetValue(m.Value, out var zh) ? zh : m.Value);
            if (!string.Equals(replaced, working, StringComparison.Ordinal))
                return replaced;
        }

        return rawCore;
    }

    private bool TryFuzzyMatch(string input, out string translated)
    {
        translated = string.Empty;
        int len = input.Length;
        if (len < 5 || len > 32) return false;

        int maxDist = len >= 10 ? 2 : 1;
        string lower = input.ToLowerInvariant();

        string? bestVal = null;
        int bestDist = maxDist + 1;

        for (int i = 0; i < _fuzzyCandidates.Count; i++)
        {
            var (key, val) = _fuzzyCandidates[i];
            int lenDiff = Math.Abs(key.Length - len);
            if (lenDiff > maxDist) continue;

            // 首字母或尾字母至少有一个相近，减少误匹配
            if (lower[0] != key[0] && lower[^1] != key[^1] && len <= 6)
                continue;

            int d = LevenshteinBounded(lower, key, bestDist - 1);
            if (d < bestDist)
            {
                bestDist = d;
                bestVal = val;
                if (bestDist == 1 && len <= 7) break;
            }
        }

        if (bestVal != null && bestDist <= maxDist)
        {
            translated = bestVal;
            return true;
        }
        return false;
    }

    private static int LevenshteinBounded(string a, string b, int limit)
    {
        int n = a.Length;
        int m = b.Length;
        if (Math.Abs(n - m) > limit) return limit + 1;

        Span<int> prev = stackalloc int[m + 1];
        Span<int> curr = stackalloc int[m + 1];

        for (int j = 0; j <= m; j++) prev[j] = j;

        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            int rowMin = curr[0];
            char ca = a[i - 1];

            for (int j = 1; j <= m; j++)
            {
                int cost = ca == b[j - 1] ? 0 : 1;
                int v = Math.Min(
                    Math.Min(prev[j] + 1, curr[j - 1] + 1),
                    prev[j - 1] + cost);
                curr[j] = v;
                if (v < rowMin) rowMin = v;
            }

            if (rowMin > limit) return limit + 1;

            var tmp = prev;
            prev = curr;
            curr = tmp;
        }

        return prev[m];
    }

    private string TryTranslateRightValue(string right)
    {
        if (_exactMenus.TryGetValue(right, out var m)) return m;
        if (_exactTerms.TryGetValue(right, out var t)) return t;
        return right;
    }

    private static string RemoveSpaces(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (!char.IsWhiteSpace(s[i]))
                sb.Append(s[i]);
        }
        return sb.ToString();
    }

    private static char ToChinesePunct(char c) => c switch
    {
        ':' => '：',
        '!' => '！',
        '?' => '？',
        _ => c
    };

    private static void MergeInto(Dictionary<string, string> src, Dictionary<string, string> dst)
    {
        foreach (var kv in src)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                dst[kv.Key] = kv.Value;
        }
    }

    private static void LoadMapFile(string path, Dictionary<string, string> target)
    {
        if (!File.Exists(path)) return;
        try
        {
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path, Encoding.UTF8), JsonOptions);
            if (map == null) return;
            foreach (var kv in map)
            {
                var k = kv.Key?.Trim();
                var v = kv.Value?.Trim();
                if (!string.IsNullOrEmpty(k) && !string.IsNullOrEmpty(v))
                    target[k] = v;
            }
        }
        catch
        {
            // 忽略单个文件解析错误
        }
    }

    private static void LoadPatternsFile(string path, List<PatternRule> target)
    {
        if (!File.Exists(path)) return;
        try
        {
            var list = JsonSerializer.Deserialize<List<PatternRule>>(File.ReadAllText(path, Encoding.UTF8), JsonOptions);
            if (list == null) return;
            foreach (var rule in list)
            {
                if (!string.IsNullOrWhiteSpace(rule.Pattern))
                    target.Add(rule);
            }
        }
        catch
        {
            // 忽略
        }
    }

    private void LoadExistingUntranslated()
    {
        try
        {
            if (string.IsNullOrEmpty(_untranslatedPath) || !File.Exists(_untranslatedPath)) return;
            foreach (var line in File.ReadAllLines(_untranslatedPath, Encoding.UTF8))
            {
                var t = line.Trim();
                if (!string.IsNullOrEmpty(t))
                    _seenUntranslated.TryAdd(t, 0);
            }
        }
        catch
        {
            // 忽略
        }
    }

    private void RecordUntranslated(string text)
    {
        if (!DumpUntranslated || string.IsNullOrEmpty(_untranslatedPath)) return;
        if (text.Length < 3 || text.Length > 80 || ContainsCjk(text)) return;

        if (_seenUntranslated.TryAdd(text, 0))
        {
            try
            {
                lock (_fileLock)
                {
                    var dir = Path.GetDirectoryName(_untranslatedPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.AppendAllText(_untranslatedPath, text + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch
            {
                // 忽略
            }
        }
    }

    public static bool ContainsAsciiLetter(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'))
                return true;
        }
        return false;
    }

    public static bool ContainsCjk(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c >= '\u4E00' && c <= '\u9FFF')
                return true;
        }
        return false;
    }
}
