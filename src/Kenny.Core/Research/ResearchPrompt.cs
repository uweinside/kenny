using System.Text.Encodings.Web;
using System.Text.Json;

namespace Kenny.Core.Research;

internal static class ResearchPrompt
{
    internal const int Version = 1;
    static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    static readonly string System = Resource();

    internal static string SystemMessage => System;

    internal static string UserMessage(string question, IReadOnlyList<ResearchEvidence> evidence) =>
        JsonSerializer.Serialize(new
        {
            question,
            evidence = evidence.Select(page => new
            {
                page.DocumentId,
                page.PageId,
                page.PageNumber,
                page.DocumentTitle,
                page.DocumentDate,
                page.Text,
            }),
        }, Json);

    static string Resource()
    {
        using var stream = typeof(ResearchPrompt).Assembly
            .GetManifestResourceStream("Kenny.Core.Ai.Prompts.research-answer.txt")
            ?? throw new InvalidOperationException("The research answer prompt resource is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().TrimEnd();
    }
}
