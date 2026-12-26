using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Kenny.Tests.Ocr;

/// <summary>A mocked Mistral API (WireMock.Net) with ready-made OCR answers.</summary>
public sealed class MistralMock : IDisposable
{
    public WireMockServer Server { get; } = WireMockServer.Start();

    public string Url => Server.Url + "/";

    public static string Answer(params string[] pages) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            pages = pages.Select((markdown, index) => new { index, markdown }),
            model = "mistral-ocr-test",
            usage_info = new { pages_processed = pages.Length, doc_size_bytes = 1000 },
        });

    /// <summary>Every OCR request gets this answer.</summary>
    public MistralMock Ocr(int status, string? body = null)
    {
        Server.Given(Request.Create().WithPath("/v1/ocr").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(status).WithHeader("Content-Type", "application/json").WithBody(body ?? "{}"));
        return this;
    }

    /// <summary>The first OCR request gets <paramref name="firstStatus"/>, later ones <paramref name="thenBody"/>.</summary>
    public MistralMock OcrFailingOnce(int firstStatus, string thenBody)
    {
        Server.Given(Request.Create().WithPath("/v1/ocr").UsingPost()).InScenario("once").WillSetStateTo("failed")
            .RespondWith(Response.Create().WithStatusCode(firstStatus));
        Server.Given(Request.Create().WithPath("/v1/ocr").UsingPost()).InScenario("once").WhenStateIs("failed")
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody(thenBody));
        return this;
    }

    /// <summary>A valid synthetic metadata reply with OmNom's German keys.</summary>
    public const string ValidReply = """
        {"titel":"Rechnung Musterfirma 2024-03","datum":"2024-03-01","datumsbeleg":"vom 01.03.2024","korrespondent":"Musterfirma GmbH","partnerbeleg":"Musterfirma GmbH, Beispielstraße 1","typ":"Rechnung","typbeleg":"Rechnung Nr. 2024-118","tags":[],"felder":[{"name":"Rechnungsbetrag","wert":"123,45 EUR","beleg":"Gesamtbetrag: 123,45 EUR"}],"kurz":"Rechnung der Musterfirma über 123,45 EUR.","unsicher":"","nicht_vorhanden":[],"entscheidung":""}
        """;

    /// <summary>A chat completion with <paramref name="content"/> (a JSON string or block list) and token counts.</summary>
    public static string ChatAnswer(object content, string finishReason = "stop", int promptTokens = 1000, int completionTokens = 500) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            choices = new[] { new { index = 0, message = new { role = "assistant", content }, finish_reason = finishReason } },
            usage = new { prompt_tokens = promptTokens, completion_tokens = completionTokens, total_tokens = promptTokens + completionTokens, completion_tokens_details = new { reasoning_tokens = completionTokens / 2 } },
        });

    /// <summary>Chat requests get these answers in turn; the last one repeats.</summary>
    public MistralMock Chat(params (int Status, string Body)[] answers)
    {
        for (var i = 0; i < answers.Length; i++)
        {
            var request = Request.Create().WithPath("/v1/chat/completions").UsingPost();
            var given = Server.Given(request).InScenario("chat");
            // The first answer has no state condition: it applies while the scenario has not started.
            if (i > 0)
                given = given.WhenStateIs($"after {i}");
            if (i < answers.Length - 1)
                given = given.WillSetStateTo($"after {i + 1}");
            given.RespondWith(Response.Create().WithStatusCode(answers[i].Status).WithHeader("Content-Type", "application/json").WithBody(answers[i].Body));
        }
        return this;
    }

    public MistralMock DelayedChat(TimeSpan delay, string content)
    {
        Server.Given(Request.Create().WithPath("/v1/chat/completions").UsingPost())
            .RespondWith(Response.Create().WithDelay(delay).WithStatusCode(200)
                .WithHeader("Content-Type", "application/json").WithBody(ChatAnswer(content)));
        return this;
    }

    public IReadOnlyList<System.Text.Json.JsonDocument> ChatRequests =>
        [.. Server.LogEntries.Where(e => e.RequestMessage?.Path == "/v1/chat/completions").Select(e => System.Text.Json.JsonDocument.Parse(e.RequestMessage?.Body ?? "{}"))];

    public int OcrRequests => Server.LogEntries.Count(e => e.RequestMessage?.Path == "/v1/ocr");

    public void Dispose() => Server.Stop();
}
