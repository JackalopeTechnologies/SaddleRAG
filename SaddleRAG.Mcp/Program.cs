// Program.cs
// Copyright © 2012–Present Jackalope Technologies, Inc. and Doug Gerard.
// SPDX-License-Identifier: MIT
// Licensed under the MIT License. See the LICENSE file in the repo root.

#region Usings

using System.Diagnostics;
using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using MudBlazor.Services;
using SaddleRAG.Core;
using SaddleRAG.Core.Interfaces;
using SaddleRAG.Core.Models;
using SaddleRAG.Database;
using SaddleRAG.Database.Repositories;
using SaddleRAG.Ingestion;
using SaddleRAG.Ingestion.Chunking;
using SaddleRAG.Ingestion.Classification;
using SaddleRAG.Ingestion.Crawling;
using SaddleRAG.Ingestion.Diagnostics;
using SaddleRAG.Ingestion.Documents.Docling;
using SaddleRAG.Ingestion.Ecosystems.Common;
using SaddleRAG.Ingestion.Ecosystems.Npm;
using SaddleRAG.Ingestion.Ecosystems.NuGet;
using SaddleRAG.Ingestion.Ecosystems.Pip;
using SaddleRAG.Ingestion.Embedding;
using SaddleRAG.Ingestion.Recon;
using SaddleRAG.Ingestion.Scanning;
using SaddleRAG.Ingestion.Suspect;
using SaddleRAG.Ingestion.Symbols;
using SaddleRAG.Ingestion.Subjects;
using SaddleRAG.Mcp;
using SaddleRAG.Mcp.Api;
using SaddleRAG.Mcp.Auth;
using SaddleRAG.Mcp.Hubs;
using SaddleRAG.Mcp.Monitor;
using SaddleRAG.Mcp.Tools;
using SaddleRAG.Monitor.Pages;
using SaddleRAG.Monitor.Services;
using SaddleRAG.Packaging;
using Serilog;
using Serilog.Core;
using Serilog.Events;

#endregion


const string AppName = "SaddleRAG";
const string PrewarmFlag = "--prewarm";
const string CrashDumpsSubdirectory = "CrashDumps";
const string WerReportArchiveRelativePath = @"Microsoft\Windows\WER\ReportArchive";
const string WerReportQueueRelativePath = @"Microsoft\Windows\WER\ReportQueue";
const string MicrosoftAspNetCoreNamespace = "Microsoft.AspNetCore";
const string LogFileNamePattern = "saddlerag-.log";
const string HttpClientNuGet = "NuGet";
const string HttpClientNpm = "npm";
const string HttpClientPyPi = "PyPI";
const string HttpClientDocUrlProbe = "DocUrlProbe";
const string OllamaProbeHttpClientName = "OllamaProbe";
const string KestrelHttpsEndpointKey = "Kestrel:Endpoints:Https:Url";
const string HealthEndpointPath = "/health";
const string MonitorHubEndpointPath = "/monitor/hub";
const string MonitorEndpointPath = "/monitor";
const string KestrelHttpPortKey = "Kestrel:Endpoints:Http:Port";
const int DefaultMonitorPort = 6100;

// Service mode logs to %ProgramData%\SaddleRAG\logs (readable without
// elevation, next to CrashDumps); interactive runs keep the per-user
// LocalApplicationData location (issue #138).
var logDirectory = LogDirectoryResolver.Resolve(WindowsServiceHelpers.IsWindowsService());

Directory.CreateDirectory(logDirectory);


// Information default so the FILE log captures lifecycle, warmup phases,
// and job progress for post-mortems (issue #138); the console sink below is
// statically floored at Warning so interactive output stays quiet. The
// toggle_logging MCP tool moves this switch at runtime (e.g. Debug for
// deeper troubleshooting, Error for silence).
var levelSwitch = new LoggingLevelSwitch(LogEventLevel.Information);

const string McpEndpointPattern = "/mcp";

const string ServiceName = "SaddleRAGMcp";

const string EventLogName = "Application";

var loggerConfig = new LoggerConfiguration()
                   .MinimumLevel.ControlledBy(levelSwitch)
                   .MinimumLevel.Override(MicrosoftAspNetCoreNamespace, LogEventLevel.Warning)
                   .WriteTo.Console(restrictedToMinimumLevel: LogEventLevel.Warning)
                   .WriteTo.File(Path.Combine(logDirectory, LogFileNamePattern),
                                 rollingInterval: RollingInterval.Day,
                                 retainedFileCountLimit: 7,
                                 shared: true
                                );

if (WindowsServiceHelpers.IsWindowsService())

