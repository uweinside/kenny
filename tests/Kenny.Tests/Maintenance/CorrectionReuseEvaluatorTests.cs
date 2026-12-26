using Kenny.Core.Documents;
using Kenny.Core.Maintenance;

namespace Kenny.Tests.Maintenance;

public sealed class CorrectionReuseEvaluatorTests
{
    [Fact]
    public void Held_out_synthetic_set_reports_fixed_and_repeated_mistakes()
    {
        var cases = Enumerable.Range(1, 3).Select(number => new CorrectionEvaluationCase(
            "case-" + number,
            Snapshot("Musterfirma GmbH"),
            Snapshot("Musterfirma"),
            Snapshot(number == 1 ? "Musterfirma GmbH" : "Musterfirma"))).ToList();
        cases.Add(new("case-4", Snapshot("Expected"), Snapshot("Expected"), Snapshot("Unexpected")));

        var report = CorrectionReuseEvaluator.Evaluate(cases);

        Assert.Equal(4, report.CaseCount);
        Assert.Equal(3, report.WithoutSupportMistakeCount);
        Assert.Equal(3, report.WithSupportMistakeCount);
        Assert.Equal(1, report.FixedMistakeCount);
        Assert.Equal(1, report.NewMistakeCount);
        var repeated = Assert.Single(report.RepeatedMistakes);
        Assert.Equal("correspondent", repeated.Target);
        Assert.Equal("Musterfirma GmbH", repeated.Expected);
        Assert.Equal("Musterfirma", repeated.Actual);
        Assert.Equal(2, repeated.Occurrences);
        Assert.Equal(3, repeated.WithoutSupportOccurrences);
        Assert.Equal(["case-2", "case-3"], repeated.CaseIds);
    }

    [Fact]
    public void Held_out_evaluation_does_not_modify_proposals()
    {
        var proposal = Snapshot("Unchanged proposal");
        var expected = Snapshot("Expected");
        var withSupport = Snapshot("Supported proposal");
        var originalJson = proposal.ToJson();

        CorrectionReuseEvaluator.Evaluate([new("synthetic", expected, proposal, withSupport)]);

        Assert.Equal(originalJson, proposal.ToJson());
    }

    static DocumentMetadataSnapshot Snapshot(string correspondent) =>
        new("Synthetic title", "Synthetic summary", new DateOnly(2026, 12, 20), correspondent,
            "Invoice", ["Synthetic"], [new(7, "Reference", DocumentFieldKind.Text, "S-42")]);
}
