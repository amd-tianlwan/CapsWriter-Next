using System.Text;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;

namespace CapsWriter.Core.Memory;

/// <summary>Request budgets do not delete or rewrite the user's stored vocabulary.</summary>
public static class GlossaryBudgetPolicy
{
    public const int LearnedEntries = 2000;
    public const int ChangesPerRun = 15;
    public const int CandidateEntries = 30;
    public const int TermChars = 60;
    public const int AliasChars = 40;
    public const int NoteChars = 80;
    public const int LearnedAliases = 8;
    public const int PromptEntries = 200;
    public const int PromptChars = 8000;
    public const int PromptTokens = 2000;
    public const int AsrChars = 2048;
    public const int ModelJsonBytes = 64 * 1024;
    public const int ModelResponseBytes = 512 * 1024;
    private const int RelevanceChars = 16000;

    internal static string Clip(string value, int limit)
    {
        if (value.Length <= limit) return value;
        int end = Math.Min(value.Length, limit);
        if (end > 0 && char.IsHighSurrogate(value[end - 1])) end--;
        return value[..end];
    }

    internal static GlossaryEntry ForPrompt(GlossaryEntry entry, bool learned)
    {
        var names = entry.Names.Take(16).Where(n => n.Length > 0).Distinct().ToList();
        var aliases = entry.Aliases.Take(learned ? LearnedAliases : 16).Where(a => a.Length > 0).Distinct().ToList();
        // Never invent a canonical spelling by clipping it. An unrepresentable entry stays stored but is omitted.
        if (names.Sum(n => (long)n.Length) + aliases.Sum(a => (long)a.Length) > PromptChars)
            return new GlossaryEntry();
        return new GlossaryEntry
        {
            Group = Clip(entry.Group, NoteChars), Names = names, Aliases = aliases,
            Note = Clip(entry.Note, learned ? NoteChars + 24 : 256),
            AsrHint = entry.AsrHint, Enabled = entry.Enabled,
        };
    }

    public static bool FitsModelJson(string json) => json.Length <= ModelJsonBytes && Encoding.UTF8.GetByteCount(json) <= ModelJsonBytes;

    public static bool FitsPrompt(string prompt, int entries) => entries <= PromptEntries
        && prompt.Length <= PromptChars && TokenEstimator.Estimate(prompt) <= PromptTokens;

    private sealed record Candidate(GlossaryEntry Entry, bool Learned, int Order, int Score);

    /// <summary>Small dictionaries keep their order; large ones prefer this request's names and aliases, then starred/manual terms.</summary>
    public static string RequestPrompt(GlossarySettings glossary, string? text = null, string? selection = null, bool polish = false, bool agent = false)
    {
        var spoken = text ?? "";
        var excerpt = agent && spoken.Length > RelevanceChars / 2
            ? Clip(spoken, RelevanceChars / 4) + "\n" + spoken[^(RelevanceChars / 4)..] : Clip(spoken, RelevanceChars / 2);
        var context = excerpt + "\n" + Clip(selection ?? "", RelevanceChars / 2);
        var candidates = new List<Candidate>();
        foreach (var (entries, learned) in new[] { (glossary.Entries, false), (glossary.Learned, true) })
        {
            foreach (var entry in entries.Where(e => e.Enabled))
            {
                var copy = ForPrompt(entry, learned);
                if (copy.Names.Count == 0) continue;
                if (polish && learned)
                {
                    var aliases = copy.Aliases.Where(a => !GlossaryLearner.IsChineseWording(copy.Names[0], a)).ToList();
                    if (aliases.Count != copy.Aliases.Count && aliases.Count == 0) continue;
                    copy.Aliases = aliases;
                }
                int score = copy.Names.Select(n => MatchScore(context, n, 100)).Concat(copy.Aliases.Select(a => MatchScore(context, a, 50))).DefaultIfEmpty().Max();
                candidates.Add(new Candidate(copy, learned, candidates.Count, score));
            }
        }
        string Render(IEnumerable<Candidate> items) => Glossary.Prompt(new GlossarySettings
        {
            Entries = items.Where(c => !c.Learned).Select(c => c.Entry).ToList(),
            Learned = items.Where(c => c.Learned).Select(c => c.Entry).ToList(),
        });
        if (candidates.Count <= PromptEntries)
        {
            var complete = Render(candidates);
            if (FitsPrompt(complete, candidates.Count)) return complete;
        }
        // A mixed transcription can have no literal overlap with its intended subject. Reserve the evidence for
        // high-confidence technical relations before dozens of common, exact matches consume the prompt budget.
        if (agent)
        {
            var names = AgentTermCorrections.Find(spoken, candidates.Select(c => c.Entry).ToList())
                .Select(c => c.Spelling).ToHashSet(StringComparer.Ordinal);
            for (int i = 0; i < candidates.Count; i++)
                if (candidates[i].Entry.Names.Any(names.Contains)) candidates[i] = candidates[i] with { Score = 1000 + candidates[i].Score };
        }
        var ordered = candidates.OrderByDescending(c => c.Score > 0).ThenByDescending(c => c.Score)
            .ThenByDescending(c => c.Entry.AsrHint).ThenBy(c => c.Learned).ThenBy(c => c.Order);
        var selected = new List<Candidate>();
        string result = "";
        foreach (var candidate in ordered.Take(PromptEntries * 4))
        {
            if (selected.Count == PromptEntries) break;
            selected.Add(candidate);
            var prompt = Render(selected);
            if (FitsPrompt(prompt, selected.Count)) result = prompt;
            else selected.RemoveAt(selected.Count - 1);
        }
        return result;
    }

    private static int MatchScore(string text, string term, int basis)
    {
        int at = 0;
        while (at < text.Length && (at = text.IndexOf(term, at, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            int end = at + term.Length;
            bool left = !char.IsAsciiLetterOrDigit(term[0]) || at == 0 || !char.IsAsciiLetterOrDigit(text[at - 1]);
            bool right = !char.IsAsciiLetterOrDigit(term[^1]) || end == text.Length || !char.IsAsciiLetterOrDigit(text[end]);
            if (left && right) return basis + term.Length;
            at++;
        }
        return 0;
    }
}
