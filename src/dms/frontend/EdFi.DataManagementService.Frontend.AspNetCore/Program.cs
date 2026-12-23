// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Linq;
using EdFi.Api.Plugins.Hosting;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Response;
using EdFi.DataManagementService.Core.Startup;
using EdFi.DataManagementService.Core.Utilities;
using EdFi.DataManagementService.Frontend.AspNetCore;
using EdFi.DataManagementService.Frontend.AspNetCore.Configuration;
using EdFi.DataManagementService.Frontend.AspNetCore.Infrastructure;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;
using AppSettings = EdFi.DataManagementService.Frontend.AspNetCore.Configuration.AppSettings;
using CoreAppSettings = EdFi.DataManagementService.Core.Configuration.AppSettings;
using ResponseCompressionDefaults = Microsoft.AspNetCore.ResponseCompression.ResponseCompressionDefaults;

// Disable reload to work around .NET file watcher bug on Linux. See:
// https://github.com/dotnet/runtime/issues/62869
// https://stackoverflow.com/questions/60295562/turn-reloadonchange-off-in-config-source-for-webapplicationfactory
Environment.SetEnvironmentVariable("DOTNET_hostBuilder:reloadConfigOnChange", "false");

var builder = WebApplication.CreateBuilder(args);
var bootstrapStartupStatusSignal = new FileStartupStatusSignal(
    builder.Configuration.GetValue<string>("AppSettings:StartupStatusFilePath"),
    Console.Error
);
bool enableAspNetCompression = false;
bool useReverseProxyHeaders = false;

// Before ConfigureServices, because AddServices reads configuration and composes against what this
// returns, and after the status signal above, so a loader fatal has somewhere to record itself. A
// deployment that allowlisted nothing gets LoadedPlugins.Empty without the loader touching the
// filesystem, which is what keeps a plugin-free boot on exactly the path it took before.
//
// The configuration phase runs in the same bootstrap phase, as soon as loading returns, because
// AddServices is the first reader of a value a plugin can supply: its first line configures logging
// from the Serilog section. builder.Configuration is each plugin's bootstrap configuration, and the
// loader inserts what each plugin added into it as one source.
LoadedPlugins loadedPlugins = RunBootstrapPhaseWithResult(
    DmsStartupPhases.LoadPlugins,
    "Loading plugins named in Plugins:Allowed and running their configuration hooks.",
    "Loaded plugins named in Plugins:Allowed and ran their configuration hooks.",
    "Loading plugins or running their configuration hooks failed before DMS services were configured.",
    () =>
    {
        LoadedPlugins loaded = PluginLoader.Load(
            builder.Configuration,
            DmsPluginContracts.Registry.ContractAssemblyNames
        );
        loaded.ContributeConfiguration(builder.Configuration);
        return loaded;
    }
);

RunBootstrapPhase(
    DmsStartupPhases.ConfigureServices,
    "Configuring DMS services and shared HTTP infrastructure.",
    "Configured DMS services.",
    "Configuring DMS services failed before the application host was built.",
    () =>
    {
        builder.Services.AddHttpClient();
        builder.AddServices(loadedPlugins);
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.Encoder = EdFi.DataManagementService
                .Frontend
                .AspNetCore
                .AspNetCoreFrontend
                .SharedSerializerOptions
                .Encoder;
            options.SerializerOptions.DefaultIgnoreCondition = EdFi.DataManagementService
                .Frontend
                .AspNetCore
                .AspNetCoreFrontend
                .SharedSerializerOptions
                .DefaultIgnoreCondition;
        });

        enableAspNetCompression = builder.Configuration.GetValue<bool>("AppSettings:EnableAspNetCompression");

        if (enableAspNetCompression)
        {
            builder.Services.AddResponseCompression(options =>
            {
                options.EnableForHttps = true;
                options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(
                    new[] { "application/json" }
                );
            });
        }

        // Configure request size limits for schema upload using the configured request-body limit.
        int maxRequestBodySizeMegabytes = int.TryParse(
            builder.Configuration["AppSettings:MaxRequestBodySizeMegabytes"],
            out int configuredMaxRequestBodySizeMegabytes
        )
            ? configuredMaxRequestBodySizeMegabytes
            : AppSettings.DefaultMaxRequestBodySizeMegabytes;
        int maxRequestBodySizeBytes = maxRequestBodySizeMegabytes * AppSettings.BytesPerMegabyte;

        builder.Services.Configure<FormOptions>(options =>
        {
            options.ValueLengthLimit = maxRequestBodySizeBytes;
            options.MultipartBodyLengthLimit = maxRequestBodySizeBytes;
        });

        builder.Services.Configure<KestrelServerOptions>(options =>
        {
            options.Limits.MaxRequestBodySize = maxRequestBodySizeBytes;
        });

        var reverseProxySettings = builder
            .Configuration.GetSection("AppSettings:ReverseProxy")
            .Get<ReverseProxySettings>()
            ?? new ReverseProxySettings();
        useReverseProxyHeaders = reverseProxySettings.UseForwardedHeaders;

        if (useReverseProxyHeaders)
        {
            builder.Services.Configure<ForwardedHeadersOptions>(options =>
                ForwardedHeadersConfigurator.Configure(options, reverseProxySettings)
            );
        }

        // Add CORS policy to allow Swagger UI to access the API
        string swaggerUiOrigin = builder.Configuration.GetValue<string>("Cors:SwaggerUIOrigin")
            ?? "http://localhost:8082";
        builder.Services.AddCors(options =>
        {
            options.AddPolicy("AllowSwaggerUI", policy =>
            {
                policy.WithOrigins(swaggerUiOrigin).AllowAnyHeader().AllowAnyMethod();

                // Any query can be answered with the ignored-parameter warning, so it is always
                // readable. The identity surface's create 201, async 202 and incomplete results 200
                // carry a Location the Swagger UI must read; with the surface off, Location is not
                // exposed.
                List<string> exposedHeaders = ["X-EdFi-Warning", "X-Correlation-ID", "WWW-Authenticate"];
                if (builder.Configuration.GetValue<bool>($"{IdentityManagementOptions.SectionName}:Enabled"))
                {
                    exposedHeaders.Add("Location");
                }
                policy.WithExposedHeaders([.. exposedHeaders]);
            });
        });
    }
);

