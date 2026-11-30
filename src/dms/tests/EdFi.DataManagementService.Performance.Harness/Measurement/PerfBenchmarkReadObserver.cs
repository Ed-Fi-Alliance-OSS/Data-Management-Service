// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Fixtures;
using EdFi.DataManagementService.Performance.Harness.Results;

namespace EdFi.DataManagementService.Performance.Harness.Measurement;

/// <summary>
/// Hooks <see cref="PerfScenarioExecutor" /> calls around every paging request, all outside
/// the timed window. <c>iteration</c> is the absolute iteration (warmups first).
/// </summary>
public interface IPerfReadObserver
{
    /// <summary>
    /// Before dispatch.
    /// </summary>
    void OnAttempt(PerfExecutedCell cell, int iteration, bool isWarmup);

    /// <summary>
    /// First after the response; throws to fail the request.
    /// </summary>
    Task VerifyAsync(PerfExecutedCell cell, int iteration, HttpStatusCode status, string body);

    /// <summary>
    /// Last after the response, only once every check passed.
    /// </summary>
    void OnCompleted(PerfExecutedCell cell, int iteration, bool isWarmup);
}

/// <summary>
/// The benchmark side's read observer. It keeps attempted and completed counts per cell,
/// warmup and measured apart, so they survive any exception; it checks that every page
/// holds exactly the expected students in order and that every item contains its student's
/// whole fixture document; and it records each cell's measured window.
/// </summary>
public sealed class PerfBenchmarkReadObserver : IPerfReadObserver
{
    private readonly int _warmupIterations;
    private readonly int _measuredIterations;
    private readonly Func<PerfWindowStamp> _clock;
    private readonly List<CellState> _cells;

    public PerfBenchmarkReadObserver(
        long deepOffset,
        int warmupIterations,
        int measuredIterations,
        Func<PerfWindowStamp>? clock = null
    )
    {
        _warmupIterations = warmupIterations;
        _measuredIterations = measuredIterations;
        _clock = clock ?? PerfWindowStamp.Now;
        _cells =
        [
            .. PerfScenarioExecutor.CellsInExecutionOrder(deepOffset).Select(cell => new CellState(cell)),
        ];
    }

    public bool AllReadsCompleted =>
        _cells.TrueForAll(state =>
            state.WarmupCompleted == _warmupIterations && state.MeasuredCompleted == _measuredIterations
        );

    /// <summary>
    /// Every planned cell in execution order, including cells never attempted.
    /// </summary>
    public IReadOnlyList<PerfReadCellCounts> Counts =>
        [
            .. _cells.Select(state => new PerfReadCellCounts(
                CellIdOf(state.Cell),
                state.WarmupAttempted,
                state.WarmupCompleted,
                state.WarmupAttempted - state.WarmupCompleted,
                state.MeasuredAttempted,
                state.MeasuredCompleted,
                state.MeasuredAttempted - state.MeasuredCompleted,
                state.MeasuredWindow
            )),
        ];

    public void OnAttempt(PerfExecutedCell cell, int iteration, bool isWarmup)
    {
        CellState state = StateOf(cell);
        if (isWarmup)
        {
            state.WarmupAttempted++;
            return;
        }

        state.MeasuredAttempted++;
        if (iteration == _warmupIterations)
        {
            state.WindowStart = _clock();
        }
    }

    public Task VerifyAsync(PerfExecutedCell cell, int iteration, HttpStatusCode status, string body)
    {
        VerifyPage(cell, iteration, status, body);
        return Task.CompletedTask;
    }

    public void OnCompleted(PerfExecutedCell cell, int iteration, bool isWarmup)
    {
        CellState state = StateOf(cell);
        if (isWarmup)
        {
            state.WarmupCompleted++;
            return;
        }

        state.MeasuredCompleted++;
        if (iteration == _warmupIterations + _measuredIterations - 1)
        {
            state.MeasuredWindow = PerfMeasuredWindow.Between(
                state.WindowStart ?? throw new PerfObservationException("The measured window never opened."),
                _clock()
            );
        }
    }

