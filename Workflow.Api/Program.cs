using Akka.Actor;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Workflow.Api.Auth;
using Workflow.Api.Cluster;
using Workflow.Api.Database;
using Workflow.Api.Observability;
using Workflow.Api.RealTime;
using Workflow.Api.Streaming;
using Workflow.Api.V1;
using Workflow.Api.Webhooks;
using Workflow.Core.Abstractions;
using Workflow.Engine.Actors;
using Workflow.Engine.Services;
using Workflow.Modules;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Builtin;
using Workflow.Modules.Builtin.Http;
using Workflow.Modules.Database;
using Workflow.Modules.Database.Abstractions;
using Workflow.Modules.Database.Configuration;
using Workflow.Modules.Database.Linq;
using Workflow.Modules.Cloud;
using Workflow.Modules.Cloud.Configuration;
using Workflow.Modules.Transform.Script;
using Workflow.Scripting;
using Workflow.Scripting.Roslyn;
using Workflow.Scripting.Lua;
using Workflow.Api.Transform;
using Workflow.Messaging.Nats;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Composite;
using Workflow.Persistence.Nats;
using Workflow.Persistence.Postgres;
using Workflow.Persistence.Postgres.Repositories;
using Workflow.Persistence.SqlServer;
using Workflow.Persistence.SqlServer.Repositories;
using Workflow.Persistence.Sqlite;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddWorkflowSwagger();

// 🚨 Phase 2.7.0 — RFC 7807 ProblemDetails for consistent error responses (D8)~
builder.Services.AddProblemDetails();

// 🔤 Phase 2.7.0 — Teach the Minimal-API JSON pipeline the LanguageExt converters so
// WorkflowDefinition (Arr<>/HashMap<>) binds + serializes over HTTP the same way persistence does~
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Converters.Add(new Workflow.Persistence.Sqlite.Serialization.ArrJsonConverterFactory());
    o.SerializerOptions.Converters.Add(new Workflow.Persistence.Sqlite.Serialization.HashMapStringJsonConverterFactory());

    // 🔤 Phase 3.6 (E3) — enums cross the wire as *names*, not ordinals. Definitions are exported
    // to files and reviewed in diffs, where `"type": 1` is unreadable; it also stops enum ordinals
    // being a load-bearing contract. Reads accept both names and numbers, so stored definitions
    // written before this change still deserialize~
    o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
});

// 🛡️ Phase 2.7.1 — Module-aware workflow validator (validates POST/PUT definitions → 422)~
builder.Services.AddSingleton<Workflow.Modules.Validation.ModuleAwareWorkflowValidator>(sp =>
    new Workflow.Modules.Validation.ModuleAwareWorkflowValidator(sp.GetRequiredService<IModuleRegistry>()));

// 🧩 Phase 2.7.2 — The engine's WorkflowSupervisor resolves the base validator from DI when it
// creates instances, so the API host must register it too~
builder.Services.AddSingleton<Workflow.Core.Abstractions.WorkflowValidator>();

// 📈 Phase 2.7.5 — Execution metrics seam + health checks (persistence + actor-system liveness)~
builder.Services.AddSingleton<Workflow.Api.Observability.IWorkflowMetrics, Workflow.Api.Observability.InMemoryWorkflowMetrics>();

// 📈 §9.3 — terminal outcomes for every run (async, sync, webhook) from the engine's EventStream~
builder.Services.AddHostedService<Workflow.Api.Observability.ExecutionMetricsRecorder>();
builder.Services.AddHealthChecks()
    .AddCheck<Workflow.Api.Observability.PersistenceHealthCheck>(
        "persistence", tags: new[] { Workflow.Api.V1.MonitoringEndpoints.ReadyTag })
    .AddCheck<Workflow.Api.Observability.ActorSystemHealthCheck>(
        "actor-system", tags: new[] { Workflow.Api.V1.MonitoringEndpoints.LiveTag });
if (builder.Configuration.GetValue<bool>(Workflow.Engine.Cluster.ClusterOptions.SectionName + ":Enabled"))
{
    // Phase 4.4.7 — a clustered node is ready only while it is Up and reaches a majority~
    builder.Services.AddHealthChecks().AddCheck<ClusterReadinessHealthCheck>("cluster", tags: new[] { Workflow.Api.V1.MonitoringEndpoints.ReadyTag });
}

// 📦 Phase 2.7.0 — Register the module registry (D5) — the one API-DI gap. Seed builtins + the
// host-wired families (database/cloud/transform-script modules resolved from DI as IWorkflowModule)~
builder.Services.AddSingleton<IModuleRegistry>(sp =>
{
    var registry = new InMemoryModuleRegistry(
        sp.GetService<Microsoft.Extensions.Logging.ILogger<InMemoryModuleRegistry>>());
    foreach (var module in BuiltinModules.GetAll())
    {
        registry.RegisterModule(module, allowOverwrite: true);
    }

    foreach (var module in sp.GetServices<IWorkflowModule>())
    {
        registry.RegisterModule(module, allowOverwrite: true);
    }

    return registry;
});

builder.Services.AddSingleton<IExecutionStateStore, InMemoryExecutionStateStore>();

// 📦 Phase 2.8 — Module packaging / install / versioning / hot-reload services~
builder.Services.Configure<Workflow.Modules.Packaging.ModulePackagingOptions>(
    builder.Configuration.GetSection(Workflow.Modules.Packaging.ModulePackagingOptions.SectionName));
