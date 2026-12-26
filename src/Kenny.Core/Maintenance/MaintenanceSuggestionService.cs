using System.Data;
using System.Text;
using Kenny.Core.Access;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Rules;
using Microsoft.EntityFrameworkCore;

namespace Kenny.Core.Maintenance;

/// <summary>Builds deterministic, read-only maintenance suggestions from the caller's visible archive.</summary>
public sealed class MaintenanceSuggestionService(IDbContextFactory<KennyDb> databases)
{
    const int MinimumGroupSize = 3;
    const int MinimumPresentFieldValues = 2;
    const int MinimumOcrCharacters = 8;
    const int MinimumReadablePercent = 55;

    /// <summary>
    /// Returns suggestions from one repeatable-read archive snapshot. Null and stale sessions see the same empty report
    /// as an account with no visible documents; no document or vocabulary record is changed.
    /// </summary>
    public async Task<MaintenanceSuggestionReport> GetAsync(SignedInUser? caller, CancellationToken cancellationToken)
    {
        if (caller is null)
            return new MaintenanceSuggestionReport(0, []);

        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database
            .BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        var documents = await DocumentReader.VisibleTo(db, caller).AsNoTracking()
            .Select(d => new Snapshot(
                d.Id,
                d.Correspondent == null ? null : new Vocabulary(d.Correspondent.Id, d.Correspondent.Name),
                d.Type == null ? null : new Vocabulary(d.Type.Id, d.Type.Name),
                d.Fields.OrderBy(f => f.FieldId).Select(f => new Field(f.FieldId, f.Field.Name)).ToList(),
                d.Pages.OrderBy(p => p.Number)
                    .Select(p => new Page(p.Id, p.Texts.OrderBy(t => t.Engine)
                        .Select(t => new PageText(t.Engine, t.Text)).ToList())).ToList(),
                d.Assets.Where(a => a.Kind == DocumentAssetKind.Original)
                    .OrderBy(a => a.Sha256).ThenBy(a => a.Id).Select(a => a.Sha256).ToList()))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        var suggestions = DuplicateOriginals(documents)
            .Concat(InconsistentCorrespondents(documents))
            .Concat(MissingTypedFields(documents))
            .Concat(PoorOcr(documents))
            .OrderByDescending(s => s.ImpactScore)
            .ThenByDescending(s => s.AffectedDocumentCount)
            .ThenBy(s => s.Kind)
            .ThenBy(s => s.Id, StringComparer.Ordinal)
            .Select((suggestion, index) => suggestion with { Rank = index + 1 })
            .ToList();
        return new MaintenanceSuggestionReport(documents.Count, suggestions);
    }

    static IEnumerable<MaintenanceSuggestion> DuplicateOriginals(IReadOnlyList<Snapshot> documents) =>
        documents.SelectMany(document => document.Originals.Select(hash => (document, hash)))
            .GroupBy(pair => pair.hash, StringComparer.Ordinal)
            .Select(group => (Hash: group.Key,
                Ids: group.Select(pair => pair.document.Id).Distinct().Order().ToList()))
            .Where(candidate => candidate.Ids.Count > 1)
            .Select(candidate => new MaintenanceSuggestion(
                "duplicate-original:" + candidate.Hash + ":"
                + string.Join(':', candidate.Ids.Select(id => id.ToString("N"))),
                MaintenanceSuggestionKind.DuplicateOriginal,
                MaintenanceImpact.High,
                400_000 + candidate.Ids.Count * 100,
                candidate.Ids.Count,
                candidate.Ids,
                [new DuplicateOriginalEvidence(candidate.Hash)]));

    static IEnumerable<MaintenanceSuggestion> InconsistentCorrespondents(IReadOnlyList<Snapshot> documents)
    {
        var groups = documents.Where(d => d.Correspondent is not null)
            .GroupBy(d => Text.Flat(d.Correspondent!.Name), StringComparer.Ordinal)
            .Where(group => group.Key.Length > 0
                && group.Select(d => d.Correspondent!.Id).Distinct().Count() > 1);
        foreach (var group in groups)
        {
            var ids = group.Select(d => d.Id).Distinct().Order().ToList();
            var variants = group.GroupBy(d => d.Correspondent!.Id)
                .Select(variant => new CorrespondentVariantEvidence(
                    variant.Key,
                    variant.First().Correspondent!.Name,
                    variant.Select(document => document.Id).Distinct().Count()))
                .OrderBy(evidence => evidence.CorrespondentId)
                .Cast<MaintenanceEvidence>()
                .ToList();
            yield return new MaintenanceSuggestion(
                "inconsistent-correspondent:" + string.Join(':', variants
                    .Cast<CorrespondentVariantEvidence>().Select(e => e.CorrespondentId)),
                MaintenanceSuggestionKind.InconsistentCorrespondent,
                MaintenanceImpact.High,
                300_000 + ids.Count * 100 + variants.Count,
                ids.Count,
                ids,
                variants);
        }
    }

