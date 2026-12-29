// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;
using EdFi.DataManagementService.Backend;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.Harness.Results;
using EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;
using Microsoft.Data.SqlClient;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Results;

/// <param name="Name">The parameter's name in the statement.</param>
/// <param name="ValueType">The .NET type of the value.</param>
/// <param name="SqlDbType">
/// The type SqlClient sends. Null on PostgreSQL, where the statement declares none and Npgsql infers it from
/// <paramref name="ValueType"/> while sending.
/// </param>
/// <param name="Size">The size SqlClient sends, zero where the type has none. Null on PostgreSQL.</param>
/// <param name="Value">The value it sends.</param>
internal sealed record PerfShapeArtifactParameter(
    string Name,
    string? ValueType,
    string? SqlDbType,
    int? Size,
    object? Value
);

/// <summary>
/// What a file holds the evidence of. It is the first line and must match what a reader expects exactly.
/// </summary>
/// <param name="Format">Tells the file from any other.</param>
/// <param name="Version">The layout of its lines.</param>
/// <param name="RunId">The run it belongs to, whose manifest holds the environment and the setup.</param>
/// <param name="Configuration">The provider and compatibility level.</param>
/// <param name="ShapeId">The matrix shape.</param>
/// <param name="Sql">The timed statement, without any instrumentation.</param>
/// <param name="Parameters">Its parameters as production binds them.</param>
internal sealed record PerfShapeArtifactHeader(
    string Format,
    int Version,
    string RunId,
    PerfReadConfiguration Configuration,
    string ShapeId,
    string Sql,
    IReadOnlyList<PerfShapeArtifactParameter> Parameters
);

/// <summary>
/// The raw evidence of one shape in one configuration, as one gzip file of JSON lines: the header, every
/// measured sample as it was captured, those of a noisy attempt included, and the result.
/// </summary>
internal static class PerfShapeArtifact
{
    private const string Format = "tracked-change-index-shape";
    private const int Version = 1;

    private static readonly XNamespace _showplan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    // Raw plans are full of quotes, which the default encoder would write as six characters each.
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    /// <summary>
    /// The same rules for a file that people read.
    /// </summary>
    public static readonly JsonSerializerOptions IndentedJson = new(Json)
    {
        WriteIndented = true,
        NewLine = "\n",
    };

