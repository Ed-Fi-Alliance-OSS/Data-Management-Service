// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Core.DocumentCache;
using Microsoft.Extensions.Time.Testing;

namespace EdFi.DataManagementService.DocumentCacheAdmin.Tests.Unit;

internal sealed class TimeoutAwareMutatingCommandDispatcher(DocumentCacheAdministrativeCommandResult result)
    : IDocumentCacheAdminMutatingCommandDispatcher
{
    public FakeTimeProvider Clock { get; } = new();
    public bool CancelledBeforeExpiry { get; private set; }
    public bool CancelledAtExpiry { get; private set; }

    public Task<DocumentCacheAdministrativeCommandResult> ExecuteAsync(
        DocumentCacheAdminMutatingCommandRequest commandRequest,
        CancellationToken cancellationToken = default
    )
    {
        TaskCompletionSource<DocumentCacheAdministrativeCommandResult> completion = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var registration = cancellationToken.Register(() => completion.SetResult(result));
        Clock.Advance(TimeSpan.FromMilliseconds(1) - TimeSpan.FromTicks(1));
        CancelledBeforeExpiry = completion.Task.IsCompleted;
        Clock.Advance(TimeSpan.FromTicks(1));
        CancelledAtExpiry = completion.Task.IsCompleted;
        return CancelledAtExpiry
            ? completion.Task
            : throw new AssertionException("The command token was not cancelled at the 1 ms deadline.");
    }
}
