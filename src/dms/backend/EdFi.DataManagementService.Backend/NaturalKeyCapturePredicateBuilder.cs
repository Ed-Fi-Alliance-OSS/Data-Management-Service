// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Data.SqlTypes;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Core.External.Model;

namespace EdFi.DataManagementService.Backend;

/// <summary>
/// Writes the own-natural-key subselect behind
/// <see cref="RelationalWriteTargetLookupSupport.BuildNaturalKeyCaptureTarget"/>. Aliases are <c>root</c> for
/// the resource's root table, <c>tN</c> for referenced targets, <c>xN</c> for descriptor lookups, <c>kN</c> for
/// SQL Server lookup links and <c>nk</c> for the SQL Server root link, so none collides with the capture
/// statement's <c>d</c>. Parameters are plain scalars named <c>@nkN</c>.
/// </summary>
/// <remarks>
/// On PostgreSQL every reference and descriptor lookup is a scalar subselect nested where its value is
/// compared. On SQL Server each lookup is instead registered as a one-row link,
/// <c>(SELECT &lt;subselect&gt; AS [Id]) kN</c>, and compared through <c>kN.[Id]</c>, so the capture can
/// resolve every lookup before it reads the root table (<see cref="LookupChainSql"/>). A reference builds its
/// own key predicates before it registers, so a descriptor inside a referenced identity registers ahead of the
/// reference that uses it.
/// </remarks>
internal sealed class NaturalKeyCapturePredicateBuilder
{
    private const string RootAlias = "root";
    private const string ParameterPrefix = "@nk";
    private const string LookupLinkColumn = "Id";

    private static readonly string MssqlIdentityCollation = IdentityEqualityContract
        .SqlServer
        .IdentityTextCollation
        ?? throw new InvalidOperationException("The SQL Server identity text collation is not defined.");

    private readonly MappingSet _mappingSet;
    private readonly SqlDialect _dialect;
    private readonly IReadOnlyList<DocumentReferenceBinding> _documentReferenceBindings;
    private readonly OwnNaturalKeyProbe _probe;
    private readonly Dictionary<string, string> _valuesByPath;
    private readonly List<RelationalParameter> _parameters = [];

    private readonly List<string> _lookupLinks = [];

    private int _targetAliasCount;
    private int _descriptorAliasCount;

    public NaturalKeyCapturePredicateBuilder(
        MappingSet mappingSet,
        IReadOnlyList<DocumentReferenceBinding> documentReferenceBindings,
        OwnNaturalKeyProbe probe,
        DocumentIdentity documentIdentity
    )
    {
        _mappingSet = mappingSet;
        _dialect = mappingSet.Key.Dialect;
        _documentReferenceBindings = documentReferenceBindings;
        _probe = probe;
        _valuesByPath = IndexIdentityValues(probe, documentIdentity);

        if (_dialect is not (SqlDialect.Pgsql or SqlDialect.Mssql))
        {
            throw new NotSupportedException(
                $"Relational POST capture predicate does not support SQL dialect '{_dialect}'."
            );
        }
    }

    public IReadOnlyList<RelationalParameter> Parameters => _parameters;

    /// <summary>
    /// The SQL Server lookup links in dependency order, joined with <c>CROSS APPLY</c>, or
    /// <see langword="null"/> on PostgreSQL and when the key holds no reference or descriptor. Read it only
    /// after <see cref="TryBuildRootSubselect"/> returned <see langword="true"/>.
    /// </summary>
    public string? LookupChainSql =>
        _lookupLinks.Count == 0 ? null : string.Join("\nCROSS APPLY ", _lookupLinks);

