// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using System.Reflection;
using EdFi.Demos.ManagedDataStores.Dashboard;
using Microsoft.AspNetCore.Http.Json;

// A local, single-user presenter's dashboard for the managed data stores demo. It serves one page and
// a handful of fixed demo operations; it is not a proxy, and it holds every credential itself.

string sourceDirectory = typeof(Program)
    .Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
    .First(attribute => attribute.Key == "DashboardSourceDirectory")
    .Value!;

WebApplicationBuilder builder = WebApplication.CreateBuilder(
    new WebApplicationOptions
    {
        Args = args,
        ContentRootPath = sourceDirectory,
        WebRootPath = "wwwroot",
    }
);

// Loopback by default. "--urls" overrides it, and then AllowedHosts is the operator's to set as well.
const string DefaultUrl = "http://localhost:5280";
bool defaultBinding = string.IsNullOrWhiteSpace(builder.Configuration["urls"]);
if (defaultBinding)
{
    builder.WebHost.UseUrls(DefaultUrl);
    builder.Configuration["AllowedHosts"] = "localhost;127.0.0.1;[::1]";
}
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.Configure<JsonOptions>(options => options.SerializerOptions.WriteIndented = false);

string demoDirectory = Path.GetFullPath(
    builder.Configuration["demoDirectory"] ?? Path.Combine(sourceDirectory, "..")
);

DemoConfig config;
try
{
    config = DemoConfig.Load(demoDirectory);
}
catch (DemoException e)
{
    Console.Error.WriteLine(e.Message);
    Console.Error.WriteLine(e.Hint);
    return 1;
}

WebApplication app = builder.Build();

Sanitizer sanitizer = new();
sanitizer.Protect(config.CmsAdminClientSecret);
ActivityFeed feed = new(sanitizer);
DemoStateFile stateFile = new(config.StatePath);
StoryBoard board = new();

// Redirects are not followed, as in the PowerShell demos: a redirect is an answer to show, not to obey.
HttpClient httpClient = new(new SocketsHttpHandler { AllowAutoRedirect = false })
{
    Timeout = TimeSpan.FromSeconds(100),
};
ServiceHttp http = new(httpClient, config, feed, sanitizer);
DemoOperations operations = new(config, stateFile, http, board);
OperationRunner runner = new(feed, sanitizer, app.Lifetime.ApplicationStopping);

app.Use(
    async (context, next) =>
    {
        IHeaderDictionary headers = context.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy =
            "default-src 'self'; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
        headers["Referrer-Policy"] = "no-referrer";
        // The page is edited and reloaded during rehearsal, and API answers are live state.
        headers.CacheControl = "no-store";

        // Every operation changes something, so a request another site makes the browser send must
        // not start one: a custom header forces a CORS preflight, which this server never grants.
        HttpRequest request = context.Request;
        if (request.Path.StartsWithSegments("/api") && !HttpMethods.IsGet(request.Method))
        {
            string origin = request.Headers.Origin.ToString();
            bool foreignOrigin =
                origin.Length > 0
                && !string.Equals(
                    origin,
                    $"{request.Scheme}://{request.Host}",
                    StringComparison.OrdinalIgnoreCase
                );
            if (foreignOrigin || request.Headers["X-Demo-Dashboard"] != "1")
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(
                    new { message = "This endpoint accepts requests from the dashboard page only." }
                );
                return;
            }
        }
        await next(context);
    }
);
app.UseDefaultFiles();
app.UseStaticFiles();

RouteGroupBuilder api = app.MapGroup("/api");

// Live status for the environment summary. Its requests are not listed in the activity feed.
api.MapGet("/environment", async (CancellationToken cancellationToken) =>
    await operations.CheckEnvironmentAsync(cancellationToken)
);

// The running or last operation, feed entries changed after a revision, and the results so far.
api.MapGet("/state", (long? after) =>
{
    (long revision, IReadOnlyList<ActivityEntry> entries) = feed.After(after ?? 0);
    long? selected = board.Selected;
    return new
    {
        revision,
        entries,
        operation = runner.Current,
        selectedManageId = selected?.ToString(CultureInfo.InvariantCulture),
        story = selected is long manageId ? board.Get(manageId) : null,
        tenant = board.Tenant,
    };
});

// The demo operations. Each is one fixed action; none takes a URL, a path or a command.
RouteGroupBuilder run = api.MapGroup("/operations");
run.MapPost("/create-store", (CreateStoreRequest request) =>
    request.Template is "Sample" or "Minimal"
        ? Start("create-store", $"Create data store ({request.Template})", (op, ct) =>
            operations.CreateStoreAsync(op, request.Template, ct)
        )
        : Results.BadRequest(new { message = "template must be Sample or Minimal." })
);
run.MapPost("/use-store", (StoreRequest request) =>
    ForStore(request.ManageId, "use-store", "Use an existing demo store", operations.UseStoreAsync)
);
run.MapPost("/explore", (StoreRequest request) =>
    ForStore(request.ManageId, "explore", "Explore organizations", operations.ExploreAsync)
);
run.MapPost("/refusals", (StoreRequest request) =>
    ForStore(request.ManageId, "refusals", "Show the two refusals", operations.ShowRefusalsAsync)
);
run.MapPost("/add-school", (StoreRequest request) =>
    ForStore(request.ManageId, "add-school", "Add demo school", operations.AddSchoolAsync)
);
run.MapPost("/refresh-store", (StoreRequest request) =>
    ForStore(request.ManageId, "refresh-store", "Refresh snapshot", operations.RefreshStoreAsync)
);
run.MapPost("/refresh-all", () =>
    Start("refresh-all", "Refresh every data store", operations.RefreshAllAsync)
);
run.MapPost("/delete-store", (DeleteStoreRequest request) =>
    ForStore(request.ManageId, "delete-store", "Delete data store", (op, manageId, ct) =>
        operations.DeleteStoreAsync(op, manageId, request.ConfirmName ?? "", ct)
    )
);

if (defaultBinding)
{
    Console.WriteLine($"Managed data stores dashboard: {DefaultUrl}");
    Console.WriteLine($"Demo package: {demoDirectory}");
    Console.WriteLine("Press Ctrl+C to stop. Stopping the dashboard does not stop the demo environment.");
}
await app.RunAsync();
return 0;

IResult Start(string kind, string title, Func<OperationContext, CancellationToken, Task> work) =>
    runner.TryStart(kind, title, work) is OperationView started
        ? Results.Accepted(value: started)
        : Results.Conflict(
            new
            {
                message = $"Another operation is still running: {runner.Current?.Title}. Wait for it to finish.",
            }
        );

IResult ForStore(
    string? manageId,
    string kind,
    string title,
    Func<OperationContext, long, CancellationToken, Task> work
) =>
    long.TryParse(manageId, NumberStyles.None, CultureInfo.InvariantCulture, out long id)
        ? Start(kind, title, (op, ct) => work(op, id, ct))
        : Results.BadRequest(new { message = "manageId must be the managed store's numeric ID." });

internal sealed record CreateStoreRequest(string? Template);

internal sealed record StoreRequest(string? ManageId);

internal sealed record DeleteStoreRequest(string? ManageId, string? ConfirmName);