    public static readonly UTF8Encoding Utf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true
    );

    public static PerfShapeArtifact<
        PerfTrackedChangeReadEvidence,
        PerfReadObservation,
        PerfReadShapeDecision
    > ForRead(string runId, PerfReadConfiguration configuration, PerfTrackedChangeStatementInput input) =>
        new(
            Header(runId, configuration, input.ShapeId, input.Command),
            evidence =>
            {
                RequireRaw(
                    configuration,
                    input.ShapeId,
                    evidence.Reads,
                    evidence.ActualPlan,
                    evidence.StatisticsText
                );
                evidence.RequirePlan(configuration.Provider, input);
                return PerfReadShapeDecision.Observe(configuration, input.ShapeId, evidence);
            },
            comparison => PerfReadShapeDecision.Decide(configuration, input.ShapeId, comparison),
            decision => new
            {
                decision.Configuration,
                decision.ShapeId,
                Attempts = Attempts(decision.Comparison, observation => observation.Reads),
                decision.ElapsedRatio,
                decision.ReadsRatio,
                decision.ResultValue,
                decision.ShowsBenefit,
                decision.SeekedIndexes,
                decision.Failures,
                BaselinePerRowAntiJoins = PerRowAntiJoins(decision, PerfVariant.Baseline),
                CandidatePerRowAntiJoins = PerRowAntiJoins(decision, PerfVariant.Candidate),
                PerfPairedProtocol.NoiseCeiling,
                PerfReadShapeDecision.ElapsedCeiling,
                PerfReadShapeDecision.BenefitCeiling,
            }
        );

    public static PerfShapeArtifact<
        PerfTrackedChangeWriteSample,
        PerfWriteObservation,
        PerfWriteShapeDecision
    > ForWrite(string runId, PerfReadConfiguration configuration, PerfTrackedChangeWriteInput input) =>
        new(
            Header(runId, configuration, input.Shape.Id, new RelationalCommand(input.InsertSql)),
            sample =>
            {
                PerfTrackedChangeWriteEvidence evidence = sample.Evidence;
                if (evidence.Sql != input.InsertSql)
                {
                    throw new PerfObservationException(
                        $"A sample of '{input.Shape.Id}' ran another statement."
                    );
                }

                if (!(sample.ResetMs >= 0 && double.IsFinite(sample.ResetMs)))
                {
                    throw new PerfObservationException(
                        $"A sample of '{input.Shape.Id}' was reset in {sample.ResetMs} ms."
                    );
                }

                RequireRaw(
                    configuration,
                    input.Shape.Id,
                    evidence.Reads,
                    evidence.ActualPlan,
                    evidence.StatisticsText
                );
                evidence.RequirePlan(configuration.Provider, input);
                return PerfWriteShapeDecision.Observe(input.Shape, evidence);
            },
            comparison => PerfWriteShapeDecision.Decide(configuration, input.Shape, comparison),
            decision => new
            {
                decision.Configuration,
                ShapeId = decision.Shape.Id,
                Attempts = Attempts(decision.Comparison, observation => observation.Reads),
                decision.ElapsedRatio,
                decision.InsertedRows,
                decision.Status,
                PerfPairedProtocol.NoiseCeiling,
                ElapsedCeiling = PerfWriteShapeDecision.ElapsedCeiling(configuration.Provider),
            }
        );

    /// <summary>
    /// The file of a shape, relative to the directory of its run.
    /// </summary>
    public static string FileOf(PerfReadConfiguration configuration, string shapeId) =>
        $"{configuration.ArtifactName()}/{shapeId}.ndjson.gz";

    internal static PerfShapeArtifactHeader Header(
        string runId,
        PerfReadConfiguration configuration,
        string shapeId,
        RelationalCommand command
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        return new PerfShapeArtifactHeader(
            Format,
            Version,
            runId,
            configuration,
            shapeId,
            command.CommandText,
            ParametersOf(configuration.Provider, command)
        );
    }

    /// <summary>
    /// The parameters of a statement as production binds them.
    /// </summary>
    internal static IReadOnlyList<PerfShapeArtifactParameter> ParametersOf(
        PerfProvider provider,
        RelationalCommand command
    ) => [.. command.Parameters.Select(parameter => Bind(provider, parameter))];

    /// <summary>
    /// What Npgsql says of a parameter's type before it is sent depends on what the process did before, so
    /// it is not asked. Nothing here declares a type to it, and a parameter that did would be refused.
    /// A parameter of SqlClient is set as production's command factory sets it, which itself cannot be used
    /// here because it needs an open transaction.
    /// </summary>
    private static PerfShapeArtifactParameter Bind(PerfProvider provider, RelationalParameter parameter)
    {
        string? valueType = parameter.Value?.GetType().Name;
        if (provider == PerfProvider.Postgresql)
        {
            return parameter.ConfigureParameter is null
                ? new PerfShapeArtifactParameter(parameter.Name, valueType, null, null, parameter.Value)
                : throw new PerfObservationException(
                    $"'{parameter.Name}' is configured for Npgsql in a way its evidence would not show."
                );
        }

        SqlParameter bound = new()
        {
            ParameterName = parameter.Name,
            Value = parameter.Value ?? DBNull.Value,
        };
        parameter.ConfigureParameter?.Invoke(bound);
        return new PerfShapeArtifactParameter(
            parameter.Name,
            valueType,
            bound.SqlDbType.ToString(),
            bound.Size,
            parameter.Value
        );
    }

    /// <summary>
    /// The reads of a sample, counted again in the raw evidence they were taken from. Without this, a sample
    /// that lost its evidence would still give the same result.
    /// </summary>
    private static void RequireRaw(
        PerfReadConfiguration configuration,
        string shapeId,
        long reads,
        string actualPlan,
        string? statisticsText
    )
    {
        long? counted;
        if (configuration.Provider == PerfProvider.Postgresql)
        {
            PerfDatabaseMetrics metrics = PgsqlPlanCapture.ParseMetrics(actualPlan);
            counted = statisticsText is null ? metrics.BuffersHit + metrics.BuffersRead : null;
        }
        else
        {
            bool hasPlan = XDocument.Parse(actualPlan).Descendants(_showplan + "RelOp").Any();
            counted = hasPlan ? MssqlStatisticsParser.Parse(statisticsText ?? "").LogicalReads : null;
        }

        if (counted != reads)
        {
            throw new PerfObservationException(
                $"A sample of '{shapeId}' has {reads} reads, but its raw evidence does not show them."
            );
        }
    }

    private static object[] Attempts<T>(PerfPairedComparison<T> comparison, Func<T, long> reads) =>
        [
            .. comparison.Attempts.Select(attempt => new
            {
                attempt.Observations[0].Execution.Attempt,
                attempt.Noise,
                attempt.IsNoisy,
                ElapsedRatio = attempt.MedianRatio(observation => observation.ElapsedMs),
                ReadsRatio = attempt.MedianRatio(observation => reads(observation.Value)),
                BaselineMedianMs = MedianMs(attempt, PerfVariant.Baseline),
                CandidateMedianMs = MedianMs(attempt, PerfVariant.Candidate),
            }),
        ];

    private static double MedianMs<T>(PerfPairedAttempt<T> attempt, PerfVariant variant) =>
        PerfPairedProtocol.Median(
            attempt
                .Observations.Where(observation => observation.Execution.Variant == variant)
                .Select(observation => observation.ElapsedMs)
        );

    /// <summary>
    /// The samples of a variant that compare row by row, which a decision fails only when it is acquired.
    /// </summary>
    private static int PerRowAntiJoins(PerfReadShapeDecision decision, PerfVariant variant) =>
        decision
            .Comparison.Attempts.SelectMany(attempt => attempt.Observations)
            .Count(observation =>
                observation.Execution.Variant == variant
                && observation.Value.Plan.AntiJoins.Any(join =>
                    join.Form == PerfAntiJoinForm.PerRowJoinFilter
                )
            );
}