{
    loggerConfig = loggerConfig.WriteTo.EventLog(ServiceName,
                                                 EventLogName,
                                                 manageEventSource: true,
                                                 restrictedToMinimumLevel: LogEventLevel.Warning
                                                );
}

Log.Logger = loggerConfig.CreateLogger();


// Crash black box (issue #139): running marker + last-crash marker live in
// the SaddleRAG data root next to the logs. The running marker is engaged
// only for real (non-prewarm) runs further below; the hooks here record
// managed crash details before the process dies. Native access violations
// bypass managed handlers entirely — those are covered by WER LocalDumps
// (issue #136) plus the leftover running marker detected at next startup.
var runSentinel = new RunSentinel(Path.GetDirectoryName(logDirectory) ?? logDirectory);

AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
{
    if (eventArgs.ExceptionObject is Exception unhandled)
    {
        runSentinel.WriteCrashMarker(unhandled, DateTime.UtcNow);
        Log.Fatal(unhandled, "Unhandled exception; process is terminating");
        Log.CloseAndFlush();
    }
};

TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
{
    Log.Error(eventArgs.Exception, "Unobserved task exception");
    eventArgs.SetObserved();
};


bool prewarmMode = args.Any(a => string.Equals(a, PrewarmFlag, StringComparison.OrdinalIgnoreCase));
var builder = WebApplication.CreateBuilder(args);

// Runtime overrides file: written by the set_active_embedding_model /
// set_active_reranker_model / set_execution_provider MCP tools via
// OnnxOverrideStore. Registered after appsettings.json so its values
// take precedence on next process start. Optional + reloadOnChange so a
// missing file is fine and edits are picked up without restart by any
// IOptionsMonitor consumers (the in-process InferenceSession still
// requires a restart, hence the RequiresRestart flag the tools return).
builder.Configuration.AddJsonFile(OnnxOverrideStore.RuntimeOverridesFileName,
                                  optional: true, reloadOnChange: true
                                 );

builder.Host.UseSerilog();
if (OperatingSystem.IsWindows())
    builder.Host.UseWindowsService(options => { options.ServiceName = ServiceName; });

