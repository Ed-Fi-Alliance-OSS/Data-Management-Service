// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using EdFi.DmsConfigurationService.Backend.OpenIddict.Extensions;
using EdFi.DmsConfigurationService.Backend.OpenIddict.Models;
using EdFi.DmsConfigurationService.Backend.OpenIddict.Repositories;
using EdFi.DmsConfigurationService.Backend.OpenIddict.SigningKeys;
using EdFi.DmsConfigurationService.Backend.Repositories;
using EdFi.DmsConfigurationService.DataModel.Model.Authorization;
using EdFi.DmsConfigurationService.DataModel.Model.Profile;
using EdFi.DmsConfigurationService.Frontend.AspNetCore.Modules;
using FakeItEasy;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using OpenIddictIdentityOptions = EdFi.DmsConfigurationService.Backend.OpenIddict.Models.IdentityOptions;

namespace EdFi.DmsConfigurationService.Frontend.AspNetCore.Tests.Unit.Infrastructure;

/// <summary>
/// The key table and the token table behind the real token manager and snapshot provider: signing keys are held per
/// key id, the active ones are served as public-key rows, and every read is counted. A key read can be held behind a
/// gate or made to fail; a status read can be made to fail.
/// </summary>
internal sealed class PipelineTokenStore
{
    private readonly ConcurrentDictionary<string, RSA> _signingKeys = new(StringComparer.Ordinal);
    private readonly List<string> _activeKeyIds = [];
    private readonly ConcurrentDictionary<Guid, string> _statuses = new();
    private readonly TaskCompletionSource _firstKeyRead = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private int _keyReads;
    private int _statusReads;

    public PipelineTokenStore()
    {
        A.CallTo(() => Repository.GetActivePublicKeysAsync(A<CancellationToken>._))
            .ReturnsLazily(
                (CancellationToken cancellationToken) =>
                {
                    Interlocked.Increment(ref _keyReads);
                    _firstKeyRead.TrySetResult();
                    return KeyReadBehavior is { } behavior ? behavior(cancellationToken) : ActiveRowsAsync();
                }
            );
        A.CallTo(() => Repository.GetTokenStatusAsync(A<Guid>._))
            .ReturnsLazily(
                (Guid tokenId) =>
                {
                    Interlocked.Increment(ref _statusReads);
                    if (StatusFailure is { } failure)
                    {
                        return Task.FromException<string?>(failure);
                    }

                    return Task.FromResult(_statuses.TryGetValue(tokenId, out var status) ? status : null);
                }
            );
    }

    public IOpenIddictTokenRepository Repository { get; } = A.Fake<IOpenIddictTokenRepository>();

    /// <summary>What a key read does instead of returning the active rows; <see langword="null"/> returns them.</summary>
    public Func<CancellationToken, Task<IEnumerable<PublicKeyInfo>>>? KeyReadBehavior { get; set; }

    /// <summary>When set, every status read fails with it.</summary>
    public Exception? StatusFailure { get; set; }

    public int KeyReads => Volatile.Read(ref _keyReads);

    public Task FirstKeyRead => _firstKeyRead.Task;

    public int StatusReads => Volatile.Read(ref _statusReads);

    /// <summary>Creates a signing key and makes it active.</summary>
    public void AddKey(string keyId)
    {
        _signingKeys[keyId] = RSA.Create(2048);
        lock (_activeKeyIds)
        {
            _activeKeyIds.Add(keyId);
        }
    }

    /// <summary>Makes a key inactive; tokens can still be signed with it.</summary>
    public void RetireKey(string keyId)
    {
        lock (_activeKeyIds)
        {
            _activeKeyIds.Remove(keyId);
        }
    }

    public RSA SigningKey(string keyId) => _signingKeys[keyId];

    public void FailKeyReads(Exception exception) =>
        KeyReadBehavior = _ => Task.FromException<IEnumerable<PublicKeyInfo>>(exception);

    /// <summary>Holds every key read until the returned gate is opened; a held read honors cancellation.</summary>
    public TaskCompletionSource GateKeyReads()
    {
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        KeyReadBehavior = async cancellationToken =>
        {
            await gate.Task.WaitAsync(cancellationToken);
            return await ActiveRowsAsync();
        };
        return gate;
    }

    public void SetStatus(Guid tokenId, string status) => _statuses[tokenId] = status;