    /// <summary>
    /// Writes <c>(SELECT root.DocumentId FROM &lt;RootTable&gt; root WHERE ...)</c>, or returns
    /// <see langword="false"/> when a request value cannot be stored, so no row can match.
    /// </summary>
    public bool TryBuildRootSubselect([NotNullWhen(true)] out string? subselect)
    {
        subselect = null;
        List<string> predicates = [];
        HashSet<int> writtenReferenceIndexes = [];

        // Key-unified identity paths can share a column. A (column, value) pair is written once; two different
        // values for one column both stay, so the conflicting request matches nothing.
        HashSet<(string Column, string Value)> writtenValues = [];

        foreach (var keyColumn in _probe.KeyColumns)
        {
            string? operand;

            switch (keyColumn.Binding)
            {
                case NaturalKeyProbeKeyBinding.DocumentReference reference:
                    // Every identity part of one reference shares the reference's _DocumentId column.
                    if (!writtenReferenceIndexes.Add(reference.DocumentReferenceBindingIndex))
                    {
                        continue;
                    }

                    operand = TryBuildReferenceSubselect(reference.DocumentReferenceBindingIndex);
                    break;
                default:
                    var rawValue = ValueAt(keyColumn.IdentityJsonPath.Canonical);

                    if (!writtenValues.Add((keyColumn.Column.Value, rawValue)))
                    {
                        continue;
                    }

                    operand = TryBuildValueOperand(keyColumn, rawValue, _probe.Resource);
                    break;
            }

            if (operand is null)
            {
                return false;
            }

            predicates.Add($"{Column(RootAlias, keyColumn.Column.Value)} = {operand}");
        }

        subselect = Subselect(
            Column(RootAlias, _probe.DocumentIdColumn.Value),
            _probe.RootTable,
            RootAlias,
            predicates
        );
        return true;
    }

    public string Column(string alias, string column) => $"{alias}.{Quote(column)}";

    /// <summary>
    /// Maps each key of the referenced target to the reference's identity binding with the same target
    /// identity path, and reads the value at that binding's reference path. One reference path can feed two
    /// key-unified target columns, which is why the mapping goes through the binding, not the path name.
    /// </summary>
    private string? TryBuildReferenceSubselect(int documentReferenceBindingIndex)
    {
        var binding = _documentReferenceBindings[documentReferenceBindingIndex];
        var target = _mappingSet.NaturalKeyProbeTargets.TryGetValue(binding.TargetResource, out var probe)
            ? probe
            : throw new InvalidOperationException(
                $"Identity reference target '{RelationalWriteSupport.FormatResource(binding.TargetResource)}' of "
                    + $"'{RelationalWriteSupport.FormatResource(_probe.Resource)}' has no compiled natural-key probe."
            );
        var alias = "t" + (++_targetAliasCount).ToString(CultureInfo.InvariantCulture);
        List<string> predicates = [];
        HashSet<(string Column, string Value)> writtenValues = [];

        foreach (var keyColumn in target.KeyColumns)
        {
            var identityBinding = binding.IdentityBindings.FirstOrDefault(identityBinding =>
                identityBinding.IdentityJsonPath.Canonical == keyColumn.IdentityJsonPath.Canonical
            )
                ?? throw new InvalidOperationException(
                    $"Reference '{binding.ReferenceObjectPath.Canonical}' of "
                        + $"'{RelationalWriteSupport.FormatResource(_probe.Resource)}' has no identity binding for "
                        + $"target key '{keyColumn.IdentityJsonPath.Canonical}'."
                );
            var rawValue = ValueAt(identityBinding.ReferenceJsonPath.Canonical);

            if (!writtenValues.Add((keyColumn.Column.Value, rawValue)))
            {
                continue;
            }

            var operand = TryBuildValueOperand(keyColumn, rawValue, target.Resource);

            if (operand is null)
            {
                return null;
            }

            predicates.Add($"{Column(alias, keyColumn.Column.Value)} = {operand}");
        }

        return Lookup(
            Subselect(Column(alias, target.DocumentIdColumn.Value), target.Table, alias, predicates)
        );
    }