var app = RunBootstrapPhaseWithResult(
    DmsStartupPhases.BuildApplication,
    "Building the DMS web application host.",
    "Built DMS web application host.",
    "Building the DMS web application host failed before HTTP binding.",
    builder.Build
);
var startupPhaseExecutor = app.Services.GetRequiredService<StartupPhaseExecutor>();
app.Logger.LogInformation(
    "DMS startup status file path: {StartupStatusFilePath}",
    startupPhaseExecutor.StatusFilePath
);

// Here and nowhere later. The logger exists from the line above, and no startup task has run: the
// executor is not entered until the RunFatalAsync calls further down, so the inventory reaches an
// operator before any check that can abort startup naming a type and not the plugin that supplied
// it. The per-file loaded flags are read at this moment rather than carried from loading, because an
// assembly first touched inside a contribution hook loaded after that phase returned.
PluginInventoryLog.Emit(app.Logger, app.Services.GetRequiredService<PluginAuditInput>());

// Before every configuration gate below, so a host that goes on to install the
// invalid-configuration middleware (and skips the startup phases) still logs it. Reads the
// flag from configuration without binding, so nothing here can throw on a configuration
// value: this line sits in the unguarded window described in ReportInvalidConfiguration.
RequireHttpsMetadataStartupWarning.Emit(app.Logger, app.Environment, app.Configuration);

var pathBase = app.Configuration.GetValue<string>("AppSettings:PathBase");
if (!string.IsNullOrEmpty(pathBase))
{
    app.UsePathBase($"/{pathBase.Trim('/')}");
}

if (useReverseProxyHeaders)
{
    // Immediately before the rewrite: afterwards the request carries the public origin, not the one
    // Kestrel counts toward its HTTP/2 and HTTP/3 request-line limit.
    app.Use(
        (context, next) =>
        {
            AspNetCoreFrontend.CaptureIncomingOriginLength(context);
            return next(context);
        }
    );
    app.UseForwardedHeaders();
}

app.UseMiddleware<SecurityHeadersMiddleware>();

app.UseMiddleware<LoggingMiddleware>();

var invalidConfigurationException = ReportInvalidConfiguration(app);

