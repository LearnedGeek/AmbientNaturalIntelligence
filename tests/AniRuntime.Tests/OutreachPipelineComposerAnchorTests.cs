using AniRuntime.Core;
using AniRuntime.Core.Interfaces;
using AniRuntime.Core.Models;
using AniRuntime.LLM;
using AniRuntime.Loops;
using AniRuntime.Loops.Coreference;
using AniRuntime.Tests.Infrastructure;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace AniRuntime.Tests;

/// <summary>
/// Pipeline-level regression for Issue #221 (PR #222) — the outreach
/// composer speaker-anchor. The sibling
/// <see cref="LeanOutreachPromptCommandTests"/> pins the prompt
/// command's output shape in isolation, but — per Copilot's PR #222
/// review — a reviewer could revert
/// <see cref="AniRuntime.Loops.Outreach.OutreachPipeline"/>'s
/// composition call back to <c>ChatAsync(systemPrompt="",
/// userMessage=recentThought)</c> and the prompt-level tests would
/// still pass because they never exercise the pipeline.
///
/// <para>
/// This test drives <c>RunOutreachAsync</c> end-to-end and captures
/// the arguments the pipeline passes to <c>IOllamaClient.ChatAsync</c>.
/// It asserts that the composition call carries a non-empty system
/// prompt containing the speaker-anchor + the seed thought, and that
/// the seed thought is NOT the user turn. If someone rewires the
/// pipeline back to the pre-#221 shape, this test fails.
/// </para>
/// </summary>
public class OutreachPipelineComposerAnchorTests : AniTestBase
{
    private const string FirstPersonSeed =
        "I'm sitting here right now — hoodie on (his gray one), legs tucked under me like I practice when nobody's watching.";

    private const string DecisionShouldReachJson =
        "{\"shouldReach\": true, \"confidence\": 0.9, \"reasoning\": \"high desire to connect\"}";

    private const string ComposedMessage = "hey, just thinking about you tonight.";

    private readonly Mock<IConversationService>     _mockConversations  = new(MockBehavior.Strict);
    private readonly Mock<IOutreachFrameSelector>   _mockFrameSelector  = new(MockBehavior.Strict);

    private static ContextSnapshot BuildSnapshot() => new()
    {
        BuiltAt        = DateTimeOffset.UtcNow,
        CharacterState = new CharacterStateDoc { Name = "Ani", PrimaryContactName = "Mark" },
        EmotionalState = new EmotionalState(),
        DesireState    = new DesireState { DesireToConnect = 0.8f },
    };

    private OutreachPhase BuildPhase(IOptions<AniOptions> options)
    {
        return OutreachPhaseTestBuilder.Build(
            MockMemory.Object,
            MockMemory.Object,
            MockMemory.Object,
            MockOllama.Object,
            new AniRuntime.Actions.AniActionDispatcher(
                Array.Empty<IAniAction>(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<AniRuntime.Actions.AniActionDispatcher>.Instance),
            new DesireEngine(
                MockMemory.Object, MockMemory.Object, options,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<DesireEngine>.Instance),
            new ClaimVerificationPhase(
                MockMemory.Object, MockOllama.Object, options,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ClaimVerificationPhase>.Instance),
            _mockConversations.Object,
            options,
            mlClassifier:   null,
            personaCache:   null,
            em9Detector:    null,
            outputGate:     null,
            vibeBias:       null,
            frameSelector:  _mockFrameSelector.Object,
            frameChecker:   null);
    }

    [Fact]
    public async Task RunOutreach_ComposerReceivesSpeakerAnchorInSystemPrompt_AndEmptyUserTurn()
    {
        var options = Options.Create(new AniOptions
        {
            MaxNightOutreach             = 100,
            OutreachFrameSelectorEnabled = true,
            ClaimVerificationEnabled     = false,
        });

        // Capture the exact arguments the pipeline passes to ChatAsync
        // on the composition step. The pipeline makes one ChatJsonAsync
        // call (decision) followed by one ChatAsync call (composition),
        // so a single-capture setup is unambiguous.
        string? capturedSystemPrompt = null;
        string? capturedUserMessage  = null;

        MockOllama
            .Setup(o => o.ChatJsonAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(DecisionShouldReachJson);

        MockOllama
            .Setup(o => o.ChatAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<float?>()))
            .Callback<string, IEnumerable<ChatMessage>, string, CancellationToken, float?>(
                (sys, _, usr, _, _) => { capturedSystemPrompt = sys; capturedUserMessage = usr; })
            .ReturnsAsync(ComposedMessage);

        MockOllama
            .Setup(o => o.EmbedAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<float>());

        MockMemory.Setup(m => m.SearchWithScoresAsync(
                It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ScoredMemory>());
        MockMemory.Setup(m => m.GetDesireStateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DesireState { DesireToConnect = 0.8f });
        MockMemory.Setup(m => m.SaveDesireStateAsync(
                It.IsAny<DesireState>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        MockMemory.Setup(m => m.SaveAsync(
                It.IsAny<MemoryRecord>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _mockConversations.Setup(c => c.GetActiveThreadAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConversationThread?)null);
        _mockConversations.Setup(c => c.SaveThreadAsync(
                It.IsAny<ConversationThread>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockConversations.Setup(c => c.AddMessageAsync(
                It.IsAny<Guid>(), It.IsAny<ConversationMessage>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var frame = new OutreachFrame(
            OutreachFrameType.AniInterior, Anchor: "i was thinking", Confidence: 0.8f);
        _mockFrameSelector.Setup(s => s.SelectFrameAsync(
                It.IsAny<ContextSnapshot>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OutreachFrameEnvelope { Frame = frame });

        var phase = BuildPhase(options);

        await phase.RunOutreachAsync(BuildSnapshot(), FirstPersonSeed, CancellationToken.None);

        // ---------- Anchor assertions ----------
        capturedSystemPrompt.Should().NotBeNullOrWhiteSpace(
            "the composition call MUST pass a non-empty system prompt; empty systemPrompt defers to the Modelfile which has no speech-act anchor — the #221 shape");
        capturedSystemPrompt!.Should().Contain("You are Ani",
            "speaker anchor must reach the model");
        capturedSystemPrompt.Should().Contain("Mark",
            "addressee anchor must reach the model");
        capturedSystemPrompt.Should().Contain("not a reply",
            "speech-act anchor must explicitly prohibit reply-shape");
        capturedSystemPrompt.Should().Contain(FirstPersonSeed,
            "the seed thought must be rendered as interior-state CONTEXT in the system prompt, not as the user turn");

        // ---------- Regression assertions ----------
        capturedUserMessage.Should().NotBe(FirstPersonSeed,
            "the pre-#221 shape was userMessage=recentThought; if this ever becomes true again, the fix has been reverted");
        capturedUserMessage.Should().BeNullOrWhiteSpace(
            "with the directive in system, the user turn must be empty so the model has no trailing user-role message to reply to");
    }
}
