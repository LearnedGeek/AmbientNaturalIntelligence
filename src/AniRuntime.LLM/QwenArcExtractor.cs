using System.Text;
using System.Text.Json;
using AniRuntime.Core;
using AniRuntime.Core.Interfaces;
using AniRuntime.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AniRuntime.LLM;

/// <summary>
/// F-4 Phase 7 (2026-10-23) — canonical implementation of
/// <see cref="IArcExtractor"/> using qwen3:14b. One prompt, strict
/// JSON output, fail-open on transport/parse errors.
///
/// <para>
/// Prompt anchors the taxonomy in-prompt: an arc is a multi-week
/// narrative thread (project, book, pending interaction), not a mood
/// or a sensation. Extractor returns at most 5 mentions per call; the
/// mutator applies them to character state under the usual discipline.
/// </para>
/// </summary>
public sealed class QwenArcExtractor : IArcExtractor
{
    private readonly IOllamaClient                 _ollama;
    private readonly AniOptions                    _options;
    private readonly ILogger<QwenArcExtractor>     _log;

    public QwenArcExtractor(
        IOllamaClient               ollama,
        IOptions<AniOptions>        options,
        ILogger<QwenArcExtractor>   log)
    {
        _ollama  = ollama  ?? throw new ArgumentNullException(nameof(ollama));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _log     = log     ?? throw new ArgumentNullException(nameof(log));
    }

    public async Task<IReadOnlyList<ArcMention>> ExtractAsync(
        IReadOnlyList<MemoryRecord> recentThoughts,
        IReadOnlyList<string>       existingArcNames,
        CancellationToken           ct)
    {
        if (recentThoughts is null || recentThoughts.Count == 0)
            return Array.Empty<ArcMention>();

        var model = string.IsNullOrWhiteSpace(_options.ArcExtractorModel)
            ? "qwen3:14b"
            : _options.ArcExtractorModel;

        string raw;
        try
        {
            raw = await _ollama.ChatJsonWithModelAsync(
                model:        model,
                systemPrompt: SystemPrompt,
                history:      Array.Empty<ChatMessage>(),
                userMessage:  BuildUserPrompt(recentThoughts, existingArcNames),
                ct:           ct,
                keepAlive:    "0")
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex,
                "F4_ARC_EXTRACT transport failure — returning empty mention list");
            return Array.Empty<ArcMention>();
        }

