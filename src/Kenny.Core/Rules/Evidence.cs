namespace Kenny.Core.Rules;

/// <summary>Grades a quotation against the OCR text (OmNom <c>evidence</c>).</summary>
public static class Evidence
{
    public static EvidenceGrade Grade(string? quote, string text)
    {
        if (quote is null || Text.Length(quote.Trim()) is < 3 or > 400)
            return EvidenceGrade.Open;
        if (Text.Norm(text).Contains(Text.Norm(quote), StringComparison.Ordinal))
            return EvidenceGrade.Verbatim;

        var pieces = Text.Split(quote, @"\.{3,}|…").Select(Text.Flat).Where(p => p.Length > 0).ToList();
        var haystack = Text.Flat(text);
        var flatQuote = Text.Flat(quote);
        if (Text.Length(flatQuote) >= 6 && haystack.Contains(flatQuote, StringComparison.Ordinal))
            return EvidenceGrade.Normalised;
        if (pieces.Count < 2 || pieces.Min(Text.Length) < 3 || pieces.Sum(Text.Length) < 10)
            return EvidenceGrade.Open;

        foreach (var match in Text.Matches(haystack, Text.Escape(pieces[0])).Cast<System.Text.RegularExpressions.Match>())
        {
            var cursor = match.Index + match.Length;
            var found = true;
            foreach (var piece in pieces.Skip(1))
            {
                // Python: h.find(p, cursor, cursor + 180 + len(p)), the piece must end inside that window.
                var end = Math.Min(haystack.Length, cursor + 180 + piece.Length);
                var j = end - cursor >= piece.Length ? haystack.IndexOf(piece, cursor, end - cursor, StringComparison.Ordinal) : -1;
                if (j < 0)
                {
                    found = false;
                    break;
                }
                cursor = j + piece.Length;
            }
            if (found)
                return EvidenceGrade.Fragments;
        }
        return EvidenceGrade.Open;
    }
}
