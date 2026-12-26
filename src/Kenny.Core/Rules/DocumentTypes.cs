namespace Kenny.Core.Rules;

/// <summary>The document types the model may choose (OmNom <c>TYPES</c>); Paperless names stay German.</summary>
public static class DocumentTypes
{
    public static readonly IReadOnlyList<string> All =
    [
        "Rechnung", "Proformarechnung", "Kassenbeleg", "Anschreiben", "Abrechnung", "Depotabrechnung", "Bestandsmitteilung",
        "Überweisungsauftrag", "Zahlungsbeleg", "Vertrag", "Versicherungspolice", "Bescheid", "Steuerbescheid", "Kontoauszug",
        "Urkunde", "Wartungsnachweis", "Garantienachweis", "Sonstiges",
    ];
}