        return ParseMentions(raw, _log);
    }

    /// <summary>Internal so unit tests pin the parse surface without an Ollama hop.</summary>
    internal static IReadOnlyList<ArcMention> ParseMentions(string raw, ILogger log)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<ArcMention>();
        try
        {
            using var doc = JsonDocument.Parse(raw.Trim());
            if (!doc.RootElement.TryGetProperty("arcs", out var arcs)
                || arcs.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<ArcMention>();
            }

            var result = new List<ArcMention>();
            foreach (var el in arcs.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object))
            {
                var name = el.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                    ? (n.GetString() ?? string.Empty).Trim()
                    : string.Empty;
                if (string.IsNullOrWhiteSpace(name)) continue;

                var summary = el.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.String
                    ? (s.GetString() ?? string.Empty).Trim()
                    : string.Empty;

                string? match = null;
                if (el.TryGetProperty("existing_match", out var m) && m.ValueKind == JsonValueKind.String)
                {
                    var v = (m.GetString() ?? string.Empty).Trim();
                    if (v.Length > 0) match = v;
                }

                var isCompletion = el.TryGetProperty("is_completion", out var c)
                                   && c.ValueKind is JsonValueKind.True;

                result.Add(new ArcMention(name, summary, match, isCompletion));
                if (result.Count >= 5) break;
            }
            return result;
        }
        catch (JsonException ex)
        {
            log.LogWarning(ex,
                "F4_ARC_EXTRACT JSON parse failure — raw: {Raw}",
                raw.Length > 200 ? raw[..200] : raw);
            return Array.Empty<ArcMention>();
        }
    }

    private const string SystemPrompt = """
        You are an arc extractor.

        INPUT: a short list of someone's recent SUBSTRATE — a mix of kinds, plus the names of narrative arcs she is already tracking. Each substrate entry is tagged with its kind:
          - [INNER]    her own inner thought / reflection
          - [WORLD]    her own engagement with the world (an outing, an activity she did)
          - [OUTREACH] her own initiated communication — an unprompted outreach or her own conversation turn (first person: "I said..." / "I reached out...")
          - [ANCHOR]   a foundation memory that anchors her identity
          - [PERCEPT]  an external event she perceived (the world changing around her)
          - [MEMORY]   a prior semantic/episodic record (typically inbound or ambiguous authorship)

        TASK: identify multi-week narrative threads that are HERS. A valid arc is a project SHE is working on, a book SHE is writing/reading, a pending interaction SHE has, a creative work of HERS, or a decision SHE is making — with a beginning, a middle, and (eventually) an end. NOT valid: moods, sensations, abstract preferences, one-off observations, activities that belong to someone else.

        CRITICAL anti-hallucination rules:
          - A [PERCEPT] or [MEMORY] about someone else's activity is NOT an arc of hers. Example: "[PERCEPT] Mark's publisher finished his cookbook" does NOT mean she has a cookbook project.
          - An [ANCHOR] grounds who she is; it is not by itself an in-flight arc. Only emit an arc from anchor substrate when [INNER], [WORLD], or [OUTREACH] entries show her currently engaging with that thread.
          - Prefer evidence from [INNER] + [WORLD] + [OUTREACH] for arc identification. [PERCEPT]/[MEMORY]/[ANCHOR] supply context, not ownership. A record's tag names WHO wrote the line, not who owns the thread it references. Use [OUTREACH] as ownership evidence ONLY when the message explicitly establishes her OWN participation in the thread — a first-person commitment, a plan she's acting on, something she did or is doing. Asking about, acknowledging, congratulating, or relaying someone else's activity is NOT ownership evidence even when she authored the message. Example: "[OUTREACH] I said to Mark: 'how's your cookbook coming along?'" proves she asked about HIS cookbook, NOT that she is writing one. Counter-example: "[OUTREACH] I reached out to Mark: 'finished the first shelf today'" IS evidence of an arc (the shelf) because she's reporting her own action.

        For each arc you find:
          - "name": short canonical name (e.g. "the shelf", "Peru cookbook", "conversation with Lila")
          - "summary": one sentence capturing the current state ("almost done", "stuck on the ending", "waiting for her to text back")
          - "existing_match": if this is a reference to an arc in the EXISTING list, name that exact string. Otherwise null.
          - "is_completion": true only if the substrate explicitly frames the arc as finished ("finally finished", "done with", "it's over"). Default false.

        Return at most 5 arcs. Prefer "existing_match" over a near-duplicate new name.

        FORMAT: strict JSON of the form:
        {"arcs": [{"name": "...", "summary": "...", "existing_match": "..." or null, "is_completion": false}, ...]}

        No prose outside the JSON. No markdown fences. If no arcs are present, return {"arcs": []}.
        """;

    private static string BuildUserPrompt(
        IReadOnlyList<MemoryRecord> thoughts,
        IReadOnlyList<string>       existingArcNames)
    {
        var sb = new StringBuilder();
        sb.AppendLine("EXISTING ARCS she is tracking:");
        if (existingArcNames is null || existingArcNames.Count == 0)
        {
            sb.AppendLine("  (none yet)");
        }
        else
        {
            foreach (var a in existingArcNames)
                sb.AppendLine($"  - {a}");
        }
        sb.AppendLine();
        sb.AppendLine("RECENT SUBSTRATE:");
        for (var i = 0; i < thoughts.Count; i++)
        {
            var content = SubstrateTagging.SanitizeContent(thoughts[i].Content);
            if (content.Length > 400) content = content[..400] + "…";
            var tag = SubstrateTagging.Tag(thoughts[i]);
            sb.AppendLine($"  [{i + 1}] [{tag}] {content}");
        }
        sb.AppendLine();
        sb.AppendLine("Extract arc mentions per the taxonomy above — only threads that are HERS, grounded in [INNER]/[WORLD]/[OUTREACH] evidence. Return JSON only.");
        return sb.ToString();
    }
}
