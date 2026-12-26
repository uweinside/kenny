using Kenny.Core.Ai;
using Kenny.Core.Rules;

namespace Kenny.Core.Tags;

/// <summary>
/// Combines the model verdict, deterministic OCR match and visible precedents. Two positive signals fill in a tag;
/// one only offers it to the reviewer, and so does any number of them against the model's explicit no. A tag in suggest mode is always offered, and manual tags never become proposals.
/// </summary>
public sealed class TagProposalService(TagPrecedentService precedents)
{
    public async Task<IReadOnlyList<TagDecision>> DecideAsync(
        string jobId,
        string ocrText,
        ModelReply proposal,
        TaggingReply reply,
        TagCatalog catalog,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(reply);
        ArgumentNullException.ThrowIfNull(catalog);
        var textMatches = TagTextMatcher.Match(catalog, ocrText).ToDictionary(match => match.Definition, StringComparer.Ordinal);
        var precedent = await precedents.GetForJobAsync(jobId, ocrText, proposal, cancellationToken).ConfigureAwait(false);
        var decisions = new List<TagDecision>();
        foreach (var verdict in reply.Verdicts)
        {
            var definition = catalog.Definitions.FirstOrDefault(candidate => candidate.Name == verdict.Candidate);
            if (definition is null || definition.Mode == TagMode.Manual || !definition.IsDefined)
                continue;
            var signals = new List<TagSignal>();
            if (verdict.Kind == TaggingVerdictKind.Yes)
                signals.Add(TagSignal.Model);
            textMatches.TryGetValue(definition.Name, out var textMatch);
            if (textMatch is not null)
                signals.Add(TagSignal.Text);
            var precedentTag = precedent.Tags.FirstOrDefault(tag =>
                tag == definition.Name || definition.MatchesYear(tag));
            if (precedentTag is not null)
                signals.Add(TagSignal.Precedent);
            if (signals.Count == 0)
                continue;

            var concrete = Concrete(definition, verdict.Tag, precedentTag, proposal.Date, ocrText);
            if (concrete is null)
                continue;
            var quote = verdict.Kind == TaggingVerdictKind.Yes && verdict.Quote.Length > 0
                ? verdict.Quote : textMatch?.Passage ?? "";
            ReviewReason? reason = definition.Mode == TagMode.Suggest ? ReviewReason.SuggestOnly
                : verdict.Kind == TaggingVerdictKind.No ? ReviewReason.ModelDisagrees
                : signals.Count < 2 ? ReviewReason.OneTagSignal : null;
            decisions.Add(new TagDecision(
                definition.Name,
                concrete,
                Evidence.Grade(quote, ocrText),
                reason is null ? ValueGrade.Review : ValueGrade.HeldBack,
                reason,
                quote,
                verdict.Reason,
                signals,
                verdict.Kind));
        }
        return decisions;
    }

    static string? Concrete(TagDefinition definition, string modelTag, string? precedentTag, string? date, string ocrText)
    {
        if (!definition.IsYearly)
            return definition.Name;
        if (definition.MatchesYear(modelTag))
            return modelTag;
        if (precedentTag is not null && definition.MatchesYear(precedentTag))
            return precedentTag;
        if (date is { Length: >= 4 } && definition.MatchesYear(definition.Name.Replace(TagDefinition.YearPlaceholder, date[..4], StringComparison.Ordinal)))
            return definition.Name.Replace(TagDefinition.YearPlaceholder, date[..4], StringComparison.Ordinal);
        var years = Text.Matches(ocrText, @"(?<!\d)(?:19|20)\d\d(?!\d)").Select(match => match.Value)
            .Distinct(StringComparer.Ordinal).ToList();
        return years.Count == 1
            ? definition.Name.Replace(TagDefinition.YearPlaceholder, years[0], StringComparison.Ordinal)
            : null;
    }
}