SaddleRagDataProtection.ConfigureDevelopment(builder.Services,
                                             builder.Environment,
                                             prewarmMode,
                                             Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

builder.Services.AddSingleton(levelSwitch);

builder.Services.AddSingleton(new DiagnosticTools.LogConfig(logDirectory));

// Monitor Logs page + error badge (issue #143) read the same log files. The badge
// counts only what the Logs page has not already shown, so both surfaces share one
// acknowledgement singleton (MainLayout lives in this project, LogsPage in Monitor).
builder.Services.AddSingleton<IServerLogReader>(new FileServerLogTailReader(logDirectory));
builder.Services.AddSingleton<IServerLogAcknowledgement, ServerLogAcknowledgement>();
builder.Services.AddSingleton<LogNotificationReader>();
builder.Services.AddSingleton(runSentinel);

// Crash triage (issue #140): get_crash_report aggregates event-log records,
// WER AppCrash reports, captured dumps (#136), the managed crash marker
// (#139), and the log tail; the Monitor /config page shows a compact card
// from the same service.
var commonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
builder.Services.AddSingleton<ICrashEventReader, WindowsEventLogCrashReader>();
builder.Services.AddSingleton(new CrashReportService.Options(Path.Combine(commonAppData, AppName, CrashDumpsSubdirectory),
                                                             [
                                                                 Path.Combine(commonAppData, WerReportArchiveRelativePath),
                                                                 Path.Combine(commonAppData, WerReportQueueRelativePath)
                                                             ],
                                                             logDirectory
                                                            ));
builder.Services.AddSingleton<CrashReportService>();

builder.Services.AddSingleton<McpWarmupState>();
builder.Services.AddSingleton<SaddleRAG.Core.DependencyHealthState>();
builder.Services.AddHostedService<DependencyHealthMonitor>();

builder.Services.AddHostedService<McpWarmupService>();


// MongoDB

builder.Services.AddSaddleRagDatabase(builder.Configuration);

// On-demand restart of a stopped local MongoDB service. Only the active profile's database
// is considered: it is the one requests use, and the health monitor and startup open every
// configured profile, so watching all of them would let an unused local profile that is down
// trigger restarts of a MongoDB nobody uses. Startup opens the active profile's database
// before any request, so this opens no connection of its own.
builder.Services.TryAddSingleton<TimeProvider>(TimeProvider.System);
builder.Services.AddSingleton<IMongoServiceControl, WindowsMongoServiceControl>();
builder.Services.AddSingleton(sp => new DatabaseRecovery(() => [sp.GetRequiredService<SaddleRagDbContextFactory>()
                                                                  .GetDefault()],
                                                         sp.GetRequiredService<IMongoServiceControl>(),
                                                         sp.GetRequiredService<IOptions<SaddleRagDbSettings>>(),
                                                         sp.GetRequiredService<TimeProvider>(),
                                                         sp.GetRequiredService<ILogger<DatabaseRecovery>>(),
                                                         DatabaseRecoveryTimings.Default,
                                                         sp.GetRequiredService<IHostApplicationLifetime>()
                                                           .ApplicationStopping
                                                        ));

// Packaging services — CollectionCompactor is shared between compact_collections MCP tool
// and the import_library compact opt-in. LibraryImporterFactory creates an importer whose
// repositories all belong to the profile selected by the MCP request.
builder.Services.AddSingleton<ICollectionCompactor, CollectionCompactor>();
builder.Services.AddSingleton<LibraryExporter>();
builder.Services.AddSingleton<LibraryImporterFactory>();

// Ollama configuration

builder.Services.Configure<OllamaSettings>(builder.Configuration.GetSection(OllamaSettings.SectionName));

// Optional user-operated Docling Serve endpoint. SaddleRAG only checks and uses
// the configured HTTP boundary; it never installs, starts, stops, or restarts Docling.
builder.Services.AddDoclingDocumentIngestion(builder.Configuration);
builder.Services.AddSaddleRagDirectoryIngestion();

// ONNX configuration (in-process embedding + reranking via Microsoft.ML.OnnxRuntime).
// When Onnx.Enabled && Onnx.EmbeddingEnabled, the OnnxEmbeddingProvider is
// registered as IEmbeddingProvider; otherwise the OllamaEmbeddingProvider
// stays as the active embedder. ToggleableReRanker reads
// RankingSettings.ReRankerStrategy per-call to decide whether to dispatch
// to OnnxReRanker, the legacy Ollama rerankers, or pass-through.
// Bind + validate Onnx settings via the AddOptions pipeline. ValidateOnStart()
// runs OnnxSettingsValidator during IHost.StartAsync (before the HTTP server
// accepts requests), so any registry misconfig — duplicate names, unknown
// ActiveEmbeddingModel, Bert entry missing VocabFile, etc. — fails the host
// with an OptionsValidationException listing every failure at once. Without
// ValidateOnStart() the validator would fire lazily on the first
// IOptions<OnnxSettings>.Value access deep inside the warmup background
// thread, hitting the warmup catch path with a generic error and never
// reaching the operator at the canonical startup-failure surface.
builder.Services.AddOptions<OnnxSettings>()
       .Bind(builder.Configuration.GetSection(OnnxSettings.SectionName))
       .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<OnnxSettings>, OnnxSettingsValidator>();

// Tracks which OnnxRuntime execution providers are compiled into this build
// flavor (USE_GPU symbol) and which one the running embedding / reranker
// sessions actually loaded with. The list_execution_providers MCP tool reads
// it so the LLM can see whether a requested GPU EP took effect or fell back.
builder.Services.AddSingleton<OnnxRuntimeCapabilities>();

// Persists set_active_embedding_model / set_active_reranker_model /
// set_execution_provider mutations to runtime-overrides.json so they survive
// restart. Mutates the live OnnxSettings singleton for in-process visibility.
builder.Services.AddSingleton<OnnxOverrideStore>();

// Ranking configuration (BM25 weight, ReRank blend weight, ProseMentionThreshold, ReRankerStrategy)
builder.Services.Configure<RankingSettings>(builder.Configuration.GetSection(RankingSettings.SectionName));


// Ollama services

builder.Services.AddSingleton<OllamaBootstrapper>();

// Embedding provider — switch between ONNX and Ollama based on Onnx.Enabled+EmbeddingEnabled.
var onnxSettingsForDi = builder.Configuration.GetSection(OnnxSettings.SectionName).Get<OnnxSettings>()
                        ?? new OnnxSettings();
if (onnxSettingsForDi is { Enabled: true, EmbeddingEnabled: true })
    builder.Services.AddSingleton<IEmbeddingProvider, OnnxEmbeddingProvider>();
else
    builder.Services.AddSingleton<IEmbeddingProvider, OllamaEmbeddingProvider>();

// Onnx model downloader (HuggingFace fetches into Onnx.ModelsDir during warmup).
builder.Services.AddHttpClient(OnnxModelDownloader.HttpClientName);
builder.Services.AddSingleton<OnnxModelDownloader>();

builder.Services.AddSingleton<IVectorSearchProvider, InMemoryBruteForceVectorSearch>();

// Re-ranker (toggleable at runtime via MCP tool). OnnxReRanker is registered
// regardless of Onnx.Enabled because ToggleableReRanker holds a reference
// to it; if Onnx.ActiveRerankerModel resolves to null at construction the
// reranker behaves as pass-through.
builder.Services.AddSingleton<OnnxReRanker>();
builder.Services.AddSingleton<ToggleableReRanker>();
builder.Services.AddSingleton<IReRanker>(sp => sp.GetRequiredService<ToggleableReRanker>());


// Classification
//
// ClassifierBackendSwitch is the live ILlmClassifier (ONNX default, Ollama
// selectable at runtime). It composes:
//   - OnnxLlmClassifier over a real OnnxClassifierGenerator. The generator's
//     model variant (directml/cuda/cpu) is resolved against the configured
//     execution provider via ClassifierEntryResolver, and its local model
//     folder is <Onnx.ModelsDir>/<entry.Name> (mirrors embed/reranker). The
//     generator loads the native GenAI model LAZILY on first use, so DI
//     construction here does NOT require the model files to be present yet —
//     warmup downloads them before the first classify.
//   - OllamaLlmClassifier as the optional Ollama backend (resolved directly,
//     not via the ILlmClassifier binding, to avoid a self-referential cycle).
//   - IOllamaProbe for the reachability check used when switching to Ollama.
builder.Services.AddSingleton<OllamaLlmClassifier>();

builder.Services.AddSingleton<OnnxClassifierGenerator>(sp =>
{
    var onnxSettings = sp.GetRequiredService<IOptions<OnnxSettings>>().Value;
    var capabilities = sp.GetRequiredService<OnnxRuntimeCapabilities>();

    // Clamp the configured EP to the compiled-in set BEFORE variant selection:
    // runtime-overrides.json requesting DirectMl on a CPU-only build resolved
    // the DirectML model variant against the CPU GenAI native and killed the
    // process with a native AV in OgaCreateGenerator (issue #135).
    var entry = ClassifierEntryResolver.Resolve(onnxSettings,
                                                onnxSettings.ExecutionProvider,
                                                capabilities.CompiledInProviders);

    if (!capabilities.CompiledInProviders.Contains(onnxSettings.ExecutionProvider))
    {
        var logger = sp.GetRequiredService<ILogger<OnnxClassifierGenerator>>();
        logger.LogWarning("Configured ONNX execution provider {Requested} is not compiled into this build; classifier clamped to the CPU model variant ({Entry})",
                          onnxSettings.ExecutionProvider,
                          entry.Name);
    }

    string modelFolder = Path.Combine(onnxSettings.ModelsDir, entry.Name);
    return new OnnxClassifierGenerator(modelFolder, entry,
                                       sp.GetRequiredService<ILogger<OnnxClassifierGenerator>>(), onnxSettings);
});

// SerializedClassifierGenerator: onnxruntime-genai Generator creation over a
// shared Model is not thread-safe; overlapping generate calls crash the whole
// process with a native AV in OgaCreateGenerator (issue #135).
builder.Services.AddSingleton<OnnxLlmClassifier>(sp =>
    new OnnxLlmClassifier(new SerializedClassifierGenerator(sp.GetRequiredService<OnnxClassifierGenerator>()),
                          sp.GetRequiredService<ILogger<OnnxLlmClassifier>>()
                         )
);

builder.Services.AddHttpClient(OllamaProbeHttpClientName);
builder.Services.AddSingleton<IOllamaProbe>(sp =>
{
    var httpFactory = sp.GetRequiredService<IHttpClientFactory>();
    var ollamaSettings = sp.GetRequiredService<IOptions<OllamaSettings>>().Value;
    return new OllamaProbe(httpFactory.CreateClient(OllamaProbeHttpClientName), ollamaSettings);
});

builder.Services.AddSingleton<ClassifierBackendSwitch>(sp =>
    new ClassifierBackendSwitch(sp.GetRequiredService<OnnxLlmClassifier>(),
                                sp.GetRequiredService<OllamaLlmClassifier>(),
                                sp.GetRequiredService<IOllamaProbe>(),
                                sp.GetRequiredService<ILogger<ClassifierBackendSwitch>>(),
                                builder.Configuration[ClassifierBackendSwitch.BackendConfigurationPath]
                                // Preserve the implicit backend of older configuration files.
                                ?? ClassifierBackendNames.Onnx
                               )
);
builder.Services.AddSingleton<ILlmClassifier>(sp => sp.GetRequiredService<ClassifierBackendSwitch>());
builder.Services.AddSingleton<IClassifierTextGenerator>(sp => sp.GetRequiredService<ClassifierBackendSwitch>());
builder.Services.AddSingleton<SubjectDescriptorBuilder>();
builder.Services.AddSingleton<ISubjectIdGenerator, GuidSubjectIdGenerator>();
builder.Services.AddSingleton<SubjectCatalogBuilder>();
builder.Services.AddSingleton<ISubjectClassifier, SubjectClassifier>();

// Recon flow (LibraryProfile validation/persistence + CLI Ollama fallback)
builder.Services.AddSingleton<LibraryProfileService>();
builder.Services.AddSingleton<CliReconFallback>();

// Identifier-aware extractor (consumed by CategoryAwareChunker and reextract_library)
builder.Services.AddSingleton<SymbolExtractor>();

// Reextract service and background job runner (consumed by reextract_library MCP tool)
builder.Services.AddSingleton<RescrubService>();
builder.Services.AddSingleton<RescrubJobRunner>();

// Shared cancellation registry — every cancellable job runner registers its
// per-job CTS here so cancel_job (and the monitor API) can signal it without
// knowing which runner owns the job.
builder.Services.AddSingleton<JobCancellationRegistry>();
builder.Services.AddSingleton<IJobCancellationRegistry>(sp => sp.GetRequiredService<JobCancellationRegistry>());
builder.Services.AddSingleton<InterruptedJobRecovery>();
builder.Services.AddSingleton<JobCancellationService>();

// Reembed service and background job runner (consumed by reembed_library MCP tool)
builder.Services.AddSingleton<ReembedService>();
builder.Services.AddSingleton<ReembedJobRunner>();
builder.Services.AddSingleton<IReembedJobDispatcher>(sp => sp.GetRequiredService<ReembedJobRunner>());
builder.Services.AddSingleton<QueuedReembedJobRecovery>();

builder.Services.AddSingleton<BackgroundJobRunner>();
builder.Services.AddSingleton<IBackgroundJobRunner>(sp =>
                                                        sp.GetRequiredService<BackgroundJobRunner>()
                                                   );
builder.Services.AddKeyedSingleton<IBackgroundJobRunner>(nameof(IBackgroundJobRunner),
                                                         (sp, _) => sp.GetRequiredService<BackgroundJobRunner>()
                                                        );

// Rechunk service (consumed by rechunk_library MCP tool)
builder.Services.AddSingleton<RechunkService>();


// Ingestion pipeline (so MCP can scrape on demand)

builder.Services.AddSingleton<GitHubRepoScraper>();

builder.Services.AddSingleton<PageCrawler>();
builder.Services.AddSingleton<IPageCrawler>(sp => sp.GetRequiredService<PageCrawler>());
builder.Services.AddSingleton<IPlaywrightRuntimeProbe, PlaywrightRuntimeProbe>();

builder.Services.AddSingleton<CategoryAwareChunker>();

builder.Services.AddSingleton<SuspectDetector>();

builder.Services.AddSingleton<IngestionOrchestrator>();

builder.Services.AddSingleton<ScrapeJobRunner>();

builder.Services.AddSingleton<IScrapeJobQueue>(sp =>
                                                   sp.GetRequiredService<ScrapeJobRunner>()
                                              );

builder.Services.AddSingleton<IScrapeAuditWriter>(sp =>
                                                      new ScrapeAuditWriter(sp.GetRequiredService<
                                                                                IScrapeAuditRepository>(),
                                                                           sp.GetRequiredService<RepositoryFactory>(),
                                                                           logger: sp.GetRequiredService<ILogger<ScrapeAuditWriter>>()
                                                                           )
                                                 );

builder.Services.AddSingleton<MonitorBroadcaster>();
builder.Services.AddSingleton<IMonitorBroadcaster>(sp =>
                                                       sp.GetRequiredService<MonitorBroadcaster>()
                                                  );
builder.Services.AddSingleton<IMonitorEvents>(sp =>
                                                  sp.GetRequiredService<MonitorBroadcaster>()
                                             );

builder.Services.AddSingleton<QueryMetricsRecorder>();
builder.Services.AddSingleton<IQueryMetrics>(sp =>
                                                 sp.GetRequiredService<QueryMetricsRecorder>()
                                            );


// HTTP clients for package registry APIs

builder.Services.AddHttpClient(HttpClientNuGet)
       .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler

                                                     {
                                                         AutomaticDecompression = DecompressionMethods.All
                                                     }
                                          );

