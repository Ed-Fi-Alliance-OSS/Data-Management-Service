// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

namespace EdFi.DataManagementService.Performance.Harness.Measurement;

/// <summary>
/// How one hydration-batch statement is replayed: setup statements (DDL) execute as-is so later
/// statements can run, and explained statements (the DML and SELECTs that do the batch's work)
/// run under EXPLAIN and contribute to the metrics.
/// </summary>
public enum PgsqlStatementKind
{
    Setup,
    Explained,
}

/// <summary>
/// One statement split out of the hydration batch: its 1-based position, its replay
/// classification, and its SQL text.
/// </summary>
public sealed record PgsqlBatchStatement(int StatementNumber, PgsqlStatementKind Kind, string Sql);

/// <summary>
/// One explained statement together with the raw EXPLAIN JSON PostgreSQL returned for it.
/// </summary>
public sealed record PgsqlExplainedStatement(PgsqlBatchStatement Statement, string ExplainJson);

/// <summary>
/// One parameter a replayed statement binds: its name, its value, and, for the page keyset array
/// only, the configuration that types it as production does. Captured values carry no
/// configuration, so the provider infers their type exactly as it did before replay modes existed.
/// </summary>
public sealed record PgsqlReplayParameter(
    string Name,
    object? Value,
    Action<DbParameter>? ConfigureParameter
);

/// <summary>
/// One statement of a replay plan, with the parameters it binds in binding order.
/// </summary>
public sealed record PgsqlReplayStatement(
    PgsqlBatchStatement Statement,
    IReadOnlyList<PgsqlReplayParameter> Parameters
);

/// <summary>
/// The captured PostgreSQL plan evidence for one cell: the plan artifact retaining every
/// statement of the replayed hydration batch (with the raw EXPLAIN JSON of each explained
/// statement), and the batch-aggregated metrics for the results row.
/// </summary>
public sealed record PgsqlPlanCaptureResult(string PlanArtifactJson, Results.PerfDatabaseMetrics Metrics);

/// <summary>
/// Replays the full recorded batch — the one DbCommand the measured request executed — on an
/// out-of-band connection to the same warm database, with the same captured parameter values
/// plus the page keyset binding its <see cref="PgsqlReplayMode" /> calls for. The batch is
/// multi-statement, so it is split and classified: setup statements execute as-is, and each
/// DML/SELECT statement runs under EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON). The replay shares one
/// explicit transaction because the production batch executes under one implicit transaction (a
/// single protocol sync): EXPLAIN ANALYZE executes the selecting statement's transaction-local
/// <c>set_config</c>, so later statements read the carrier it set, exactly as in production.
/// Root-node shared buffer counters are cumulative over children, so summing them across the
/// explained statements yields the batch totals.
/// </summary>
public static class PgsqlPlanCapture
{
    private const int CommandTimeoutSeconds = 600;

    private const string SelectingStatementPrefix = "WITH page_ids AS (";

    /// <summary>
    /// The PostgreSQL page keyset array parameter, without its <c>@</c>. It equals production's
    /// <c>KeysetTableConventions.PgsqlDocumentIdsParameterName</c>, which the harness cannot name: the
    /// traditional baseline overlays this harness onto a subject that predates it.
    /// </summary>
    public const string KeysetParameterName = "page_document_ids";

    /// <summary>
    /// The transaction-local setting that carries a query keyset's selected ids. It equals production's
    /// <c>KeysetTableConventions.PgsqlCarrierSettingName</c>, for the reason given on
    /// <see cref="KeysetParameterName" />.
    /// </summary>
    public const string CarrierSettingName = "dms.page_keyset";

    /// <summary>
    /// The keyset temp table of a subject that predates the carrier.
    /// </summary>
    public const string LegacyKeysetTableName = "page";

    private const string CarrierLiteral = $"'{CarrierSettingName}'";

    private const string SetCarrier = $"set_config({CarrierLiteral}";

    private const string SetCarrierCall = SetCarrier + ", ";

    private const string LegacyDropStatement = $"DROP TABLE IF EXISTS \"{LegacyKeysetTableName}\"";

    private const string LegacyCreatePrefix = $"CREATE TEMP TABLE \"{LegacyKeysetTableName}\" (";

