using Kenny.Core.Configuration;

namespace Kenny.Tests.Configuration;

public sealed class KennyOptionsValidatorTests
{
    const string DevPaperless = "http://paperless-dev-webserver-1:8000";

    static KennyOptions Valid() => new()
    {
        Paperless = { Url = DevPaperless },
        Presets = { new PresetOptions { Id = "page-by-page" } },
    };

    [Fact]
    public void Default_settings_with_one_preset_are_valid()
    {
        Assert.Empty(KennyOptionsValidator.Check(Valid()));
    }

    [Fact]
    public void Retention_above_a_year_and_a_daily_limit_above_1000_dollars_are_refused()
    {
        var options = Valid();
        options.Jobs.RetentionDays = 366;
        options.Mistral.DailyLimitUsd = 1001;
        options.Archive.Folder = "";

        var errors = KennyOptionsValidator.Check(options);

        Assert.Contains(errors, e => e.Contains("Kenny:Jobs:RetentionDays", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("Kenny:Mistral:DailyLimitUsd", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("Kenny:Archive:Folder", StringComparison.Ordinal));
    }

    [Fact]
    public void The_private_archive_folder_is_required()
    {
        var options = Valid();
        options.Archive.Folder = "";

        Assert.Contains(KennyOptionsValidator.Check(options), e => e.Contains("Kenny:Archive:Folder", StringComparison.Ordinal));
    }

    [Fact]
    public void Embedding_configuration_must_match_the_pgvector_column_and_have_a_price()
    {
        var options = Valid();
        options.Mistral.EmbeddingModel = "";
        options.Mistral.EmbeddingDimensions = 768;
        options.Mistral.EmbeddingPricePerMillionUsd = 0;

        var errors = KennyOptionsValidator.Check(options);

        Assert.Contains(errors, e => e.Contains("EmbeddingModel", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("EmbeddingDimensions", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("EmbeddingPricePerMillionUsd", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("dd.MM.yyyy")]
    [InlineData("yyyy-MM-dd")]
    [InlineData("d. MMMM yyyy")]
    public void Date_formats_that_show_day_month_and_year_are_accepted(string format)
    {
        var options = Valid();
        options.Display.DateFormat = format;

        Assert.Empty(KennyOptionsValidator.Check(options));
    }

    [Theory]
    [InlineData("")]
    [InlineData("MM.yyyy")]
    [InlineData("dd.MM.")]
    [InlineData("%")]
    public void Date_formats_that_lose_part_of_the_date_are_refused(string format)
    {
        var options = Valid();
        options.Display.DateFormat = format;

        Assert.Contains(KennyOptionsValidator.Check(options), e => e.Contains("Kenny:Display:DateFormat", StringComparison.Ordinal));
    }

    [Fact]
    public void Mistral_ocr_alone_is_refused_until_retention_is_confirmed()
    {
        var options = Valid();
        options.Ocr.Engine = OcrEngine.Mistral;
        options.Ocr.TestDocumentsOnly = true;

        Assert.Contains(KennyOptionsValidator.Check(options), e => e.Contains("MistralRetentionConfirmed", StringComparison.Ordinal));

        options.Ocr.MistralRetentionConfirmed = true;
        Assert.Empty(KennyOptionsValidator.Check(options));
    }

    [Fact]
    public void Test_documents_only_does_not_tie_kenny_to_a_development_paperless()
    {
        // Kenny no longer uploads (decision 24), so any Paperless address is fine for the sign-in.
        var options = Valid();
        options.Ocr.Engine = OcrEngine.Compare;
        options.Ocr.TestDocumentsOnly = true;
        options.Paperless.Url = "http://webserver:8000";

        Assert.Empty(KennyOptionsValidator.Check(options));
    }

    [Fact]
    public void Compare_without_confirmed_retention_needs_test_documents_only()
    {
        var options = Valid();
        options.Ocr.Engine = OcrEngine.Compare;

        Assert.Contains(KennyOptionsValidator.Check(options), e => e.Contains("TestDocumentsOnly=true", StringComparison.Ordinal));

        options.Ocr.TestDocumentsOnly = true;
        Assert.Empty(KennyOptionsValidator.Check(options));
    }

    [Fact]
    public void Kenny_starts_without_a_paperless_token_or_sign_in_group()
    {
        var options = Valid();
        options.Paperless.TokenFile = "";

        Assert.Empty(KennyOptionsValidator.Check(options));
    }

    [Fact]
    public void Scanners_and_presets_are_checked()
    {
        var options = Valid();
        options.Scanners.Add(new ScannerOptions { Name = "HP", Url = "192.168.178.20" });
        options.Scanners.Add(new ScannerOptions { Name = "hp", Url = "http://192.168.178.21" });
        options.Presets.Add(new PresetOptions { Id = "letter", Size = "Letter", Resolution = 50 });

        var errors = KennyOptionsValidator.Check(options);

        Assert.Contains(errors, e => e.Contains("Scanner 'HP': Url", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("used more than once", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("only the size A4", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("outside 75–1200 dpi", StringComparison.Ordinal));
    }

    [Fact]
    public void At_least_one_preset_is_required()
    {
        var options = Valid();
        options.Presets.Clear();

        Assert.Contains(KennyOptionsValidator.Check(options), e => e.Contains("at least one preset", StringComparison.Ordinal));
    }

    [Fact]
    public void Archive_and_job_folders_must_be_separate()
    {
        var options = Valid();
        options.Jobs.Folder = "/data/kenny";
        options.Archive.Folder = "/data/kenny/archive";

        Assert.Contains(KennyOptionsValidator.Check(options), e => e.Contains("Archive:Folder", StringComparison.Ordinal));
    }
}