builder.Services.AddSingleton(sp =>
{
    var opts = new Workflow.Modules.Packaging.ModulePackagingOptions();
    builder.Configuration.GetSection(Workflow.Modules.Packaging.ModulePackagingOptions.SectionName).Bind(opts);

    // The engine's SemVer version drives the MinEngineVersion install gate (Q6)~
    opts.EngineVersion ??= typeof(Workflow.Engine.Actors.WorkflowSupervisor).Assembly.GetName().Version?.ToString();

    // Bind the security sub-section (RequireSigned + trusted tokens, D9)~
    builder.Configuration.GetSection("Modules:Security").Bind(opts);

    // Q1: default archival on when a persistence provider is configured (unless explicitly set)~
    if (builder.Configuration["Modules:ArchivePackages"] is null
        && !string.IsNullOrWhiteSpace(builder.Configuration["Persistence:Provider"]))
    {
        opts.ArchivePackages = true;
    }

    return opts;
});
builder.Services.AddSingleton<Workflow.Modules.Packaging.ModulePackageReader>();
builder.Services.AddSingleton<Workflow.Modules.Packaging.IModulePackageArchive>(sp =>
{
    var blob = sp.GetService<IBlobStore>();
    return blob is not null
        ? new Workflow.Api.Modules.BlobStoreModulePackageArchive(blob)
        : new Workflow.Api.Modules.NoOpModulePackageArchive();
});
builder.Services.AddSingleton<Workflow.Modules.Security.IAssemblyVerifier>(sp =>
{
    var opts = sp.GetRequiredService<Workflow.Modules.Packaging.ModulePackagingOptions>();
    return new Workflow.Modules.Security.StrongNameVerifier(opts.TrustedPublicKeyTokens);
});
builder.Services.AddSingleton<Workflow.Modules.Loading.IModuleLoader>(sp =>
    new Workflow.Modules.Loading.AssemblyModuleLoader(
        sp.GetRequiredService<IModuleRegistry>(),
        logger: sp.GetService<Microsoft.Extensions.Logging.ILogger<Workflow.Modules.Loading.AssemblyModuleLoader>>()));
// 🔏 Stage 7.4 — trusted publishers for signed module packages: the server's configuration (locked)
// plus the ones saved from Settings → Trusted publishers (blob-persisted, audited)~
builder.Services.AddSingleton(sp =>
{
    var publishers = new Workflow.Modules.Security.TrustedPublisherOptions();
    builder.Configuration.GetSection(Workflow.Modules.Security.TrustedPublisherOptions.SectionName).Bind(publishers);
    var blobs = sp.GetService<IBlobStore>();
    return new Workflow.Api.Modules.TrustedPublisherService(
        publishers,
        builder.Configuration.GetValue<bool?>(Workflow.Modules.Security.TrustedPublisherOptions.SectionName + ":CheckRevocation"),
        sp.GetRequiredService<Workflow.Modules.Packaging.ModulePackagingOptions>().RequireSigned,
        blobs is not null
            ? new Workflow.Api.Modules.BlobTrustedPublisherPersistence(blobs)
            : new Workflow.Api.Modules.InMemoryTrustedPublisherPersistence());
});
builder.Services.TryAddSingleton<Workflow.Modules.Security.ITrustedPublisherProvider>(
    sp => sp.GetRequiredService<Workflow.Api.Modules.TrustedPublisherService>());
builder.Services.AddHostedService<Workflow.Api.Modules.TrustedPublisherHostedService>();
builder.Services.AddSingleton(sp => new Workflow.Modules.Security.PackageSignatureVerifier(
    sp.GetRequiredService<Workflow.Modules.Security.ITrustedPublisherProvider>()));
builder.Services.AddSingleton<Workflow.Modules.Packaging.ModulePackageInstaller>(sp =>
    new Workflow.Modules.Packaging.ModulePackageInstaller(
        sp.GetRequiredService<Workflow.Modules.Loading.IModuleLoader>(),
        sp.GetRequiredService<IModuleRegistry>(),
        sp.GetRequiredService<Workflow.Modules.Packaging.ModulePackagingOptions>(),
        sp.GetRequiredService<Workflow.Modules.Packaging.ModulePackageReader>(),
        sp.GetService<Workflow.Modules.Packaging.IModulePackageArchive>(),
        sp.GetService<Workflow.Modules.Security.IAssemblyVerifier>(),
        sp.GetService<Microsoft.Extensions.Logging.ILogger<Workflow.Modules.Packaging.ModulePackageInstaller>>(),
        sp.GetRequiredService<Workflow.Modules.Security.PackageSignatureVerifier>()));
builder.Services.AddSingleton<Workflow.Modules.Loading.IActiveExecutionTracker, Workflow.Api.Modules.MetricsActiveExecutionTracker>();

// 🗂️ Phase 2.8.2 — Module state store (file default; repository when Modules:StateStore=repository + provider, Q2)~
builder.Services.AddSingleton<Workflow.Modules.State.IModuleStateStore>(sp =>
{
    var opts = sp.GetRequiredService<Workflow.Modules.Packaging.ModulePackagingOptions>();
    var path = Workflow.Modules.State.ModuleStateStoreFactory.DefaultStateFilePath(opts.PackagesPath);
    return Workflow.Modules.State.ModuleStateStoreFactory.Create(
        builder.Configuration["Modules:StateStore"],
        path,
        sp.GetService<Workflow.Modules.State.IModuleStatePersistence>(),
        sp.GetService<Microsoft.Extensions.Logging.ILogger<Workflow.Modules.State.FileModuleStateStore>>());
});

//  Expression Evaluators (Phase 2.2.5)~ — default: Jint (JS/ES2020); opt-in fallback: DynamicExpresso (C#)
builder.Services.AddSingleton<IExpressionEvaluator, JintExpressionEvaluator>();
builder.Services.AddKeyedSingleton<IExpressionEvaluator, DynamicExpressoEvaluator>("csharp");
builder.Services.AddSingleton<IExpressionEvaluatorFactory, KeyedExpressionEvaluatorFactory>();

//  PropertyBinder (Phase 3.1.7)~ — inline expression evaluation ({{Variable.Count > 5}}) via the
//  default IExpressionEvaluator. Registered explicitly so NodeExecutor resolves an expression-enabled
//  binder instead of the parameterless (reference-only) fallback.
builder.Services.AddSingleton<Workflow.Modules.Binding.IPropertyBinder>(sp =>
    new Workflow.Modules.Binding.PropertyBinder(sp.GetService<IExpressionEvaluator>()));

// 🌐 Stage 7.3 — outbound HTTP policy (SSRF): host settings (Http:Outbound, locked) merged over the
// policy saved from Settings → Outbound HTTP. Registered BEFORE the HTTP modules so their fail-closed
// fallback (TryAdd) defers to this one. Unconfigured channels run as PublicOnly and warn at startup~
var outboundHttpHost = builder.Configuration.GetSection(Workflow.Core.Http.OutboundHttpOptions.SectionName)
    .Get<Workflow.Core.Http.OutboundHttpOptions>();
builder.Services.AddSingleton(sp => new Workflow.Api.Http.OutboundHttpPolicyService(
    outboundHttpHost,
    sp.GetService<IBlobStore>() is { } outboundBlobs
        ? new Workflow.Api.Http.BlobOutboundHttpPolicyPersistence(outboundBlobs)
        : new Workflow.Api.Http.InMemoryOutboundHttpPolicyPersistence()));