    /// <summary>
    /// A token for the host's issuer and audience with the scope and role every profile endpoint requires, signed by
    /// <paramref name="signer"/> (by default the key named <paramref name="keyId"/>), whose <c>kid</c> header is
    /// <paramref name="keyId"/> (omitted when <see langword="null"/>), and stored with <paramref name="status"/>.
    /// When <paramref name="authorizationClaims"/> is given, it replaces the default scope and role claims (the
    /// generated <c>jti</c> stays, even over a <c>jti</c> among them); a value may be a string or a string array. The
    /// token is signed with <paramref name="signingAlgorithm"/>, RS256 as issued unless a test names another.
    /// </summary>
    public (string Token, Guid TokenId) Mint(
        string? keyId,
        RSA? signer = null,
        string issuer = BearerPipelineHost.Issuer,
        string audience = BearerPipelineHost.Audience,
        DateTime? expires = null,
        string status = "valid",
        IReadOnlyDictionary<string, object>? authorizationClaims = null,
        string signingAlgorithm = SecurityAlgorithms.RsaSha256
    )
    {
        Guid tokenId = Guid.NewGuid();
        DateTime expiresAt = expires ?? DateTime.UtcNow.AddMinutes(10);
        Dictionary<string, object> claims = [];
        foreach (
            (string type, object value) in authorizationClaims
                ?? new Dictionary<string, object>
                {
                    ["scope"] = AuthorizationScopes.AdminScope.Name,
                    [BearerPipelineHost.RoleClaimType] = BearerPipelineHost.ConfigServiceRole,
                }
        )
        {
            claims[type] = value;
        }

        // Seeded last, so the stored status always belongs to the token's own jti.
        claims[JwtRegisteredClaimNames.Jti] = tokenId.ToString();

        string token = new JsonWebTokenHandler().CreateToken(
            new SecurityTokenDescriptor
            {
                Issuer = issuer,
                Audience = audience,
                IssuedAt = expiresAt.AddMinutes(-30),
                NotBefore = expiresAt.AddMinutes(-30),
                Expires = expiresAt,
                Claims = claims,
                SigningCredentials = new SigningCredentials(
                    new RsaSecurityKey(signer ?? SigningKey(keyId!)) { KeyId = keyId },
                    signingAlgorithm
                ),
            }
        );
        SetStatus(tokenId, status);
        return (token, tokenId);
    }

    private Task<IEnumerable<PublicKeyInfo>> ActiveRowsAsync()
    {
        string[] active;
        lock (_activeKeyIds)
        {
            active = [.. _activeKeyIds];
        }

        return Task.FromResult<IEnumerable<PublicKeyInfo>>([
            .. active.Select(keyId => new PublicKeyInfo
            {
                KeyId = keyId,
                PublicKey = _signingKeys[keyId].ExportSubjectPublicKeyInfo(),
            }),
        ]);
    }
}

/// <summary>Signals when the expected callers have joined the pending startup load.</summary>
internal sealed class CountingSnapshotProvider(ISigningKeySnapshotProvider inner)
    : ISigningKeySnapshotProvider
{
    private readonly TaskCompletionSource _allWaiting = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private int _remaining;

    public Task ExpectWaiters(int count)
    {
        _remaining = count;
        return _allWaiting.Task;
    }

    public SigningKeySnapshot? Current => inner.Current;

    public SigningKeyProviderStatus Status => inner.Status;

    public DateTimeOffset NextAttemptAt => inner.NextAttemptAt;

    public Task AttemptStateChanged => inner.AttemptStateChanged;

    public Task<SigningKeySnapshot> GetUsableAsync(CancellationToken cancellationToken)
    {
        Task<SigningKeySnapshot> snapshot = inner.GetUsableAsync(cancellationToken);
        if (Volatile.Read(ref _remaining) > 0)
        {
            if (snapshot.IsCompleted)
            {
                _allWaiting.TrySetException(
                    new InvalidOperationException(
                        "A snapshot request completed while the startup load was gated."
                    )
                );
            }
            else if (Interlocked.Decrement(ref _remaining) == 0)
            {
                _allWaiting.TrySetResult();
            }
        }

        return snapshot;
    }

    public Task<SigningKeyRefreshOutcome> RefreshAsync(
        SigningKeyRefreshTrigger trigger,
        CancellationToken cancellationToken
    ) => inner.RefreshAsync(trigger, cancellationToken);

    public Task<SigningKeyRefreshOutcome> RefreshIfUnchangedAsync(
        SigningKeyRefreshTrigger trigger,
        long observedStateVersion,
        CancellationToken cancellationToken
    ) => inner.RefreshIfUnchangedAsync(trigger, observedStateVersion, cancellationToken);

    public Task<SigningKeyUnknownKeyOutcome> TryRefreshForUnknownKeyAsync(
        string keyId,
        CancellationToken cancellationToken
    ) => inner.TryRefreshForUnknownKeyAsync(keyId, cancellationToken);
}