if (invalidConfigurationException is null)
{
    // Initialize data stores first to ensure connection strings are available
    await startupPhaseExecutor.RunFatalAsync(
        DmsStartupPhases.LoadDataStores,
        "Loading data stores from Configuration Service.",
        "Loaded data stores from Configuration Service.",
        "Unable to load data stores from Configuration Service. DMS cannot start without proper data store configuration.",
        () => InitializeDataStores(app)
    );
    await startupPhaseExecutor.RunFatalAsync(
        DmsStartupPhases.InitializeApiSchemas,
        "Loading API schemas and initializing effective schema metadata.",
        "API schema loading and effective-schema initialization completed successfully.",
        "API schema initialization failed. DMS cannot start with invalid schemas.",
        () => InitializeApiSchemas(app)
    );
    await startupPhaseExecutor.RunFatalAsync(
        DmsStartupPhases.ValidatePluginRegistrations,
        "Validating custom validator and plugin service registrations.",
        "Custom validator and plugin service registration validation completed successfully.",
        "Custom validator or plugin registration validation failed. DMS cannot start with invalid custom validator or plugin service registrations.",
        () => ValidatePluginRegistrations(app)
    );
    await startupPhaseExecutor.RunFatalAsync(
        DmsStartupPhases.InitializeBackendMappings,
        "Compiling backend mappings from initialized effective schemas.",
        "Backend mapping initialization completed successfully.",
        "Backend mapping initialization failed. DMS cannot start without compiled backend mappings.",
        () => InitializeBackendMappings(app)
    );
    await startupPhaseExecutor.RunFatalAsync(
        DmsStartupPhases.InitializeAuthMetadata,
        "Initializing authentication metadata caches (OIDC warm-up and claim sets).",
        "Authentication metadata initialization completed successfully.",
        "Authentication metadata initialization failed. JWT authentication will not function correctly.",
        () => InitializeAuthMetadata(app),
        exitCode: 1
    );

    startupPhaseExecutor.WriteStarting(
        DmsStartupPhases.ConfigureEndpoints,
        "Configuring DMS middleware and endpoints."
    );

    try
    {
        if (enableAspNetCompression)
        {
            app.UseResponseCompression();
        }

        app.UseRouting();

        app.UseMiddleware<IdentityResponseCachePolicyMiddleware>();
        app.UseMiddleware<TokenResponseCachePolicyMiddleware>();
        app.UseMiddleware<DataResponseCachePolicyMiddleware>();

        if (app.Configuration.GetSection(RateLimitOptions.RateLimit).Exists())
        {
            app.UseMiddleware<GlobalRateLimitingMiddleware>();
        }

        app.UseCors("AllowSwaggerUI");

        app.MapRouteEndpoints();

        app.MapHealthChecks("/health");

        // Catch-all fallback for unmatched routes
        app.MapFallback(context =>
        {
            context.Response.StatusCode = 404;

            // Routed through the same ingestion point as every other path so the correlation ID
            // is normalized identically. This also drops a hardcoded "correlationid" fallback
            // header name that used to honor client-supplied values on unmatched routes even
            // when the host had left AppSettings:CorrelationIdHeader empty to disable them.
            TraceId traceId = AspNetCoreFrontend.ExtractTraceIdFrom(
                context.Request,
                context.RequestServices.GetRequiredService<IOptions<AppSettings>>()
            );

            var response = FailureResponse.ForNotFound("The specified data could not be found.", traceId);

            // WriteAsJsonAsync sets the content type itself, and without one it writes
            // application/json over any set before it. The charset matches every other problem
            // response the frontend writes.
            return context.Response.WriteAsJsonAsync(
                response,
                options: null,
                contentType: "application/problem+json; charset=utf-8"
            );
        });
    }
    catch (Exception ex)
    {
        // Endpoint configuration is fatal, and the throw below preserves that. RunFatalAsync is
        // the wrong tool here: endpoint mapping is synchronous and RunFatalAsync would invoke the
        // process-exit hook, whereas the rethrow already terminates the process. Without this the
        // status file would be stranded at Starting, losing ErrorType and ErrorMessage.
        startupPhaseExecutor.WriteFatalFailure(
            DmsStartupPhases.ConfigureEndpoints,
            "Middleware and endpoint configuration failed. DMS cannot serve requests without mapped HTTP endpoints.",
            ex
        );
        throw;
    }

    startupPhaseExecutor.WriteReady("DMS startup completed successfully and HTTP endpoints are configured.");
}
else
{
    startupPhaseExecutor.WriteFailed(
        DmsStartupPhases.ConfigureEndpoints,
        "Configuration validation failed; requests are being short-circuited by invalid-configuration middleware.",
        invalidConfigurationException
    );
}

await app.RunAsync();

