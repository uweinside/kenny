using Kenny.Core.Research;

namespace Kenny.Tests.Research;

public sealed class CitedAnswerPolicyTests
{
    [Fact]
    public void Verifies_exact_citations_and_calculates_arithmetic_locally()
    {
        var first = new Guid("00000000-0000-0000-0000-000000000001");
        var second = new Guid("00000000-0000-0000-0000-000000000002");
        var firstPage = new Guid("00000000-0000-0000-0000-000000000011");
        var secondPage = new Guid("00000000-0000-0000-0000-000000000012");
        var evidence = new ResearchEvidenceSet(
        [
            new(first, firstPage, 1, "First receipt", new(2026, 1, 2), "The first receipt totals EUR 12.50."),
            new(second, secondPage, 3, "Second receipt", new(2026, 1, 3), "The second receipt totals EUR 7.25."),
        ]);
        var json = $$$"""
            {
              "status": "answered",
              "claims": [{
                "text": "Both selected receipts contain exact totals.",
                "citations": [
                  {"documentId":"{{{first}}}","pageId":"{{{firstPage}}}","pageNumber":1,"quote":"EUR 12.50"},
                  {"documentId":"{{{second}}}","pageId":"{{{secondPage}}}","pageNumber":3,"quote":"EUR 7.25"}
                ]
              }],
              "calculation": {
                "operation": "sum",
                "operands": [
                  {"literal":"EUR 12.50","value":12.50,"currency":"EUR",
                   "citation":{"documentId":"{{{first}}}","pageId":"{{{firstPage}}}","pageNumber":1,"quote":"EUR 12.50"}},
                  {"literal":"EUR 7.25","value":7.25,"currency":"EUR",
                   "citation":{"documentId":"{{{second}}}","pageId":"{{{secondPage}}}","pageNumber":3,"quote":"EUR 7.25"}}
                ]
              },
              "insufficientReason": null
            }
            """;

        Assert.True(CitedAnswerPolicy.TryValidate(json, evidence, out var answer, out var outcome));
        Assert.Equal("Verified", outcome);
        Assert.Equal(ResearchAnswerStatus.Answered, answer.Status);
        Assert.Equal(19.75m, Assert.IsType<ResearchArithmeticResult>(answer.Arithmetic).Value);
        Assert.Equal(2, Assert.Single(answer.Claims).Citations.Count);
    }

    [Fact]
    public void Refuses_a_citation_or_amount_not_found_verbatim_on_the_visible_page()
    {
        var document = Guid.NewGuid();
        var page = Guid.NewGuid();
        var evidence = new ResearchEvidenceSet([new(document, page, 2, "Synthetic", null, "Amount EUR 10.00")]);
        const string Template = """
            {
              "status":"answered",
              "claims":[{"text":"The amount is ten.","citations":[
                {"documentId":"DOCUMENT","pageId":"PAGE","pageNumber":2,"quote":"QUOTE"}
              ]}],
              "calculation":null,
              "insufficientReason":null
            }
            """;

        var invented = Template.Replace("DOCUMENT", document.ToString(), StringComparison.Ordinal)
            .Replace("PAGE", page.ToString(), StringComparison.Ordinal).Replace("QUOTE", "EUR 11.00", StringComparison.Ordinal);
        Assert.False(CitedAnswerPolicy.TryValidate(invented, evidence, out var rejected, out _));
        Assert.Equal(ResearchAnswerStatus.InsufficientEvidence, rejected.Status);

        var wrongPage = Template.Replace("DOCUMENT", Guid.NewGuid().ToString(), StringComparison.Ordinal)
            .Replace("PAGE", page.ToString(), StringComparison.Ordinal).Replace("QUOTE", "EUR 10.00", StringComparison.Ordinal);
        Assert.False(CitedAnswerPolicy.TryValidate(wrongPage, evidence, out _, out _));
    }

    [Fact]
    public void Refuses_a_proposed_total_and_rejects_mixed_currencies()
    {
        var document = Guid.NewGuid();
        var page = Guid.NewGuid();
        var evidence = new ResearchEvidenceSet(
            [new(document, page, 1, "Synthetic", null, "EUR 10.00 and USD 2.00")]);
        var json = $$$"""
            {
              "status":"answered",
              "claims":[{"text":"There are two amounts.","citations":[
                {"documentId":"{{{document}}}","pageId":"{{{page}}}","pageNumber":1,"quote":"EUR 10.00 and USD 2.00"}
              ]}],
              "calculation":{"operation":"sum","operands":[
                {"literal":"EUR 10.00","value":9.99,"currency":"EUR",
                 "citation":{"documentId":"{{{document}}}","pageId":"{{{page}}}","pageNumber":1,"quote":"EUR 10.00"}},
                {"literal":"USD 2.00","value":2.00,"currency":"USD",
                 "citation":{"documentId":"{{{document}}}","pageId":"{{{page}}}","pageNumber":1,"quote":"USD 2.00"}}
              ]},
              "insufficientReason":null
            }
            """;

        Assert.False(CitedAnswerPolicy.TryValidate(json, evidence, out _, out _));
    }

    [Fact]
    public void Accepts_an_explicit_evidence_gap_without_inventing_a_claim()
    {
        const string Json = """
            {
              "status":"insufficient",
              "claims":[],
              "calculation":null,
              "insufficientReason":"The selected pages do not include the comparison period."
            }
            """;

        Assert.True(CitedAnswerPolicy.TryValidate(Json, new([]), out var answer, out var outcome));
        Assert.Equal("InsufficientEvidence", outcome);
        Assert.Equal(ResearchAnswerStatus.InsufficientEvidence, answer.Status);
        Assert.Contains("comparison period", answer.Explanation, StringComparison.Ordinal);
        Assert.Empty(answer.Claims);
    }
}