/// <summary>Counts the handler's requests for its configuration.</summary>
internal sealed class CountingConfigurationManager(IConfigurationManager<OpenIdConnectConfiguration> inner)
    : IConfigurationManager<OpenIdConnectConfiguration>
{
    private int _calls;

    public IConfigurationManager<OpenIdConnectConfiguration> Inner => inner;

    public int Calls => Volatile.Read(ref _calls);

    public Task<OpenIdConnectConfiguration> GetConfigurationAsync(CancellationToken cancel)
    {
        Interlocked.Increment(ref _calls);
        return inner.GetConfigurationAsync(cancel);
    }

    public void RequestRefresh() => inner.RequestRefresh();
}

/// <summary>Records every request sent over the scheme's backchannel and answers 404 (I-5: there should be none).</summary>
internal sealed class RecordingBackchannelHandler : HttpMessageHandler
{
    private readonly ConcurrentQueue<Uri?> _sent = new();

    public IReadOnlyCollection<Uri?> Sent => [.. _sent];

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        _sent.Enqueue(request.RequestUri);
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }
}

/// <summary>
/// Stands in for an <see cref="ILogger{TCategoryName}"/> that code resolves from the request services, such as the one
/// the <c>DmsJwtBearer</c> scheme's own challenge and authentication-failed events use, and records what it logs.
/// </summary>
internal sealed class RecordingLogger<TCategoryName> : ILogger<TCategoryName>
{
    private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

    public IReadOnlyCollection<(LogLevel Level, string Message, Exception? Exception)> Entries =>
        [.. _entries];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter
    ) => _entries.Enqueue((logLevel, formatter(state, exception), exception));
}

/// <summary>
/// Serves <see cref="BearerPipelineHost.DmsJwtBearerProbePath"/> ahead of the application's own middleware. The probe
/// carries the attribute production code uses to select the <c>DmsJwtBearer</c> scheme
/// (<see cref="JwtAuthenticationExtensions.CreateJwtAuthorizeAttribute"/>) and runs through the real authorization
/// middleware, which authenticates and challenges with that scheme only. The application's authentication middleware,
/// which would run the default <c>Bearer</c> scheme, is never reached on this path. No production endpoint selects the
/// scheme (F2), so this is the only way to reach it through the pipeline.
/// </summary>
internal sealed class DmsJwtBearerProbeStartupFilter(Action onProbeReached) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
        app =>
        {
            app.Map(BearerPipelineHost.DmsJwtBearerProbePath, branch =>
            {
                Endpoint probe = new(
                    async context =>
                    {
                        onProbeReached();
                        string? scheme = context
                            .Features.Get<IAuthenticateResultFeature>()
                            ?.AuthenticateResult?.Ticket?.AuthenticationScheme;
                        await context.Response.WriteAsync(scheme ?? string.Empty);
                    },
                    new EndpointMetadataCollection(JwtAuthenticationExtensions.CreateJwtAuthorizeAttribute()),
                    "DmsJwtBearer probe"
                );
                branch.Use(
                    (context, nextMiddleware) =>
                    {
                        context.SetEndpoint(probe);
                        return nextMiddleware(context);
                    }
                );
                branch.UseAuthorization();
                branch.Run(probe.RequestDelegate!);
            });
            next(app);
        };
}

