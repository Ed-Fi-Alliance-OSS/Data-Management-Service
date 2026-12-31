// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;
using EdFi.DataManagementService.Backend.External;

namespace EdFi.DataManagementService.Backend.Mssql;

internal sealed class MssqlCanonicalWriteCapabilityValidator
{
    private const string _stampRowsCapture = "SET @dmsCanonicalStampRows += ROWCOUNT_BIG();";
    private const string _historyRowsCapture = "SET @dmsCanonicalHistoryRows += ROWCOUNT_BIG();";
    private const string _messageFormat = CanonicalWriteObservationProtocol.MessagePrefix + "%s|%I64d|%I64d";
    private const string _messageGuard = """
        EXISTS\s*\(\s*SELECT\s+1\s+FROM\s+inserted\s*\)
        \s+OR\s+EXISTS\s*\(\s*SELECT\s+1\s+FROM\s+deleted\s*\)
        """;

    private const string _inventorySql = """
        SELECT s.name, tb.name, t.name, t.is_disabled, m.definition,
               COUNT(DISTINCT te.type_desc)
        FROM sys.triggers t
        INNER JOIN sys.tables tb ON tb.object_id = t.parent_id
        INNER JOIN sys.schemas s ON s.schema_id = tb.schema_id
        LEFT JOIN sys.sql_modules m ON m.object_id = t.object_id
        LEFT JOIN sys.trigger_events te ON te.object_id = t.object_id
        WHERE t.parent_class = 1 AND t.is_ms_shipped = 0
        GROUP BY s.name, tb.name, t.name, t.is_disabled, m.definition;
        """;