    private const string LegacyFillPrefix = $"INSERT INTO \"{LegacyKeysetTableName}\" (";

    /// <summary>
    /// The <c>bigint[]</c> type production gives the page keyset array.
    /// <see cref="NpgsqlDbType.Array" /> combines with an element type by design, though the enum
    /// carries no <c>[Flags]</c> attribute.
    /// </summary>
    private static readonly NpgsqlDbType _bigintArrayDbType = (NpgsqlDbType)(
        (int)NpgsqlDbType.Array | (int)NpgsqlDbType.Bigint
    );

    public static string ExplainSql(string statementSql) =>
        "EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)\n" + statementSql;

    /// <summary>
    /// Splits the generated hydration batch into classified statements. The splitter handles
    /// exactly the constructs the batch generator emits — double-quoted identifiers, plain
    /// single-quoted string literals (such as the <c>'#'</c> of a descriptor URI projection,
    /// with <c>''</c> as the only escape, as standard_conforming_strings defines them) and
    /// semicolon terminators — and refuses anything it cannot split or classify safely
    /// (prefixed string literals such as <c>E''</c>, dollar quoting, comments, unexpected
    /// leading keywords), because a missplit batch would silently produce wrong plan evidence.
    /// </summary>
    public static IReadOnlyList<PgsqlBatchStatement> SplitHydrationBatch(string hydrationBatchSql)
    {
        List<PgsqlBatchStatement> statements = [];
        StringBuilder current = new();
        bool inQuotedIdentifier = false;
        bool inStringLiteral = false;

        void FlushStatement()
        {
            string sql = current.ToString().Trim();
            current.Clear();
            if (sql.Length == 0)
            {
                return;
            }

            statements.Add(new PgsqlBatchStatement(statements.Count + 1, ClassifyStatement(sql), sql));
        }

        for (int index = 0; index < hydrationBatchSql.Length; index++)
        {
            char character = hydrationBatchSql[index];
            if (inQuotedIdentifier)
            {
                current.Append(character);
                if (character == '"')
                {
                    inQuotedIdentifier = false;
                }

                continue;
            }

            if (inStringLiteral)
            {
                // A doubled quote ('') closes here and reopens on the next character, so the
                // escape needs no lookahead.
                current.Append(character);
                inStringLiteral = character != '\'';
                continue;
            }

            switch (character)
            {
                case '"':
                    inQuotedIdentifier = true;
                    current.Append(character);
                    break;
                case '\'' when index > 0 && IsLiteralPrefix(hydrationBatchSql[index - 1]):
                    throw Unsupported("a prefixed string literal");
                case '\'':
                    inStringLiteral = true;
                    current.Append(character);
                    break;
                case '$':
                    throw Unsupported("dollar quoting");
                case '-' when Peek(hydrationBatchSql, index + 1) == '-':
                    throw Unsupported("a line comment");
                case '/' when Peek(hydrationBatchSql, index + 1) == '*':
                    throw Unsupported("a block comment");
                case ';':
                    FlushStatement();
                    break;
                default:
                    current.Append(character);
                    break;
            }
        }

        if (inQuotedIdentifier)
        {
            throw Unsupported("an unterminated quoted identifier");
        }

        if (inStringLiteral)
        {
            throw Unsupported("an unterminated string literal");
        }

        FlushStatement();
        if (!statements.Exists(statement => statement.Kind == PgsqlStatementKind.Explained))
        {
            throw new PerfObservationException(
                "The hydration batch contains no explainable DML/SELECT statement."
            );
        }

        return statements;
    }