builder.Services.AddHttpClient(HttpClientNpm);

builder.Services.AddHttpClient(HttpClientPyPi);

builder.Services.AddHttpClient(HttpClientDocUrlProbe);


// Shared utilities

builder.Services.AddSingleton<CommonDocUrlPatterns>();

builder.Services.AddSingleton<PackageFilter>();


// NuGet ecosystem

builder.Services.AddSingleton<IProjectFileParser, NuGetProjectFileParser>();

builder.Services.AddSingleton<IPackageRegistryClient, NuGetRegistryClient>();

builder.Services.AddSingleton<IDocUrlResolver, NuGetDocUrlResolver>();


// npm ecosystem

builder.Services.AddSingleton<IProjectFileParser, NpmProjectFileParser>();

builder.Services.AddSingleton<IPackageRegistryClient, NpmRegistryClient>();

builder.Services.AddSingleton<IDocUrlResolver, NpmDocUrlResolver>();


// pip ecosystem

builder.Services.AddSingleton<IProjectFileParser, PipProjectFileParser>();

builder.Services.AddSingleton<IPackageRegistryClient, PyPiRegistryClient>();

builder.Services.AddSingleton<IDocUrlResolver, PipDocUrlResolver>();


// Dependency indexing orchestrator

builder.Services.AddSingleton<DependencyIndexer>();