builder.Services.AddSingleton<Workflow.Core.Http.IOutboundHttpPolicyProvider>(
    sp => sp.GetRequiredService<Workflow.Api.Http.OutboundHttpPolicyService>());
builder.Services.AddHostedService<Workflow.Api.Http.OutboundHttpPolicyHostedService>();

//  HTTP built-in modules (Phase 2.3.0)~ — IHttpClientFactory named client "dotflow.http"
// (was: builder.Services.AddHttpModules(); — now aggregated under AddWorkflowModules)
builder.Services.AddWorkflowModules();

//  Webhook services (Phase 2.3.6/2.3.9)~ — registration repository + dispatcher + response strategy
// CopilotNote (2.3.9): IWebhookRegistrationRepository is registered here as InMemory default.
// If a persistence provider with Webhooks support (e.g. SQLite) is configured, it is swapped in
// AFTER persistenceProvider is built (see after BuildPersistenceProvider call below)~
builder.Services.AddSingleton<IWebhookRegistrationRepository, InMemoryWebhookRegistrationRepository>();
builder.Services.AddSingleton<IWebhookResponseStrategy, Async202ResponseStrategy>();
builder.Services.AddSingleton<WebhookDispatcher>();

// 🗄️ Database module family (Phase 2.4.a.5)~ — shared infra + 4 built-in modules.
// CopilotNote: AddDatabaseModules() can't be called from AddWorkflowModules() (circular ref —
// Workflow.Modules.Database references Workflow.Modules), so the host wires it here (D14)~
builder.Services.AddDatabaseModules();
builder.Services.Configure<DatabaseConnectionsOptions>(
    builder.Configuration.GetSection(DatabaseConnectionsOptions.SectionName));

// 💾 Persisted connection store — when enabled, UI-defined connections live in a purpose-built
// SQLite file instead of process memory, so they survive restarts~
builder.Services.Configure<ConnectionStoreOptions>(
    builder.Configuration.GetSection(ConnectionStoreOptions.SectionName));

// 🔒 Data-Protection-backed connection-string encryption (replaces the no-op default from
// AddDatabaseModules) so persisted connection strings are encrypted at rest~
// 🔑 Plan 08 — where the Data Protection keys live: DataProtection:KeyStorage = PersistenceStore
// (default, shared by every server) / Folder / Default (dangerous: lost on restart)~
Workflow.Api.Security.DataProtectionKeys.AddDotFlowDataProtection(builder.Services, builder.Configuration);
builder.Services.AddSingleton<IConnectionStringProtector, DataProtectionConnectionStringProtector>();

// 🔒 Plan 08 — which stored variables are secret (mode, follow-mode state, who/when trail)~
builder.Services.AddSingleton(sp => new Workflow.Api.Variables.SecretVariableService(
    sp.GetService<IBlobStore>(),
    () => sp.GetService<Workflow.Persistence.Abstractions.IWorkflowRepository>()));
builder.Services.AddSingleton<Workflow.Persistence.Abstractions.ISecretVariableCatalog>(sp => sp.GetRequiredService<Workflow.Api.Variables.SecretVariableService>());
builder.Services.AddHostedService<Workflow.Api.Variables.SecretVariableHostedService>();

// ☁️ Cloud storage module family (Phase 2.5.b)~ — S3 + Azure Blob modules.
// CopilotNote: host-wired (not in AddWorkflowModules) — Workflow.Modules.Cloud references
// Workflow.Modules, so the reverse call would be circular; same rule as AddDatabaseModules (D4)~
builder.Services.AddCloudStorageModules();
builder.Services.Configure<CloudStorageOptions>(
    builder.Configuration.GetSection(CloudStorageOptions.SectionName));

// 🧬 Typed linq family (Phase 2.4.b)~ — opt-in Roslyn compile/preview/cache pipeline (D14).
// Quarantined in Workflow.Modules.Database.Linq; the host opts in here so raw-SQL-only hosts don't pay for it~
builder.Services.AddDatabaseLinqModules();
builder.Services.Configure<LinqEndpointsOptions>(
    builder.Configuration.GetSection(LinqEndpointsOptions.SectionName));

//  Akka actor system + WorkflowSupervisor (Phase 2.3.9)~
// CopilotNote: The factory runs lazily on first IWorkflowLauncher resolution so the full DI
// container (including IWorkflowRepository) is available at that point~
builder.Services.AddDotFlowActorSystem(builder.Configuration);
var runCleanup = new Workflow.Api.Execution.RunCleanupOptions();
builder.Configuration.GetSection(Workflow.Api.Execution.RunCleanupOptions.SectionName).Bind(runCleanup);
runCleanup.ThrowIfInvalid();
builder.Services.AddSingleton(runCleanup);

// Who can be told that a run ended (Completion:Endpoints). The sender needs it when the server starts, so a wrong
// setting stops the server, not a notice later.
builder.Services.AddSingleton(sp =>
{
    var completion = new Workflow.Api.Execution.CompletionOptions();
    sp.GetRequiredService<IConfiguration>().GetSection(Workflow.Api.Execution.CompletionOptions.SectionName).Bind(completion);
    completion.ThrowIfInvalid();
    return completion;
});
builder.Services.AddSingleton(sp =>
{
    var options = new Workflow.Api.Execution.SignalOptions();
    sp.GetRequiredService<IConfiguration>().GetSection(Workflow.Api.Execution.SignalOptions.SectionName).Bind(options);
    options.ThrowIfInvalid();
    return options;
});
builder.Services.AddSingleton(sp =>
{
    var options = new Workflow.Api.Execution.WaitTypeOptions();
    sp.GetRequiredService<IConfiguration>().GetSection(Workflow.Api.Execution.WaitTypeOptions.SectionName).Bind(options);
    options.ThrowIfInvalid();
    return options;
});
builder.Services.AddSingleton(sp =>
{
    return Workflow.Api.Messages.MessageSourceOptions.Read(sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<Workflow.Api.Messages.MessageKinds>());
});