    public static async Task<PgsqlPlanCaptureResult> CaptureAsync(
        DbConnection connection,
        string hydrationBatchSql,
        IReadOnlyDictionary<string, object?> parameterValues,
        PgsqlReplayMode mode
    )
    {
        IReadOnlyList<PgsqlReplayStatement> plan = PlanReplay(hydrationBatchSql, parameterValues, mode);
        List<PgsqlExplainedStatement> explained = [];

        await using (DbTransaction transaction = await connection.BeginTransactionAsync())
        {
            foreach (PgsqlReplayStatement replay in plan)
            {
                PgsqlBatchStatement statement = replay.Statement;
                if (statement.Kind == PgsqlStatementKind.Setup)
                {
                    await using DbCommand setup = CreateStatementCommand(
                        connection,
                        transaction,
                        statement.Sql,
                        replay.Parameters
                    );
                    await setup.ExecuteNonQueryAsync();
                    continue;
                }

                await using DbCommand command = CreateStatementCommand(
                    connection,
                    transaction,
                    ExplainSql(statement.Sql),
                    replay.Parameters
                );
                object? scalar = await command.ExecuteScalarAsync();
                string explainJson =
                    scalar as string
                    ?? throw new PerfObservationException(
                        $"EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) returned no JSON document for "
                            + $"hydration batch statement {statement.StatementNumber}."
                    );
                explained.Add(new PgsqlExplainedStatement(statement, explainJson));
            }

            await transaction.CommitAsync();
        }

        return AssembleResult([.. plan.Select(replay => replay.Statement)], explained);
    }

    /// <summary>
    /// Splits the batch and decides, before anything executes, what every statement binds. The
    /// replay mode comes from the capture source; this method checks that the batch agrees with
    /// it and never infers the mode from the SQL.
    /// <list type="bullet">
    /// <item>The hydration modes refuse a captured <c>page_document_ids</c> value (PostgreSQL paging
    /// plans reserve the name for the keyset), require the batch shape of their keyset kind, and bind
    /// the keyset parameter, typed as production types it, on exactly the statements that reference
    /// it.</item>
    /// <item><see cref="PgsqlReplayMode.LegacyTempTableQuery" /> requires the legacy temp-table batch,
    /// executes its setup statements as-is, and binds every reference from the captured values; it
    /// injects nothing.</item>
    /// <item><see cref="PgsqlReplayMode.NoKeyset" /> binds every reference, <c>page_document_ids</c>
    /// included, from the captured values and injects nothing.</item>
    /// <item>In every mode, a reference with no source fails before execution, naming the statement
    /// and the parameter.</item>
    /// </list>
    /// References are found by a literal-aware scan (string literals and quoted identifiers are
    /// skipped; the longest <c>@identifier</c> is taken) and compared case-insensitively, so a
    /// renamed <c>@page_document_ids_2</c> query field binds from the captured values, never as the
    /// keyset.
    /// </summary>
    public static IReadOnlyList<PgsqlReplayStatement> PlanReplay(
        string hydrationBatchSql,
        IReadOnlyDictionary<string, object?> parameterValues,
        PgsqlReplayMode mode
    )
    {
        ArgumentNullException.ThrowIfNull(parameterValues);
        ArgumentNullException.ThrowIfNull(mode);

        IReadOnlyList<PgsqlBatchStatement> statements = SplitHydrationBatch(hydrationBatchSql);
        IReadOnlyList<IReadOnlyList<string>> references =
        [
            .. statements.Select(statement => ParameterReferences(statement.Sql)),
        ];

        PgsqlReplayParameter? keysetBinding = mode switch
        {
            PgsqlReplayMode.ResourceQuery => KeysetBinding(DBNull.Value),
            PgsqlReplayMode.SelectedPage selectedPage => KeysetBinding(selectedPage.DocumentIds.ToArray()),
            PgsqlReplayMode.LegacyTempTableQuery => null,
            PgsqlReplayMode.NoKeyset => null,
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unexpected replay mode."),
        };

        if (mode is PgsqlReplayMode.LegacyTempTableQuery)
        {
            EnsureLegacyTempTableBatch(statements);
        }
        else if (keysetBinding is not null)
        {
            EnsureHydrationBatchMatchesMode(statements, references, parameterValues, mode);
        }

        return
        [
            .. statements.Select(
                (statement, index) =>
                    PlanStatement(statement, references[index], parameterValues, keysetBinding)
            ),
        ];
    }

    /// <summary>
    /// The page keyset array binding production makes: the <c>@page_document_ids</c> parameter typed
    /// <c>bigint[]</c>, holding <c>NULL</c> for a query keyset (the readers then read the carrier) or the
    /// selected ids in caller order.
    /// </summary>
    private static PgsqlReplayParameter KeysetBinding(object value) =>
        new($"@{KeysetParameterName}", value, ConfigureKeysetParameter);