// MCP server version — SaddleRagVersion reads the AssemblyInformationalVersion that
// the build workflow stamps from the git tag (e.g. "0.1.0-alpha.3"); local dev builds
// get the Directory.Build.props default ("0.0.0-dev") so clients can tell they're not
// running a tagged release. Directory.Build.props stamps every project alike, so the
// Monitor shell and the CLI report the identical string from the same helper.
string serverVersion = SaddleRagVersion.Informational;

// Server-level instructions returned in the MCP initialize response. Every compliant
// client folds this into the model's context, so it is the one client-agnostic lever
// that delivers the "SaddleRAG-first" role to clients with no skill concept (Claude
// Desktop, Cursor, Codex, Gemini, Windsurf), mirroring the saddlerag-first skill that
// Claude Code gets as a file. This is a deliberately condensed summary of the same guidance
// as SaddleRAG.ClientIntegration/Resources/saddlerag-first.md (they intentionally differ in
// length); update both when the SaddleRAG-first workflow changes.
string SaddleRagServerInstructions = $"""
    This server is SaddleRAG {SaddleRagVersion.Informational}. Report that string verbatim when
    the user asks which SaddleRAG they are running, and include it in any bug report.

    SaddleRAG provides indexed, current documentation for libraries, frameworks, and APIs —
    often more current than an LLM's training data and authoritative for niche or
    post-cutoff topics.

    Skill-capable MCP clients can discover the packaged SaddleRAG guides with skills/list,
    confirm a guide with skills/get, and read its files with resources/read. For example,
    skill://saddlerag-query/SKILL.md describes the documentation search workflow. The prompts
    interface remains available for other clients. Reading a guide does not activate it or
    authorize its actions; the host controls skill approval and content verification.

    Use SaddleRAG FIRST, before answering from memory, whenever a request names or implies a
    specific library, framework, API, product, or symbol — including any code you write that
    imports or calls an external library.

    Workflow:
    1. Call list_libraries to see what is indexed (do this once early in a session before
       answering coding questions, so later queries are scoped correctly).
    2. Then query: search_docs (natural-language; pass `library` and optional `category` to
       scope), get_class_reference (exact-then-fuzzy symbol lookup by name),
       get_library_overview (concepts / getting-started), or list_symbols (enumerate
       documented types).

    Rules:
    - Verify against the indexed docs before recommending; check the version on results
      against the user's actual dependency.
    - Do not paste raw search output as the answer — synthesize the relevant snippet.
    - If a library is not indexed (absent from list_libraries), say so explicitly. You can
      offer to index it (see below), or fall back to training/web rather than implying you
      checked.

    Getting a library indexed, and managing scrapes:
    - recon_library characterizes an unfamiliar docs site (canonical root URL, structure,
      suggested exclude patterns) — use it first when you don't know the site.
    - dryrun_scrape validates crawl scope (what would be fetched) WITHOUT ingesting; review it
      before committing to a large crawl.
    - scrape_docs runs the full pipeline (crawl, classify, chunk, embed, index) against the
      live site and returns a job id. Full refreshes of published content require a new
      version identifier. rescrape_library retries unpublished attempts using prior configuration.
    - Manage in-flight work with get_scrape_status / get_job_status / list_scrape_jobs, and
      cancel_job to stop a runaway crawl. Diagnose thin or noisy results with inspect_scrape
      and get_library_health; if results are wrong, recon again and adjust patterns before
      re-scraping.

    Local document directories are an explicit, manual workflow:
    - register_directory_library requires the user's explicit local path and stores it without
      scanning, watching, or scheduling the directory.
    - scan_directory_library queues one manual scan of an already registered root; it cannot
      replace or register a root.
    - For PDF or DOCX capability problems, call get_document_ingestion_status for the observed
      reason and get_docling_install_instructions for official recovery documentation.
    - Docling is user-managed. SaddleRAG does not install, license, start, stop, or upgrade it.

    Do NOT use SaddleRAG for questions about the user's own working-directory code (use file
    tools) or for purely conceptual questions independent of a specific library.
    """;

