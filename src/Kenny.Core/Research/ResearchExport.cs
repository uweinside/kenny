namespace Kenny.Core.Research;

/// <summary>The exact visible documents in a persisted selection, ordered as selected by the user.</summary>
public sealed record ResearchExport(int Version, DateTimeOffset ExportedAt, IReadOnlyList<ResearchExport.Document> Documents)
{
    /// <summary>One archive document without blob paths or private storage references.</summary>
    public sealed record Document(
        Guid Id,
        string Source,
        string SourceItemId,
        int SourcePart,
        string Title,
        string Summary,
        DateOnly? DocumentDate,
        string? Correspondent,
        string? Type,
        IReadOnlyList<string> Tags,
        IReadOnlyList<Field> Fields,
        IReadOnlyList<Page> Pages,
        IReadOnlyList<Asset> Assets);

    /// <summary>One typed metadata value in its native representation.</summary>
    public sealed record Field(string Name, string Kind, string? Text, DateOnly? Date, long? WholeNumber,
        decimal? Number, bool? Boolean, string? Currency);

    /// <summary>One stable page and its available engine texts.</summary>
    public sealed record Page(Guid Id, int Number, int SourceNumber, IReadOnlyList<PageText> Texts);

    /// <summary>One available page-text engine result.</summary>
    public sealed record PageText(string Engine, string Text);

    /// <summary>One archive asset reference; hashes do not grant storage access.</summary>
    public sealed record Asset(Guid Id, string Kind, string Sha256, string MediaType);
}