/// <summary>
/// The host's clock: <see cref="FakeTimeProvider"/> time whose wall clock can also be stepped on its own (review
/// remediation R3.1). Timestamps, their frequency and timers come from the wrapped fake unchanged, so
/// <see cref="FakeTimeProvider.Advance"/> on it moves both clocks while <see cref="StepWallClock"/> moves only the wall
/// clock. The backend unit tests' <c>SkewableTimeProvider</c> is the same wrapper.
/// </summary>
internal sealed class SkewableTimeProvider(FakeTimeProvider inner) : TimeProvider
{
    private readonly TaskCompletionSource<TimeSpan> _refreshScheduled = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    public Task<TimeSpan> FirstRefreshScheduled => _refreshScheduled.Task;

    public TimeSpan WallOffset { get; private set; }

    public void StepWallClock(TimeSpan step) => WallOffset += step;

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow() + WallOffset;

    public override long GetTimestamp() => inner.GetTimestamp();

    public override long TimestampFrequency => inner.TimestampFrequency;

    public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period
    )
    {
        ITimer timer = inner.CreateTimer(callback, state, dueTime, period);
        // Only the scheduled refresh uses the 300 s interval with 10% jitter. Exclude load deadlines.
        if (dueTime.TotalSeconds is >= 270 and <= 330)
        {
            _refreshScheduled.TrySetResult(dueTime);
        }

        return timer;
    }
}

/// <summary>
/// The application with its real bearer schemes, real token manager, real snapshot provider and real refresh service,
/// over <see cref="PipelineTokenStore"/>, a faked profile repository and fake time (spec §5 steps 3.1 to 3.3). The
/// provider is wrapped by <see cref="CountingSnapshotProvider"/> and the configuration manager of the scheme under test
/// (<c>Bearer</c> by default, or <c>DmsJwtBearer</c>) by <see cref="CountingConfigurationManager"/>; that scheme's
/// backchannel handler is <see cref="RecordingBackchannelHandler"/>. The manager is wrapped after every other
/// post-configuration, so a scheme left without a manager would get the framework's HTTP manager, wrapped, and it would
/// send over the backchannel. The name of the scheme behind every message-received event is recorded in
/// <see cref="SchemesAuthenticating"/>, so a fixture can show which scheme ran.
/// Arrange <see cref="Store"/> before <see cref="StartAsync"/>: the refresh service's startup load begins with the host.
/// </summary>
internal sealed class BearerPipelineHost : IDisposable
{
    public const string Issuer = "http://localhost/realms/dms";
    public const string Audience = "account";
    public const string ConfigServiceRole = "test-role";
    public const string DmsJwtBearerProbePath = "/dms-jwt-bearer-probe";

    /// <summary>
    /// The role claim as <c>JwtTokenGenerator</c> issues it and the production settings expect it. The Test settings'
    /// short <c>role</c> would be renamed by the handler's inbound claim mapping, so the host restores this one.
    /// </summary>
    public const string RoleClaimType = "http://schemas.microsoft.com/ws/2008/06/identity/claims/role";

    public const string ProfileDefinition =
        "<Profile name=\"TestProfile\"><Resource name=\"Resource1\"></Resource></Profile>";

    private const string UnreachableDatabase =
        "host=127.0.0.1;port=1;database=unreachable;username=none;timeout=1";

    private readonly WebApplicationFactory<Program> _factory;
    private readonly ConcurrentQueue<string> _schemesAuthenticating = new();
    private HttpClient? _client;
    private CountingConfigurationManager? _manager;
    private int _probeHits;

