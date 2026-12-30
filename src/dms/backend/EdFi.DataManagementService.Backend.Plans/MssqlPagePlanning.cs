// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using System.Numerics;

namespace EdFi.DataManagementService.Backend.Plans;

/// <summary>
/// How SQL Server is told to plan the statements of a page read.
/// </summary>
public static class MssqlPagePlanning
{
    /// <summary>
    /// From this offset on, a page is planned for its own depth.
    /// </summary>
    private const long DeepOffset = 16384;

    /// <summary>
    /// The offset to plan a page for: zero for the first pages, and for a deep page the power of two at or
    /// below its offset.
    /// </summary>
    /// <remarks>
    /// The cheapest plan depends on how many authorized rows come before the page. The first pages check
    /// row after row and stop early; far into the collection, checking all rows at once is several times
    /// cheaper. SQL Server keeps one plan per statement text and plans it for the first offset it sees, so
    /// one early deep page would slow down every first page after it. Planning for a given offset avoids
    /// that, and rounding it keeps the number of plans small.
    /// </remarks>
    public static long PlanOffsetFor(long offset) =>
        offset < DeepOffset ? 0 : 1L << BitOperations.Log2((ulong)offset);

    /// <summary>
    /// Whether the page is planned to check all candidate rows at once instead of stopping early.
    /// </summary>
    internal static bool ReadsAllCandidates(PageCandidateMode mode) =>
        mode is PageCandidateMode.UnpagedCandidates or PageCandidateMode.Traditional { PlannedOffset: > 0 };

    /// <summary>
    /// The clause for the statement that selects a page, or null when it takes none.
    /// </summary>
    internal static string? PageOptionSql(PageCandidateMode mode)
    {
        if (mode is not PageCandidateMode.Traditional traditional)
        {
            return null;
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"OPTION (OPTIMIZE FOR (@{traditional.OffsetParameterName} = {traditional.PlannedOffset}))"
        );
    }
}
