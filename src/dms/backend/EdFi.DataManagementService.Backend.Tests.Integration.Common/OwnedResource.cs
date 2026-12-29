// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace EdFi.DataManagementService.Backend.Tests.Integration.Common;

/// <summary>
/// Hands over databases and backups so that a failure on the way leaves none behind and hides no error.
/// </summary>
public static class OwnedResource
{
    /// <summary>
    /// Makes a resource from another one and releases that one, whatever happens. The new resource is
    /// released too when it cannot be returned because releasing the old one failed.
    /// </summary>
    public static async Task<TResult> ReplaceAsync<TResult>(
        IAsyncDisposable source,
        Func<Task<TResult>> createAsync
    )
        where TResult : IAsyncDisposable
    {
        TResult result;
        try
        {
            result = await createAsync();
        }
        catch (Exception failure)
        {
            await ReleaseAfterAsync(failure, source);
            throw;
        }

        try
        {
            await source.DisposeAsync();
            return result;
        }
        catch (Exception failure)
        {
            await ReleaseAfterAsync(failure, result);
            throw;
        }
    }

    /// <summary>
    /// Releases a resource because of a failure, which the caller rethrows. Throws only when the release
    /// fails as well, and then reports both.
    /// </summary>
    public static async Task ReleaseAfterAsync(Exception failure, IAsyncDisposable resource)
    {
        try
        {
            await resource.DisposeAsync();
        }
        catch (Exception releaseFailure)
        {
            throw new AggregateException(
                "An operation failed, and so did releasing what it had acquired, which may be left behind.",
                failure,
                releaseFailure
            );
        }
    }
}
