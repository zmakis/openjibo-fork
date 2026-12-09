using Jibo.Cloud.Application.Abstractions;
using Jibo.Runtime.Abstractions;

namespace Jibo.Cloud.Application.Services;

public sealed partial class JiboInteractionService
{
    private async Task<JiboInteractionDecision> BuildChatFallbackDecisionAsync(
        TurnContext turn,
        JiboExperienceCatalog catalog,
        string transcript,
        string lowered,
        string? chitchatEmotion,
        string? preferredName,
        GreetingPresenceProfile greetingPresence,
        CancellationToken cancellationToken)
    {
        var command = NormalizeCommandPhrase(transcript);
        var request = TranscriptTextNormalizer.StripTrailingCourtesyWords(command);
        if (!PegasusQuipRoutes.IsTopicOpinionQuestion(request) &&
            ChitchatStateMachine.TryBuildChatEmotionDecision(
                lowered, catalog, randomizer, chitchatEmotion, preferredName) is { } emotion)
            return emotion;

        var searchFallback = PegasusQuipRoutes.ResolveSearchFallback(request);
        var isQuestion = TranscriptHeuristics.IsLikelyQuestion(transcript) || TranscriptHeuristics.IsLikelyQuestion(command);
        if (!isQuestion && searchFallback is null)
        {
            // Fallback: send unrecognised sentences of 2+ words to the AI instead of answering
            // "I don't understand", so short requests like "flip a coin" or "happy birthday"
            // (or Greek "με ακούς") get a real answer. The AI is told to say it didn't catch
            // that when the words are speech-to-text noise. Single words still get
            // "I don't understand".
            var wordCount = transcript.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            const int minimumWords = 2;
            if (wordCount < minimumWords || knowledgeSearchService?.IsConfigured != true)
                return ChitchatStateMachine.BuildNotUnderstoodDecision(transcript);

            await EnsureSearchThinkingPreludeAsync(cancellationToken);
            var fallbackDecision = await TryBuildKnowledgeSearchDecisionAsync(transcript, cancellationToken);
            return IsKnowledgeSearchFound(fallbackDecision)
                ? fallbackDecision!
                : ChitchatStateMachine.BuildNotUnderstoodDecision(transcript);
        }

        var isWhoWhatLookup = WikipediaLookupParser.TryParse(transcript, out _);
        var skipKnowledgeSearch = SkillListenOwnership.IsNonQuestionKnowledgeQuery(lowered);
        var willSearch =
            !skipKnowledgeSearch &&
            (isWhoWhatLookup ||
             (knowledgeSearchService?.IsConfigured == true));

        if (willSearch)
            await EnsureSearchThinkingPreludeAsync(cancellationToken);

        // When an AI backend is configured, ask it first: it gives short, direct, current answers
        // and keeps conversation memory for follow-ups. Wikipedia becomes the backup when the AI
        // has no answer or is down. Without an AI backend, Wikipedia stays first as before.
        var preferAi = !skipKnowledgeSearch && knowledgeSearchService?.IsConfigured == true;

        JiboInteractionDecision? searchDecision = null;
        if (preferAi)
        {
            searchDecision = await TryBuildKnowledgeSearchDecisionAsync(transcript, cancellationToken);
            if (IsKnowledgeSearchFound(searchDecision))
                return searchDecision!;
        }

        var wikipediaLookup = skipKnowledgeSearch
            ? null
            : await TryLookupWikipediaAsync(transcript, cancellationToken);
        if (IsWikipediaFound(wikipediaLookup))
            return BuildWikipediaFoundDecision(wikipediaLookup!);

        if (!preferAi)
        {
            searchDecision = skipKnowledgeSearch
                ? null
                : await TryBuildKnowledgeSearchDecisionAsync(transcript, cancellationToken);
            if (IsKnowledgeSearchFound(searchDecision))
                return searchDecision!;
        }

        if (searchFallback is not null && PegasusQuipRoutes.GetMimId(searchFallback) is { } fallbackMim)
        {
            var (speakerName, speakerIsLoopOwner) = ResolvePegasusReplySpeaker(turn, fallbackMim, greetingPresence);
            return BuildPerformanceDecision(catalog, searchFallback, "I couldn't find that information.",
                fallbackMim, speakerName: speakerName, speakerIsLoopOwner: speakerIsLoopOwner);
        }

        if (isWhoWhatLookup)
        {
            var wikipediaRecheck = await TryLookupWikipediaAsync(
                transcript,
                cancellationToken,
                bypassCache: true);
            if (IsWikipediaFound(wikipediaRecheck))
                return BuildWikipediaFoundDecision(wikipediaRecheck!);

            if (IsKnowledgeSearchUnavailable(searchDecision) ||
                wikipediaRecheck?.Outcome == WikipediaSummaryOutcome.Unavailable ||
                (searchDecision is null && wikipediaLookup?.Outcome == WikipediaSummaryOutcome.Unavailable))
                return ChitchatStateMachine.BuildKnowledgeSearchUnavailableDecision();

            return ChitchatStateMachine.BuildKnowledgeSearchNotFoundDecision(transcript);
        }

        if (searchDecision is not null)
            return searchDecision;

        if (LegacyMimScriptedReplyBuilder.TrySelectMimReply(catalog, randomizer, "chat",
                LegacyMimScriptedReplyBuilder.BuildScriptedContext(), null, "CC_Fallback", [], out var fallback))
            return ChitchatStateMachine.BuildChatErrorResponseDecision(fallback!.ReplyText, transcript) with
            {
                SkillPayload = LegacyMimDecisionMetadata.BuildSkillPayload(fallback)
            };

        return ChitchatStateMachine.BuildChatErrorResponseDecision(
            BuildGenericReply(catalog, transcript, lowered),
            transcript);
    }

