using System.Text.Json;
using Kenny.Core.Configuration;
using Kenny.Core.Ocr;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Kenny.Tests.Ocr;

public sealed class MistralOcrClientTests : IDisposable
{
    readonly TempFolder _temp = new();
    readonly MistralMock _mistral = new();

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static readonly MistralTimings Fast = new() { RetryDelay = TimeSpan.FromMilliseconds(10), RequestTimeout = TimeSpan.FromSeconds(10) };

    MistralOcrClient Client(bool withKey = true)
    {
        var keyFile = Path.Combine(_temp.Path, "mistral_key");
        if (withKey)
            File.WriteAllText(keyFile, "test-key\n");
        var options = new KennyOptions();
        options.Mistral.KeyFile = keyFile;
        options.Mistral.OcrModel = "mistral-ocr-test";
        var monitor = new StaticMonitor(options);
        var http = new HttpClient { BaseAddress = new Uri(_mistral.Url) };
        return new MistralOcrClient(http, new MistralKey(monitor), monitor, Fast, new Random(1), TimeProvider.System, NullLogger<MistralOcrClient>.Instance);
    }

    [Fact]
    public async Task Pages_are_joined_in_order_and_the_request_carries_key_model_and_pdf()
    {
        _mistral.Ocr(200, MistralMock.Answer("# Seite eins", "Seite zwei"));

        var result = await Client().ReadAsync([1, 2, 3], Ct);

        Assert.Equal("# Seite eins\n\nSeite zwei", result.Text);
        Assert.Equal(2, result.Pages);
        Assert.Equal(
            [new OcrPageText(1, "# Seite eins"), new OcrPageText(2, "Seite zwei")],
            result.PageTexts);
        Assert.Null(result.Problem);
        var request = Assert.Single(_mistral.Server.LogEntries).RequestMessage ?? throw new InvalidOperationException("No request.");
        Assert.Equal("Bearer test-key", request.Headers?["Authorization"].Single());
        using var body = JsonDocument.Parse(request.Body ?? "{}");
        Assert.Equal("mistral-ocr-test", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("data:application/pdf;base64,AQID", body.RootElement.GetProperty("document").GetProperty("document_url").GetString());
    }

    [Fact]
    public async Task Engine_page_indexes_are_ordered_and_kept_for_source_mapping()
    {
        _mistral.Ocr(200, """{"pages":[{"index":1,"markdown":"Seite zwei"},{"index":0,"markdown":"Seite eins"}]}""");

        var result = await Client().ReadAsync([1], Ct);

        Assert.Equal("Seite eins\n\nSeite zwei", result.Text);
        Assert.Equal(
            [new OcrPageText(1, "Seite eins"), new OcrPageText(2, "Seite zwei")],
            result.PageTexts);
    }

    [Fact]
    public async Task Rate_limit_is_retried()
    {
        _mistral.OcrFailingOnce(429, MistralMock.Answer("Text"));

        var result = await Client().ReadAsync([1], Ct);

        Assert.Equal("Text", result.Text);
        Assert.Equal(2, _mistral.OcrRequests);
    }

    [Fact]
    public async Task Server_errors_give_up_after_the_last_attempt()
    {
        _mistral.Ocr(503);

        var result = await Client().ReadAsync([1], Ct);

        Assert.Equal(MistralOcrProblem.ServerError, result.Problem);
        Assert.Equal(3, _mistral.OcrRequests);
    }

    [Theory]
    [InlineData(401, MistralOcrProblem.Unauthorized)]
    [InlineData(402, MistralOcrProblem.PaymentRequired)]
    [InlineData(400, MistralOcrProblem.InvalidResponse)]
    public async Task Client_errors_are_not_retried(int status, MistralOcrProblem expected)
    {
        _mistral.Ocr(status);

        var result = await Client().ReadAsync([1], Ct);

        Assert.Equal(expected, result.Problem);
        Assert.Equal(1, _mistral.OcrRequests);
    }

    [Fact]
    public async Task Empty_text_is_a_problem_but_the_pages_are_still_charged()
    {
        _mistral.Ocr(200, MistralMock.Answer("  ", ""));

        var result = await Client().ReadAsync([1], Ct);

        Assert.Equal(MistralOcrProblem.EmptyText, result.Problem);
        Assert.Equal(2, result.Pages);
    }

    [Fact]
    public async Task Unreadable_answer_is_a_problem()
    {
        _mistral.Ocr(200, "not json");

        Assert.Equal(MistralOcrProblem.InvalidResponse, (await Client().ReadAsync([1], Ct)).Problem);
    }

    [Fact]
    public async Task Missing_key_file_sends_nothing()
    {
        _mistral.Ocr(200, MistralMock.Answer("Text"));

        var result = await Client(withKey: false).ReadAsync([1], Ct);

        Assert.Equal(MistralOcrProblem.NoKey, result.Problem);
        Assert.Equal(0, _mistral.OcrRequests);
    }

    [Fact]
    public void Key_file_path_may_start_in_the_home_folder() =>
        Assert.Equal(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config/kenny/mistral_key"),
            HomePath.Expand("~/.config/kenny/mistral_key"));

    public void Dispose()
    {
        _mistral.Dispose();
        _temp.Dispose();
    }

    sealed class StaticMonitor(KennyOptions value) : IOptionsMonitor<KennyOptions>
    {
        public KennyOptions CurrentValue => value;
        public KennyOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<KennyOptions, string?> listener) => null;
    }
}