    /// <summary>
    /// Item <c>i</c> must be the student at ordinal <c>offset + i + 1</c>, by document id
    /// and by studentUniqueId, and must contain that student's fixture document: every
    /// member at every depth with the fixture's value, arrays element by element in order.
    /// Members the server adds (<c>id</c>, <c>_etag</c>, <c>_lastModifiedDate</c>) are
    /// allowed. A page of the right size holding the wrong students, or any item missing or
    /// changing a fixture value, fails.
    /// </summary>
    public static void VerifyPage(PerfExecutedCell cell, int iteration, HttpStatusCode status, string body)
    {
        string at = $"{CellIdOf(cell)} iteration {iteration}";
        if (status != HttpStatusCode.OK)
        {
            throw new PerfObservationException($"{at}: HTTP {(int)status}.");
        }

        JsonArray items;
        try
        {
            items =
                JsonNode.Parse(body) as JsonArray
                ?? throw new PerfObservationException($"{at}: the response body is not a JSON array.");
        }
        catch (JsonException exception)
        {
            throw new PerfObservationException($"{at}: the response body is not JSON: {exception.Message}");
        }

        if (items.Count != cell.PageSize)
        {
            throw new PerfObservationException($"{at}: {items.Count} items; expected {cell.PageSize}.");
        }

        for (int index = 0; index < items.Count; index++)
        {
            long ordinal = cell.Offset + index + 1;
            JsonNode? item = items[index];
            bool idMatches =
                Guid.TryParse(Text(item?["id"]), out Guid id)
                && id == PerfFixtureDefinition.DocumentUuidFor(ordinal);
            if (
                !idMatches
                || Text(item?["studentUniqueId"]) != PerfFixtureDefinition.StudentUniqueIdFor(ordinal)
            )
            {
                throw new PerfObservationException(
                    $"{at}: item {index} must be student {PerfFixtureDefinition.StudentUniqueIdFor(ordinal)} "
                        + $"({PerfFixtureDefinition.DocumentUuidFor(ordinal)}); got "
                        + $"{Text(item?["studentUniqueId"])} ({Text(item?["id"])})."
                );
            }

            string? mismatch = FirstMismatch(PerfWriteScenarioExecutor.FixtureDocument(ordinal), item, "");
            if (mismatch is not null)
            {
                throw new PerfObservationException(
                    $"{at}: item {index} {mismatch} is missing, unexpected or differs from the student's fixture document."
                );
            }
        }
    }

    /// <summary>
    /// The members DMS adds to every document it serves, and the only ones a served document
    /// may hold beyond its expected document, at the root only.
    /// </summary>
    public static readonly IReadOnlySet<string> ServerMembers = new HashSet<string>(StringComparer.Ordinal)
    {
        "id",
        "_etag",
        "_lastModifiedDate",
    };

    /// <summary>
    /// The path of the first place where <paramref name="actual" /> differs from
    /// <paramref name="expected" />, or null when they are equal: every member at every depth,
    /// no member the expected document lacks except <see cref="ServerMembers" /> at the root,
    /// arrays equal in length and order, leaves by value. The read check applies it to every
    /// page item and the write check to every written document.
    /// </summary>
    public static string? FirstMismatch(JsonNode? expected, JsonNode? actual, string path)
    {
        switch (expected)
        {
            case JsonObject expectedObject:
                if (actual is not JsonObject actualObject)
                {
                    return path;
                }

                foreach ((string name, JsonNode? expectedValue) in expectedObject)
                {
                    string member = path.Length == 0 ? name : $"{path}.{name}";
                    if (!actualObject.TryGetPropertyValue(name, out JsonNode? actualValue))
                    {
                        return member;
                    }

                    if (FirstMismatch(expectedValue, actualValue, member) is string mismatch)
                    {
                        return mismatch;
                    }
                }

                foreach ((string name, JsonNode? _) in actualObject)
                {
                    bool serverMember = path.Length == 0 && ServerMembers.Contains(name);
                    if (!expectedObject.ContainsKey(name) && !serverMember)
                    {
                        return path.Length == 0 ? name : $"{path}.{name}";
                    }
                }

                return null;

            case JsonArray expectedArray:
                if (actual is not JsonArray actualArray || actualArray.Count != expectedArray.Count)
                {
                    return path;
                }

                for (int position = 0; position < expectedArray.Count; position++)
                {
                    if (
                        FirstMismatch(expectedArray[position], actualArray[position], $"{path}[{position}]")
                        is string mismatch
                    )
                    {
                        return mismatch;
                    }
                }

                return null;

            default:
                return JsonNode.DeepEquals(expected, actual) ? null : path;
        }
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private static string CellIdOf(PerfExecutedCell cell) =>
        PerfBenchmarkScenarios.ReadCellId(cell.ScenarioId, cell.PageSize);

    private CellState StateOf(PerfExecutedCell cell) =>
        _cells.SingleOrDefault(state => state.Cell == cell)
        ?? throw new PerfObservationException(
            $"{CellIdOf(cell)} at offset {cell.Offset} is not a planned cell."
        );

    private sealed class CellState(PerfExecutedCell cell)
    {
        public PerfExecutedCell Cell { get; } = cell;

        public int WarmupAttempted { get; set; }

        public int WarmupCompleted { get; set; }

        public int MeasuredAttempted { get; set; }

        public int MeasuredCompleted { get; set; }

        public PerfWindowStamp? WindowStart { get; set; }

        public PerfMeasuredWindow? MeasuredWindow { get; set; }
    }
}
