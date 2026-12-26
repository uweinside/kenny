using System.Text.RegularExpressions;
using Kenny.Core.Access;
using Kenny.Core.Ai;
using Kenny.Core.Data;
using Kenny.Core.Maintenance;
using Microsoft.EntityFrameworkCore;
using Pgvector;
using Pgvector.EntityFrameworkCore;

namespace Kenny.Core.Documents;

/// <summary>Queries the archive with classic search and, when vectors exist, scoped reciprocal-rank fusion.</summary>
public sealed partial class DocumentSearch(
    IDbContextFactory<KennyDb> databases,
    AiTaskEmbeddings? embeddings = null,
    OperationGate? gate = null)
{
    const int RankFusionConstant = 60;
    const int MinimumCandidatePool = 400;
    const int SourcesPerDocument = 4;

    /// <summary>Returns a bounded page of visible results, with the same access and filters for every rank.</summary>
    public async Task<IReadOnlyList<DocumentSearchHit>> SearchAsync(
        DocumentSearchRequest request, SignedInUser? caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (caller is null)
            return [];

        var text = request.Text?.Trim() ?? "";
        Validate(request, text);
        await using var db = await databases.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var documents = Filter(DocumentReader.VisibleTo(db, caller), request);
        if (text.Length == 0)
            return await BrowseAsync(documents, request, cancellationToken).ConfigureAwait(false);

        var pool = CandidatePool(request);
        var classic = await ClassicCandidatesAsync(db, documents, text, pool, cancellationToken).ConfigureAwait(false);
        var semantic = await SemanticCandidatesAsync(db, documents, text, pool, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<Candidate> candidates = semantic.Count == 0 ? classic : Fuse(classic, semantic);

        var sorted = request.Sort switch
        {
            DocumentSearchSort.Relevance => candidates
                .OrderByDescending(candidate => candidate.FusedScore)
                .ThenBy(candidate => candidate.DocumentId),
            DocumentSearchSort.Newest => candidates
                .OrderBy(candidate => candidate.DocumentDate is null)
                .ThenByDescending(candidate => candidate.DocumentDate)
                .ThenBy(candidate => candidate.DocumentId),
            DocumentSearchSort.Oldest => candidates
                .OrderBy(candidate => candidate.DocumentDate is null)
                .ThenBy(candidate => candidate.DocumentDate)
                .ThenBy(candidate => candidate.DocumentId),
            DocumentSearchSort.Title => candidates
                .OrderBy(candidate => candidate.Title)
                .ThenBy(candidate => candidate.DocumentId),
            _ => throw new ArgumentOutOfRangeException(nameof(request)),
        };
        return sorted.Skip(request.Offset).Take(request.Limit).Select(ToHit).ToArray();
    }

    static async Task<IReadOnlyList<DocumentSearchHit>> BrowseAsync(
        IQueryable<Document> documents, DocumentSearchRequest request, CancellationToken cancellationToken)
    {
        var ordered = request.Sort switch
        {
            DocumentSearchSort.Relevance => documents.OrderBy(d => d.Id),
            DocumentSearchSort.Newest => documents.OrderBy(d => d.DocumentDate == null)
                .ThenByDescending(d => d.DocumentDate).ThenBy(d => d.Id),
            DocumentSearchSort.Oldest => documents.OrderBy(d => d.DocumentDate == null)
                .ThenBy(d => d.DocumentDate).ThenBy(d => d.Id),
            DocumentSearchSort.Title => documents.OrderBy(d => d.Title).ThenBy(d => d.Id),
            _ => throw new ArgumentOutOfRangeException(nameof(request)),
        };
        var page = await ordered.Skip(request.Offset).Take(request.Limit)
            .Select(d => new { d.Id, d.Title, d.DocumentDate })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return page.Select(row => new DocumentSearchHit(row.Id, row.Title, row.DocumentDate, null)).ToArray();
    }

    static async Task<List<Candidate>> ClassicCandidatesAsync(
        KennyDb db,
        IQueryable<Document> documents,
        string text,
        int limit,
        CancellationToken cancellationToken)
    {
        var query =
            from document in documents
            join match in Matches(db, text) on document.Id equals match.DocumentId
            orderby match.Score descending, document.Id
            select new Candidate
            {
                DocumentId = document.Id,
                Title = document.Title,
                DocumentDate = document.DocumentDate,
                PageId = match.PageId,
                PageNumber = match.PageNumber,
                Headline = DocumentSearchModel.Passage(match.Body, text, match.Mode),
                FusedScore = match.Score,
            };
        return await query.Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    async Task<List<Candidate>> SemanticCandidatesAsync(
        KennyDb db,
        IQueryable<Document> documents,
        string text,
        int limit,
        CancellationToken cancellationToken)
    {
        // A restore locks the vectors for minutes while it builds their index; the words are searched all the same.
        if (embeddings is null || gate is { IsBackgroundPaused: true })
            return [];
        var model = embeddings.Model;
        var hasVectors =
            from embedding in db.DocumentEmbeddings
            join document in documents on embedding.DocumentId equals document.Id
            where embedding.Model == model
            select embedding.Id;
        if (!await hasVectors.AnyAsync(cancellationToken).ConfigureAwait(false))
            return [];

        var generated = await embeddings.GenerateAsync(
            [text],
            new AiTaskSource(Source: "research", SourceItemId: "embedding-query", SourcePart: 1),
            cancellationToken).ConfigureAwait(false);
        if (generated.Failure is not null)
            return [];
        var query = new Vector(generated.Vectors[0].ToArray());
        var sources =
            from embedding in db.DocumentEmbeddings
            join document in documents on embedding.DocumentId equals document.Id
            where embedding.Model == model
                && (embedding.PageId != null || embedding.DocumentRevision == document.Revision)
                && (embedding.PageId == null || db.Set<DocumentPageText>().Any(source =>
                    source.PageId == embedding.PageId && source.Engine == embedding.Engine))
            select new
            {
                embedding.DocumentId,
                document.Title,
                document.DocumentDate,
                document.Summary,
                embedding.SourceId,
                embedding.PageId,
                embedding.Engine,
                PageNumber = embedding.PageId == null ? (int?)null
                    : db.Set<DocumentPage>().Where(page => page.Id == embedding.PageId)
                        .Select(page => (int?)page.Number).Single(),
                Body = embedding.PageId == null
                    ? document.Title + "\n" + document.Summary
                    : db.Set<DocumentPageText>()
                        .Where(source => source.PageId == embedding.PageId && source.Engine == embedding.Engine)
                        .Select(source => source.Text).Single(),
                Distance = embedding.Vector.CosineDistance(query),
            };
        var rows = await sources.OrderBy(row => row.Distance)
            .ThenBy(row => row.DocumentId).ThenBy(row => row.SourceId)
            .Take(Math.Min(int.MaxValue / SourcesPerDocument, limit) * SourcesPerDocument)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.GroupBy(row => row.DocumentId)
            .Select(group => group.OrderBy(row => row.Distance).ThenBy(row => row.SourceId).First())
            .OrderBy(row => row.Distance).ThenBy(row => row.DocumentId)
            .Take(limit)
            .Select(row => new Candidate
            {
                DocumentId = row.DocumentId,
                Title = row.Title,
                DocumentDate = row.DocumentDate,
                PageId = row.PageId,
                PageNumber = row.PageNumber,
                Headline = Excerpt(row.Body),
                FusedScore = 1 - row.Distance,
                Semantic = true,
            }).ToList();
    }

    static Candidate[] Fuse(
        IReadOnlyList<Candidate> classic, IReadOnlyList<Candidate> semantic)
    {
        var merged = new Dictionary<Guid, Candidate>();
        for (var index = 0; index < classic.Count; index++)
        {
            var candidate = classic[index];
            candidate.FusedScore = RankContribution(index);
            merged[candidate.DocumentId] = candidate;
        }
        for (var index = 0; index < semantic.Count; index++)
        {
            var candidate = semantic[index];
            var contribution = RankContribution(index);
            if (merged.TryGetValue(candidate.DocumentId, out var existing))
                existing.FusedScore += contribution;
            else
            {
                candidate.FusedScore = contribution;
                merged[candidate.DocumentId] = candidate;
            }
        }
        return merged.Values.ToArray();
    }

    static double RankContribution(int zeroBasedRank) => 1d / (RankFusionConstant + zeroBasedRank + 1);

    static DocumentSearchHit ToHit(Candidate candidate) =>
        new(candidate.DocumentId, candidate.Title, candidate.DocumentDate,
            candidate.Headline is null
                ? null
                : new DocumentSearchHit.Passage(
                    candidate.PageId,
                    candidate.PageNumber,
                    candidate.Semantic
                        ? [new DocumentSearchHit.Span(candidate.Headline, false)]
                        : ParseSpans(candidate.Headline)));

    static IQueryable<Document> Filter(IQueryable<Document> documents, DocumentSearchRequest request)
    {
        if (request.DocumentIds.Count > 0)
        {
            var selection = request.DocumentIds.Distinct().ToArray();
            documents = documents.Where(d => selection.Contains(d.Id));
        }
        if (request.CorrespondentId is int correspondent)
            documents = documents.Where(d => d.CorrespondentId == correspondent);
        if (request.TypeId is int type)
            documents = documents.Where(d => d.TypeId == type);
        if (request.FromDate is DateOnly from)
            documents = documents.Where(d => d.DocumentDate >= from);
        if (request.ThroughDate is DateOnly through)
            documents = documents.Where(d => d.DocumentDate <= through);
        foreach (var tag in request.TagIds.Distinct())
            documents = documents.Where(d => d.Tags.Any(t => t.Id == tag));
        foreach (var range in request.NumericRanges)
        {
            var (fieldId, minimum, maximum, currency) = range;
            var wholePossible = currency is null && (minimum is null || minimum <= long.MaxValue)
                && (maximum is null || maximum >= long.MinValue);
            var lower = (long)Math.Clamp(decimal.Ceiling(minimum ?? long.MinValue), long.MinValue, long.MaxValue);
            var upper = (long)Math.Clamp(decimal.Floor(maximum ?? long.MaxValue), long.MinValue, long.MaxValue);
            documents = documents.Where(d => d.Fields.Any(f => f.FieldId == fieldId &&
                ((wholePossible && f.WholeNumber != null && f.WholeNumber >= lower && f.WholeNumber <= upper) ||
                (f.Number != null && f.Currency == currency &&
                    (minimum == null || f.Number >= minimum) && (maximum == null || f.Number <= maximum)))));
        }
        return documents;
    }

    static void Validate(DocumentSearchRequest request, string text)
    {
        if (text.Length > 256 || text.AsSpan().ContainsAny('\0', '\u0001', '\u0002') ||
            request.Limit is < 1 or > 100 || request.Offset < 0 ||
            request.DocumentIds.Any(id => id == Guid.Empty) || request.DocumentIds.Count > 10_000 ||
            request.FromDate > request.ThroughDate || !Enum.IsDefined(request.Sort) ||
            request.NumericRanges.Any(r => r.FieldId <= 0 || r.Minimum > r.Maximum ||
                (r.Currency is not null && !CurrencyCode().IsMatch(r.Currency))))
            throw new ArgumentException("Invalid archive search criteria.", nameof(request));
    }

    internal static IQueryable<RankedMatch> Matches(KennyDb db, string text)
    {
        var pattern = HasTrigram().IsMatch(text)
            ? "%" + text.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%"
            : null;
        var fuzzy = FuzzyWord().IsMatch(text);
        return db.Database.SqlQuery<RankedMatch>($"""
            WITH terms AS (
                SELECT {text}::text AS term, {pattern}::text AS pattern, {fuzzy} AS fuzzy,
                    plainto_tsquery('pg_catalog.german', {text}) AS de,
                    plainto_tsquery('pg_catalog.english', {text}) AS en
            ), sources AS (
                SELECT id AS document_id, NULL::uuid AS page_id, NULL::integer AS page_number, ''::text AS engine,
                    search_text AS body, search_german, search_english
                FROM documents
                UNION ALL
                SELECT p.document_id, p.id, p.number, t.engine, t.text, t.search_german, t.search_english
                FROM document_page_texts t JOIN document_pages p ON p.id = t.page_id
            ), matches AS (
                SELECT document_id, page_id, page_number, engine, body,
                    CASE WHEN search_german @@ de THEN ts_rank(search_german, de, 32) ELSE 0 END AS rank_de,
                    CASE WHEN search_english @@ en THEN ts_rank(search_english, en, 32) ELSE 0 END AS rank_en,
                    body ILIKE pattern AS partial,
                    strict_word_similarity(term, body) AS similarity
                FROM sources CROSS JOIN terms
                WHERE search_german @@ de OR search_english @@ en OR body ILIKE pattern OR (fuzzy AND body %>> term)
            )
            SELECT DISTINCT ON (document_id)
                document_id, page_id, page_number, body,
                CASE WHEN rank_de > 0 AND rank_de >= rank_en THEN 'german' WHEN rank_en > 0 THEN 'english'
                     WHEN partial THEN 'partial' ELSE 'fuzzy' END AS mode,
                CASE WHEN rank_de > 0 OR rank_en > 0 THEN 2 + greatest(rank_de, rank_en)
                     WHEN partial THEN 1 ELSE similarity END AS score
            FROM matches
            ORDER BY document_id, score DESC, page_number NULLS FIRST, engine COLLATE "C", page_id
            """);
    }

    static int CandidatePool(DocumentSearchRequest request)
    {
        var needed = (long)request.Offset + request.Limit;
        return (int)Math.Min(Math.Max(MinimumCandidatePool, needed), int.MaxValue / SourcesPerDocument);
    }

    static string Excerpt(string body)
    {
        const int length = 400;
        var text = body.ReplaceLineEndings(" ").Trim();
        if (text.Length <= length)
            return text;
        var end = text.LastIndexOf(' ', length);
        return text[..(end > length / 2 ? end : length)] + "…";
    }

    static List<DocumentSearchHit.Span> ParseSpans(string headline)
    {
        var spans = new List<DocumentSearchHit.Span>();
        var highlighted = false;
        var start = 0;
        for (var i = 0; i < headline.Length; i++)
        {
            if (headline[i] is not ('\u0001' or '\u0002'))
                continue;
            if (i > start)
                spans.Add(new(headline[start..i], highlighted));
            highlighted = headline[i] == '\u0001';
            start = i + 1;
        }
        if (start < headline.Length)
            spans.Add(new(headline[start..], highlighted));
        return spans;
    }

    [GeneratedRegex(@"[\p{L}\p{Nd}]{3}")]
    private static partial Regex HasTrigram();

    [GeneratedRegex(@"\A[\p{L}\p{Nd}]{4,}\z")]
    private static partial Regex FuzzyWord();

    [GeneratedRegex(@"\A[A-Z]{3}\z")]
    private static partial Regex CurrencyCode();

    internal sealed class RankedMatch
    {
        public Guid DocumentId { get; set; }
        public Guid? PageId { get; set; }
        public int? PageNumber { get; set; }
        public required string Body { get; set; }
        public required string Mode { get; set; }
        public float Score { get; set; }
    }

    sealed class Candidate
    {
        public Guid DocumentId { get; init; }
        public required string Title { get; init; }
        public DateOnly? DocumentDate { get; init; }
        public Guid? PageId { get; init; }
        public int? PageNumber { get; init; }
        public string? Headline { get; init; }
        public double FusedScore { get; set; }
        public bool Semantic { get; init; }
    }
}