    private static void ConfigureKeysetParameter(DbParameter parameter)
    {
        if (parameter is not NpgsqlParameter npgsqlParameter)
        {
            throw new PerfObservationException(
                "The PostgreSQL page keyset binding requires an NpgsqlParameter instance."
            );
        }

        npgsqlParameter.NpgsqlDbType = _bigintArrayDbType;
    }

    /// <summary>
    /// The legacy query keyset batch drops and creates the <c>"page"</c> temp table, fills it from the
    /// page selection, and joins it in every reader. It never touches the carrier, so a batch that
    /// does, or that lacks the table's setup and fill, is not the batch this mode replays.
    /// </summary>
    private static void EnsureLegacyTempTableBatch(IReadOnlyList<PgsqlBatchStatement> statements)
    {
        const string ModeName = nameof(PgsqlReplayMode.LegacyTempTableQuery);

        PgsqlBatchStatement? carrierStatement = statements.FirstOrDefault(statement =>
            statement.Sql.Contains(CarrierLiteral, StringComparison.Ordinal)
        );
        if (carrierStatement is not null)
        {
            throw new PerfObservationException(
                $"The {ModeName} replay requires a batch that never touches the '{CarrierSettingName}' "
                    + $"carrier; statement {carrierStatement.StatementNumber} does."
            );
        }

        if (
            statements.Count < 2
            || statements[0].Kind != PgsqlStatementKind.Setup
            || !statements[0].Sql.Equals(LegacyDropStatement, StringComparison.Ordinal)
            || statements[1].Kind != PgsqlStatementKind.Setup
            || !statements[1].Sql.StartsWith(LegacyCreatePrefix, StringComparison.Ordinal)
        )
        {
            throw new PerfObservationException(
                $"The {ModeName} replay requires statements 1 and 2 to drop and create the "
                    + $"\"{LegacyKeysetTableName}\" keyset temp table; statement 1 is "
                    + $"'{Preview(statements[0].Sql)}'."
            );
        }

        if (
            !statements
                .Skip(2)
                .Any(statement =>
                    statement.Kind == PgsqlStatementKind.Explained
                    && statement.Sql.Contains(LegacyFillPrefix, StringComparison.Ordinal)
                )
        )
        {
            throw new PerfObservationException(
                $"The {ModeName} replay requires a statement that fills the \"{LegacyKeysetTableName}\" "
                    + "keyset temp table; no statement does."
            );
        }
    }

    private static void EnsureHydrationBatchMatchesMode(
        IReadOnlyList<PgsqlBatchStatement> statements,
        IReadOnlyList<IReadOnlyList<string>> references,
        IReadOnlyDictionary<string, object?> parameterValues,
        PgsqlReplayMode mode
    )
    {
        string modeName = mode.GetType().Name;

        PgsqlBatchStatement? setupStatement = statements.FirstOrDefault(statement =>
            statement.Kind == PgsqlStatementKind.Setup
        );
        if (setupStatement is not null)
        {
            throw new PerfObservationException(
                $"The {modeName} replay requires a batch that creates no table; statement "
                    + $"{setupStatement.StatementNumber} is '{Preview(setupStatement.Sql)}'."
            );
        }

        foreach (string capturedName in parameterValues.Keys)
        {
            if (IsKeysetName(capturedName))
            {
                throw new PerfObservationException(
                    $"The {modeName} replay received a captured value for '{capturedName}', "
                        + $"{DescribeReferencingStatements(statements, references, capturedName)}. "
                        + "PostgreSQL paging plans reserve that name for the page keyset array, so the "
                        + "capture source is mislabeled."
                );
            }
        }

        if (mode is PgsqlReplayMode.ResourceQuery)
        {
            PgsqlBatchStatement first = statements[0];
            if (
                !first.Sql.StartsWith(SelectingStatementPrefix, StringComparison.Ordinal)
                || !first.Sql.Contains(SetCarrierCall, StringComparison.Ordinal)
            )
            {
                throw new PerfObservationException(
                    "The ResourceQuery replay requires statement 1 to select the page and set the "
                        + $"'{CarrierSettingName}' carrier; statement 1 is "
                        + $"'{Preview(first.Sql)}'."
                );
            }
        }
        else
        {
            PgsqlBatchStatement? setting = statements.FirstOrDefault(statement =>
                statement.Sql.Contains(SetCarrier, StringComparison.Ordinal)
            );
            if (setting is not null)
            {
                throw new PerfObservationException(
                    $"The {modeName} replay requires a batch that sets no "
                        + $"'{CarrierSettingName}' carrier; statement "
                        + $"{setting.StatementNumber} sets it."
                );
            }
        }

        if (!references.Any(names => names.Any(IsKeysetName)))
        {
            throw new PerfObservationException(
                $"The {modeName} replay requires a batch that reads @{KeysetParameterName}; no statement "
                    + "references it."
            );
        }
    }