    private string? TryBuildValueOperand(
        NaturalKeyProbeKeyColumn keyColumn,
        string rawValue,
        QualifiedResourceName owner
    ) =>
        keyColumn.Binding switch
        {
            NaturalKeyProbeKeyBinding.Scalar scalar => TryBuildScalarOperand(scalar.ScalarType, rawValue),
            NaturalKeyProbeKeyBinding.Descriptor descriptor => TryBuildDescriptorSubselect(
                descriptor.DescriptorResource,
                rawValue
            ),
            _ => throw new InvalidOperationException(
                $"Natural-key probe for '{RelationalWriteSupport.FormatResource(owner)}' has an unsupported "
                    + $"binding '{keyColumn.Binding.GetType().Name}' on '{keyColumn.IdentityJsonPath.Canonical}'."
            ),
        };

    /// <summary>
    /// Binds a scalar key value declared as its key column on SQL Server, or returns <see langword="null"/>
    /// when no stored row can equal it.
    /// </summary>
    /// <remarks>
    /// A SQL Server decimal parameter is rounded to its column's scale, the way an assignment to the column
    /// rounds. This predicate compares rather than stores, so rounding <c>1.239</c> to <c>1.24</c> would turn
    /// today's miss against a stored <c>1.24</c> into a match, and a create into an update of another
    /// document. A value the column cannot hold exactly cannot equal any stored value, so it is a definite
    /// miss instead.
    /// </remarks>
    private string? TryBuildScalarOperand(RelationalScalarType scalarType, string rawValue)
    {
        var value = NaturalKeyValueConverter.ConvertScalar(_dialect, rawValue, scalarType);

        if (value is null)
        {
            return null;
        }

        if (
            _dialect is SqlDialect.Mssql
            && value is decimal decimalValue
            && scalarType.Decimal is { Precision: var precision, Scale: var scale }
            && !IsExactAt(decimalValue, precision, scale)
        )
        {
            return null;
        }

        return AddParameter(value, MssqlParameterDeclarations.For(scalarType));
    }

    /// <summary>
    /// Whether <paramref name="value"/> fits <c>decimal(precision, scale)</c> without rounding, by the
    /// conversion the SQL Server binding applies.
    /// </summary>
    private static bool IsExactAt(decimal value, int precision, int scale) =>
        MssqlParameterDeclarations.TryConvertDecimal(value, precision, scale, out var converted)
        && (converted == new SqlDecimal(value)).IsTrue;

    /// <summary>
    /// Resolves a descriptor URI to its <c>int DescriptorId</c> with the same fold the descriptor's unique
    /// index uses, so the lookup seeks <c>UX_Descriptor_UriLowered_ResourceKeyId</c>.
    /// </summary>
    private string? TryBuildDescriptorSubselect(QualifiedResourceName descriptorResource, string uri)
    {
        if (
            !NaturalKeyValueConverter.FitsDescriptorUri(_dialect, uri)
            || (_dialect == SqlDialect.Pgsql && uri.Contains('\0'))
        )
        {
            return null;
        }

        var descriptorProbe = _mappingSet.DescriptorProbeTarget;
        var alias = "x" + (++_descriptorAliasCount).ToString(CultureInfo.InvariantCulture);
        var foldPredicate = BuildDescriptorUriFoldPredicate(
            _dialect,
            descriptorProbe,
            alias,
            AddParameter(
                uri,
                MssqlParameterDeclarations.ForString(NaturalKeyLookupLimits.MaxMssqlDescriptorUriProbeLength)
            )
        );
        var resourceKeyId = RelationalWriteSupport.GetResourceKeyIdOrThrow(_mappingSet, descriptorResource);

        return Lookup(
            Subselect(
                Column(alias, descriptorProbe.DescriptorIdColumn.Value),
                descriptorProbe.DescriptorTable,
                alias,
                [
                    foldPredicate,
                    $"{Column(alias, descriptorProbe.ResourceKeyIdColumn.Value)} = "
                        + $"CAST({resourceKeyId.ToString(CultureInfo.InvariantCulture)} AS smallint)",
                ]
            )
        );
    }