    static IEnumerable<MaintenanceSuggestion> MissingTypedFields(IReadOnlyList<Snapshot> documents)
    {
        foreach (var suggestion in MissingFields(
            documents.Where(document => document.Correspondent is not null),
            MaintenanceFieldScope.Correspondent,
            document => document.Correspondent!))
            yield return suggestion;
        foreach (var suggestion in MissingFields(
            documents.Where(document => document.Type is not null),
            MaintenanceFieldScope.DocumentType,
            document => document.Type!))
            yield return suggestion;
    }

    static IEnumerable<MaintenanceSuggestion> MissingFields(
        IEnumerable<Snapshot> documents,
        MaintenanceFieldScope scope,
        Func<Snapshot, Vocabulary> vocabulary)
    {
        foreach (var group in documents.GroupBy(document => vocabulary(document).Id))
        {
            var members = group.OrderBy(document => document.Id).ToList();
            if (members.Count < MinimumGroupSize)
                continue;
            var fields = members.SelectMany(document => document.Fields)
                .GroupBy(field => field.Id)
                .OrderBy(field => field.Key);
            foreach (var values in fields)
            {
                var present = values.Select(value => value).Count();
                if (present < MinimumPresentFieldValues || present * 2 < members.Count)
                    continue;
                var missing = members.Where(document => document.Fields.All(field => field.Id != values.Key))
                    .Select(document => document.Id).Order().ToList();
                if (missing.Count == 0)
                    continue;
                var first = values.First();
                var label = vocabulary(members[0]);
                yield return new MaintenanceSuggestion(
                    $"missing-{scope.ToString().ToLowerInvariant()}-field:{label.Id}:{first.Id}",
                    MaintenanceSuggestionKind.MissingTypedField,
                    MaintenanceImpact.Medium,
                    200_000 + missing.Count * 100 + present,
                    missing.Count,
                    missing,
                    [new MissingFieldEvidence(first.Id, first.Name, scope, label.Id, label.Name, present, members.Count)]);
            }
        }
    }

    static IEnumerable<MaintenanceSuggestion> PoorOcr(IReadOnlyList<Snapshot> documents)
    {
        foreach (var document in documents.OrderBy(d => d.Id))
        {
            var evidence = document.Pages.SelectMany(page => page.Texts
                    .Where(text => !string.IsNullOrWhiteSpace(text.Text))
                    .Select(text => (Page: page, Text: text, Quality: Measure(text.Text)))
                    .OrderByDescending(text => text.Quality.Percent)
                    .ThenByDescending(text => text.Quality.Alphanumeric)
                    .ThenBy(text => text.Text.Engine)
                    .Take(1))
                .Where(text => text.Quality.Characters >= MinimumOcrCharacters
                    && text.Quality.Percent < MinimumReadablePercent)
                .Select(text => new PoorOcrEvidence(
                    text.Page.Id, text.Text.Engine, text.Quality.Alphanumeric, text.Quality.Characters, text.Quality.Percent))
                .Cast<MaintenanceEvidence>()
                .ToList();
            if (evidence.Count == 0)
                continue;
            yield return new MaintenanceSuggestion(
                "poor-ocr:" + document.Id.ToString("N"),
                MaintenanceSuggestionKind.PoorOcr,
                MaintenanceImpact.Medium,
                100_000 + evidence.Count * 100,
                1,
                [document.Id],
                evidence);
        }
    }

    static Quality Measure(string value)
    {
        var characters = 0;
        var alphanumeric = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
                continue;
            characters++;
            if (Rune.IsLetterOrDigit(rune) || Rune.IsNumber(rune))
                alphanumeric++;
        }
        return new Quality(characters, alphanumeric,
            characters == 0 ? 100 : alphanumeric * 100 / characters);
    }

    sealed record Snapshot(
        Guid Id,
        Vocabulary? Correspondent,
        Vocabulary? Type,
        IReadOnlyList<Field> Fields,
        IReadOnlyList<Page> Pages,
        IReadOnlyList<string> Originals);

    sealed record Vocabulary(int Id, string Name);
    sealed record Field(int Id, string Name);
    sealed record Page(Guid Id, IReadOnlyList<PageText> Texts);
    sealed record PageText(PageTextEngine Engine, string Text);
    sealed record Quality(int Characters, int Alphanumeric, int Percent);
}