    private static PgsqlReplayStatement PlanStatement(
        PgsqlBatchStatement statement,
        IReadOnlyList<string> references,
        IReadOnlyDictionary<string, object?> parameterValues,
        PgsqlReplayParameter? keysetBinding
    )
    {
        bool bindsKeyset = false;
        HashSet<string> capturedReferences = new(StringComparer.OrdinalIgnoreCase);
        foreach (string reference in references)
        {
            if (keysetBinding is not null && IsKeysetName(reference))
            {
                bindsKeyset = true;
                continue;
            }

            int sources = parameterValues.Keys.Count(name =>
                string.Equals(name, reference, StringComparison.OrdinalIgnoreCase)
            );
            if (sources == 0)
            {
                throw new PerfObservationException(
                    $"Hydration batch statement {statement.StatementNumber} references @{reference}, "
                        + "which has no captured value"
                        + (keysetBinding is null ? "" : " and is not the page keyset")
                        + "; replaying it would fail or run different SQL."
                );
            }

            if (sources > 1)
            {
                throw new PerfObservationException(
                    $"Hydration batch statement {statement.StatementNumber} references @{reference}, "
                        + "which matches more than one captured value when names compare "
                        + "case-insensitively."
                );
            }

            capturedReferences.Add(reference);
        }

        // Captured values bind in capture order, as before replay modes existed; the keyset follows.
        List<PgsqlReplayParameter> parameters =
        [
            .. parameterValues
                .Where(pair => capturedReferences.Contains(pair.Key))
                .Select(pair => new PgsqlReplayParameter(pair.Key, pair.Value, ConfigureParameter: null)),
        ];
        if (bindsKeyset)
        {
            parameters.Add(keysetBinding!);
        }

        return new PgsqlReplayStatement(statement, parameters);
    }

    /// <summary>
    /// The distinct <c>@name</c> references of one split statement, in first-occurrence order.
    /// Uses the splitter's state machine: string literals (with <c>''</c>) and quoted identifiers
    /// (with <c>""</c>) are skipped, and the identifier taken is the longest
    /// <c>[A-Za-z_][A-Za-z0-9_]*</c> after the <c>@</c>. The splitter has already refused comments,
    /// dollar quoting and prefixed literals.
    /// </summary>
    private static IReadOnlyList<string> ParameterReferences(string statementSql)
    {
        List<string> names = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        bool inQuotedIdentifier = false;
        bool inStringLiteral = false;
        int index = 0;

        while (index < statementSql.Length)
        {
            char character = statementSql[index];
            index++;
            if (inQuotedIdentifier)
            {
                inQuotedIdentifier = character != '"';
                continue;
            }

            if (inStringLiteral)
            {
                inStringLiteral = character != '\'';
                continue;
            }

            switch (character)
            {
                case '"':
                    inQuotedIdentifier = true;
                    break;
                case '\'':
                    inStringLiteral = true;
                    break;
                case '@' when IsIdentifierStart(Peek(statementSql, index)):
                    int start = index;
                    while (index < statementSql.Length && IsIdentifierPart(statementSql[index]))
                    {
                        index++;
                    }

                    string name = statementSql[start..index];
                    if (seen.Add(name))
                    {
                        names.Add(name);
                    }

                    break;
            }
        }

        return names;
    }

    private static bool IsKeysetName(string name) =>
        string.Equals(name, KeysetParameterName, StringComparison.OrdinalIgnoreCase);

    private static bool IsIdentifierStart(char? character) =>
        character is { } value && (char.IsAsciiLetter(value) || value == '_');

    private static bool IsIdentifierPart(char character) =>
        char.IsAsciiLetterOrDigit(character) || character == '_';