    internal static async Task<CanonicalWriteCapability> ValidateAsync(
        DbConnection connection,
        DerivedRelationalModelSet model,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(model);

        IReadOnlyList<TriggerExpectation> expected = CreateExpectedInventory(model);
        if (expected.Count == 0)
        {
            return new CanonicalWriteCapability(false, CanonicalWriteUnavailableReason.MissingInventory);
        }

        var actual = new Dictionary<TriggerIdentity, TriggerDefinition>();
        await using (DbCommand command = connection.CreateCommand())
        {
            command.CommandText = _inventorySql;
            await using DbDataReader reader = await command
                .ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string schema = reader.GetString(0);
                string table = reader.GetString(1);
                string name = reader.GetString(2);
                bool isDisabled = reader.GetBoolean(3);
                string? definition = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false)
                    ? null
                    : reader.GetString(4);
                int eventCount = reader.GetInt32(5);
                actual[new TriggerIdentity(schema, name)] = new TriggerDefinition(
                    table,
                    isDisabled,
                    definition,
                    eventCount
                );
            }
        }

        foreach (TriggerExpectation trigger in expected)
        {
            if (!actual.TryGetValue(trigger.Identity, out TriggerDefinition? definition))
            {
                return new CanonicalWriteCapability(false, CanonicalWriteUnavailableReason.MissingInventory);
            }

            if (definition.Definition is null)
            {
                return new CanonicalWriteCapability(
                    false,
                    CanonicalWriteUnavailableReason.MetadataUnavailable
                );
            }

            if (
                !string.Equals(definition.Table, trigger.Table, StringComparison.OrdinalIgnoreCase)
                || definition.IsDisabled
                || definition.EventCount != 3
                || !HasExpectedExecutableSites(
                    definition.Definition,
                    trigger.HistoryInsertSites,
                    trigger.StampSites
                )
            )
            {
                return new CanonicalWriteCapability(false, CanonicalWriteUnavailableReason.InvalidDefinition);
            }
        }

        return new CanonicalWriteCapability(true, null);
    }

    internal static bool HasExpectedExecutableSites(
        string definition,
        int historyInsertSites,
        int stampSites = 1
    )
    {
        string executable = RemoveComments(definition);
        string sessionContextKeyPattern = Regex.Escape(CanonicalWriteObservationProtocol.SessionContextKey);
        if (
            CountOccurrences(executable, _stampRowsCapture) != stampSites
            || CountOccurrences(executable, _historyRowsCapture) != historyInsertSites
            || CountStatementsFollowedByCapture(
                executable,
                @"UPDATE\s+d\b[^;]*;\s*SET\s+@dmsCanonicalStampRows\s*\+=\s*ROWCOUNT_BIG\s*\(\s*\)\s*;"
            ) != stampSites
            || CountStatementsFollowedByCapture(
                executable,
                @"INSERT\s+INTO\b[^;]*;\s*SET\s+@dmsCanonicalHistoryRows\s*\+=\s*ROWCOUNT_BIG\s*\(\s*\)\s*;"
            ) != historyInsertSites
            || Regex
                .Matches(
                    executable,
                    @"\bRAISERROR\s*\(\s*N'" + Regex.Escape(_messageFormat) + @"'[^;]*;",
                    RegexOptions.IgnoreCase | RegexOptions.Singleline
                )
                .Count != 1
            || !Regex.IsMatch(
                executable,
                $$"""
                \bDECLARE\s+@dmsCanonicalToken\s+nvarchar\s*\(\s*32\s*\)\s*=\s*
                TRY_CONVERT\s*\(\s*nvarchar\s*\(\s*32\s*\)\s*,\s*
                    SESSION_CONTEXT\s*\(\s*N'(?-i:{{sessionContextKeyPattern}})'\s*\)
                \s*\)\s*;\s*
                IF\s*\(\s*{{_messageGuard}}\s*\)
                \s+AND\s+@dmsCanonicalToken\s+IS\s+NOT\s+NULL
                \s+AND\s+LEN\s*\(\s*@dmsCanonicalToken\s*\)\s*=\s*32
                \s+AND\s+@dmsCanonicalToken\s+NOT\s+LIKE\s+'(?-i:%\[\^0-9a-f\]%)'
                \s+BEGIN\s+RAISERROR\s*\(\s*N'(?-i:{{Regex.Escape(_messageFormat)}})'
                    \s*,\s*10\s*,\s*1\s*,\s*@dmsCanonicalToken
                    \s*,\s*@dmsCanonicalStampRows\s*,\s*@dmsCanonicalHistoryRows\s*
                \)\s*;\s*END\s*;
                """,
                RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace
            )
        )
        {
            return false;
        }

        return true;
    }

    internal static string RemoveComments(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);

        var output = new StringBuilder(sql.Length);
        bool inString = false;
        bool inLineComment = false;
        bool skipNext = false;
        int blockDepth = 0;

        for (int i = 0; i < sql.Length; i++)
        {
            if (skipNext)
            {
                skipNext = false;
                continue;
            }

            char current = sql[i];
            char next = i + 1 < sql.Length ? sql[i + 1] : '\0';

            if (inLineComment)
            {
                if (current is '\r' or '\n')
                {
                    inLineComment = false;
                    output.Append(current);
                }
                continue;
            }

            if (blockDepth > 0)
            {
                if (current == '/' && next == '*')
                {
                    blockDepth++;
                    skipNext = true;
                }
                else if (current == '*' && next == '/')
                {
                    blockDepth--;
                    skipNext = true;
                }
                continue;
            }

            if (inString)
            {
                output.Append(current);
                if (current == '\'' && next == '\'')
                {
                    output.Append(next);
                    skipNext = true;
                }
                else if (current == '\'')
                {
                    inString = false;
                }
                continue;
            }

            if (current == '\'')
            {
                inString = true;
                output.Append(current);
            }
            else if (current == '-' && next == '-')
            {
                inLineComment = true;
                skipNext = true;
            }
            else if (current == '/' && next == '*')
            {
                blockDepth = 1;
                skipNext = true;
            }
            else
            {
                output.Append(current);
            }
        }

        return output.ToString();
    }

    private static IReadOnlyList<TriggerExpectation> CreateExpectedInventory(DerivedRelationalModelSet model)
    {
        var expectations = new Dictionary<TriggerIdentity, TriggerExpectation>();
        const int DescriptorStampSites = 1;

        // The core DDL emitter owns this trigger even though it remains in the model inventory.
        var descriptorIdentity = new TriggerIdentity("dms", "TR_Descriptor_Stamp_Document");
        foreach (
            DbTriggerInfo trigger in model.TriggersInCreateOrder.Where(static trigger =>
                trigger.Parameters is TriggerKindParameters.DocumentStamping
            )
        )
        {
            var stamping = (TriggerKindParameters.DocumentStamping)trigger.Parameters;
            int historyInsertSites = 0;
            if (stamping.ChangeTracking is { } changeTracking)
            {
                TrackedChangeTableInfo? trackedTable = model.TrackedChangeTablesInNameOrder.FirstOrDefault(
                    table => table.Table == changeTracking.TrackedChangeTable
                );
                if (trackedTable is null)
                {
                    return [];
                }

                historyInsertSites = 1;
                if (
                    trackedTable.Kind == TrackedChangeTableKind.Resource
                    && trigger.IdentityProjectionColumns.Count > 0
                )
                {
                    historyInsertSites++;
                }
            }

            var identity = new TriggerIdentity(trigger.Table.Schema.Value, trigger.Name.Value);
            // Changed rows have two stamping statements, one for a single document and one for several, and a
            // root has one more for its deleted rows.
            int stampSites = trigger.Table == trigger.StampTargetTable ? 3 : 2;
            expectations[identity] = new TriggerExpectation(
                identity,
                trigger.Table.Name,
                historyInsertSites,
                identity == descriptorIdentity ? DescriptorStampSites : stampSites
            );
        }

        if (!expectations.ContainsKey(descriptorIdentity))
        {
            int descriptorHistorySites = model.TrackedChangeTablesInNameOrder.Any(static table =>
                table.Kind == TrackedChangeTableKind.SharedDescriptor
            )
                ? 1
                : 0;
            expectations.Add(
                descriptorIdentity,
                new TriggerExpectation(
                    descriptorIdentity,
                    "Descriptor",
                    descriptorHistorySites,
                    DescriptorStampSites
                )
            );
        }

        return expectations.Values.ToArray();
    }

    private static int CountOccurrences(string source, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = source.IndexOf(value, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }

    private static int CountStatementsFollowedByCapture(string source, string pattern) =>
        Regex.Matches(source, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline).Count;

    private readonly record struct TriggerIdentity(string Schema, string Name);

    private sealed record TriggerExpectation(
        TriggerIdentity Identity,
        string Table,
        int HistoryInsertSites,
        int StampSites
    );

    private sealed record TriggerDefinition(
        string Table,
        bool IsDisabled,
        string? Definition,
        int EventCount
    );
}