// Where messages can come from, and how approvals can ask. A server that should not have a broker's library leaves its line out.
builder.Services.AddSingleton<Workflow.Messaging.IMessageSourceKind, Workflow.Api.Messages.WebhookSourceKind>();
builder.Services.AddNatsMessaging();
builder.Services.AddSingleton<Workflow.Api.Messages.MessageKinds>();
builder.Services.AddHttpClient(Workflow.Api.Execution.CompletionNoticeSender.HttpClientName)
    .RemoveAllLoggers() // an address can contain a secret
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddSingleton(sp =>
{
    var system = sp.GetRequiredService<ActorSystem>();
    // CopilotNote: WorkflowSupervisor.Props(sp) captures the root IServiceProvider — safe for
    // singleton actors that live for the process lifetime~
    var supervisorRef = system.ActorOf(WorkflowSupervisor.Props(sp), "workflow-supervisor");
    return new WorkflowSupervisorActorRef(supervisorRef);
});
builder.Services.AddSingleton<IWorkflowLauncher, ActorWorkflowLauncher>();  // 2.3.9 — replaces NullWorkflowLauncher~

// 🔄 Phase 2.8.3 — Hot-reload hosted service (self-disables unless Modules:HotReload:Enabled)~
builder.Services.AddHostedService<Workflow.Api.Modules.ModuleHotReloadHostedService>();

var persistenceProvider = BuildPersistenceProvider(builder.Configuration);
if (persistenceProvider is not null)
{
    builder.Services.AddSingleton<IPersistenceProvider>(persistenceProvider);
    builder.Services.AddSingleton(persistenceProvider);

    // Repositories are resolved through the provider so late-init providers (like NATS) remain safe.
    builder.Services.AddSingleton(sp => sp.GetRequiredService<IPersistenceProvider>().Workflows);
    builder.Services.AddSingleton(sp => sp.GetRequiredService<IPersistenceProvider>().ExecutionHistory);
    // 🔒 Plan 08 — secret variables are stored encrypted, write-only, with no earlier values~
    builder.Services.AddSingleton<IVariableStore>(sp => new Workflow.Api.Variables.SecretVariableStore(
        sp.GetRequiredService<IPersistenceProvider>().Variables,
        sp.GetRequiredService<Workflow.Api.Variables.SecretVariableService>(),
        sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>()));

    // 🚀 Phase 2.7.2 — General execution service (start/status/cancel) — needs the repos above~
    builder.Services.AddSingleton<Workflow.Api.Execution.IWorkflowExecutionService, Workflow.Api.Execution.ActorWorkflowExecutionService>();

    // 🗄️ Phase 2.8.2 — When a provider with blob support is configured, expose a persistence-backed
    // module state seam so Modules:StateStore=repository is available (Q2)~
    builder.Services.AddSingleton<Workflow.Modules.State.IModuleStatePersistence>(sp =>
    {
        var blob = sp.GetService<IBlobStore>();
        return blob is not null
            ? new Workflow.Api.Modules.BlobStoreModuleStatePersistence(blob)
            : new Workflow.Api.Modules.NoOpModuleStatePersistence();
    });

    if (persistenceProvider.Audit is not null)
    {
        builder.Services.AddSingleton(persistenceProvider.Audit);
    }

    if (persistenceProvider.Blobs is not null)
    {
        builder.Services.AddSingleton<IBlobStore>(sp => sp.GetRequiredService<IPersistenceProvider>().Blobs!);
    }

    // Phase 4.4.5 — the provider's database lock, else a process-local one
    builder.Services.AddSingleton<IDistributedLock>(persistenceProvider.Locks ?? new InProcessDistributedLock());

    builder.Services.AddHostedService(sp => new Workflow.Api.Execution.CompletionNoticeSender(
        persistenceProvider.CompletionNotices,
        sp.GetRequiredService<Workflow.Api.Execution.CompletionOptions>(),
        sp.GetRequiredService<IHttpClientFactory>(),
        sp.GetRequiredService<ILogger<Workflow.Api.Execution.CompletionNoticeSender>>()));

    // Addresses at which other systems answer a wait. Without them builtin.signal-address fails and says why.
    if (persistenceProvider.RunWaits is not null)
    {
        builder.Services.AddSingleton(persistenceProvider.RunWaits);
        builder.Services.AddSingleton(persistenceProvider.WaitTypes!);
        builder.Services.AddSingleton<Workflow.Api.Execution.SignalAddresses>();
        builder.Services.AddSingleton<Workflow.Modules.Abstractions.ISignalAddresses>(sp => sp.GetRequiredService<Workflow.Api.Execution.SignalAddresses>());

        // Every way to answer a wait goes through the one service, and the types say who may.
        builder.Services.AddSingleton<Workflow.Api.Execution.WaitAnswerService>();
        builder.Services.AddSingleton(sp => new Workflow.Api.Execution.WaitTypeService(
            sp.GetRequiredService<IWaitTypeStore>(),
            persistenceProvider.Audit,
            sp.GetRequiredService<Workflow.Api.Execution.WaitTypeOptions>(),
            sp.GetRequiredService<ILogger<Workflow.Api.Execution.WaitTypeService>>()));
        builder.Services.AddSingleton<Workflow.Modules.Abstractions.IWaitTypes>(sp => sp.GetRequiredService<Workflow.Api.Execution.WaitTypeService>());
        builder.Services.AddSingleton<Workflow.Api.Execution.Approvals>();
        builder.Services.AddSingleton<Workflow.Modules.Abstractions.IApprovals>(sp => sp.GetRequiredService<Workflow.Api.Execution.Approvals>());
        builder.Services.AddHostedService<Workflow.Api.Execution.ApprovalReminderService>();

        // Messages that start workflows or answer waits. They need the waits, and a run history that knows repeated starts.
        if (persistenceProvider.MessageSources is not null)
        {
            builder.Services.AddSingleton(persistenceProvider.MessageSources);
            builder.Services.AddSingleton(persistenceProvider.MessageConnections!);
            builder.Services.AddSingleton(sp => new Workflow.Api.Messages.MessageSourceService(
                sp.GetRequiredService<IMessageSourceStore>(),
                sp.GetRequiredService<IMessageConnectionStore>(),
                sp.GetRequiredService<IWaitTypeStore>(),
                sp.GetRequiredService<IWorkflowRepository>,
                persistenceProvider.Audit,
                sp.GetRequiredService<Workflow.Api.Messages.MessageSourceOptions>(),
                sp.GetRequiredService<Workflow.Api.Messages.MessageKinds>(),
                sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
                sp.GetRequiredService<ILogger<Workflow.Api.Messages.MessageSourceService>>()));
            builder.Services.AddSingleton<Workflow.Modules.Abstractions.IMessageSources>(sp => sp.GetRequiredService<Workflow.Api.Messages.MessageSourceService>());
            builder.Services.AddSingleton<Workflow.Api.Messages.MessageRouter>();
            builder.Services.AddSingleton(sp => new Workflow.Api.Messages.MessageConnectionService(
                sp.GetRequiredService<IMessageConnectionStore>(),
                sp.GetRequiredService<IMessageSourceStore>(),
                sp.GetRequiredService<Workflow.Api.Messages.MessageSourceService>(),
                sp.GetRequiredService<IWorkflowRepository>,
                persistenceProvider.Audit,
                sp.GetRequiredService<Workflow.Api.Messages.MessageSourceOptions>(),
                sp.GetRequiredService<Workflow.Api.Messages.MessageKinds>(),
                sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
                sp.GetRequiredService<ILogger<Workflow.Api.Messages.MessageConnectionService>>()));
            builder.Services.AddSingleton<Workflow.Modules.Abstractions.IQuestionSender, Workflow.Api.Messages.QuestionSender>();

            // After the engine's services: these are stopped the other way round, and messages need the engine.
            builder.Services.AddSingleton<Func<Workflow.Api.Messages.MessageRouter>>(sp => sp.GetRequiredService<Workflow.Api.Messages.MessageRouter>);
            builder.Services.AddSingleton<Workflow.Api.Messages.MessageReceiverHost>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<Workflow.Api.Messages.MessageReceiverHost>());
        }
    }

    // Runs that a stopped process left unfinished. In a cluster the recovery coordinator does this.
    if (!builder.Configuration.GetValue<bool>(Workflow.Engine.Cluster.ClusterOptions.SectionName + ":Enabled"))
    {
        // Runs can wait here too, if the stores keep waits. The supervisor finds this.
        if (persistenceProvider is { RunWaits: { } runWaits, ExecutionOwnership: { } runOwnership })
        {
            builder.Services.AddSingleton<Workflow.Engine.Cluster.IExecutionCheckpointProtector, DataProtectionCheckpointProtector>();
            builder.Services.AddSingleton(sp => new Workflow.Engine.Cluster.LocalWaitServices
            {
                Waits = runWaits,
                Ownership = runOwnership,
                History = persistenceProvider.ExecutionHistory,
                Protector = sp.GetRequiredService<Workflow.Engine.Cluster.IExecutionCheckpointProtector>(),
            });
        }

        builder.Services.AddHostedService(sp => new Workflow.Api.Execution.SingleNodeRunCleanupService(
            () => sp.GetRequiredService<IExecutionHistoryRepository>(),
            sp.GetRequiredService<IDistributedLock>(),
            sp.GetRequiredService<WorkflowSupervisorActorRef>(),
            runCleanup,
            sp.GetRequiredService<ILogger<Workflow.Api.Execution.SingleNodeRunCleanupService>>(),
            sp.GetService<Workflow.Engine.Cluster.LocalWaitServices>()));
    }

    //  Phase 2.3.9 — If the persistence provider supports webhook persistence, use it~
    // CopilotNote: Swap out the InMemory default registered above with the provider's repo.
    // This keeps the DI registration order clean and avoids requiring providers to register themselves~
    if (persistenceProvider.Webhooks is not null)
    {
        // Signing secrets are stored encrypted, whichever provider it is~
        builder.Services.AddSingleton<IWebhookRegistrationRepository>(sp => new SecretWebhookRegistrationRepository(
            persistenceProvider.Webhooks,
            sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>()));
    }

    // 📇 Phase 2.4.a.5 — When SQLite persistence is configured, override the in-memory
    // connection registry with the SQLite-persisted one (encrypted at rest). The registry is
    // resolved lazily so the DataProtection-backed protector is available; the db_connections
    // table is created by Migration_006 during InitializeAsync~
    if (persistenceProvider is SqlitePersistenceProvider sqliteProvider)
    {
        builder.Services.AddSingleton<IDbConnectionRegistry>(sp =>
            sqliteProvider.CreateDbConnectionRegistry(sp.GetRequiredService<IConnectionStringProtector>()));
        builder.Services.AddSingleton(sqliteProvider.CreateTableCatalog());
    }

    // Phase 4.4 — with Postgres or SQL Server the connections and the table catalog live in the shared database, also when
    // it is only a part of a composite provider. This wins over Workflow:Database:ConnectionStore: that
    // file exists on one node only, and a run can execute on any of them.
    var sharedRegistries = persistenceProvider as ISharedDatabaseRegistries
        ?? (persistenceProvider as CompositePersistenceProvider)?.SubProviders.OfType<ISharedDatabaseRegistries>().FirstOrDefault();
    if (sharedRegistries is not null)
    {
        builder.Services.AddSingleton<IDbConnectionRegistry>(sp =>
            sharedRegistries.CreateDbConnectionRegistry(sp.GetRequiredService<IConnectionStringProtector>()));
        builder.Services.AddSingleton(sharedRegistries.CreateTableCatalog());
    }
}