    internal static bool ContainsNonLatinLetters(string text)
    {
        foreach (var c in text)
        {
            if (char.IsLetter(c) && c > '\u024F')
                return true;
        }

        return false;
    }

    private async Task EnsureSearchThinkingPreludeAsync(CancellationToken cancellationToken)
    {
        if (turnProgressPublisher is null) return;

        // Flush EOS + non-final LISTEN (skillID=answer) so the robot remaps to Nimbus and
        // starts Thinking_Eye_Loop_01, then begin HTTP search. Never send an interim SKILL_ACTION.
        await turnProgressPublisher.PublishSearchThinkingPreludeAsync(cancellationToken);
    }

    private async Task<WikipediaSummaryResult?> TryLookupWikipediaAsync(
        string transcript,
        CancellationToken cancellationToken,
        bool bypassCache = false)
    {
        if (wikipediaSummaryProvider is null) return null;
        if (!WikipediaLookupParser.TryParse(transcript, out var subject) ||
            string.IsNullOrWhiteSpace(subject))
            return null;

        try
        {
            return await wikipediaSummaryProvider.GetSummaryAsync(subject, cancellationToken, bypassCache);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return WikipediaSummaryResult.Unavailable();
        }
    }

    private async Task<JiboInteractionDecision> BuildRelativeCesAttendanceDecisionAsync(
        JiboExperienceCatalog catalog, PegasusQuipRoutes.CesAttendanceQuestion question,
        DateTimeOffset? referenceLocalTime, CancellationToken cancellationToken)
    {
        var year = (referenceLocalTime ?? DateTimeOffset.UtcNow).Year + question.YearOffset;
        if (question.YearOffset < 0 && !question.IsForecast && year is 2017 or 2018)
            return BuildPerformanceDecision(catalog, $"robot_ces_attendance_{year}",
                $"I don't have a verified attendance figure for C E S in {year}.", $"JF_CESAttendeeCount{year}",
                referenceLocalTime);

        var query = question.IsForecast
            ? $"What is the expected attendance at CES in {year}?"
            : $"How many people attended CES in {year}?";
        if (knowledgeSearchService?.IsConfigured == true)
            await EnsureSearchThinkingPreludeAsync(cancellationToken);

        var decision = await TryBuildKnowledgeSearchDecisionAsync(query, cancellationToken);
        return IsKnowledgeSearchFound(decision)
            ? decision!
            : new JiboInteractionDecision(PegasusQuipRoutes.RelativeCesAttendanceIntent,
                question.IsForecast
                    ? $"I couldn't find an attendance estimate for C E S in {year}."
                    : $"I couldn't find a verified attendance figure for C E S in {year}.");
    }