// MCP server with Streamable HTTP transport

builder.Services
       .AddMcpServer(options =>
                     {
                         options.ServerInfo = new Implementation

                                                  {
                                                      Name = "SaddleRAG — Documentation RAG MCP Server",

                                                      Version = serverVersion
                                                  };
                         options.ServerInstructions = SaddleRagServerInstructions;
                     }
                    )
       .WithHttpTransport(t => t.Stateless = true)
       .UseToolExceptionFilter()
       .WithSaddleRagSkills()
       .WithListPromptsHandler(static (request, cancellationToken) =>
                                   ValueTask.FromResult(SaddleRAG.Mcp.SaddleRagPrompts.List()))
       .WithGetPromptHandler(static (request, cancellationToken) =>
                                 ValueTask.FromResult(SaddleRAG.Mcp.SaddleRagPrompts.Get(request.Params?.Name)))
       .WithToolsFromAssembly();

// Blazor Server + SignalR for /monitor
builder.Services.AddRazorComponents()
       .AddInteractiveServerComponents();
// Default DisconnectedCircuitRetentionPeriod is 3 minutes — too short for the
// monitor pages which operators leave open overnight. After expiry the server
// purges the circuit and reconnects fail; without the reconnect modal in
// App.razor that would silently surface as stale data.
builder.Services.Configure<CircuitOptions>(options =>
                                           {
                                               options.DisconnectedCircuitRetentionPeriod =
                                                   TimeSpan.FromHours(value: 8);
                                           }
                                          );
