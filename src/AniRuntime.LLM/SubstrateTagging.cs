using AniRuntime.Core;
using AniRuntime.Core.Models;

namespace AniRuntime.LLM;

/// <summary>
/// Issue #215 (2026-12-15, PR #216) — maps a <see cref="MemoryRecord"/> to
/// a short attribution tag the arc + person-trope extractor prompts render
/// per substrate line. Devin finding #3 on PR #216: the prompts said
/// "RECENT INNER THOUGHTS" but the caller fed in perceptions + anchors +
/// world records too — unlabelled lines made the extractor hallucinate
/// arcs from external events ("publisher finished cookbook" became "Ani
/// has a cookbook project"). Tagging each line lets the prompt tell the
/// model which kind of substrate each entry is, so arc ownership stays
/// with [INNER]/[WORLD] evidence.
///
/// Internal to AniRuntime.LLM — the two extractors share this helper;
/// tests pin via the extractors' own BuildUserPrompt paths.
/// </summary>
internal static class SubstrateTagging
{
    /// <summary>
    /// Returns the short tag label for <paramref name="record"/>. Precedence:
    /// Anchored tier > Perception type > WorldExperience source > InnerThought
    /// type > fallback MEMORY. Anchor precedence matches the extractor
    /// substrate-selection rules in ReflectionPhase.SelectArcExtractorSubstrate.
    /// </summary>
    public static string Tag(MemoryRecord record)
    {
        if (record is null) return "MEMORY";

        if (record.DecayTier == DecayTier.Anchored) return "ANCHOR";
        if (record.Type == MemoryType.Perception)   return "PERCEPT";

        if (record.Type == MemoryType.InnerThought)
        {
            return string.Equals(record.SourceName, SourceNames.WorldExperience, StringComparison.Ordinal)
                ? "WORLD"
                : "INNER";
        }

        return "MEMORY";
    }
}