// 🗃️ Phase 2.4.b.5 — Fallback blob store for the compiled-assembly cache when no persistence
// provider supplies one (dev/tests). A persistence-backed IBlobStore (registered above) wins via TryAdd~
builder.Services.TryAddSingleton<IBlobStore, InMemoryBlobStore>();
builder.Services.TryAddSingleton<IDistributedLock>(_ => new InProcessDistributedLock());

// 🌟 Phase 2.6.b — Typed transform-script family (opt-in Roslyn; uses the IBlobStore above for the
// compiled-assembly cache). Host-wired, NOT in AddWorkflowModules() (Roslyn quarantine, D4)~
builder.Services.AddTransformScriptModules();

// 📜 Phase 3.1 — General-purpose scripting: JS (Jint) + C# (Roslyn) + Lua (MoonSharp) executors for
// builtin.script + the /api/v1/scripts endpoints. Host ceilings bound from Scripting:*~
builder.Services.AddSingleton(sp =>
{
    var ceilings = new Workflow.Scripting.Abstractions.ScriptHostCeilings();
    builder.Configuration.GetSection(Workflow.Scripting.Abstractions.ScriptHostCeilings.SectionName).Bind(ceilings);
    return ceilings;
});
builder.Services.AddWorkflowScripting();
builder.Services.AddRoslynScripting();
builder.Services.AddLuaScripting();
builder.Services.AddSingleton<Workflow.Scripting.Libraries.IScriptLibraryStore>(sp =>
{
    var blob = sp.GetService<IBlobStore>();
    return blob is not null
        ? new Workflow.Scripting.Libraries.PersistedScriptLibraryStore(new Workflow.Api.Modules.BlobScriptLibraryPersistence(blob))
        : new Workflow.Scripting.Libraries.InMemoryScriptLibraryStore();
});

