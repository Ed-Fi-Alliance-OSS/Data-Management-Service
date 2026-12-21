// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Core.Security;
using EdFi.DataManagementService.Core.Security.Model;

namespace EdFi.DataManagementService.Core.Tests.Unit.Security;

/// <summary>Holds the first fetch while allowing a reload to complete independently.</summary>
internal sealed class GatedClaimSetProvider(IList<ClaimSet> claims, IList<ClaimSet>? reloadClaims = null)
    : IConfigurationServiceClaimSetProvider
{
    private readonly TaskCompletionSource<CancellationToken> _entered = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly TaskCompletionSource<IList<ClaimSet>> _release = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public Task<CancellationToken> Entered => _entered.Task;

    public void Release() => _release.TrySetResult(claims);

    public Task<IList<ClaimSet>> GetAllClaimSets(
        string? tenant = null,
        CancellationToken cancellationToken = default
    )
    {
        if (Interlocked.Increment(ref _calls) == 1)
        {
            Task<IList<ClaimSet>> pending = _release.Task.WaitAsync(cancellationToken);
            _entered.SetResult(cancellationToken);
            return pending;
        }

        return Task.FromResult(reloadClaims ?? claims);
    }
}