    /// <summary>
    /// Returns the operand that compares a lookup's result. On PostgreSQL it is the scalar subselect itself. On
    /// SQL Server the subselect becomes the next link, <c>(SELECT &lt;subselect&gt; AS [Id]) kN</c>, and the
    /// operand is <c>kN.[Id]</c>. The link stays a scalar subselect, so a lookup that matches more than one row
    /// still fails the statement.
    /// </summary>
    private string Lookup(string subselect)
    {
        if (_dialect is not SqlDialect.Mssql)
        {
            return subselect;
        }

        var alias = "k" + (_lookupLinks.Count + 1).ToString(CultureInfo.InvariantCulture);
        _lookupLinks.Add($"(SELECT {subselect} AS {Quote(LookupLinkColumn)}) {alias}");
        return Column(alias, LookupLinkColumn);
    }

    /// <summary>
    /// Adds the next <c>@nkN</c> parameter. The configurator declares it on SQL Server and does nothing on
    /// PostgreSQL.
    /// </summary>
    private string AddParameter(object value, Action<DbParameter> configureParameter)
    {
        var name = ParameterPrefix + (_parameters.Count + 1).ToString(CultureInfo.InvariantCulture);
        _parameters.Add(new RelationalParameter(name, value, configureParameter));
        return name;
    }

    private string Subselect(
        string selectColumn,
        DbTableName table,
        string alias,
        IReadOnlyList<string> predicates
    ) => $"(SELECT {selectColumn} FROM {QuoteTable(table)} {alias} WHERE {string.Join(" AND ", predicates)})";

    private string ValueAt(string identityJsonPath) =>
        _valuesByPath.TryGetValue(identityJsonPath, out var value)
            ? value
            : throw new InvalidOperationException(
                $"Identity of '{RelationalWriteSupport.FormatResource(_probe.Resource)}' is missing path "
                    + $"'{identityJsonPath}'."
            );

    /// <summary>
    /// Compares the descriptor row aliased <paramref name="alias"/> to a whole-URI expression (a parameter, or
    /// a tracked-change <c>namespace#codeValue</c> from <see cref="BuildTrackedDescriptorUri"/>), folding the
    /// expression exactly as <c>UX_Descriptor_UriLowered_ResourceKeyId</c> folds the stored URI: PostgreSQL
    /// lowers both sides under <see cref="DescriptorProbeTarget.PostgresqlUriFoldCollation"/>, matching the
    /// expression index; SQL Server compares the indexed <see cref="DescriptorProbeTarget.MssqlUriLoweredColumn"/>
    /// to the expression collated under the identity collation inside <c>LOWER</c>. Every descriptor probe uses
    /// this one predicate, so no request can miss a probe yet violate the index.
    /// </summary>
    internal static string BuildDescriptorUriFoldPredicate(
        SqlDialect dialect,
        DescriptorProbeTarget descriptorProbe,
        string alias,
        string uriExpression
    )
    {
        string Column(string column) => $"{alias}.{QuoteIdentifier(dialect, column)}";

        return dialect switch
        {
            SqlDialect.Pgsql => $"lower(({Column(descriptorProbe.NamespaceColumn.Value)} || '#' || "
                + $"{Column(descriptorProbe.CodeValueColumn.Value)}) COLLATE {PostgresqlFoldCollation}) "
                + $"= lower({uriExpression} COLLATE {PostgresqlFoldCollation})",
            SqlDialect.Mssql => $"{Column(DescriptorProbeTarget.MssqlUriLoweredColumn)} "
                + $"= LOWER({uriExpression} COLLATE {MssqlIdentityCollation})",
            _ => throw new NotSupportedException(
                $"Relational descriptor URI probe does not support SQL dialect '{dialect}'."
            ),
        };
    }