// 🛡️ §9.2 — script approval catalog. The same instance is the compilers' approval gate (C# script,
// transform and LINQ compilers deny flagged code unless it's approved here)~
builder.Services.AddSingleton<Workflow.Scripting.Approvals.IScriptApprovalStore>(sp =>
{
    var blob = sp.GetService<IBlobStore>();
    return new Workflow.Scripting.Approvals.ScriptApprovalStore(
        blob is not null ? new Workflow.Api.Modules.BlobScriptApprovalPersistence(blob) : null);
});
builder.Services.AddSingleton<Workflow.Scripting.Approvals.IScriptApprovalGate>(
    sp => sp.GetRequiredService<Workflow.Scripting.Approvals.IScriptApprovalStore>());

// 🔐 Phase 2.7.7 — API authentication (API-key + JWT bearer) + named authorization policies~
builder.Services.AddWorkflowApiAuth(builder.Configuration);

// 📡 Phase 3.2 — SignalR real-time hub (WorkflowHub), connection tracker, execution-event
// bridge (hosted), and the deny-by-default CORS policy for browser clients~
builder.Services.AddRealTime(builder.Configuration);

// 🚦 Phase 2.7.8 — Rate-limiting seam (disabled unless Api:RateLimit:Enabled)~
builder.Services.AddWorkflowRateLimiting(builder.Configuration);

// 💾 Phase 5.1.6 — Streaming spill. No implicit default: without Streaming:Spill:Store a node with
// spill enabled fails loudly rather than landing scratch somewhere nobody provisioned~
builder.Services.AddStreamingSpill(builder.Configuration);

// ⏱️ Stage 7.5 — streaming region stall / overall limits (0 = off, the default; a region's source
// node can override them)~
builder.Services.AddSingleton(new Workflow.Engine.Messages.StreamingTimeoutOptions(
    builder.Configuration.GetValue("Streaming:RegionStallTimeoutMs", 0),
    builder.Configuration.GetValue("Streaming:RegionTimeoutMs", 0)));

// 📡 Stage 7.6 — how often a running streaming region pushes live item counts (0 = final only)~
builder.Services.AddSingleton(new Workflow.Engine.Messages.StreamingProgressOptions(
    builder.Configuration.GetValue("Streaming:ProgressIntervalMs", Workflow.Engine.Messages.StreamingProgressOptions.DefaultIntervalMs)));

var app = builder.Build();

// A wrong setting is reported now, and not by the first run that needs it.
_ = app.Services.GetRequiredService<Workflow.Api.Execution.SignalOptions>();
var waitTypeOptions = app.Services.GetRequiredService<Workflow.Api.Execution.WaitTypeOptions>();
var messageSourceOptions = app.Services.GetRequiredService<Workflow.Api.Messages.MessageSourceOptions>();

// 📢 Phase 5.1.6 (Q-D) — first of the three required spill warnings: startup, per-execution,
// designer. Disabling spill encryption is allowed, never quiet~
Workflow.Api.Streaming.SpillServiceCollectionExtensions.LogSpillConfiguration(app.Services);

// 🔑 Plan 08 — say loudly when the keys that decrypt stored secrets can be lost~
if (app.Services.GetService<Workflow.Api.Security.DataProtectionKeyStatus>() is { Warning: { } keyWarning })
{
    app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Workflow.Api.Security").LogWarning("🔑 {Warning}", keyWarning);
}
// 📖 Phase 2.7.8 — Serve the OpenAPI document + UI (docs are useful in every environment)~
app.UseSwagger();
if (app.Environment.IsDevelopment())
{
    app.UseSwaggerUI();
}

// HTTPS redirection is skipped in Development: the Blazor WASM client makes cross-origin
// calls over http, and a 307 redirect (no CORS headers) breaks the browser's CORS preflight~
if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

// 📡 Phase 3.2 — CORS middleware (the named policy is applied to the hub endpoint via RequireCors)~
app.UseCors();

// 🔐 Phase 2.7.7 — Authenticate then authorize (no-op policies when Api:Auth:Require=false)~
app.UseAuthentication();
app.UseAuthorization();

// 🚦 Phase 2.7.8 — Rate-limiting seam (no-op unless Api:RateLimit:Enabled)~
app.UseRateLimiter();

//  Phase 2.3.6 — Webhook trigger + management endpoints~
app.MapWebhookEndpoints();

// 📇 Phase 2.4.a.5 — Named database-connection CRUD endpoints~
app.MapDatabaseConnectionEndpoints();

// 🧬 Phase 2.4.b.5 — Typed linq validate/preview/compile + catalog import endpoints~
app.MapDatabaseLinqEndpoints();

// 🌟 Phase 2.6.b.2 — Typed transform-script validate/preview/compile endpoints~
app.MapTransformScriptEndpoints();

// 📋 Phase 2.7.1 — Workflow definition CRUD endpoints (/api/v1/workflows)~
app.MapWorkflowEndpoints();

// Plan 13, G2 — who changed what (/api/v1/audit)
app.MapAuditEndpoints();
app.MapCompletionNoticeEndpoints();

// ⚡ Phase 2.7.2 — Execution endpoints (start/by-name/sync/status/cancel/list)~
app.MapExecutionEndpoints();
app.MapSignalEndpoints();
app.MapWaitEndpoints();
Workflow.Api.Messages.MessageEndpoints.MapMessageEndpoints(app);
Workflow.Api.Messages.MessageConnectionEndpoints.MapMessageConnectionEndpoints(app);

// Sign-in with an API key: short-lived tokens for browsers (/api/v1/auth)
app.MapSessionEndpoints();

// 📦 Phase 2.7.3 — Module discovery endpoints (/api/v1/modules)~
app.MapModuleEndpoints();

// 📦 Phase 2.8.5 — Module management endpoints (upload/enable/disable/uninstall)~
app.MapModuleManagementEndpoints();

// 🔧 Phase 2.7.4 — Variable endpoints (/api/v1/variables)~
app.MapVariableEndpoints();

// 📜 Phase 3.1.6 — Script test + language + library endpoints (/api/v1/scripts)~
app.MapScriptEndpoints();

