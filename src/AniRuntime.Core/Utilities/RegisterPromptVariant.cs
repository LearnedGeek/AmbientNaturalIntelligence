namespace AniRuntime.Core.Utilities;

/// <summary>
/// Theme R.1 (2026-05-24, Issue #64) — maps the register taxonomy (canonical
/// source: <c>AniRuntime.Core.Models.RegisterFamily</c>) to a small set of
/// composition prompt-variant keys. The live consumers are
/// <c>LeanConversationPromptCommand</c> and <c>InnerThoughtPromptCommand</c>,
/// which each call <c>Select</c> on their respective register input and
/// branch on the returned key to select between system-prompt template
/// variants. (The outreach composer that formerly consumed this value was
/// retired under Theme K.3.)
///
/// <para>
/// The variant set is deliberately small — three variants — to keep the
/// initial wiring observable and the test set tight. Subsequent R-phases
/// (R.1.x) can expand the variant set if empirical observation shows
/// register variation is reaching production output but more nuance is
/// useful.
/// </para>
///
/// <para>
/// Per R.0 contract: this maps an architectural input (register) to a
/// code-path branch (variant key). Composers selecting different system
/// prompts based on the key is STRUCTURAL consumption — different code
/// paths run, different prompt text is emitted, behavior observably
/// differs across registers.
/// </para>
/// </summary>
public static class RegisterPromptVariant
{
    /// <summary>
    /// Default-warm shape. Existing prompts. Used when register is null
    /// (cold start, non-hybrid path) or when register is in the warm
    /// family (Tenderness, Playfulness, Delight, Curiosity, Warmth).
    /// </summary>
    public const string DefaultWarm = "default_warm";

    /// <summary>
    /// Quieter, more reflective, less performative shape. Used when
    /// register is Concern, Existential, or the legacy Wistful — quieter
    /// registers that don't suit the warm-text default.
    /// </summary>
    public const string Reflective = "reflective";

    /// <summary>
    /// Honest hard-edge shape. Used when register is Hurt, Longing, or
    /// Yearning — registers where warm framing would feel false or (in
    /// Yearning's case) would re-amplify the warm-forward-reaching loop
    /// that register itself describes.
    /// </summary>
    public const string HonestEdge = "honest_edge";

    /// <summary>
    /// Map a register name to a variant key. Expected inputs are the
    /// string-form names of <c>AniRuntime.Core.Models.RegisterFamily</c>
    /// as emitted by <c>QwenRegisterClassifier</c> (the canonical runtime
    /// source). <c>ClosedConversationSummarizer.Registers</c> is a 9-entry
    /// legacy subset used elsewhere; it predates the v1.4 Resilience and
    /// v1.5 Yearning additions and is not the authoritative input list.
    /// Null / unrecognized → <see cref="DefaultWarm"/>.
    /// </summary>
    public static string Select(string? register) => register switch
    {
        // Canonical RegisterFamily names emitted by QwenRegisterClassifier.
        "Tenderness"  => DefaultWarm,
        "Playfulness" => DefaultWarm,
        "Delight"     => DefaultWarm,
        "Curiosity"   => DefaultWarm,
        "Warmth"      => DefaultWarm,
        "Existential" => Reflective,
        // A.1.5 Channel 3 follow-up (#220, 2026-12-17): canonical Concern
        // was unmapped — "worry/protective anxiety" is a quieter register
        // that doesn't fit the warm default; Reflective keeps composition
        // from performing optimism over an anxious signal.
        "Concern"     => Reflective,
        "Longing"     => HonestEdge,
        // A.1.5 Channel 3 (#220, 2026-12-17): Yearning added v1.5
        // (2026-08-14) but was never wired here — fell through to
        // DefaultWarm for ~42% of cycles (Dec 2026 observation),
        // re-amplifying the warm-forward-reaching register with warm
        // framing. HonestEdge damps that loop.
        "Yearning"    => HonestEdge,
        // A.1.5 Channel 3 follow-up (#220, 2026-12-17): canonical Hurt
        // (withdrawal/pain/disappointment) was unmapped; the classifier
        // normalizes "frustration" to "Hurt" so the legacy "Frustration"
        // case below is dead for canonical input. Warm framing on Hurt
        // feels false — HonestEdge is the right shape.
        "Hurt"        => HonestEdge,
        // Legacy register names (pre-canonical taxonomy). Preserved as
        // aliases so any non-normalized input still routes correctly.
        // QwenRegisterClassifier emits canonical names; these are dead
        // for the Qwen path but harmless.
        "Desire"      => DefaultWarm,
        "Wistful"     => Reflective,
        "Frustration" => HonestEdge,
        _             => DefaultWarm,
    };
}
