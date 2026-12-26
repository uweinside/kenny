using System.Collections.Concurrent;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kenny.Core;
using Kenny.Core.Access;
using Kenny.Core.Ai;
using Kenny.Core.Archive;
using Kenny.Core.Configuration;
using Kenny.Core.Data;
using Kenny.Core.Jobs;
using Kenny.Core.Ocr;
using Kenny.Core.Paperless;
using Kenny.Core.Settings;
using Kenny.Core.Transfer;
using Kenny.Tests.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Kenny.Tests.Transfer;

/// <summary>
/// A complete Kenny without its web pages: its own database, folders and services, an administrator and the example
/// context, exactly what a fresh installation has. Every outgoing request is refused and counted.
/// </summary>
internal sealed class TransferInstance : IAsyncDisposable
{
    public const string AdminName = "tester";
    public const string Password = "synthetic passphrase";

    static readonly string[] s_stored = ["archive/originals", "archive/derivatives", "jobs"];

    readonly TempFolder _data;
    readonly TestDatabase _database;
    readonly bool _ownsData;
    readonly IHost _host;
    DatabaseLease? _lease;

    TransferInstance(TempFolder data, TestDatabase database, bool ownsData, Action<KennyOptions>? configure, TimeProvider? time)
    {
        _data = data;
        _database = database;
        _ownsData = ownsData;
        _host = Build(configure, time);
    }

    public SignedInUser Admin { get; private set; } = null!; // Set by the factory methods.
    public RefusingHandler Requests { get; } = new();
    public CountingEmbeddings Embeddings { get; } = new();
    public ConcurrentQueue<string> Log { get; } = new();
    public LostConfirmation Commits { get; } = new();
    public CommandHook Commands { get; } = new();
    public TestDatabase Database => _database;
    public string Folder => _data.Path;
    public TransferService Transfer => Get<TransferService>();
    public ArchiveBlobStore Blobs => Get<ArchiveBlobStore>();
    public JobFolders Jobs => Get<JobFolders>();
    public TransferFolder Space => Get<TransferFolder>();

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<TransferInstance> CreateAsync(Action<KennyOptions>? configure = null, TimeProvider? time = null,
        string admin = AdminName, string language = UiLanguage.English)
    {
        var instance = new TransferInstance(new TempFolder(), PostgresFixture.Instance.CreateDatabase(), ownsData: true, configure, time);
        await instance.StartAsync();
        var created = await instance.Get<AccountService>().CreateAsync(admin, "Test User", Password, isAdmin: true, actorId: null, language, Ct);
        instance.Admin = created.Account ?? throw new InvalidOperationException("The administrator was not created.");
        return instance;
    }

    /// <summary>Another process on the same database and folders, as after a crash of this one.</summary>
    public async Task<TransferInstance> RestartAsync()
    {
        var instance = new TransferInstance(_data, _database, ownsData: false, null, null) { Admin = Admin };
        await instance.StartAsync();
        return instance;
    }

    /// <summary>Ends this process's hold on the database without any of its clean-up, as a killed process would.</summary>
    public async Task CrashAsync()
    {
        if (_lease is not null)
            await _lease.DisposeAsync();
        _lease = null;
    }

    public T Get<T>() where T : notnull => _host.Services.GetRequiredService<T>();
    public KennyDb Open() => _database.CreateDbContext();

    async Task StartAsync()
    {
        _lease = await DatabaseLease.AcquireAsync(_database.Connection, Ct);
        Get<DatabaseLeaseAccessor>().Set(_lease);
        await Get<ArchiveContextStore>().InitializeAsync(Ct);
        await ((IHostedService)Transfer).StartAsync(Ct);
    }