// 🛡️ §9.2 — review/approval of C# code that uses sensitive APIs~
app.MapScriptApprovalEndpoints();

// 🌐 Stage 7.3 — outbound HTTP setup screen API~
app.MapOutboundHttpEndpoints();
app.MapTrustedPublisherEndpoints();

// 📊 Phase 2.7.5 — Monitoring endpoints (/api/v1/health, /status, /metrics)~
app.MapMonitoringEndpoints();

// 📡 Phase 3.2 — Real-time hub (/hubs/workflow) streaming execution/node lifecycle events~
app.MapHub<WorkflowHub>(RealTimeServiceCollectionExtensions.HubPath)
    .RequireCors(RealTimeServiceCollectionExtensions.CorsPolicy);

if (persistenceProvider is not null)
{
    await persistenceProvider.InitializeAsync().ConfigureAwait(false);
    WarnIfReadsWaitForWrites(persistenceProvider, app.Logger);
    WarnWithoutWriteAheadLog(persistenceProvider, app.Logger);
}

// Before the first request, so that no answer is checked against the rules of an earlier start.
if (app.Services.GetService<Workflow.Api.Execution.WaitTypeService>() is { } waitTypes)
{
    await waitTypes.ApplySettingsAsync().ConfigureAwait(false);
}
else if (waitTypeOptions.Types.Count > 0)
{
    app.Logger.LogWarning("The wait types in the settings aren't used: this server's store keeps no waits. That needs SQLite, Postgres or SQL Server for the run history");
}

// Before anything is encrypted: seeding the connections below would otherwise create the first key on several
// nodes at once~
await Workflow.Api.Security.DataProtectionKeys.EnsureKeysAsync(app.Services).ConfigureAwait(false);

// Their secrets are encrypted, so after the keys.
if (app.Services.GetService<Workflow.Api.Messages.MessageSourceService>() is { } messageSources)
{
    await app.Services.GetRequiredService<Workflow.Api.Messages.MessageConnectionService>().ApplySettingsAsync().ConfigureAwait(false);
    await messageSources.ApplySettingsAsync().ConfigureAwait(false);
}
else if (messageSourceOptions.Sources.Count + messageSourceOptions.Connections.Count > 0)
{
    app.Logger.LogWarning("The message sources and connections in the settings aren't used: this server's store keeps none. That needs SQLite, Postgres or SQL Server for the run history");
}

// 📇 Phase 2.4.a.5 — Seed config-declared connections into the active registry (so the
// persisted registries still honour appsettings Workflow:Database:Connections). Idempotent~
await SeedConfiguredConnectionsAsync(app.Services).ConfigureAwait(false);

// 🔁 Phase 2.8 — Rehydrate previously-installed module packages + apply persisted enabled state~
await RehydrateModulesAsync(app.Services).ConfigureAwait(false);

var summaries = new[]
{
    "Freezing", "Bracing", "Chilly", "Cool", "Mild", "Warm", "Balmy", "Hot", "Sweltering", "Scorching"
};

app.MapGet("/weatherforecast", (HttpContext httpContext) =>
    {
        var callerId = httpContext.ResolveCallerId();
        var forecast = Enumerable.Range(1, 5).Select(index =>
                new WeatherForecast
                (
                    DateOnly.FromDateTime(DateTime.Now.AddDays(index)),
                    Random.Shared.Next(-20, 55),
                    summaries[Random.Shared.Next(summaries.Length)]))
            .ToArray();

        return Results.Ok(new
        {
            CallerId = callerId,
            Forecast = forecast,
        });
    })
    .WithName("GetWeatherForecast")
    .RequireAuthorization(AuthConstants.WorkflowReadPolicy)
    .WithOpenApi();

app.Run();

// After the last run has stopped. SQLite then has everything in one file, so that a copy of it is complete.
if (persistenceProvider is not null)
{
    await persistenceProvider.DisposeAsync().ConfigureAwait(false);
}

// The setting is the administrator's to change: it applies to the whole database, also to other applications in it.
static void WarnIfReadsWaitForWrites(IPersistenceProvider provider, Microsoft.Extensions.Logging.ILogger logger)
{
    var providers = provider is CompositePersistenceProvider composite ? composite.SubProviders : new[] { provider };
    foreach (var sqlServer in providers.OfType<SqlServerPersistenceProvider>().Where(p => p.ReadsWaitForWrites))
    {
        logger.LogWarning(
            "In the SQL Server database {Database}, reading waits for writing, for example the list of runs while a workflow is purged. "
            + "To change that, stop everything that uses the database and run: ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON",
            new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(sqlServer.ConnectionString).InitialCatalog);
    }
}

static void WarnWithoutWriteAheadLog(IPersistenceProvider provider, Microsoft.Extensions.Logging.ILogger logger)
{
    var providers = provider is CompositePersistenceProvider composite ? composite.SubProviders : new[] { provider };
    foreach (var sqlite in providers.OfType<SqlitePersistenceProvider>().Where(p => p.WriteAheadLogProblem is not null))
    {
        logger.LogWarning(
            "The write-ahead log of the SQLite database {Database} isn't as configured: {Problem}. Everything works, but without the log it is slow with several runs at once",
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(sqlite.ConnectionString).DataSource,
            sqlite.WriteAheadLogProblem);
    }
}

// Unset: with it. A typing error must not pass for "on", where somebody wanted it off.
static bool UsesWriteAheadLog(string? setting)
    => string.IsNullOrWhiteSpace(setting)
        || (bool.TryParse(setting, out var use)
            ? use
            : throw new InvalidOperationException($"Persistence:WriteAheadLog is '{setting}'; it can be true or false."));

static IPersistenceProvider? BuildPersistenceProvider(IConfiguration configuration)
{
    var providerName = configuration["Persistence:Provider"];
    if (string.IsNullOrWhiteSpace(providerName))
    {
        return null;
    }

    return providerName.Trim().ToLowerInvariant() switch
    {
        "sqlite" => new SqlitePersistenceProvider(
            NormalizeSqliteConnectionString(configuration["Persistence:ConnectionString"]),
            UsesWriteAheadLog(configuration["Persistence:WriteAheadLog"])),
        "postgres" => new PostgresPersistenceProvider(configuration["Persistence:ConnectionString"]
            ?? throw new InvalidOperationException("Persistence:ConnectionString is required for postgres provider.")),
        "sqlserver" => new SqlServerPersistenceProvider(
            configuration["Persistence:ConnectionString"]
                ?? throw new InvalidOperationException("Persistence:ConnectionString is required for sqlserver provider."),
            SqlServerReleases.Parse(configuration["Persistence:ServerVersion"])),
        "nats" => new NatsPersistenceProvider(configuration["Persistence:ConnectionString"]
            ?? throw new InvalidOperationException("Persistence:ConnectionString is required for nats provider.")),
        "composite" => BuildCompositeProvider(configuration),
        _ => throw new InvalidOperationException($"Unsupported persistence provider '{providerName}'."),
    };
}

