// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Reflection;
using EdFi.DataManagementService.Performance.Harness.Measurement;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

/// <summary>
/// The code that measures.
/// </summary>
/// <param name="Commit">The commit the worktree is at.</param>
/// <param name="BuiltFrom">The commit the running harness was built at.</param>
/// <param name="DirtyPaths">What the worktree has that is not committed.</param>
internal sealed record PerfCodeIdentity(string Commit, string BuiltFrom, IReadOnlyList<string> DirtyPaths)
{
    public static PerfCodeIdentity Read() =>
        new(
            GitIdentity.HeadCommit(AppContext.BaseDirectory),
            CommitOf(
                typeof(PerfCodeIdentity)
                    .Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                    ?.InformationalVersion
            ),
            GitIdentity.DirtyPaths(AppContext.BaseDirectory)
        );

    /// <summary>
    /// The build appends the commit to the version: <c>8.0.0+&lt;commit&gt;</c>.
    /// </summary>
    internal static string CommitOf(string? informationalVersion) =>
        informationalVersion?.Split('+') is [_, { Length: 40 } commit]
            ? commit
            : throw new PerfObservationException(
                $"The harness version '{informationalVersion}' does not name a commit."
            );

    /// <summary>
    /// Refuses code that its commit does not describe. A build made with changes that were discarded since
    /// is not noticed.
    /// </summary>
    public void RequireCommitted()
    {
        if (DirtyPaths.Count > 0)
        {
            throw new PerfObservationException(
                $"The worktree has uncommitted changes: {string.Join(", ", DirtyPaths)}."
            );
        }

        if (BuiltFrom != Commit)
        {
            throw new PerfObservationException(
                $"The harness was built at {BuiltFrom}, but the worktree is at {Commit}. Build it again."
            );
        }
    }
}