/// <summary>
/// Triggers configuration validation. If configuration is invalid, injects a short-circuit middleware to report.
/// Returns true if the middleware was injected.
/// </summary>
OptionsValidationException? ReportInvalidConfiguration(WebApplication app)
{
    try
    {
        // Accessing IOptions<T> forces validation
        _ = app.Services.GetRequiredService<IOptions<AppSettings>>().Value;
        // Core AppSettings is validated at startup by ValidateOnStart. Resolving it here as well is
        // what routes a failure into the graceful path below instead of surfacing later, during host
        // start, past every guard in this file.
        _ = app.Services.GetRequiredService<IOptions<CoreAppSettings>>().Value;
        // Likewise validated by ValidateOnStart, whether or not the endpoint is enabled.
        _ = app.Services.GetRequiredService<IOptions<EducationOrganizationProjectionSettings>>().Value;
        _ = app.Services.GetRequiredService<IOptions<ConfigurationServiceSettings>>().Value;
        _ = app.Services.GetRequiredService<IOptions<MappingSetProviderOptions>>().Value;
        _ = app.Services.GetRequiredService<IOptions<ReverseProxySettings>>().Value;
        DocumentCacheOptions documentCacheOptions = app
            .Services.GetRequiredService<IOptions<DocumentCacheOptions>>()
            .Value;
        DocumentCacheStartupDiagnostics.Log(app.Logger, documentCacheOptions);

        // Resolved here so an invalid cap is reported through this guarded path, and the
        // deprecation warning precedes the first Configuration Service load.
        ConfigurationServiceTokenCacheOptions.LogDeprecationIfSet(
            app.Services.GetRequiredService<IOptions<ConfigurationServiceTokenCacheOptions>>().Value,
            app.Logger
        );
    }
    catch (OptionsValidationException ex)
    {
        app.UseMiddleware<ReportInvalidConfigurationMiddleware>(ex.Failures);
        return ex;
    }
    catch (Exception ex)
    {
        // Options binding is lazy, so the accesses above are the first eager IOptions<T>.Value in
        // startup. A value that cannot be converted to its target type - a non-numeric
        // AppSettings__MaxRequestBodySizeMegabytes, say - surfaces here as InvalidOperationException
        // rather than OptionsValidationException, and carries no Failures collection for the
        // short-circuit middleware to report. Recording it matters because this call is the last
        // statement in the unguarded window between the BuildApplication phase and the first
        // RunFatalAsync: without this the status file would be left reading Completed/BuildApplication
        // on a process that is about to die, which is worse than a stranded Starting because
        // Completed reads as success. The statements ahead of it in that window - resolving
        // StartupPhaseExecutor, the startup log line, the path-base call, and the middleware
        // registrations - are unguarded too, deliberately: they fail on a missing DI registration or
        // a malformed middleware type, which breaks in every environment rather than on one
        // deployment's configuration. Anything added there that a configuration value can break
        // needs its own guard; bootstrapStartupStatusSignal is still in scope for that.
        startupPhaseExecutor.WriteFatalFailure(
            DmsStartupPhases.ConfigureEndpoints,
            "Configuration could not be read or bound. DMS cannot start without valid configuration values.",
            ex
        );
        throw;
    }
    return null;
}

async Task InitializeApiSchemas(WebApplication app)
{
    app.Logger.LogInformation("Initializing API schemas at startup");
    var orchestrator = app.Services.GetRequiredService<DmsStartupOrchestrator>();
    await orchestrator.RunByOrderRangeAsync(
        0,
        DmsStartupTaskOrderRanges.ApiSchemaInitializationMaximum,
        CancellationToken.None
    );
    app.Logger.LogInformation(
        "API schema loading and effective schema initialization completed successfully"
    );
}

async Task ValidatePluginRegistrations(WebApplication app)
{
    app.Logger.LogInformation("Validating custom validator and plugin service registrations at startup");
    var orchestrator = app.Services.GetRequiredService<DmsStartupOrchestrator>();
    await orchestrator.RunByOrderRangeAsync(
        DmsStartupTaskOrderRanges.PluginRegistrationValidationMinimum,
        DmsStartupTaskOrderRanges.PluginRegistrationValidationMaximum,
        CancellationToken.None
    );
    app.Logger.LogInformation(
        "Custom validator and plugin service registration validation completed successfully"
    );
}

async Task InitializeBackendMappings(WebApplication app)
{
    app.Logger.LogInformation("Initializing backend mappings at startup");
    var orchestrator = app.Services.GetRequiredService<DmsStartupOrchestrator>();
    await orchestrator.RunByOrderRangeAsync(
        DmsStartupTaskOrderRanges.BackendMappingMinimum,
        DmsStartupTaskOrderRanges.BackendMappingMaximum,
        CancellationToken.None
    );
    app.Logger.LogInformation("Backend mapping initialization completed successfully");
}

async Task InitializeAuthMetadata(WebApplication app)
{
    app.Logger.LogInformation("Initializing authentication metadata caches at startup");
    var orchestrator = app.Services.GetRequiredService<DmsStartupOrchestrator>();
    await orchestrator.RunByOrderRangeAsync(
        DmsStartupTaskOrderRanges.AuthInitializationMinimum,
        DmsStartupTaskOrderRanges.AuthInitializationMaximum,
        CancellationToken.None
    );
    app.Logger.LogInformation("Authentication metadata initialization completed successfully");
}