    private static string DescribeReferencingStatements(
        IReadOnlyList<PgsqlBatchStatement> statements,
        IReadOnlyList<IReadOnlyList<string>> references,
        string name
    )
    {
        List<int> numbers =
        [
            .. statements
                .Where((_, index) => references[index].Contains(name, StringComparer.OrdinalIgnoreCase))
                .Select(statement => statement.StatementNumber),
        ];
        return numbers.Count == 0
            ? "which no statement references"
            : $"referenced by statement {string.Join(", ", numbers)}";
    }

    private static string Preview(string sql)
    {
        string singleLine = sql.ReplaceLineEndings(" ");
        return singleLine.Length <= 60 ? singleLine : singleLine[..60] + "…";
    }

    /// <summary>
    /// Builds the cell's plan artifact and batch-aggregated metrics from the replayed
    /// statements. Every explained statement must carry EXPLAIN evidence — a batch replay
    /// that skipped a statement is not full-batch evidence.
    /// </summary>
    public static PgsqlPlanCaptureResult AssembleResult(
        IReadOnlyList<PgsqlBatchStatement> statements,
        IReadOnlyList<PgsqlExplainedStatement> explained
    )
    {
        int explainableCount = statements.Count(statement => statement.Kind == PgsqlStatementKind.Explained);
        if (explained.Count == 0 || explained.Count != explainableCount)
        {
            throw new PerfObservationException(
                $"Expected EXPLAIN evidence for all {explainableCount} explainable hydration batch "
                    + $"statements; got {explained.Count}."
            );
        }

        Dictionary<int, string> explainByStatementNumber = explained.ToDictionary(
            entry => entry.Statement.StatementNumber,
            entry => entry.ExplainJson
        );

        long buffersHit = 0;
        long buffersRead = 0;
        double executionMs = 0;
        JsonArray statementsJson = [];
        foreach (PgsqlBatchStatement statement in statements)
        {
            JsonObject entry = new()
            {
                ["statementNumber"] = statement.StatementNumber,
                ["kind"] = statement.Kind == PgsqlStatementKind.Setup ? "setup" : "explained",
                ["sql"] = statement.Sql,
            };
            if (explainByStatementNumber.TryGetValue(statement.StatementNumber, out string? explainJson))
            {
                Results.PerfDatabaseMetrics metrics = ParseMetrics(explainJson);
                buffersHit += metrics.BuffersHit!.Value;
                buffersRead += metrics.BuffersRead!.Value;
                executionMs += metrics.DbExecutionMs!.Value;
                entry["explain"] = JsonNode.Parse(explainJson)
                    ?? throw new PerfObservationException("EXPLAIN JSON parsed to null.");
            }

            statementsJson.Add(entry);
        }

        JsonObject artifact = new()
        {
            ["replay"] =
                "full hydration batch on an out-of-band connection; setup statements execute "
                + "unexplained, DML/SELECT statements run under EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)",
            ["statements"] = statementsJson,
        };

        return new PgsqlPlanCaptureResult(
            artifact.ToJsonString(
                // LF-only like every other artifact, so runs diff identically across platforms.
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }
            ),
            new Results.PerfDatabaseMetrics(
                BuffersHit: buffersHit,
                BuffersRead: buffersRead,
                DbExecutionMs: executionMs,
                LogicalReads: null,
                PhysicalReads: null,
                DbCpuMs: null,
                DbElapsedMs: null
            )
        );
    }

    public static Results.PerfDatabaseMetrics ParseMetrics(string explainJson)
    {
        JsonNode root = JsonNode.Parse(explainJson)
            ?? throw new PerfObservationException("EXPLAIN JSON parsed to null.");

        if (root is not JsonArray array || array.Count == 0)
        {
            throw new PerfObservationException("EXPLAIN JSON must be a non-empty array.");
        }

        JsonNode entry = array[0] ?? throw new PerfObservationException("EXPLAIN JSON entry is missing.");
        JsonNode plan = entry["Plan"]
            ?? throw new PerfObservationException("EXPLAIN JSON entry carries no Plan node.");

        double executionMs = RequiredDouble(entry, "Execution Time");
        long buffersHit = RequiredLong(plan, "Shared Hit Blocks");
        long buffersRead = RequiredLong(plan, "Shared Read Blocks");

        return new Results.PerfDatabaseMetrics(
            BuffersHit: buffersHit,
            BuffersRead: buffersRead,
            DbExecutionMs: executionMs,
            LogicalReads: null,
            PhysicalReads: null,
            DbCpuMs: null,
            DbElapsedMs: null
        );
    }

    /// <summary>
    /// Setup classification is deliberately narrow: only DROP TABLE and a column-defined
    /// CREATE TEMP TABLE execute unexplained. PostgreSQL hydration batches no longer emit either
    /// (the page keyset is a relation over a transaction-local carrier or a bound bigint[]), so
    /// no current batch has a setup statement. Any other DROP/CREATE form — above all
    /// CREATE TEMP TABLE ... AS SELECT, which does query work — fails loudly rather than being
    /// silently excluded from the EXPLAIN totals.
    /// </summary>
    private static PgsqlStatementKind ClassifyStatement(string sql)
    {
        int wordEnd = 0;
        while (wordEnd < sql.Length && char.IsAsciiLetter(sql[wordEnd]))
        {
            wordEnd++;
        }

        string firstWord = sql[..wordEnd].ToUpperInvariant();
        switch (firstWord)
        {
            case "WITH" or "SELECT" or "INSERT":
                return PgsqlStatementKind.Explained;
            case "DROP":
                return Regex.IsMatch(sql, @"^DROP\s+TABLE\b", RegexOptions.IgnoreCase)
                    ? PgsqlStatementKind.Setup
                    : throw Unsupported("a DROP statement other than DROP TABLE");
            case "CREATE":
                if (!Regex.IsMatch(sql, @"^CREATE\s+TEMP\s+TABLE\b", RegexOptions.IgnoreCase))
                {
                    throw Unsupported("a CREATE statement other than CREATE TEMP TABLE");
                }

                // The splitter has rejected comments but keeps plain literals, so a SELECT
                // inside one refuses the statement too. That is conservative: the generated
                // CREATE TEMP TABLE statements carry no literal, and a refusal fails loudly
                // rather than leaving query work out of the EXPLAIN totals.
                return Regex.IsMatch(sql, @"\bSELECT\b", RegexOptions.IgnoreCase)
                    ? throw Unsupported("a CREATE TEMP TABLE statement containing SELECT")
                    : PgsqlStatementKind.Setup;
            default:
                throw Unsupported($"a statement starting with '{firstWord}'");
        }
    }

    private static DbCommand CreateStatementCommand(
        DbConnection connection,
        DbTransaction transaction,
        string commandText,
        IReadOnlyList<PgsqlReplayParameter> parameters
    )
    {
        DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = commandText;
        command.CommandTimeout = CommandTimeoutSeconds;
        foreach (PgsqlReplayParameter replayParameter in parameters)
        {
            DbParameter parameter = command.CreateParameter();
            parameter.ParameterName = replayParameter.Name;
            parameter.Value = replayParameter.Value ?? DBNull.Value;
            replayParameter.ConfigureParameter?.Invoke(parameter);
            command.Parameters.Add(parameter);
        }

        return command;
    }

    private static double RequiredDouble(JsonNode node, string propertyName) =>
        node[propertyName]?.GetValue<double>()
        ?? throw new PerfObservationException($"EXPLAIN JSON carries no '{propertyName}' value.");

    private static long RequiredLong(JsonNode node, string propertyName) =>
        node[propertyName]?.GetValue<long>()
        ?? throw new PerfObservationException($"EXPLAIN JSON plan carries no '{propertyName}' value.");

    private static char? Peek(string text, int index) => index < text.Length ? text[index] : null;

    /// <summary>
    /// A quote directly after a letter, digit, underscore or ampersand opens a prefixed
    /// literal (E'', B'', X'', U&amp;''), whose escape rules the splitter does not implement.
    /// </summary>
    private static bool IsLiteralPrefix(char previous) =>
        char.IsLetterOrDigit(previous) || previous is '_' or '&';

    private static PerfObservationException Unsupported(string construct) =>
        new(
            $"The hydration batch contains {construct}, which the replay splitter does not "
                + "support; extend the splitter before trusting the plan evidence."
        );
}