    IHost Build(Action<KennyOptions>? configure, TimeProvider? time)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new() { EnvironmentName = "Testing" });
        var services = builder.Services;
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddFilter("Microsoft", LogLevel.None)
            .AddProvider(new QueueLogger(Log)));
        if (time is not null)
            services.AddSingleton(time);
        services.AddOptions<KennyOptions>().Configure(o =>
        {
            o.Presets.Add(new PresetOptions { Id = "simplex", Label = "Simplex", Mode = ScanMode.Simplex });
            o.Jobs.Folder = Path.Combine(_data.Path, "jobs");
            o.Archive.Folder = Path.Combine(_data.Path, "archive");
            o.Transfer.Folder = Path.Combine(_data.Path, "transfer");
            o.Context.File = Path.Combine(_data.Path, "context", "context.json");
            o.Mistral.KeyFile = Path.Combine(_data.Path, "mistral_key");
            o.Paperless.Url = "http://paperless.test/";
            configure?.Invoke(o);
        });
        File.WriteAllText(Path.Combine(_data.Path, "mistral_key"), "test-key");
        Directory.CreateDirectory(Path.Combine(_data.Path, "context"));
        if (!File.Exists(Path.Combine(_data.Path, "context", "context.json")))
            File.Copy(Path.Combine(AppContext.BaseDirectory, "examples", "context.example.json"), Path.Combine(_data.Path, "context", "context.json"));
        services.AddSingleton(_database.Connection);
        services.AddKennyCore();
        services.ConfigureDbContext<KennyDb>(db => db.AddInterceptors(Commits, Commands));
        services.AddHttpClient<MistralOcrClient>().ConfigurePrimaryHttpMessageHandler(() => Requests);
        services.AddHttpClient<MistralChatClient>().ConfigurePrimaryHttpMessageHandler(() => Requests);
        services.AddHttpClient<MistralEmbeddingGenerator>().ConfigurePrimaryHttpMessageHandler(() => Requests);
        services.AddHttpClient<PaperlessClient>().ConfigurePrimaryHttpMessageHandler(() => Requests);
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(Embeddings);
        return builder.Build();
    }

    /// <summary>Exports this instance and returns the path of the archive.</summary>
    public async Task<string> ExportAsync()
    {
        Assert.Equal(TransferCommandResult.Accepted, await Transfer.StartExportAsync(Admin, Ct));
        var status = await FinishAsync();
        Assert.Null(status.ExportFailure);
        Assert.NotNull(status.Export);
        var file = await Transfer.OpenExportAsync(Admin, status.Export.Id, Ct);
        Assert.NotNull(file);
        return file.Value.Path;
    }

    /// <summary>Uploads an archive in pieces, as the page does, and returns the status after the check.</summary>
    public async Task<TransferStatus> UploadAsync(string archive, int pieceBytes = 1 << 20)
    {
        var bytes = new FileInfo(archive).Length;
        var upload = (await Transfer.BeginUploadAsync(Admin, Path.GetFileName(archive), bytes, 1, Ct)).Upload;
        Assert.NotNull(upload);
        await using var file = File.OpenRead(archive);
        var piece = new byte[pieceBytes];
        while (upload.Received < bytes)
        {
            file.Position = upload.Received;
            var read = await file.ReadAsync(piece, Ct);
            using var content = new MemoryStream(piece, 0, read);
            upload = (await Transfer.AppendAsync(Admin, upload.Id, upload.Received, content, Ct)).Upload;
            Assert.NotNull(upload);
        }
        return await FinishAsync();
    }

    /// <summary>Uploads and restores an archive that must be acceptable.</summary>
    public async Task<TransferStatus> ImportAsync(string archive)
    {
        var status = await UploadAsync(archive);
        Assert.Null(status.ImportFailure);
        Assert.NotNull(status.Summary);
        Assert.Empty(status.Summary.Blockers);
        Assert.Equal(TransferCommandResult.Accepted, await Transfer.RestoreAsync(Admin, status.Summary.Fingerprint, Ct));
        status = await FinishAsync();
        Assert.Null(status.ImportFailure);
        Assert.NotNull(status.Restored);
        return status;
    }

    public async Task<TransferStatus> FinishAsync()
    {
        await Transfer.WaitAsync().WaitAsync(TimeSpan.FromMinutes(5), Ct);
        return await Transfer.GetAsync(Admin, Ct) ?? throw new InvalidOperationException("The administrator has no access.");
    }

    /// <summary>Every row of every table as JSON, computed columns included, by table and in key order.</summary>
    public async Task<SortedDictionary<string, List<JsonObject>>> ReadRowsAsync()
    {
        await using var db = Open();
        var tables = db.Model.GetEntityTypes().Select(t => (Name: t.GetTableName()!, Key: t.FindPrimaryKey()!))
            .Select(t => (t.Name, Order: string.Join(", ", t.Key.Properties.Select(p => $"\"{p.GetColumnName()}\"")))).Distinct().ToList();
        await using var connection = new NpgsqlConnection(_database.Connection.ConnectionString);
        await connection.OpenAsync(Ct);
        var rows = new SortedDictionary<string, List<JsonObject>>(StringComparer.Ordinal);
        foreach (var (name, order) in tables)
        {
            var list = rows[name] = [];
            // Table and column names come from the model.
            await using var command = new NpgsqlCommand($"SELECT to_jsonb(t)::text FROM \"{name}\" AS t ORDER BY {order}", connection);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
                list.Add(JsonNode.Parse(reader.GetString(0))!.AsObject());
        }
        return rows;
    }

    /// <summary>The digest of every stored file by its path, without thumbnails, which Kenny makes itself.</summary>
    public SortedDictionary<string, string> ReadFiles()
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var root in s_stored.Select(r => Path.Combine(_data.Path, r)).Where(Directory.Exists))
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                files.Add(Path.GetRelativePath(_data.Path, file), Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file))));
        return files;
    }

    public async ValueTask DisposeAsync()
    {
        await ((IHostedService)Transfer).StopAsync(CancellationToken.None);
        await CrashAsync();
        _host.Dispose();
        if (!_ownsData)
            return;
        _database.Dispose();
        _data.Dispose();
    }

    /// <summary>Stands for the internet: refuses and counts every request.</summary>
    public sealed class RefusingHandler : HttpMessageHandler
    {
        int _count;
        public int Count => _count;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            throw new HttpRequestException("No requests leave the tests.");
        }
    }

    /// <summary>Breaks the connection right after PostgreSQL has committed the next transaction of a restore.</summary>
    public sealed class LostConfirmation : DbTransactionInterceptor
    {
        public bool Armed { get; set; }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            // Only the restore works with such a long timeout.
            if (!Armed || eventData.Context?.Database.GetCommandTimeout() != 3600)
                return Task.CompletedTask;
            Armed = false;
            throw new NpgsqlException("The connection broke.");
        }
    }

    /// <summary>Does something right before the first command that starts with a text, as another person could.</summary>
    public sealed class CommandHook : DbCommandInterceptor
    {
        (string Start, Func<Task> Action)? _next;

        public void Before(string start, Func<Task> action) => _next = (start, action);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_next is { } next && command.CommandText.StartsWith(next.Start, StringComparison.Ordinal))
            {
                _next = null;
                await next.Action();
            }
            return result;
        }
    }

    /// <summary>The configured embedding model, which counts how often it is asked.</summary>
    public sealed class CountingEmbeddings : IEmbeddingGenerator<string, Embedding<float>>
    {
        public const string Model = "synthetic-embedding";
        int _calls;
        public int Calls => _calls;

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(_ => new Embedding<float>(new float[1024]))));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(EmbeddingGeneratorMetadata) ? new EmbeddingGeneratorMetadata("synthetic", null, Model, 1024) : null;

        public void Dispose()
        {
        }
    }

    sealed class QueueLogger(ConcurrentQueue<string> lines) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Enqueue(formatter(state, exception) + exception);

        public void Dispose()
        {
        }
    }
}
