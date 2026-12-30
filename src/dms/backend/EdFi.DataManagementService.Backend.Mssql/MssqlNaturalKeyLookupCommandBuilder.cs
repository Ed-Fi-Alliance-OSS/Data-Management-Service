// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Plans;
using Microsoft.Data.SqlClient;

namespace EdFi.DataManagementService.Backend.Mssql;

/// <summary>
/// Builds the SQL Server natural-key lookup commands. A group with a single entry, the common case, binds its
/// key values as parameters. Any other group binds one JSON parameter and reads it through a leftmost
/// <c>OPENJSON(...) WITH (...)</c>, so the command text never depends on how many entries it has.
/// <c>FORCE ORDER</c> makes the keys drive the descriptor and target seeks in the written order.
/// </summary>
/// <remarks>
/// <c>KEEPFIXED PLAN</c> stops statistics changes from recompiling the statement. The targets are the tables
/// being written, so their statistics thresholds are crossed continuously, and compiling costs far more than
/// running. A kept plan must be right at any table size, including one compiled while the tables were empty.
/// <c>LOOP JOIN</c> and <c>FORCESEEK</c> are not enough for that: on an empty table every index looks equally
/// good, so the seek may use one that holds only part of the key. The hint therefore names the unique index
/// and all of its key columns.
/// </remarks>
internal sealed class MssqlNaturalKeyLookupCommandBuilder : INaturalKeyLookupCommandBuilder
{
    private const string KeysAlias = "keys";
    private const string TargetAlias = "target";
    private const string DescriptorTargetAlias = "d";
    private const string OrdinalKeyName = "o";
    private const string PlanOptions = "OPTION (FORCE ORDER, LOOP JOIN, KEEPFIXED PLAN)";

    private static readonly string DescriptorSeekHint = SeekHint(
        DescriptorProbeTarget.UriLoweredIndexName,
        [
            new DbColumnName(DescriptorProbeTarget.MssqlUriLoweredColumn),
            DescriptorProbeTarget.SharedDescriptorTable.ResourceKeyIdColumn,
        ]
    );

    private static readonly string IdentityCollation = IdentityEqualityContract
        .SqlServer
        .IdentityTextCollation
        ?? throw new InvalidOperationException("The SQL Server identity text collation is not defined.");

    public RelationalCommand BuildCommand(NaturalKeyLookupRequest request) =>
        Build(request, statements =>
            string.Join(
                Environment.NewLine,
                statements.Select(s => $"{s}{Environment.NewLine}{PlanOptions};")
            )
        );

    public RelationalCommand BuildEmbeddableCommand(NaturalKeyLookupRequest request) =>
        Build(request, statements =>
            string.Join(Environment.NewLine + "UNION ALL" + Environment.NewLine, statements)
            + Environment.NewLine
            + PlanOptions
        );

    private static RelationalCommand Build(
        NaturalKeyLookupRequest request,
        Func<IReadOnlyList<string>, string> combineStatements
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Groups.Count == 0)
        {
            throw new ArgumentException(
                "A natural-key lookup request must contain at least one group.",
                nameof(request)
            );
        }

        // Each group binds at least one parameter.
        if (request.Groups.Count > MssqlCommandLimits.MaxUserParametersPerCommand)
        {
            throw new InvalidOperationException(
                $"SQL Server natural-key lookup requires {request.Groups.Count} parameters, which exceeds the "
                    + $"{MssqlCommandLimits.MaxUserParametersPerCommand}-parameter command limit."
            );
        }

        List<string> statements = [];
        List<RelationalParameter> parameters = [];

        foreach (var group in request.Groups)
        {
            var laterGroups = request.Groups.Count - statements.Count - 1;
            statements.Add(
                BuildGroup(
                    request.MappingSet,
                    group,
                    parameters,
                    MssqlCommandLimits.MaxUserParametersPerCommand - parameters.Count - laterGroups
                )
            );
        }