builder.Services.AddSignalR();
builder.Services.AddMudServices();
builder.Services.AddHostedService<MonitorTickService>();
builder.Services.AddHostedService<MonitorLifecycleRelay>();
builder.Services.AddSingleton<IUnifiedJobView, UnifiedJobView>();
builder.Services.AddSingleton<MonitorDataService>();
builder.Services.AddSingleton<IDirectoryLibraryMonitorDataService, DirectoryLibraryMonitorDataService>();
builder.Services.AddSingleton<IDoclingLaunchRequestService, DoclingLaunchRequestService>();
builder.Services.AddSingleton<MonitorJobService>();
builder.Services.AddSingleton<IMonitorConfigSource, McpMonitorConfigSource>();

var monitorPort = builder.Configuration.GetValue<int?>(KestrelHttpPortKey) ?? DefaultMonitorPort;
builder.Services.AddHttpClient<MonitorWriteService>(client =>
                                                        client.BaseAddress = new Uri($"http://localhost:{monitorPort}/")
                                                   );
builder.Services.AddTransient<IDirectoryLibraryMonitorCommands>(provider =>
    provider.GetRequiredService<MonitorWriteService>());

builder.Services.AddAuthorization(opts =>
                                      opts.AddPolicy(DiagnosticsWriteRequirement.PolicyName,
                                                     policy => policy.AddRequirements(new DiagnosticsWriteRequirement())
                                                    )
                                 );
builder.Services.AddSingleton<IAuthorizationHandler,
    DiagnosticsWriteHandler>();


SaddleRagDataProtection.IsolatePrewarm(builder.Services, prewarmMode);

var startupSw = Stopwatch.StartNew();

var app = builder.Build();

// Force the skill catalog to load eagerly at startup so a missing or renamed embedded skill
// resource fails here, in the boot log, rather than lazily (as a TypeInitializationException)
// on the first prompts/list or prompts/get call.
app.Logger.LogInformation("Loaded {Count} SaddleRAG skills and prompt fallbacks.",
                          SaddleRagSkills.Count);

var exitCode = 0;

if (prewarmMode)

