using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Kenny.Core.Research;

internal static partial class CitedAnswerPolicy
{
    static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    internal static bool TryValidate(
        string content,
        ResearchEvidenceSet evidence,
        out ResearchAnswer answer,
        out string problem)
    {
        answer = Insufficient("Kenny could not verify an answer from the visible evidence.");
        problem = "The provider returned an invalid research answer.";
        ModelReply? reply;
        try
        {
            reply = JsonSerializer.Deserialize<ModelReply>(content, Json);
        }
        catch (JsonException)
        {
            return false;
        }
        if (reply is null || string.IsNullOrWhiteSpace(reply.Status))
            return false;
        if (reply.Status.Equals("insufficient", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(reply.InsufficientReason) || reply.InsufficientReason.Length > 1000)
                return false;
            answer = Insufficient(reply.InsufficientReason.Trim());
            problem = "InsufficientEvidence";
            return true;
        }
        if (!reply.Status.Equals("answered", StringComparison.OrdinalIgnoreCase)
            || reply.Claims is null or { Count: 0 or > 25 })
            return false;

        var claims = new List<ResearchClaim>();
        foreach (var claim in reply.Claims)
        {
            if (string.IsNullOrWhiteSpace(claim.Text) || claim.Text.Length > 2000
                || claim.Citations is null or { Count: 0 or > 10 }
                || !TryCitations(claim.Citations, evidence, out var citations))
                return false;
            claims.Add(new(claim.Text.Trim(), citations));
        }

        ResearchArithmeticResult? arithmetic = null;
        if (reply.Calculation is not null)
        {
            if (!TryArithmetic(reply.Calculation, evidence, out arithmetic))
                return false;
        }
        answer = new(ResearchAnswerStatus.Answered, claims, arithmetic, null);
        problem = "Verified";
        return true;
    }

    internal static ResearchAnswer Insufficient(string explanation) =>
        new(ResearchAnswerStatus.InsufficientEvidence, [], null, explanation);

    static bool TryCitations(
        IReadOnlyList<ModelCitation> input,
        ResearchEvidenceSet evidence,
        out IReadOnlyList<ResearchCitation> citations)
    {
        citations = [];
        var result = new List<ResearchCitation>();
        foreach (var item in input)
        {
            if (!TryCitation(item, evidence, out var citation))
                return false;
            result.Add(citation);
        }
        citations = result;
        return true;
    }

    static bool TryCitation(
        ModelCitation input,
        ResearchEvidenceSet evidence,
        out ResearchCitation citation)
    {
        citation = new(Guid.Empty, Guid.Empty, 0, "");
        if (input.Quote is null || input.Quote.Length is < 1 or > 600 || input.PageNumber < 1)
            return false;
        var page = evidence.Pages.FirstOrDefault(p =>
            p.DocumentId == input.DocumentId && p.PageId == input.PageId && p.PageNumber == input.PageNumber);
        if (page is null || !page.Text.Contains(input.Quote, StringComparison.Ordinal))
            return false;
        citation = new(page.DocumentId, page.PageId, page.PageNumber, input.Quote);
        return true;
    }

    static bool TryArithmetic(
        ModelCalculation input,
        ResearchEvidenceSet evidence,
        out ResearchArithmeticResult? result)
    {
        result = null;
        if (!TryOperation(input.Operation, out var operation) || input.Operands is null or { Count: 0 or > 100 })
            return false;
        var operands = new List<ResearchArithmeticOperand>();
        string? currency = null;
        foreach (var item in input.Operands)
        {
            if (item.Citation is null || item.Literal is null || item.Literal.Length is < 1 or > 100
                || !TryCitation(item.Citation, evidence, out var citation)
                || !citation.Quote.Contains(item.Literal, StringComparison.Ordinal)
                || !TryAmount(item.Literal, item.Currency, out var value, out var unit)
                || value != item.Value)
                return false;
            if (operation == ResearchArithmeticOperation.Difference && operands.Count == 1 && input.Operands.Count < 2)
                return false;
            currency ??= unit;
            if (!string.Equals(currency, unit, StringComparison.Ordinal))
                return false;
            operands.Add(new(item.Literal, value, unit, citation));
        }
        if (operation == ResearchArithmeticOperation.Difference && operands.Count < 2)
            return false;
        try
        {
            var total = operation switch
            {
                ResearchArithmeticOperation.Sum => checked(operands.Sum(o => o.Value)),
                ResearchArithmeticOperation.Difference =>
                    checked(operands[0].Value - operands.Skip(1).Sum(o => o.Value)),
                ResearchArithmeticOperation.Average => checked(operands.Sum(o => o.Value) / operands.Count),
                _ => throw new InvalidOperationException("Unknown arithmetic operation."),
            };
            result = new(operation, total, currency ?? "", operands);
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    static bool TryOperation(string? text, out ResearchArithmeticOperation operation) =>
        Enum.TryParse(text, ignoreCase: true, out operation) && Enum.IsDefined(operation);

    static bool TryAmount(string literal, string? suppliedCurrency, out decimal value, out string currency)
    {
        value = 0;
        currency = "";
        var match = Amount().Match(literal);
        if (!match.Success)
            return false;
        var prefix = match.Groups["prefix"].Value;
        var suffix = match.Groups["suffix"].Value;
        if (prefix.Length > 0 && suffix.Length > 0 && !string.Equals(prefix, suffix, StringComparison.Ordinal))
            return false;
        currency = prefix.Length > 0 ? prefix : suffix;
        if (!string.IsNullOrWhiteSpace(suppliedCurrency)
            && !string.Equals(currency, suppliedCurrency, StringComparison.Ordinal))
            return false;
        if (!currency.Equals(suppliedCurrency ?? "", StringComparison.Ordinal))
            return false;
        var number = match.Groups["number"].Value.Replace(',', '.');
        return decimal.TryParse(number, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out value);
    }

    [GeneratedRegex(
        @"\A(?: (?<prefix>[A-Z]{3})\s+)?(?<number>[+-]?\d+(?:[.,]\d{1,2})?)(?:\s+(?<suffix>[A-Z]{3}))?\z",
        RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Amount();

    sealed class ModelReply
    {
        public string? Status { get; init; }
        public IReadOnlyList<ModelClaim>? Claims { get; init; }
        public ModelCalculation? Calculation { get; init; }
        [JsonPropertyName("insufficientReason")]
        public string? InsufficientReason { get; init; }
    }

    sealed class ModelClaim
    {
        public string? Text { get; init; }
        public IReadOnlyList<ModelCitation>? Citations { get; init; }
    }

    sealed class ModelCalculation
    {
        public string? Operation { get; init; }
        public IReadOnlyList<ModelOperand>? Operands { get; init; }
    }

    sealed class ModelOperand
    {
        public string? Literal { get; init; }
        public decimal Value { get; init; }
        public string? Currency { get; init; }
        public ModelCitation? Citation { get; init; }
    }

    sealed class ModelCitation
    {
        public Guid DocumentId { get; init; }
        public Guid PageId { get; init; }
        public int PageNumber { get; init; }
        public string? Quote { get; init; }
    }
}