async Task InitializeDataStores(WebApplication app)
{
    app.Logger.LogInformation("Loading data stores from Configuration Service");
    var dataStoreProvider = app.Services.GetRequiredService<IDataStoreProvider>();
    var multiTenancyEnabled = app.Configuration.GetValue<bool>("AppSettings:MultiTenancy");

    if (multiTenancyEnabled)
    {
        await InitializeDataStoresForMultiTenancy(app, dataStoreProvider);
    }
    else
    {
        await InitializeDataStoresForSingleTenancy(app, dataStoreProvider);
    }
}

async Task InitializeDataStoresForMultiTenancy(WebApplication app, IDataStoreProvider dataStoreProvider)
{
    app.Logger.LogInformation("Multi-tenancy is enabled. Fetching tenants from Configuration Service.");

    IList<string> tenants = await dataStoreProvider.LoadTenants();

    if (tenants.Count == 0)
    {
        // When multi-tenancy is enabled, having 0 tenants at startup is not fatal.
        // Tenants may be created after DMS starts, and the cache-miss fallback will load instances on demand.
        app.Logger.LogWarning(
            "No tenants found in Configuration Service. Data stores will be loaded on-demand when tenants are created and requests arrive."
        );
        return;
    }

    app.Logger.LogInformation(
        "Found {TenantCount} tenants. Loading data stores for each tenant.",
        tenants.Count
    );

    int totalInstances = 0;
    foreach (string tenant in tenants)
    {
        app.Logger.LogInformation(
            "Loading data stores for tenant: {TenantName}",
            LoggingSanitizer.SanitizeInternalValueForLogging(tenant)
        );

        IList<DataStore> instances = await dataStoreProvider.LoadDataStores(tenant);
        totalInstances += instances.Count;

        app.Logger.LogInformation(
            "Loaded {InstanceCount} data stores for tenant {TenantName}",
            instances.Count,
            LoggingSanitizer.SanitizeInternalValueForLogging(tenant)
        );

        LogInstanceDetails(app, instances);
    }

    app.Logger.LogInformation(
        "Successfully loaded {TotalInstanceCount} total data stores across {TenantCount} tenants",
        totalInstances,
        tenants.Count
    );
}

async Task InitializeDataStoresForSingleTenancy(WebApplication app, IDataStoreProvider dataStoreProvider)
{
    IList<DataStore> instances = await dataStoreProvider.LoadDataStores();

    if (instances.Count == 0)
    {
        throw new InvalidOperationException(
            "No data stores were loaded from Configuration Service. DMS cannot start without data store configuration."
        );
    }

    app.Logger.LogInformation("Successfully loaded {InstanceCount} data stores", instances.Count);
    LogInstanceDetails(app, instances);
}

void LogInstanceDetails(WebApplication app, IList<DataStore> instances)
{
    foreach (var instance in instances)
    {
        var hasConnectionString = !string.IsNullOrWhiteSpace(instance.ConnectionString);
        app.Logger.LogInformation(
            "Data Store: ID={DataStoreId}, Name='{Name}', Type='{DataStoreType}', HasConnectionString={HasConnectionString}",
            instance.Id,
            instance.Name,
            instance.DataStoreType,
            hasConnectionString
        );
    }
}

void RunBootstrapPhase(
    string phase,
    string startingSummary,
    string successSummary,
    string failureSummary,
    Action action
)
{
    bootstrapStartupStatusSignal.WriteStarting(phase, startingSummary);

    try
    {
        action();
        bootstrapStartupStatusSignal.WriteCompleted(phase, successSummary);
    }
    catch (Exception ex)
    {
        bootstrapStartupStatusSignal.WriteFailed(phase, failureSummary, ex);
        throw;
    }
}

T RunBootstrapPhaseWithResult<T>(
    string phase,
    string startingSummary,
    string successSummary,
    string failureSummary,
    Func<T> action
)
{
    bootstrapStartupStatusSignal.WriteStarting(phase, startingSummary);

    try
    {
        T result = action();
        bootstrapStartupStatusSignal.WriteCompleted(phase, successSummary);
        return result;
    }
    catch (Exception ex)
    {
        bootstrapStartupStatusSignal.WriteFailed(phase, failureSummary, ex);
        throw;
    }
}

public partial class Program
{
    // Compliant solution for Sonar lint S1118
    private Program() { }
}
