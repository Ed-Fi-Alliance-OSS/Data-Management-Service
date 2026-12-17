// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Concurrent;
using EdFi.DataManagementService.Core.External.Security;
using EdFi.DataManagementService.Core.Profile;
using EdFi.DataManagementService.Core.Security;
using EdFi.DataManagementService.Core.Security.Model;
using Serilog.Core;
using Serilog.Events;

namespace ProfileSpike.Runner;

/// <summary>
/// Serves the corpus profiles as the Configuration Service would. Nothing is assigned to the
/// application, so an unprofiled request reads and writes the whole document and a profiled request
/// selects its profile explicitly through the media type.
/// </summary>
public sealed class CorpusProfileCmsProvider(CorpusFiles corpus) : IProfileCmsProvider
{
    private readonly Lazy<IReadOnlyList<CmsProfileResponse>> _catalog = new(() =>
        [
            .. corpus
                .Profiles()
                .Select((profile, index) => new CmsProfileResponse(index + 1, profile.Name, profile.Xml)),
        ]
    );

    public Task<ApplicationProfileInfo?> GetApplicationProfileInfoAsync(
        long applicationId,
        string? tenantId
    ) => Task.FromResult<ApplicationProfileInfo?>(null);

    public Task<CmsProfileResponse?> GetProfileAsync(long profileId, string? tenantId) =>
        Task.FromResult(_catalog.Value.FirstOrDefault(profile => profile.Id == profileId));

    public Task<IReadOnlyList<CmsProfileResponse>> GetProfilesAsync(string? tenantId) =>
        Task.FromResult(_catalog.Value);
}

/// <summary>
/// Grants create, read, update and delete on every core resource of the corpus without further
/// authorization. The claim set name is the one the harness's JWT double issues. The core project
/// name and endpoint name lowercase alike, so the claim URI is the same whichever of the two a
/// revision composes it from.
/// </summary>
public sealed class CorpusClaimSetProvider(CorpusFiles corpus) : IClaimSetProvider
{
    public const string ClaimSetName = "SIS-Vendor";

    public Task<IList<ClaimSet>> GetAllClaimSets(
        string? tenant = null,
        CancellationToken cancellationToken = default
    )
    {
        List<ResourceClaim> claims =
        [
            .. corpus.CoreResources.SelectMany(resource =>
                new[] { "Create", "Read", "Update", "Delete" }.Select(action => new ResourceClaim(
                    $"{Conventions.EdFiOdsResourceClaimBaseUri}/ed-fi/{resource.ToLowerInvariant()}",
                    action,
                    [
                        new AuthorizationStrategy(
                            AuthorizationStrategyNameConstants.NoFurtherAuthorizationRequired
                        ),
                    ]
                ))
            ),
        ];
        return Task.FromResult<IList<ClaimSet>>([new ClaimSet(ClaimSetName, claims)]);
    }
}

/// <summary>
/// Collects every log event the host writes with an exception, or at Error or above, so that a case
/// records the internal failure behind its response, whatever status the response carries.
/// </summary>
public sealed class ExceptionCapture : ILogEventSink
{
    private readonly ConcurrentQueue<LogEvent> _events = new();

    public void Emit(LogEvent logEvent)
    {
        if (logEvent.Exception is not null || logEvent.Level >= LogEventLevel.Error)
        {
            _events.Enqueue(logEvent);
        }
    }

    public IReadOnlyList<LogEvent> Drain()
    {
        List<LogEvent> drained = [];
        while (_events.TryDequeue(out LogEvent? logEvent))
        {
            drained.Add(logEvent);
        }
        return drained;
    }
}