    private async Task<JiboInteractionDecision?> TryBuildKnowledgeSearchDecisionAsync(
        string transcript,
        CancellationToken cancellationToken)
    {
        if (knowledgeSearchService is null || !knowledgeSearchService.IsConfigured)
            return null;

        var query = NormalizeCommandPhrase(transcript).Trim();
        if (string.IsNullOrWhiteSpace(query)) return null;
        if (SkillListenOwnership.IsNonQuestionKnowledgeQuery(query)) return null;

        KnowledgeSearchResult? result;
        try
        {
            result = await knowledgeSearchService.SearchAsync(query, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return ChitchatStateMachine.BuildKnowledgeSearchUnavailableDecision();
        }

        if (result is null)
            return ChitchatStateMachine.BuildKnowledgeSearchUnavailableDecision();

        // Claude-first brain: the AI recognised a request for a built-in skill.
        if (!string.IsNullOrWhiteSpace(result.CommandPhrase))
            return BuildAiCommandDecision(result.CommandPhrase);

        return result.Outcome switch
        {
            KnowledgeSearchOutcome.Found when !string.IsNullOrWhiteSpace(result.AnswerText) =>
                WithExpression(
                    ChitchatStateMachine.BuildKnowledgeSearchResponseDecision(
                        KnowledgeSearchSpokenReplyFormatter.FormatReply(result.AnswerText, result.BackendKind)),
                    result.Mood,
                    result.Animation),
            KnowledgeSearchOutcome.Unavailable =>
                ChitchatStateMachine.BuildKnowledgeSearchUnavailableDecision(),
            _ => ChitchatStateMachine.BuildKnowledgeSearchNotFoundDecision(transcript)
        };
    }

    private static bool IsWikipediaFound(WikipediaSummaryResult? result) =>
        result?.Outcome == WikipediaSummaryOutcome.Found &&
        !string.IsNullOrWhiteSpace(result.Summary);

    private static JiboInteractionDecision BuildWikipediaFoundDecision(WikipediaSummaryResult result) =>
        ChitchatStateMachine.BuildKnowledgeSearchResponseDecision(
            KnowledgeSearchSpokenReplyFormatter.FormatReply(result.Summary!, SearchBackendKind.Wikipedia));

    private static bool IsKnowledgeSearchFound(JiboInteractionDecision? decision) =>
        decision is not null &&
        (string.Equals(decision.IntentName, "knowledge_search", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(decision.IntentName, AiCommandIntent, StringComparison.OrdinalIgnoreCase));

    internal const string AiCommandIntent = "ai_command";
    internal const string AiCommandPayloadKey = "ai_command";

    private static JiboInteractionDecision BuildAiCommandDecision(string commandPhrase) =>
        new(
            AiCommandIntent,
            string.Empty,
            SkillPayload: new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                [AiCommandPayloadKey] = commandPhrase.Trim()
            });

    // Speak the answer with Jibo's embodied-speech mood (body language) when the AI chose
    // happy or sad, and play a catalog animation (emoji picture, Jiboji or gesture) while
    // speaking. Neutral with no valid animation keeps the default rendering.
    internal static JiboInteractionDecision WithExpression(
        JiboInteractionDecision decision,
        string? mood,
        string? animation)
    {
        if (string.IsNullOrWhiteSpace(decision.ReplyText))
            return decision;

        var category = mood?.Trim().ToLowerInvariant();
        var hasMood = category is "happy" or "sad";
        var text = EscapeForEsml(decision.ReplyText);
        string esml;
        if (JiboAnimationCatalog.TryBuildEmojiWrapOpenTag(animation, out var emojiOpen))
        {
            // Emoji pictures are eye-only: wrap the words so the picture stays on screen while
            // Jibo talks (Jibo's own scripts do this), and hold it briefly after the last word.
            esml = $"<speak>{emojiOpen}{text}<break size='1.5'/></anim></speak>";
        }
        else
        {
            var hasAnimation = JiboAnimationCatalog.TryBuildAnimTag(animation, out var animTag);
            if (!hasMood && !hasAnimation)
                return decision;
            esml =
                $"<speak>{(hasAnimation ? animTag : string.Empty)}<es cat='{(hasMood ? category : "neutral")}' filter='!ssa-only, !sfx-only' endNeutral='true'>{text}</es></speak>";
        }

        var payload = decision.SkillPayload is null
            ? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, object?>(decision.SkillPayload, StringComparer.OrdinalIgnoreCase);
        payload["esml"] = esml;
        return decision with { SkillPayload = payload };
    }

    private static bool IsKnowledgeSearchUnavailable(JiboInteractionDecision? decision) =>
        decision is not null &&
        string.Equals(decision.IntentName, "knowledge_search_unavailable", StringComparison.OrdinalIgnoreCase);
}