{
    app.Logger.LogInformation("[Prewarm] Host built in {Sec:F1}s, starting full host to warm cache",
                          startupSw.Elapsed.TotalSeconds
                         );

    // Scale prewarm timeout when ONNX is enabled: first install downloads
    // ~364 MB (nomic-fp16 + mxbai-base quantized). 60s is fine for warm
    // re-runs; cold first-install needs more.
    const int PrewarmBaseTimeoutSeconds = 60;
    const int PrewarmOnnxOverheadSeconds = 600;
    int prewarmSeconds = onnxSettingsForDi.Enabled
                             ? PrewarmBaseTimeoutSeconds + PrewarmOnnxOverheadSeconds
                             : PrewarmBaseTimeoutSeconds;
    using var prewarmCts = new CancellationTokenSource(TimeSpan.FromSeconds(prewarmSeconds));

    try

    {
        await app.StartAsync(prewarmCts.Token);

        await app.StopAsync(prewarmCts.Token);

        app.Logger.LogInformation("[Prewarm] Host start+stop complete in {Sec:F1}s, reading install dir to warm OS file cache",
                              startupSw.Elapsed.TotalSeconds
                             );

        (var fileCount, var totalBytes) = PrewarmHelpers.ReadAllFiles(AppContext.BaseDirectory);

        app.Logger.LogInformation("[Prewarm] Read {Count} files ({MB:F0} MB) in {Sec:F1}s total",
                              fileCount,
                              totalBytes / (double) PrewarmHelpers.BytesPerMegabyte,
                              startupSw.Elapsed.TotalSeconds
                             );
    }

    catch(Exception ex)

    {
        app.Logger.LogError(ex, "[Prewarm] Failed during host start/stop");

        if (StartupFailureReporter.IsPortBindFailure(ex))
            StartupFailureReporter.WriteBanner(StartupFailureReporter.ExtractPort(ex, monitorPort));

        exitCode = 1;
    }
}

else

{
    app.Logger.LogInformation("[Startup] T+{Sec:F1}s — HTTP server starting", startupSw.Elapsed.TotalSeconds);

    // Engage the crash black box for real runs only: prewarm's start/stop
    // cycle must not leave (or clear) a running marker. A leftover marker
    // here means the previous run died without ApplicationStopped firing —
    // surface its identity so the post-mortem knows what was running.
    const string UnknownProductVersion = "unknown";
    string productVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? UnknownProductVersion;
    var priorRun = runSentinel.MarkStarted(Environment.ProcessId, productVersion, DateTime.UtcNow);

    if (priorRun != null)
        app.Logger.LogError("Previous run (PID {Pid}, version {Version}, started {StartedUtc:O}) did not shut down cleanly — check the Application event log and the CrashDumps folder for evidence",
                            priorRun.Pid,
                            priorRun.Version,
                            priorRun.StartedUtc
                           );

    app.Lifetime.ApplicationStopped.Register(runSentinel.MarkStoppedCleanly);


    // Log first real request

    var firstRequestLogged = false;

    app.UseMiddleware<ShutdownConnectionMiddleware>();
    app.UseMiddleware<MonitorDatabaseRecoveryMiddleware>();
    app.Use(async (context, next) =>

            {
                if (!firstRequestLogged)

                {
                    firstRequestLogged = true;

                    app.Logger.LogInformation("[Startup] T+{Sec:F1}s — First request: {Method} {Path}",
                                              startupSw.Elapsed.TotalSeconds,
                                              context.Request.Method,
                                              context.Request.Path
                                             );
                }


                await next();
            }
           );


    // HTTPS redirection — enabled only when an HTTPS endpoint is configured

    var httpsEndpointUrl = app.Configuration[KestrelHttpsEndpointKey];

    if (!string.IsNullOrWhiteSpace(httpsEndpointUrl))

        app.UseHttpsRedirection();

    // Static files for Blazor framework script and Razor Class Library assets (e.g. MudBlazor)
    app.UseStaticFiles();
    app.MapStaticAssets();


    // Health check

    app.MapGet(HealthEndpointPath,
               (McpWarmupState warmupState,
                IDoclingCapabilityService doclingCapability,
                SaddleRAG.Core.DependencyHealthState dependencies,
                LogNotificationReader notifications) =>
                   ServiceHealthResponseFactory.CreateResult(warmupState, doclingCapability,
                                                              dependencies, notifications)
              );


    // Root redirect → monitor UI
    app.MapGet("/", () => Results.Redirect(MonitorEndpointPath));

    // MCP endpoint

    app.UseMiddleware<McpOriginValidationMiddleware>();
    app.MapMcp(McpEndpointPattern);

    // Blazor Server monitor
    app.MapRazorComponents<App>()
       .AddInteractiveServerRenderMode()
       .AddAdditionalAssemblies(typeof(LandingPage).Assembly);

    // SignalR hub
    app.MapHub<MonitorHub>(MonitorHubEndpointPath);

    // Monitor write API
    app.UseAuthorization();
    app.UseAntiforgery();
    MonitorApiEndpoints.Map(app);
    MonitorLibraryActionsEndpoints.Map(app);
    MonitorDirectoryLibraryEndpoints.Map(app);
    MonitorSnapshotEndpoints.Map(app);
    MonitorDoclingLaunchEndpoints.Map(app);


    try
    {
        app.Run();
    }
    catch(Exception ex) when (StartupFailureReporter.IsPortBindFailure(ex))
    {
        StartupFailureReporter.WriteBanner(StartupFailureReporter.ExtractPort(ex, monitorPort));
        exitCode = 1;
    }
}

Log.CloseAndFlush();

return exitCode;