/// <summary>
/// Writes and reads the file of one shape. Both refuse a file whose samples do not give its result by the
/// decision that measured it, which includes samples that are missing, repeated or out of order.
/// </summary>
/// <typeparam name="TSample">The raw sample a measurement hands over.</typeparam>
/// <typeparam name="TObservation">What the decision needs of it.</typeparam>
/// <typeparam name="TDecision">The decision.</typeparam>
/// <param name="header">What the file is about.</param>
/// <param name="observe">Interprets a raw sample as the measurement does.</param>
/// <param name="decide">Decides the comparison as the measurement does.</param>
/// <param name="summarize">What the result line says of a decision.</param>
internal sealed class PerfShapeArtifact<TSample, TObservation, TDecision>(
    PerfShapeArtifactHeader header,
    Func<TSample, (double ElapsedMs, TObservation Value)> observe,
    Func<PerfPairedComparison<TObservation>, TDecision> decide,
    Func<TDecision, object> summarize
)
    where TSample : class
{
    /// <summary>
    /// One line, which is a header, a sample with its execution, a result or the reason there is none.
    /// </summary>
    private sealed record Line(
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            PerfShapeArtifactHeader? Header = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            PerfScheduledExecution? Execution = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TSample? Sample = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? Result = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            IReadOnlyList<PerfFailureCause>? Failure = null
    );

    /// <summary>
    /// Where the finished file is.
    /// </summary>
    public string PathIn(string runDirectory) =>
        Path.Combine(runDirectory, PerfShapeArtifact.FileOf(header.Configuration, header.ShapeId));

    /// <summary>
    /// Measures the shape into a file of this attempt's own and publishes that only once it is complete and
    /// was read back. Whatever goes wrong, that file stays under its other name, which ends in
    /// <c>.partial</c>, with the samples there were. A published file is never replaced.
    /// </summary>
    /// <param name="runDirectory">The directory of the run.</param>
    /// <param name="measureAsync">Runs the paired protocol and hands over each measured sample.</param>
    public async Task<TDecision> WriteAsync(
        string runDirectory,
        Func<Func<PerfScheduledExecution, TSample, Task>, Task<TDecision>> measureAsync
    )
    {
        string path = PathIn(runDirectory);
        if (File.Exists(path))
        {
            throw new IOException($"'{path}' is there already.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string partial = $"{path}.{Guid.NewGuid():N}.partial";
        await using (FileStream file = new(partial, FileMode.CreateNew, FileAccess.Write))
        {
            await using (GZipStream gzip = new(file, CompressionLevel.Optimal, leaveOpen: true))
            {
                await WriteLineAsync(gzip, Serialize(new Line(Header: header)));
                try
                {
                    TDecision measured = await measureAsync(
                        (execution, sample) => WriteSampleAsync(gzip, execution, sample)
                    );
                    await WriteLineAsync(gzip, Serialize(new Line(Result: summarize(measured))));
                }
                catch (Exception failure)
                {
                    await WriteFailureAsync(gzip, failure);
                    throw;
                }
            }

            file.Flush(flushToDisk: true);
        }

        TDecision decision = await ReadFileAsync(partial);
        File.Move(partial, path, overwrite: false);
        return decision;
    }

    /// <summary>
    /// Decides the shape again from its published file.
    /// </summary>
    public Task<TDecision> ReadAsync(string runDirectory) => ReadFileAsync(PathIn(runDirectory));

    private async Task<TDecision> ReadFileAsync(string path)
    {
        List<List<PerfPairedObservation<TObservation>>> attempts = [];
        string? result = null;
        try
        {
            await using FileStream file = new(path, FileMode.Open, FileAccess.Read);
            await using GZipStream gzip = new(file, CompressionMode.Decompress);
            using StreamReader reader = new(gzip, PerfShapeArtifact.Utf8);
            string expectedHeader = Serialize(new Line(Header: header));
            if (await reader.ReadLineAsync() != expectedHeader)
            {
                throw Refused(path, "it is not of this run, configuration, shape and statement");
            }

            uint length = LengthOf(expectedHeader);
            while (await reader.ReadLineAsync() is { } text)
            {
                length = unchecked(length + LengthOf(text));
                if (result is not null)
                {
                    throw Refused(path, "it goes on after its result");
                }

                switch (Parse(text))
                {
                    case {
                        Header: null,
                        Execution: { } execution,
                        Sample: { } sample,
                        Result: null,
                        Failure: null
                    }:
                        if (execution.Attempt == attempts.Count + 1)
                        {
                            attempts.Add([]);
                        }

                        if (execution.Attempt != attempts.Count)
                        {
                            throw Refused(path, $"a sample of attempt {execution.Attempt} is out of place");
                        }

                        (double elapsedMs, TObservation value) = observe(sample);
                        attempts[^1].Add(new(execution, elapsedMs, value));
                        break;
                    case { Header: null, Execution: null, Sample: null, Result: not null, Failure: null }:
                        result = text;
                        break;
                    default:
                        throw Refused(path, "it has a line that is neither a sample nor a result");
                }
            }

            // GZipStream checks the checksum only if it is there, and takes a file without it for a whole one.
            // The length after it, modulo 2^32, ends the file.
            byte[] storedLength = new byte[sizeof(uint)];
            file.Seek(-storedLength.Length, SeekOrigin.End);
            await file.ReadExactlyAsync(storedLength);
            if (BinaryPrimitives.ReadUInt32LittleEndian(storedLength) != length)
            {
                throw Refused(path, "its end is missing");
            }
        }
        catch (Exception damage)
            when (damage is InvalidDataException or JsonException or XmlException or DecoderFallbackException)
        {
            throw Refused(path, $"it is damaged: {damage.Message}");
        }

        if (result is null)
        {
            throw Refused(path, "it has no result");
        }

        TDecision decision = decide(
            new([.. attempts.Select(observations => new PerfPairedAttempt<TObservation>(observations))])
        );
        return Serialize(new Line(Result: summarize(decision))) == result
            ? decision
            : throw Refused(path, "its samples do not give its result");
    }

    private static async Task WriteSampleAsync(
        GZipStream gzip,
        PerfScheduledExecution execution,
        TSample sample
    )
    {
        Line line = new(Execution: execution, Sample: sample);
        string text = Serialize(line);
        await WriteLineAsync(gzip, text);
        // JSON has no way to write half of a surrogate pair, and replaces it.
        if (Parse(text) != line)
        {
            throw new PerfObservationException($"The sample of {execution} cannot be stored as it is.");
        }
    }

    private static async Task WriteFailureAsync(GZipStream gzip, Exception failure)
    {
        try
        {
            await WriteLineAsync(gzip, Serialize(new Line(Failure: PerfFailureCause.Of(failure))));
        }
        catch (Exception writeFailure)
        {
            throw new AggregateException(
                "A measurement failed and its file cannot say so.",
                failure,
                writeFailure
            );
        }
    }

    /// <summary>
    /// Leaves nothing in memory, so that a run that is killed keeps every sample it has recorded.
    /// </summary>
    private static async Task WriteLineAsync(GZipStream gzip, string text)
    {
        await gzip.WriteAsync(PerfShapeArtifact.Utf8.GetBytes(text + "\n"));
        await gzip.FlushAsync();
    }

    private static uint LengthOf(string line) =>
        unchecked((uint)PerfShapeArtifact.Utf8.GetByteCount(line) + 1);

    private static string Serialize(Line line) => JsonSerializer.Serialize(line, PerfShapeArtifact.Json);

    private static Line? Parse(string text) => JsonSerializer.Deserialize<Line>(text, PerfShapeArtifact.Json);

    private static PerfObservationException Refused(string path, string reason) =>
        new($"'{Path.GetFileName(path)}' is not evidence: {reason}.");
}