// 📇 Phase 2.4.a.5 — Seeds appsettings-declared connections into the active IDbConnectionRegistry.
// No-op for the in-memory registry (it hydrates from config at construction); meaningful for the
// persisted registries, which start empty. SQLite only gets absent ids. In a shared store (Postgres, SQL Server) the
// configuration wins, so that a password changed there takes effect at the next start~
static async Task SeedConfiguredConnectionsAsync(IServiceProvider services)
{
    var registry = services.GetRequiredService<IDbConnectionRegistry>();
    var configurationWins = registry is PostgresDbConnectionRegistry or SqlServerDbConnectionRegistry;

    var fileStore = services.GetRequiredService<IOptions<ConnectionStoreOptions>>().Value;
    if (configurationWins && fileStore.Enabled)
    {
        services.GetRequiredService<ILoggerFactory>().CreateLogger("Workflow.Api.Database").LogWarning(
            "{Setting}:Enabled is ignored: database connections are stored in the shared database. Connections in {Path} are not used",
            ConnectionStoreOptions.SectionName,
            fileStore.Path);
    }

    var options = services.GetRequiredService<IOptions<DatabaseConnectionsOptions>>().Value;
    foreach (var (key, descriptor) in options.Connections)
    {
        var configured = descriptor with { Id = key };
        var existing = await registry.GetAsync(key).ConfigureAwait(false);
        if (existing.IsNone || (configurationWins && existing != configured))
        {
            await registry.UpsertAsync(configured).ConfigureAwait(false);
        }
    }
}

// 🔁 Phase 2.8 — Reload installed packages on start and apply persisted enabled/disabled state~
static async Task RehydrateModulesAsync(IServiceProvider services)
{
    var installer = services.GetService<Workflow.Modules.Packaging.ModulePackageInstaller>();
    if (installer is not null)
    {
        try
        {
            await installer.RehydrateAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            services.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?
                .CreateLogger("ModuleRehydration")
                .LogWarning(ex, "🔁 Module rehydration failed~");
        }
    }

    var stateStore = services.GetService<Workflow.Modules.State.IModuleStateStore>();
    var moduleRegistry = services.GetService<IModuleRegistry>();
    if (stateStore is not null && moduleRegistry is not null)
    {
        try
        {
            var snapshot = await stateStore.LoadAsync().ConfigureAwait(false);
            foreach (var record in snapshot.Modules)
            {
                if (Version.TryParse(record.Version, out var version))
                {
                    moduleRegistry.SetModuleEnabled(record.ModuleId, version, record.Enabled);
                }
            }
        }
        catch (Exception ex)
        {
            services.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?
                .CreateLogger("ModuleState")
                .LogWarning(ex, "🗂️ Applying module state failed~");
        }
    }
}

static IPersistenceProvider BuildCompositeProvider(IConfiguration configuration)
{
    var workflows = ReadProviderSection(configuration.GetSection("Persistence:Composite:Workflows"));
    if (workflows is null)
    {
        throw new InvalidOperationException("Persistence:Composite:Workflows is required when using composite provider.");
    }

    var execution = ReadProviderSection(configuration.GetSection("Persistence:Composite:ExecutionHistory")) ?? workflows;
    var variables = ReadProviderSection(configuration.GetSection("Persistence:Composite:Variables")) ?? workflows;
    var blobs = ReadProviderSection(configuration.GetSection("Persistence:Composite:Blobs"));

    var workflowsProvider = CreateProvider(workflows);
    var executionProvider = CreateProvider(execution);
    var variablesProvider = CreateProvider(variables);
    var blobsProvider = blobs is null ? null : CreateProvider(blobs);

    return new CompositePersistenceProvider(workflowsProvider, executionProvider, variablesProvider, blobsProvider);
}

static ProviderConfig? ReadProviderSection(IConfiguration section)
{
    var provider = section["Provider"];
    if (string.IsNullOrWhiteSpace(provider))
    {
        return null;
    }

    return new ProviderConfig(provider.Trim(), section["ConnectionString"] ?? string.Empty, section["ServerVersion"], section["WriteAheadLog"]);
}

static IPersistenceProvider CreateProvider(ProviderConfig config)
{
    return config.Provider.ToLowerInvariant() switch
    {
        "sqlite" => new SqlitePersistenceProvider(NormalizeSqliteConnectionString(config.ConnectionString), UsesWriteAheadLog(config.WriteAheadLog)),
        "postgres" => new PostgresPersistenceProvider(config.ConnectionString),
        "sqlserver" => new SqlServerPersistenceProvider(config.ConnectionString, SqlServerReleases.Parse(config.ServerVersion)),
        "nats" => new NatsPersistenceProvider(config.ConnectionString),
        _ => throw new InvalidOperationException($"Unsupported composite provider '{config.Provider}'."),
    };
}

static string NormalizeSqliteConnectionString(string? connectionString)
{
    if (string.Equals(connectionString, ":memory:", StringComparison.OrdinalIgnoreCase))
    {
        // A uniquely NAMED shared-cache in-memory database per provider. A bare shared-cache
        // ":memory:" is one database per *process*, so every host in a process (test hosts,
        // composite roles) shared it and raced each other's migrations ("table VersionInfo already
        // exists"). Shared cache still lets this provider's connections see one database~
        return $"Data Source=file:dotflow-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    }

    if (string.IsNullOrWhiteSpace(connectionString))
    {
        throw new InvalidOperationException("Persistence:ConnectionString is required for sqlite provider.");
    }

    return connectionString;
}

record WeatherForecast(DateOnly Date, int TemperatureC, string? Summary)
{
    public int TemperatureF => 32 + (int)(TemperatureC / 0.5556);
}

internal sealed record ProviderConfig(string Provider, string ConnectionString, string? ServerVersion = null, string? WriteAheadLog = null);