    /// <summary>
    /// Reconstructs the whole descriptor URI <c>namespace#codeValue</c> from the namespace and code value
    /// columns of the row aliased <paramref name="alias"/>, typically a tracked-change row's old values. A null
    /// component makes the URI null, so no fold over it can match.
    /// </summary>
    internal static string BuildTrackedDescriptorUri(
        SqlDialect dialect,
        string alias,
        DbColumnName namespaceColumn,
        DbColumnName codeValueColumn
    )
    {
        string Column(DbColumnName column) => $"{alias}.{QuoteIdentifier(dialect, column.Value)}";

        return dialect switch
        {
            SqlDialect.Pgsql => $"({Column(namespaceColumn)} || '#' || {Column(codeValueColumn)})",
            SqlDialect.Mssql => $"({Column(namespaceColumn)} + N'#' + {Column(codeValueColumn)})",
            _ => throw new NotSupportedException(
                $"Relational descriptor URI does not support SQL dialect '{dialect}'."
            ),
        };
    }

    /// <summary>
    /// Compares two whole-URI expressions under the same per-engine fold as
    /// <see cref="BuildDescriptorUriFoldPredicate"/>, for comparisons where neither side is a live
    /// <c>dms.Descriptor</c> row (for example two tracked-change rows): PostgreSQL lowers both sides under
    /// <see cref="DescriptorProbeTarget.PostgresqlUriFoldCollation"/>; SQL Server collates both sides under the
    /// identity collation inside <c>LOWER</c>.
    /// </summary>
    internal static string BuildTrackedDescriptorUriFoldPredicate(
        SqlDialect dialect,
        string leftUriExpression,
        string rightUriExpression
    ) =>
        dialect switch
        {
            SqlDialect.Pgsql => $"lower({leftUriExpression} COLLATE {PostgresqlFoldCollation}) "
                + $"= lower({rightUriExpression} COLLATE {PostgresqlFoldCollation})",
            SqlDialect.Mssql => $"LOWER({leftUriExpression} COLLATE {MssqlIdentityCollation}) "
                + $"= LOWER({rightUriExpression} COLLATE {MssqlIdentityCollation})",
            _ => throw new NotSupportedException(
                $"Relational descriptor URI comparison does not support SQL dialect '{dialect}'."
            ),
        };

    internal static string QuoteIdentifier(SqlDialect dialect, string identifier) =>
        dialect switch
        {
            SqlDialect.Pgsql => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"",
            SqlDialect.Mssql => "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]",
            _ => throw new NotSupportedException($"Relational SQL does not support SQL dialect '{dialect}'."),
        };

    private static string PostgresqlFoldCollation =>
        "\"" + DescriptorProbeTarget.PostgresqlUriFoldCollation + "\"";

    private string Quote(string identifier) => QuoteIdentifier(_dialect, identifier);

    private string QuoteTable(DbTableName table) => $"{Quote(table.Schema.Value)}.{Quote(table.Name)}";

    /// <summary>
    /// Indexes the request identity by path and requires it to carry exactly the own probe's identity paths.
    /// </summary>
    private static Dictionary<string, string> IndexIdentityValues(
        OwnNaturalKeyProbe probe,
        DocumentIdentity documentIdentity
    )
    {
        Dictionary<string, string> valuesByPath = new(StringComparer.Ordinal);

        foreach (var element in documentIdentity.DocumentIdentityElements)
        {
            if (!valuesByPath.TryAdd(element.IdentityJsonPath.Value, element.IdentityValue))
            {
                throw new InvalidOperationException(
                    $"Identity of '{RelationalWriteSupport.FormatResource(probe.Resource)}' repeats path "
                        + $"'{element.IdentityJsonPath.Value}'."
                );
            }
        }

        var probePaths = probe
            .KeyColumns.Select(keyColumn => keyColumn.IdentityJsonPath.Canonical)
            .ToHashSet(StringComparer.Ordinal);

        if (!probePaths.SetEquals(valuesByPath.Keys))
        {
            throw new InvalidOperationException(
                $"Identity of '{RelationalWriteSupport.FormatResource(probe.Resource)}' carries paths "
                    + $"[{string.Join(", ", valuesByPath.Keys.Order(StringComparer.Ordinal))}] but its own "
                    + $"natural-key probe declares [{string.Join(", ", probePaths.Order(StringComparer.Ordinal))}]."
            );
        }

        return valuesByPath;
    }
}
