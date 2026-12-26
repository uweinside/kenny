namespace Kenny.Core.Documents;

/// <summary>A typed archive value. Missing fields have no row; money uses a decimal and currency code.</summary>
public sealed class DocumentFieldValue
{
    public Guid DocumentId { get; init; }
    public int FieldId { get; init; }
    public required DocumentFieldKind Kind { get; init; }
    public required DocumentField Field { get; init; }
    public string? Text { get; set; }
    public DateOnly? Date { get; set; }
    public long? WholeNumber { get; set; }
    public decimal? Number { get; set; }
    public bool? Boolean { get; set; }
    public string? Currency { get; set; }
}
