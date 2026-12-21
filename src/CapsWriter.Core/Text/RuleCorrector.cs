using System.Text;
using System.Text.RegularExpressions;

namespace CapsWriter.Core.Text;

public sealed record RegexRule(string Pattern, string Replacement, bool Enabled = true);

/// <summary>
/// Regex replacement rules (old hot-rule.txt / hotword/hot_rule.py). Rules are written in Python's regex syntax
/// and translated to .NET; a rule that fails to translate or compile is skipped, as the old code ignored it.
/// </summary>
public sealed class RuleCorrector
{
    private sealed record Compiled(Regex Regex, string Replacement);

    private readonly List<Compiled> _rules = new();

    public RuleCorrector(IEnumerable<RegexRule> rules)
    {
        // Same pattern twice: the later replacement wins at the position of the first, like the old dict.
        var ordered = new List<(string Pattern, string Replacement)>();
        foreach (var r in rules)
        {
            if (!r.Enabled || string.IsNullOrEmpty(r.Pattern))
                continue;
            int i = ordered.FindIndex(x => x.Pattern == r.Pattern);
            if (i >= 0)
                ordered[i] = (r.Pattern, r.Replacement);
            else
                ordered.Add((r.Pattern, r.Replacement));
        }
        foreach (var (pattern, replacement) in ordered)
        {
            if (TryCompile(pattern, replacement, out var compiled, out _))
                _rules.Add(compiled!);
        }
    }

    public int Count => _rules.Count;

    public string Substitute(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;
        foreach (var rule in _rules)
        {
            try
            {
                text = rule.Regex.Replace(text, rule.Replacement);
            }
            catch (RegexMatchTimeoutException)
            {
            }
        }
        return text;
    }

    /// <summary>Validates a rule for the settings UI. Returns null when valid, otherwise the reason.</summary>
    public static string? Validate(string pattern, string replacement)
        => TryCompile(pattern, replacement, out _, out var error) ? null : error;

    private static bool TryCompile(string pattern, string replacement, out Compiled? compiled, out string? error)
    {
        compiled = null;
        try
        {
            var regex = new Regex(TranslatePattern(pattern), RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            var repl = TranslateReplacement(replacement, regex);
            compiled = new Compiled(regex, repl);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Parses the old hot-rule.txt format: "pattern = replacement" per line, '#' comments.</summary>
    public static List<RegexRule> ParseRuleFile(string text)
    {
        var rules = new List<RegexRule>();
        foreach (var line in PyText.SplitLines(text))
        {
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            var parts = line.Split(" = ");
            if (parts.Length != 2)
                continue;
            rules.Add(new RegexRule(PyText.Strip(parts[0]), PyText.Strip(parts[1]).Replace(@"\s", " ")));
        }
        return rules;
    }

    // Python-only syntax: (?P<name>...) and (?P=name).
    private static string TranslatePattern(string pattern)
    {
        pattern = Regex.Replace(pattern, @"\(\?P<(\w+)>", "(?<$1>");
        pattern = Regex.Replace(pattern, @"\(\?P=(\w+)\)", @"\k<$1>");
        return pattern;
    }

    /// <summary>Translates a Python re.sub template (\1, \g&lt;name&gt;, \n, ...) to a .NET replacement string.</summary>
    private static string TranslateReplacement(string template, Regex regex)
    {
        var groupNumbers = regex.GetGroupNumbers().ToHashSet();
        var groupNames = regex.GetGroupNames().ToHashSet();
        var sb = new StringBuilder();
        for (int i = 0; i < template.Length; i++)
        {
            char c = template[i];
            if (c == '$')
            {
                sb.Append("$$");
                continue;
            }
            if (c != '\\' || i + 1 >= template.Length)
            {
                sb.Append(c);
                continue;
            }

            char next = template[i + 1];
            if (next == 'g' && i + 2 < template.Length && template[i + 2] == '<')
            {
                int close = template.IndexOf('>', i + 3);
                if (close < 0)
                    throw new ArgumentException("missing > in group reference");
                var name = template[(i + 3)..close];
                if (int.TryParse(name, out int num) ? !groupNumbers.Contains(num) : !groupNames.Contains(name))
                    throw new ArgumentException($"unknown group {name}");
                sb.Append("${").Append(name).Append('}');
                i = close;
            }
            else if (next >= '1' && next <= '9')
            {
                int num = next - '0';
                int consumed = 1;
                if (i + 2 < template.Length && char.IsAsciiDigit(template[i + 2]))
                {
                    num = num * 10 + (template[i + 2] - '0');
                    consumed = 2;
                }
                if (!groupNumbers.Contains(num))
                    throw new ArgumentException($"invalid group reference {num}");
                sb.Append("${").Append(num).Append('}');
                i += consumed;
            }
            else if (next == '0')
            {
                int j = i + 2, value = 0, digits = 0;
                while (j < template.Length && digits < 2 && template[j] >= '0' && template[j] <= '7')
                {
                    value = value * 8 + (template[j] - '0');
                    j++;
                    digits++;
                }
                sb.Append((char)value);
                i = j - 1;
            }
            else
            {
                char? escaped = next switch
                {
                    'n' => '\n', 't' => '\t', 'r' => '\r', 'f' => '\f', 'v' => '\v', 'a' => '\a', 'b' => '\b', '\\' => '\\',
                    _ => null,
                };
                if (escaped is { } e)
                    sb.Append(e == '$' ? "$$" : e.ToString());
                else if (char.IsAsciiLetter(next))
                    throw new ArgumentException($"bad escape \\{next}");
                else
                    sb.Append('\\').Append(next);
                i++;
            }
        }
        return sb.ToString();
    }
}
