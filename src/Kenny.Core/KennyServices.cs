using Kenny.Core.Access;
using Kenny.Core.Ai;
using Kenny.Core.Archive;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Core.Documents;
using Kenny.Core.Escl;
using Kenny.Core.Imaging;
using Kenny.Core.Jobs;
using Kenny.Core.Maintenance;
using Kenny.Core.Ocr;
using Kenny.Core.Paperless;
using Kenny.Core.Research;
using Kenny.Core.Settings;
using Kenny.Core.Tags;
using Kenny.Core.Transfer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kenny.Core;

/// <summary>Registers kenny's services, so the web app and the tests wire them up the same way.</summary>
public static class KennyServices
{
    public static IServiceCollection AddKennyCore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(new ScanTimings());
        services.TryAddSingleton(new MistralTimings());
        services.TryAddSingleton(new PaperlessTimings());
        // Retry jitter only; injectable so tests are deterministic.
        services.TryAddSingleton(Random.Shared);

        // EsclClient sets a timeout per request (10 s, 90 s while a page is read); this is only a backstop.
        services.AddHttpClient(EsclClientFactory.HttpClientName, http => http.Timeout = TimeSpan.FromMinutes(3))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddSingleton<EsclClientFactory>();
        services.AddSingleton<ScannerProbe>();
        services.AddSingleton<ScanOperation>();

        services.AddSingleton<PageEnhancer>();
        services.AddSingleton<ExternalTool>();
        services.AddSingleton<OcrMyPdf>();
        services.AddSingleton<MistralKey>();
        // The request timeout is per attempt in MistralOcrClient; this is only a backstop.
        services.AddHttpClient<MistralOcrClient>((provider, http) =>
        {
            http.BaseAddress = new Uri(provider.GetRequiredService<IOptions<KennyOptions>>().Value.Mistral.Url);
            http.Timeout = TimeSpan.FromMinutes(10);
        }).UseSocketsHttpHandler(LongLived).SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddSingleton<Spending>();
        services.AddSingleton<ArchiveContextStore>();
        services.AddSingleton<ArchiveContextProvider>();
        services.AddSingleton<TagStore>();
        services.AddSingleton<TagPerformanceService>();
        services.AddSingleton<TagTrialService>();
        services.AddHostedService<ArchiveContextCheck>();
        services.AddHttpClient<MistralChatClient>((provider, http) =>
        {
            http.BaseAddress = new Uri(provider.GetRequiredService<IOptions<KennyOptions>>().Value.Mistral.Url);
            // The timeout is per request in MistralChatClient (900 s); this is only a backstop.
            http.Timeout = TimeSpan.FromMinutes(20);
        }).UseSocketsHttpHandler(LongLived).SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddSingleton<IChatClient>(provider => provider.GetRequiredService<MistralChatClient>());
        services.AddHttpClient<MistralEmbeddingGenerator>((provider, http) =>
        {
            http.BaseAddress = new Uri(provider.GetRequiredService<IOptions<KennyOptions>>().Value.Mistral.Url);
            http.Timeout = TimeSpan.FromMinutes(20);
        }).UseSocketsHttpHandler(LongLived).SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.TryAddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(
            provider => provider.GetRequiredService<MistralEmbeddingGenerator>());
        services.AddSingleton<AiTaskEmbeddings>();
        services.AddSingleton<AiTaskChat>();
        services.AddSingleton<MetadataAnalyzer>();
        services.AddSingleton<TagAnalyzer>();
        services.AddSingleton<TagPrecedentService>();
        services.AddSingleton<TagProposalService>();
        services.AddSingleton<JobProcessor>();
        services.AddSingleton<PdfTools>();
        services.AddSingleton<PdfIntake>();
        services.AddSingleton(provider =>
            new ArchiveBlobStore(provider.GetRequiredService<IOptions<KennyOptions>>().Value.Archive.Folder));
        services.AddSingleton<ReviewDrafts>();
        services.AddSingleton(provider =>
            new ArchiveBlobStore(provider.GetRequiredService<IOptions<KennyOptions>>().Value.Archive.Folder));
        services.AddSingleton<DocumentWriter>();
        services.AddSingleton<ReviewDocumentFiler>();

        services.AddSingleton<PaperlessToken>();
        // The timeout is per request in PaperlessClient (30 s); this is only a backstop.
        services.AddHttpClient<PaperlessClient>((provider, http) =>
        {
            http.BaseAddress = new Uri(provider.GetRequiredService<IOptions<KennyOptions>>().Value.Paperless.Url.TrimEnd('/') + "/");
            http.Timeout = TimeSpan.FromMinutes(5);
        }).UseSocketsHttpHandler((handler, provider) =>
        {
            LongLived(handler, provider);
            handler.AllowAutoRedirect = false;
        }).SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddSingleton<SignInThrottle>();
        services.AddSingleton<AccountService>();
        services.AddSingleton<SignInService>();

