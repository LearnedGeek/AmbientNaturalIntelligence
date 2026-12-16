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

    /// <summary>
    /// Collapses newlines + carriage returns in substrate content before it
    /// is interpolated into a tagged prompt row. Prevents a perception whose
    /// content contains <c>\n[N] [INNER] ...</c> from forging a fake
    /// first-person evidence row in the extractor prompt — Copilot finding
    /// on PR #216 round 5 (2026-12-16). The tag is trusted (we emit it);
    /// the content is not (it originates from external sources such as
    /// Twilio SMS, RSS, or anything a perception source captures).
    ///
    /// <para>
    /// Uses a one-character marker so sanitization never grows the row past
    /// the caller's length cap and clips real evidence — Devin finding on
    /// PR #216 round 6 (2026-12-16). CRLF collapses to a single marker
    /// (1 char), lone LF/CR stay at 1 char, tab stays at 1 char. Any
    /// combination of control chars produces a string no longer than the
    /// input.
    /// </para>
    /// </summary>
    public static string SanitizeContent(string? content)
    {
        if (string.IsNullOrEmpty(content)) return string.Empty;
        // U+23CE RETURN SYMBOL — one UTF-16 code unit; keeps the visible
        // "there was a line break here" signal without padding the row.
        // Order: CRLF first so the pair doesn't become two markers.
        return content
            .Replace("\r\n", "⏎")
            .Replace("\n",   "⏎")
            .Replace("\r",   "⏎")
            .Replace('\t',   ' ');
    }
}