    /// <param name="scheme">The scheme whose configuration manager and backchannel are observed.</param>
    /// <param name="dmsJwtBearerIssuer">
    /// When given, replaces the <c>DmsJwtBearer</c> scheme's <c>ValidIssuer</c>, as <c>AddJwtAuthentication</c> sets it
    /// from a <c>JwtSettings.Issuer</c> that differs from <c>IdentitySettings:Authority</c>.
    /// </param>
    public BearerPipelineHost(
        string scheme = JwtBearerDefaults.AuthenticationScheme,
        string? dmsJwtBearerIssuer = null
    )
    {
        Scheme = scheme;
        Clock = new SkewableTimeProvider(Time);
        A.CallTo(() => Profiles.GetProfile(A<int>._))
            .ReturnsLazily(
                (int id) =>
                    new ProfileGetResult.Success(
                        new ProfileResponse
                        {
                            Id = id,
                            Name = "TestProfile",
                            Definition = ProfileDefinition,
                        }
                    )
            );

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("DatabaseSettings:DatabaseConnection", UnreachableDatabase);
            builder.UseSetting("IdentitySettings:RoleClaimType", RoleClaimType);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(Clock);
                services.RemoveAll<IOpenIddictTokenRepository>();
                services.AddSingleton(Store.Repository);
                services.RemoveAll<IProfileRepository>();
                services.AddSingleton(Profiles);

                services.RemoveAll<ISigningKeySnapshotProvider>();
                services.AddSingleton(serviceProvider => new SigningKeySnapshotProvider(
                    serviceProvider.GetRequiredService<ISigningKeySource>(),
                    serviceProvider.GetRequiredService<IOptions<OpenIddictIdentityOptions>>(),
                    Clock,
                    serviceProvider.GetRequiredService<ILogger<SigningKeySnapshotProvider>>()
                ));
                services.AddSingleton<ISigningKeySnapshotProvider>(
                    serviceProvider => new CountingSnapshotProvider(
                        serviceProvider.GetRequiredService<SigningKeySnapshotProvider>()
                    )
                );

                services.Configure<JwtBearerOptions>(scheme, options =>
                    options.BackchannelHttpHandler = Backchannel
                );
                if (dmsJwtBearerIssuer is not null)
                {
                    services.Configure<JwtBearerOptions>(JwtAuthenticationExtensions.JwtSchemeName, options =>
                        options.TokenValidationParameters.ValidIssuer = dmsJwtBearerIssuer
                    );
                }

                services.PostConfigure<JwtBearerOptions>(scheme, options =>
                {
                    _manager = new CountingConfigurationManager(options.ConfigurationManager!);
                    options.ConfigurationManager = _manager;
                });

                foreach (
                    string recorded in new[]
                    {
                        JwtBearerDefaults.AuthenticationScheme,
                        JwtAuthenticationExtensions.JwtSchemeName,
                    }
                )
                {
                    services.PostConfigure<JwtBearerOptions>(recorded, options =>
                    {
                        Func<MessageReceivedContext, Task> messageReceived = options.Events.OnMessageReceived;
                        options.Events.OnMessageReceived = context =>
                        {
                            _schemesAuthenticating.Enqueue(context.Scheme.Name);
                            return messageReceived(context);
                        };

                        Func<TokenValidatedContext, Task> tokenValidated = options.Events.OnTokenValidated;
                        options.Events.OnTokenValidated = async context =>
                        {
                            await tokenValidated(context);
                            if (context.Result is null && context.Principal is not null)
                            {
                                LastValidatedClaims =
                                [
                                    .. context.Principal.Claims.Select(claim => new Claim(
                                        claim.Type,
                                        claim.Value,
                                        claim.ValueType,
                                        claim.Issuer,
                                        claim.OriginalIssuer
                                    )),
                                ];
                            }
                        };
                    });
                }

                services.AddSingleton<ILogger<JwtBearerHandler>>(HandlerLogger);
                services.AddSingleton<ILogger<JwksEndpointModule>>(JwksLogger);
                services.AddTransient<IStartupFilter>(_ => new DmsJwtBearerProbeStartupFilter(() =>
                    Interlocked.Increment(ref _probeHits)
                ));
            });
        });
    }

    /// <summary>The scheme whose configuration manager and backchannel are observed.</summary>
    public string Scheme { get; }

    /// <summary>
    /// Starts at the same instant in every fixture; advancing it moves both of <see cref="Clock"/>'s clocks. Only the
    /// provider and the refresh service read the time.
    /// </summary>
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 9, 30, 12, 0, 0, TimeSpan.Zero));

    /// <summary>The registered clock: <see cref="Time"/>, with a wall clock that a fixture can step on its own.</summary>
    public SkewableTimeProvider Clock { get; }

    public PipelineTokenStore Store { get; } = new();

    public IProfileRepository Profiles { get; } = A.Fake<IProfileRepository>();

    public RecordingBackchannelHandler Backchannel { get; } = new();

    /// <summary>What the <c>DmsJwtBearer</c> scheme's own challenge and authentication-failed events logged.</summary>
    public RecordingLogger<JwtBearerHandler> HandlerLogger { get; } = new();

    /// <summary>What the JWKS endpoint logged.</summary>
    public RecordingLogger<JwksEndpointModule> JwksLogger { get; } = new();

    /// <summary>The scheme behind each message-received event, in order.</summary>
    public IReadOnlyCollection<string> SchemesAuthenticating => [.. _schemesAuthenticating];

    /// <summary>
    /// A detached copy of the claims of the principal the most recent request's successful token validation produced,
    /// taken after the scheme's own token-validated checks passed. Cleared as each request is sent, so it is empty
    /// after a request whose token did not validate.
    /// </summary>
    public IReadOnlyList<Claim> LastValidatedClaims { get; private set; } = [];

    /// <summary>How many requests reached the <c>DmsJwtBearer</c> probe endpoint.</summary>
    public int ProbeHits => Volatile.Read(ref _probeHits);

    /// <summary>The scheme's configuration manager, once the scheme's options exist.</summary>
    public CountingConfigurationManager Manager =>
        _manager
        ?? throw new InvalidOperationException($"The {Scheme} scheme's options have not been built.");

    public CountingSnapshotProvider Provider =>
        (CountingSnapshotProvider)_factory.Services.GetRequiredService<ISigningKeySnapshotProvider>();

    public IServiceProvider Services => _factory.Services;

    private HttpClient Client =>
        _client ?? throw new InvalidOperationException("Start the host before sending requests.");

    /// <summary>Starts the host, and with it the refresh service's startup load, and waits for that load's key read.</summary>
    public async Task StartAsync()
    {
        _client = _factory.CreateClient();
        await Store.FirstKeyRead.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>Waits for the startup load to publish, so later fake-time moves cannot time it out.</summary>
    public async Task StartWarmAsync()
    {
        await StartAsync();
        Task published = Provider.AttemptStateChanged;
        if (Provider.Status.LastOutcome is null)
        {
            await published.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Provider.Current.Should().NotBeNull("the startup load must publish a snapshot");
    }

    public async Task AdvanceToFirstRefreshAsync()
    {
        TimeSpan due = await Clock.FirstRefreshScheduled.WaitAsync(TimeSpan.FromSeconds(10));
        Task refreshed = Provider.AttemptStateChanged;
        TimeSpan beforeRefresh = due - TimeSpan.FromTicks(1);
        Time.Advance(beforeRefresh);
        Store.KeyReads.Should().Be(1, "only the startup load should have run before the refresh deadline");
        // Cross the timer with the old snapshot already overdue, even at the earliest jitter.
        Time.Advance(TimeSpan.FromSeconds(331) - beforeRefresh);
        await refreshed.WaitAsync(TimeSpan.FromSeconds(10));
    }

    public async Task<(int CompletedBeforeLoad, HttpResponseMessage[] Responses)> SendDuringStartupAsync(
        int count,
        Func<Task<HttpResponseMessage>> send
    )
    {
        TaskCompletionSource gate = Store.GateKeyReads();
        Task<HttpResponseMessage>[] requests;
        int completed;
        try
        {
            await StartAsync();
            Task waiting = Provider.ExpectWaiters(count);
            requests = [.. Enumerable.Range(0, count).Select(_ => send())];
            await waiting.WaitAsync(TimeSpan.FromSeconds(10));
            completed = requests.Count(request => request.IsCompleted);
        }
        finally
        {
            gate.TrySetResult();
        }

        return (completed, await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(30)));
    }

    public Task<HttpResponseMessage> GetProfileAsync(string? token) =>
        SendAsync(token is null ? null : new AuthenticationHeaderValue("Bearer", token));

    /// <summary>Requests the probe endpoint, which only the <c>DmsJwtBearer</c> scheme authenticates.</summary>
    public Task<HttpResponseMessage> GetDmsJwtBearerProbeAsync(string token) =>
        SendAsync(new AuthenticationHeaderValue("Bearer", token), DmsJwtBearerProbePath);

    /// <summary>Requests the JWKS document, anonymously as its consumers do.</summary>
    public Task<HttpResponseMessage> GetJwksAsync() => SendAsync(null, "/.well-known/jwks.json");

    public Task<HttpResponseMessage> SendAsync(
        AuthenticationHeaderValue? authorization,
        string path = "/v3/profiles/7",
        HttpMethod? method = null
    )
    {
        HttpRequestMessage request = new(method ?? HttpMethod.Get, path);
        request.Headers.Authorization = authorization;
        LastValidatedClaims = [];
        return Client.SendAsync(request);
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory.Dispose();
    }
}
