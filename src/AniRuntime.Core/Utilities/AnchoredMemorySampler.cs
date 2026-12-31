using AniRuntime.Core.Models;

namespace AniRuntime.Core.Utilities;

/// <summary>
/// Substrate-aware per-voice sampling for anchored memories in inner-thought
/// composition (Substrate attention-balance, 2026-12-31).
///
/// <para>
/// Reuses the existing retrieval composite from <see cref="PerceptionScoring"/>:
/// <c>significance × importance × FuzzyTopicValenceLookup × FatigueDecay</c>.
/// That formula was originally shipped for Perception surfacing (Phase 4a.1b/c,
/// 2026-10-23) but the four axes are substrate-agnostic — each factor is a
/// field on <see cref="MemoryRecord"/> that applies equally to anchored
/// records. Reusing it means PR #231's importance downweights (bookstore to
/// 0.6, template-dups to 0.3) and the quarantine flips become load-bearing
/// at anchored composition, and the exponential fatigue-recovery shape
/// (halfLife=3, recoveryHours=48) gives natural rotation through the full
/// anchored set without discarding substrate.
/// </para>
///
/// <para>
/// Sampling is per-voice (<see cref="AnchoredMemoryVoiceClassifier"/> groups)
/// so heading-group balance is preserved (5 self + 5 Mark + 5 narrative = 15
/// rendered, down from the full 99-record dump). Caller is responsible for
/// calling <c>IMemoryPersistence.IncrementExposureAsync</c> on the returned
/// IDs so the fatigue axis bites on next cycle — mirrors the pattern at
/// <c>ContextBuilder.cs:148-158</c> for perceptions.
/// </para>
/// </summary>
public static class AnchoredMemorySampler
{
    /// <summary>
    /// Score each record via <see cref="PerceptionScoring.PerceptionEffectiveWeight"/>,
    /// partition by voice, take top-<paramref name="capPerVoice"/> per voice
    /// by descending effective weight, and return the flat union.
    ///
    /// <para>
    /// When <paramref name="capPerVoice"/> is zero or negative, returns the
    /// input unchanged (pre-cap / disabled behavior).
    /// </para>
    ///
    /// <para>
    /// When <paramref name="fatigueEnabled"/> is false, the fatigue axis of the
    /// composite is forced to 1.0 (neutral) by passing zero exposure to the
    /// scorer — persisted exposure history does not influence ranking. Keeps
    /// the opt-out a clean kill-switch instead of letting saved history keep
    /// downranking records until it wears off.
    /// </para>
    /// </summary>
    public static IReadOnlyList<MemoryRecord> SampleByVoice(
        IReadOnlyList<MemoryRecord> anchored,
        string? anchoredContactName,
        IReadOnlyDictionary<string, float> topicValence,
        int capPerVoice,
        DateTimeOffset now,
        bool fatigueEnabled = true)
    {
        if (anchored is null || anchored.Count == 0) return Array.Empty<MemoryRecord>();
        if (capPerVoice <= 0) return anchored;

        var tv = topicValence ?? new Dictionary<string, float>();

        return anchored
            .GroupBy(m => AnchoredMemoryVoiceClassifier.Classify(m, anchoredContactName))
            .SelectMany(g => g
                .OrderByDescending(m => PerceptionScoring.PerceptionEffectiveWeight(
                    significance: m.Significance,
                    importance: m.Importance,
                    content: m.Content,
                    topicValence: tv,
                    exposureCount: fatigueEnabled ? m.ExposureCount : 0,
                    lastExposedAt: fatigueEnabled ? m.LastExposedAt : null,
                    now: now))
                .Take(capPerVoice))
            .ToList();
    }
}
