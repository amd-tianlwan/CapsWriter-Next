using System.Text;
using System.Text.Json;

namespace CapsWriter.Core.Text;

/// <summary>Simplified/Traditional Chinese conversion with the MediaWiki tables (old core/tools/zhconv).</summary>
public static class Zhconv
{
    public static readonly IReadOnlyList<(string Locale, string Display)> TraditionalLocales =
    [
        ("zh-hant", "繁体（标准）"),
        ("zh-tw", "繁体（台湾）"),
        ("zh-hk", "繁体（香港）"),
    ];

    private static readonly Lazy<Dictionary<string, Dictionary<string, string>>> Tables = new(LoadTables);
    private static readonly Dictionary<string, (Dictionary<string, string> Map, HashSet<string> Prefixes)> Cache = new();
    private static readonly Lock CacheGate = new();

    private static readonly HashSet<string> Locales =
        ["zh-cn", "zh-hk", "zh-tw", "zh-sg", "zh-my", "zh-mo", "zh-hant", "zh-hans", "zh"];

    private static Dictionary<string, Dictionary<string, string>> LoadTables()
    {
        using var doc = JsonDocument.Parse(EmbeddedResources.Open("zhcdict.json"));
        var tables = new Dictionary<string, Dictionary<string, string>>();
        foreach (var name in new[] { "zh2Hans", "zh2Hant", "zh2CN", "zh2TW", "zh2HK", "zh2SG" })
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in doc.RootElement.GetProperty(name).EnumerateObject())
                map[p.Name] = p.Value.GetString() ?? "";
            tables[name] = map;
        }
        return tables;
    }

    private static (Dictionary<string, string> Map, HashSet<string> Prefixes) GetDict(string locale)
    {
        lock (CacheGate)
        {
            if (Cache.TryGetValue(locale, out var cached))
                return cached;

            var t = Tables.Value;
            Dictionary<string, string> Merge(string a, string b)
            {
                var d = new Dictionary<string, string>(t[a], StringComparer.Ordinal);
                foreach (var kv in t[b])
                    d[kv.Key] = kv.Value;
                return d;
            }

            var map = locale switch
            {
                "zh-cn" => Merge("zh2Hans", "zh2CN"),
                "zh-tw" => Merge("zh2Hant", "zh2TW"),
                "zh-hk" or "zh-mo" => Merge("zh2Hant", "zh2HK"),
                "zh-sg" or "zh-my" => Merge("zh2Hans", "zh2SG"),
                "zh-hans" => t["zh2Hans"],
                "zh-hant" => t["zh2Hant"],
                _ => new Dictionary<string, string>(),
            };

            var prefixes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var word in map.Keys)
            {
                var cps = CodePoints.From(word);
                for (int i = 1; i <= cps.Length; i++)
                    prefixes.Add(CodePoints.ToString(cps.AsSpan(0, i)));
            }
            return Cache[locale] = (map, prefixes);
        }
    }

    public static string Convert(string s, string locale)
    {
        if (locale == "zh" || !Locales.Contains(locale))
            return s;
        var (map, prefixes) = GetDict(locale);
        var cps = CodePoints.From(s);
        int n = cps.Length, pos = 0;
        var sb = new StringBuilder(s.Length);
        while (pos < n)
        {
            int i = pos;
            string frag = char.ConvertFromUtf32(cps[pos]);
            string? maxWord = null;
            int maxPos = 0;
            while (i < n && prefixes.Contains(frag))
            {
                if (map.TryGetValue(frag, out var to))
                {
                    maxWord = to;
                    maxPos = i;
                }
                i++;
                frag = i < n ? frag + char.ConvertFromUtf32(cps[i]) : frag + "\0";
            }
            if (maxWord == null)
            {
                sb.Append(char.ConvertFromUtf32(cps[pos]));
                pos++;
            }
            else
            {
                sb.Append(maxWord);
                pos = maxPos + 1;
            }
        }
        return sb.ToString();
    }
}
