namespace Kenny.Core.Rules;

/// <summary>
/// Why a value is held back or needs a look. The comments give OmNom's German wording.
/// The last four are soft: the value is still proposed, marked for review.
/// </summary>
public enum ReviewReason
{
    /// <summary>Außerhalb der Regeln: not an allowed type, field or tag.</summary>
    OutsideRules,
    /// <summary>Mehrere Werte: the field was proposed with different values.</summary>
    MultipleValues,
    /// <summary>Mehrfachbeleg: several invoice or contract numbers, so fields may mix documents.</summary>
    MultipleDocuments,
    /// <summary>Eigene Seite: the correspondent is one of the owner's own names.</summary>
    OwnSide,
    /// <summary>Aussteller prüfen: no word of the correspondent appears in its quotation.</summary>
    CheckIssuer,
    /// <summary>Datumsbezug prüfen: the quotation does not contain the date.</summary>
    CheckDateReference,
    /// <summary>Stichtag statt Zeitraum prüfen: a cut-off date where a period was expected.</summary>
    CutOffInsteadOfPeriod,
    /// <summary>Datumsformat: not an ISO date.</summary>
    DateFormat,
    /// <summary>Betrag prüfen: the amount's digits are not in the quotation.</summary>
    CheckAmount,
    /// <summary>Nummer prüfen: the number is not in the quotation.</summary>
    CheckNumber,
    /// <summary>Keine eindeutige Kundennummer: no customer number label next to the value.</summary>
    NoClearCustomerNumber,
    /// <summary>Produktbezug fehlt: a bank or payment where a product was expected.</summary>
    NoProductReference,
    /// <summary>Depotnummer prüfen: a depot number proposed as contract number.</summary>
    CheckDepotNumber,
    /// <summary>Zahlungsdatum prüfen: the quotation does not mention a payment.</summary>
    CheckPaymentDate,
    /// <summary>Kein Texttreffer: the quotation is not in the OCR text.</summary>
    NoTextMatch,
    /// <summary>Kein Rechnungsbeleg: an invoice field on a document that is not an invoice.</summary>
    NotAnInvoice,
    /// <summary>Nur manuell · keine automatische Zuordnung: the tag's mode leaves it to a person.</summary>
    ManualOnly,
    /// <summary>kenny: the tag passed the checks, but its mode only offers it to the reviewer.</summary>
    SuggestOnly,
    /// <summary>Only one independent tagging signal spoke for the tag, so a person should confirm it.</summary>
    OneTagSignal,
    /// <summary>The model said no to a tag that other signals speak for.</summary>
    ModelDisagrees,
    /// <summary>Erbfall nicht belegt: the inheritance tag without evidence of an inheritance.</summary>
    InheritanceNotEvidenced,
    /// <summary>Typ passt nicht: a type tag that differs from the document type.</summary>
    TypeMismatch,
    /// <summary>Fahrzeugkonflikt: tags of vehicles that exclude each other.</summary>
    VehicleConflict,

    /// <summary>Name nur im Dokumenttext gefunden: the correspondent appears in the text, but not in its quotation.</summary>
    NameOnlyInText,
    /// <summary>Typ ohne bestätigtes Zitat: an allowed type whose quotation is not in the text.</summary>
    TypeWithoutQuote,
    /// <summary>Zeitraum aus Monat oder Jahr abgeleitet: a period derived from a month or year.</summary>
    PeriodDerived,
    /// <summary>Bezeichnung nur im Dokumenttext gefunden: the customer number label is only in the surrounding text.</summary>
    LabelOnlyInText,
}