        // Settings changed in the UI override the configuration files; a save rebuilds the options (docs/design.md, "Settings").
        services.AddSingleton<SettingsStore>();
        services.AddSingleton<SettingsOverlay>();
        services.AddSingleton<IPostConfigureOptions<KennyOptions>>(provider => provider.GetRequiredService<SettingsOverlay>());
        services.AddSingleton<IOptionsChangeTokenSource<KennyOptions>>(provider =>
            new SettingsChangeTokenSource<KennyOptions>(provider.GetRequiredService<SettingsStore>()));
        services.AddSingleton<SettingsEditor>();
        services.AddSingleton<ScannerSettingsGate>();
        services.AddSingleton<ScannerSettings>();

        // PostgreSQL (docs/design.md, "Job store"). DatabaseConnection is registered by the host, from the configuration and not
        // from KennyOptions, because building those options reads the settings from this database.
        services.TryAddSingleton(new DatabaseTimings());
        services.AddDbContextFactory<KennyDb>((provider, db) =>
            KennyDb.Configure(db, provider.GetRequiredService<DatabaseConnection>().ConnectionString));
        services.AddSingleton<DatabaseStartup>();
        services.AddSingleton<DatabaseLeaseAccessor>();
        services.AddSingleton<JobEvents>();
        services.AddSingleton<JobStore>();
        services.AddSingleton<DocumentReader>();
        services.AddSingleton<DocumentEditor>();
        services.AddSingleton<DocumentDeletionService>();
        services.AddSingleton<TrashCollector>();
        services.AddSingleton(provider => new ArchiveBlobStore(provider.GetRequiredService<IOptions<KennyOptions>>().Value.Archive.Folder));
        services.AddSingleton<ArchiveThumbnails>();
        services.AddHostedService<ArchiveThumbnailWarmer>();
        services.AddSingleton<DocumentWriter>();
        services.AddSingleton<DocumentSearch>();
        services.AddSingleton<ResearchWorkspaceService>();
        services.AddSingleton<DocumentEmbeddingIndex>();
        services.AddHostedService<DocumentEmbeddingWarmer>();
        services.AddSingleton<IResearchEvidenceRetriever, HybridResearchEvidenceRetriever>();
        services.AddSingleton<AskKenny>();
        services.AddSingleton<MaintenanceSuggestionService>();
        services.AddSingleton<OperationGate>();
        services.AddSingleton<ResetNotifications>();
        services.AddSingleton<DevelopmentReset>();
        services.AddSingleton<CorrectionReuseService>();
        services.AddSingleton<MaintenanceSessionService>();
        services.AddSingleton<IPaperlessImportEnricher, PaperlessImportEnricher>();
        services.AddSingleton<PaperlessImporter>();
        services.AddSingleton<DevPaperlessImport>();
        services.AddHostedService(provider => provider.GetRequiredService<DevPaperlessImport>());
        services.AddSingleton<TransferFolder>();
        services.AddSingleton<ArchiveUpload>();
        services.AddSingleton<InstanceExporter>();
        services.AddSingleton<InstanceRestorer>();
        // Its constructor is internal, like the parts it is made of.
        services.AddSingleton(provider => new TransferService(
            provider.GetRequiredService<InstanceExporter>(), provider.GetRequiredService<InstanceRestorer>(),
            provider.GetRequiredService<ArchiveUpload>(), provider.GetRequiredService<TransferFolder>(),
            provider.GetRequiredService<AccountService>(), provider.GetRequiredService<OperationGate>(),
            provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<ILogger<TransferService>>()));
        services.AddHostedService(provider => provider.GetRequiredService<TransferService>());
        services.AddSingleton<DoneJobBackfill>();
        services.AddSingleton<JobInbox>();
        services.AddSingleton<JobFolders>();
        services.AddSingleton<CapturePreviews>();
        services.AddSingleton<JobRunner>();
        services.AddSingleton<ReviewNavigator>();
        services.AddHostedService(provider => provider.GetRequiredService<JobRunner>());
        return services;
    }

    // The Mistral and Paperless clients live in singletons (processor, analyser, sign-in), so the handler is never replaced; pooled connections
    // are renewed instead, so a changed DNS entry is picked up (the documented pattern for long-lived clients).
    static void LongLived(SocketsHttpHandler handler, IServiceProvider provider) =>
        handler.PooledConnectionLifetime = TimeSpan.FromMinutes(5);
}
