// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Core.Utilities;
using Microsoft.Extensions.Logging;

namespace EdFi.DataManagementService.Core.Profile;

/// <summary>
/// Supplies the collection item keys that profile validation checks ExcludeOnly rules against, and
/// that a loaded profile adds to its IncludeOnly collection rules.
/// </summary>
internal interface IProfileCollectionItemKeyProvider
{
    /// <summary>
    /// Gets the collection item keys of the deployment's current compiled relational model.
    /// </summary>
    /// <exception cref="ProfileDataUnavailableException">
    /// The compiled model cannot be had now; a later call may succeed.
    /// </exception>
    Task<ProfileCollectionItemKeys> GetAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Reads collection item keys from the mapping set the relational backend compiles for the
/// deployment's effective schema, through the same provider and selection key that request
/// handling uses, so it needs no database request. A failure is logged here, where its cause is
/// known: callers that catch <see cref="ProfileDataUnavailableException"/> do not log it again.
/// </summary>
internal sealed class ProfileCollectionItemKeyProvider(
    IMappingSetProvider mappingSetProvider,
    IEnumerable<IRuntimeMappingSetCompiler> runtimeCompilers,
    ILogger<ProfileCollectionItemKeyProvider> logger
) : IProfileCollectionItemKeyProvider
{
    // One compiler is registered per deployment, for the configured backend.
    private readonly IRuntimeMappingSetCompiler? _runtimeCompiler = runtimeCompilers.FirstOrDefault();

    public async Task<ProfileCollectionItemKeys> GetAsync(CancellationToken cancellationToken)
    {
        if (_runtimeCompiler is null)
        {
            logger.LogError(
                "Profile collection keys are unavailable: no relational backend compiler is registered."
            );
            throw new ProfileDataUnavailableException(
                "Profile collection keys are unavailable: no relational backend compiler is registered."
            );
        }

        MappingSetKey? resolvedKey = null;
        try
        {
            MappingSetKey key = _runtimeCompiler.GetCurrentKey();
            resolvedKey = key;
            MappingSet mappingSet = await mappingSetProvider.GetOrCreateAsync(key, cancellationToken);
            return ProfileCollectionItemKeys.FromModel(mappingSet.Model);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is MappingSetUnavailableException or InvalidOperationException)
        {
            // The mapping set is missing or the schema state it derives from is not ready.
            logger.LogError(
                ex,
                "Profile collection keys are unavailable: the relational mapping set cannot be resolved. "
                    + "EffectiveSchemaHash {EffectiveSchemaHash}, Dialect {Dialect}, "
                    + "RelationalMappingVersion {RelationalMappingVersion}",
                LoggingSanitizer.SanitizeInternalValueForLogging(
                    resolvedKey?.EffectiveSchemaHash ?? "unresolved"
                ),
                _runtimeCompiler.Dialect,
                LoggingSanitizer.SanitizeInternalValueForLogging(
                    resolvedKey?.RelationalMappingVersion ?? "unresolved"
                )
            );
            throw new ProfileDataUnavailableException(
                "Profile collection keys are unavailable: the relational mapping set cannot be resolved.",
                ex
            );
        }
    }
}