        return new RelationalCommand(combineStatements(statements), parameters);
    }

    private static string BuildGroup(
        MappingSet mappingSet,
        NaturalKeyLookupGroup group,
        List<RelationalParameter> parameters,
        int availableParameters
    )
    {
        if (group.Entries.Count == 0)
        {
            throw new ArgumentException(
                $"Natural-key lookup group {group.GroupOrdinal} for '{RelationalWriteSupport.FormatResource(group.Target.Resource)}' has no entries."
            );
        }

        var keyTypes = ResolveKeyTypes(group.Target);

        if (group.Entries.FirstOrDefault(entry => entry.KeyValues.Count != keyTypes.Count) is { } mismatch)
        {
            throw new ArgumentException(
                $"Natural-key lookup group {group.GroupOrdinal} for '{RelationalWriteSupport.FormatResource(group.Target.Resource)}' "
                    + $"expects {keyTypes.Count} key values per entry but an entry carries {mismatch.KeyValues.Count}."
            );
        }

        var fromKeys =
            group.Entries.Count == 1 && keyTypes.Count <= availableParameters
                ? BuildFromParameters(group, keyTypes, parameters)
                : BuildFromJson(group, keyTypes, parameters);

        StringBuilder sql = new();
        var descriptorProbe = mappingSet.DescriptorProbeTarget;

        if (group.Target.Probe is not { } probe)
        {
            sql.Append(
                BuildProjection(
                    group.GroupOrdinal,
                    documentId: Column(DescriptorTargetAlias, descriptorProbe.DocumentIdColumn),
                    descriptorId: Column(DescriptorTargetAlias, descriptorProbe.DescriptorIdColumn),
                    resourceKeyId: Column(DescriptorTargetAlias, descriptorProbe.ResourceKeyIdColumn)
                )
            );
            sql.AppendLine();
            sql.Append(fromKeys);
            AppendDescriptorJoin(
                sql,
                descriptorProbe,
                DescriptorTargetAlias,
                KeyColumn(0),
                group.Target.ResourceKeyId
            );

            return sql.ToString();
        }

        sql.Append(
            BuildProjection(
                group.GroupOrdinal,
                documentId: Column(TargetAlias, probe.DocumentIdColumn),
                descriptorId: "CAST(NULL AS int)",
                resourceKeyId: probe.Kind switch
                {
                    NaturalKeyProbeTargetKind.Abstract => Column(
                        TargetAlias,
                        probe.ResourceKeyIdColumn
                            ?? throw new InvalidOperationException(
                                $"Abstract natural-key probe for '{RelationalWriteSupport.FormatResource(probe.Resource)}' has no ResourceKeyId column."
                            )
                    ),
                    _ => SmallintLiteral(group.Target.ResourceKeyId),
                }
            )
        );
        sql.AppendLine();
        sql.Append(fromKeys);

        // Descriptor parts are joined before the target so that every target key predicate is known when the
        // target is read. Each part compares the compact DescriptorId the target stores, never DocumentId.
        List<string> targetPredicates = [];
        var descriptorPartCount = 0;

        for (var keyIndex = 0; keyIndex < probe.KeyColumns.Count; keyIndex++)
        {
            var keyColumn = probe.KeyColumns[keyIndex];
            var targetColumn = Column(TargetAlias, keyColumn.Column);

            // ResolveKeyTypes has already rejected any binding other than Scalar and Descriptor.
            if (keyColumn.Binding is not NaturalKeyProbeKeyBinding.Descriptor descriptorBinding)
            {
                targetPredicates.Add($"{targetColumn} = {KeyOperand(keyIndex, keyTypes[keyIndex])}");
                continue;
            }

            descriptorPartCount++;
            var descriptorAlias =
                DescriptorTargetAlias + descriptorPartCount.ToString(CultureInfo.InvariantCulture);
            AppendDescriptorJoin(
                sql,
                descriptorProbe,
                descriptorAlias,
                KeyColumn(keyIndex),
                RelationalWriteSupport.GetResourceKeyIdOrThrow(
                    mappingSet,
                    descriptorBinding.DescriptorResource
                )
            );
            targetPredicates.Add(
                $"{targetColumn} = {Column(descriptorAlias, descriptorProbe.DescriptorIdColumn)}"
            );
        }

        sql.AppendLine();
        sql.Append(
            $"INNER JOIN {QuoteTable(probe.Table)} AS {TargetAlias} {SeekHint(RequireRefKeyName(probe), probe.KeyColumns.Select(static key => key.Column).Distinct())}"
        );
        sql.AppendLine();
        sql.Append("    ON ");
        sql.Append(string.Join(Environment.NewLine + "   AND ", targetPredicates));

        return sql.ToString();
    }

    private static string BuildProjection(
        int groupOrdinal,
        string documentId,
        string descriptorId,
        string resourceKeyId
    ) =>
        $"SELECT CAST({groupOrdinal.ToString(CultureInfo.InvariantCulture)} AS int) AS {QuoteIdentifier(NaturalKeyLookupColumns.GroupOrdinal)}, "
        + $"{KeysAlias}.{OrdinalKeyName} AS {QuoteIdentifier(NaturalKeyLookupColumns.Ordinal)}, "
        + $"{documentId} AS {QuoteIdentifier(NaturalKeyLookupColumns.DocumentId)}, "
        + $"{descriptorId} AS {QuoteIdentifier(NaturalKeyLookupColumns.DescriptorId)}, "
        + $"{resourceKeyId} AS {QuoteIdentifier(NaturalKeyLookupColumns.ResourceKeyId)}";

    private static string BuildFromParameters(
        NaturalKeyLookupGroup group,
        IReadOnlyList<KeyType> keyTypes,
        List<RelationalParameter> parameters
    )
    {
        List<string> names = [];

        for (var keyIndex = 0; keyIndex < keyTypes.Count; keyIndex++)
        {
            var parameterName = ParameterName(group, KeyName(keyIndex));
            names.Add(parameterName);
            parameters.Add(
                new RelationalParameter(
                    parameterName,
                    group.Entries[0].KeyValues[keyIndex],
                    MssqlParameterDeclarations.For(keyTypes[keyIndex].ScalarType)
                )
            );
        }

        return $"FROM (VALUES (1, {string.Join(", ", names)})) AS {KeysAlias}({OrdinalKeyName}, {string.Join(", ", keyTypes.Select(static (_, keyIndex) => KeyName(keyIndex)))})";
    }

    private static string BuildFromJson(
        NaturalKeyLookupGroup group,
        IReadOnlyList<KeyType> keyTypes,
        List<RelationalParameter> parameters
    )
    {
        var parameterName = ParameterName(group, "keys");
        parameters.Add(CreateJsonParameter(parameterName, SerializeKeys(group.Entries)));

        return $"FROM OPENJSON({parameterName}) WITH ({OrdinalKeyName} int '$.{OrdinalKeyName}', {string.Join(", ", keyTypes.Select(static (keyType, keyIndex) => $"{KeyName(keyIndex)} {keyType.SqlType} '$.{KeyName(keyIndex)}'"))}) AS {KeysAlias}";
    }

    private static string ParameterName(NaturalKeyLookupGroup group, string suffix) =>
        $"@g{group.GroupOrdinal.ToString(CultureInfo.InvariantCulture)}_{suffix}";

    private static void AppendDescriptorJoin(
        StringBuilder sql,
        DescriptorProbeTarget descriptorProbe,
        string alias,
        string keyColumn,
        short resourceKeyId
    )
    {
        sql.AppendLine();
        sql.Append(
            $"INNER JOIN {QuoteTable(descriptorProbe.DescriptorTable)} AS {alias} {DescriptorSeekHint}"
        );
        sql.AppendLine();
        sql.Append(
            $"    ON {alias}.{QuoteIdentifier(DescriptorProbeTarget.MssqlUriLoweredColumn)} = LOWER({keyColumn} COLLATE {IdentityCollation})"
        );
        sql.AppendLine();
        sql.Append(
            $"   AND {Column(alias, descriptorProbe.ResourceKeyIdColumn)} = {SmallintLiteral(resourceKeyId)}"
        );
    }

    private static string RequireRefKeyName(NaturalKeyProbeTarget probe) =>
        probe.RefKeyName
        ?? throw new InvalidOperationException(
            $"Natural-key probe for '{RelationalWriteSupport.FormatResource(probe.Resource)}' has no RefKey constraint name."
        );

    private static string SeekHint(string indexName, IEnumerable<DbColumnName> keyColumns) =>
        $"WITH (FORCESEEK({QuoteIdentifier(indexName)}({string.Join(", ", keyColumns.Select(static column => QuoteIdentifier(column.Value)))})))";

    private static string KeyOperand(int keyIndex, KeyType keyType) =>
        keyType.IsText ? $"{KeyColumn(keyIndex)} COLLATE {IdentityCollation}" : KeyColumn(keyIndex);

    private static IReadOnlyList<KeyType> ResolveKeyTypes(NaturalKeyLookupTarget target)
    {
        if (target.Probe is not { } probe)
        {
            return [KeyType.DescriptorUri];
        }

        return
        [
            .. probe.KeyColumns.Select(keyColumn =>
                keyColumn.Binding switch
                {
                    NaturalKeyProbeKeyBinding.Scalar scalar => KeyType.ForScalar(scalar.ScalarType),
                    NaturalKeyProbeKeyBinding.Descriptor => KeyType.DescriptorUri,
                    _ => throw new InvalidOperationException(
                        $"Natural-key probe for '{RelationalWriteSupport.FormatResource(probe.Resource)}' has an unsupported binding "
                            + $"'{keyColumn.Binding.GetType().Name}' on '{keyColumn.IdentityJsonPath.Canonical}'."
                    ),
                }
            ),
        ];
    }

    /// <summary>
    /// Writes the group's entries as <c>[{"o":1,"k1":...},...]</c>. Dates and times use the invariant ISO 8601
    /// forms OPENJSON converts without a style, decimals are JSON numbers and booleans JSON booleans.
    /// </summary>
    private static string SerializeKeys(IReadOnlyList<NaturalKeyLookupEntry> entries)
    {
        using MemoryStream stream = new();

        using (Utf8JsonWriter writer = new(stream))
        {
            writer.WriteStartArray();

            for (var entryIndex = 0; entryIndex < entries.Count; entryIndex++)
            {
                writer.WriteStartObject();
                writer.WriteNumber(OrdinalKeyName, entryIndex + 1);

                var keyValues = entries[entryIndex].KeyValues;

                for (var keyIndex = 0; keyIndex < keyValues.Count; keyIndex++)
                {
                    writer.WritePropertyName(KeyName(keyIndex));
                    WriteKeyValue(writer, keyValues[keyIndex]);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteKeyValue(Utf8JsonWriter writer, object value)
    {
        switch (value)
        {
            case string text:
                writer.WriteStringValue(text);
                break;
            case short int16:
                writer.WriteNumberValue(int16);
                break;
            case int int32:
                writer.WriteNumberValue(int32);
                break;
            case long int64:
                writer.WriteNumberValue(int64);
                break;
            case decimal number:
                writer.WriteNumberValue(number);
                break;
            case bool boolean:
                writer.WriteBooleanValue(boolean);
                break;
            case DateOnly date:
                writer.WriteStringValue(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                break;
            case TimeOnly time:
                writer.WriteStringValue(time.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
                break;
            case DateTime dateTime:
                writer.WriteStringValue(
                    dateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture)
                );
                break;
            default:
                throw new InvalidOperationException(
                    $"Natural-key lookup value type '{value.GetType().Name}' is not supported by SQL Server."
                );
        }
    }

    private static RelationalParameter CreateJsonParameter(string name, string json) =>
        new(name, json, static parameter =>
        {
            if (parameter is not SqlParameter sqlParameter)
            {
                throw new InvalidOperationException(
                    "SQL Server natural-key lookup parameter configuration requires a SqlParameter instance."
                );
            }

            sqlParameter.SqlDbType = SqlDbType.NVarChar;
            sqlParameter.Size = -1;
        });

    private static string KeyName(int keyIndex) =>
        "k" + (keyIndex + 1).ToString(CultureInfo.InvariantCulture);

    private static string KeyColumn(int keyIndex) => $"{KeysAlias}.{KeyName(keyIndex)}";

    private static string Column(string alias, DbColumnName column) =>
        $"{alias}.{QuoteIdentifier(column.Value)}";

    private static string SmallintLiteral(short value) =>
        $"CAST({value.ToString(CultureInfo.InvariantCulture)} AS smallint)";

    private static string QuoteTable(DbTableName table) =>
        $"{QuoteIdentifier(table.Schema.Value)}.{QuoteIdentifier(table.Name)}";

    private static string QuoteIdentifier(string identifier) =>
        "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]";

    /// <summary>
    /// The type of one key and its OPENJSON column type. Text is compared under the identity text collation.
    /// </summary>
    private sealed record KeyType(RelationalScalarType ScalarType, string SqlType)
    {
        public static KeyType DescriptorUri { get; } =
            ForScalar(
                new RelationalScalarType(
                    ScalarKind.String,
                    NaturalKeyLookupLimits.MaxMssqlDescriptorUriProbeLength
                )
            );

        public bool IsText => ScalarType.Kind is ScalarKind.String;

        public static KeyType ForScalar(RelationalScalarType scalarType) =>
            new(
                scalarType,
                scalarType.Kind switch
                {
                    ScalarKind.String => scalarType.MaxLength is { } maxLength
                        ? $"nvarchar({maxLength.ToString(CultureInfo.InvariantCulture)})"
                        : "nvarchar(max)",
                    ScalarKind.Int16 => "smallint",
                    ScalarKind.Int32 => "int",
                    ScalarKind.Int64 => "bigint",
                    ScalarKind.Decimal when scalarType.Decimal is { } decimalType =>
                        $"decimal({decimalType.Precision.ToString(CultureInfo.InvariantCulture)}, "
                            + $"{decimalType.Scale.ToString(CultureInfo.InvariantCulture)})",
                    ScalarKind.Boolean => "bit",
                    ScalarKind.Date => "date",
                    ScalarKind.DateTime => "datetime2(7)",
                    ScalarKind.Time => "time(7)",
                    _ => throw new InvalidOperationException(
                        $"Scalar kind '{scalarType.Kind}' is not supported by the SQL Server natural-key lookup."
                    ),
                }
            );
    }
}
