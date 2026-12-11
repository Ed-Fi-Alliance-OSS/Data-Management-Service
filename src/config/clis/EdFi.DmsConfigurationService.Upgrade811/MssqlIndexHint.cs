// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Globalization;
using Dapper;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace EdFi.DmsConfigurationService.Upgrade811;

internal sealed class MssqlIndexHint : TSqlFragmentVisitor
{
    internal sealed record Dependency(
        int Pos,
        int IndexId,
        int OwnerId,
        int ReferencedId,
        int ModuleId,
        bool QuotedIdentifier,
        string? Definition
    );

    private sealed record Operand(
        SchemaObjectName Table,
        string? IndexName,
        int? IndexId,
        string? Exposed,
        string? Target
    );

    private readonly List<Operand> _hints = [];
    private readonly Dictionary<SchemaObjectName, string[]> _inScopeCtes = [];

    public override void Visit(NamedTableReference node) => AddHints(node, node.TableHints);

    public override void Visit(StatementWithCtesAndXmlNamespaces node)
    {
        var options = node.OptimizerHints.OfType<TableHintsOptimizerHint>().ToArray();
        var ctes = node.WithCtesAndXmlNamespaces?.CommonTableExpressions;
        if (options.Length == 0 && ctes is not { Count: > 0 })
        {
            return;
        }
        var tables = new TableReferences();
        node.Accept(tables);
        if (ctes is { Count: > 0 })
        {
            var names = ctes.Select(cte => cte.ExpressionName.Value).ToArray();
            foreach (var table in tables.References.Where(table => table.SchemaObject.Identifiers.Count == 1))
            {
                _inScopeCtes[table.SchemaObject] = names;
            }
        }
        // OPTION (TABLE HINT(...)) refers to the exposed table name or alias in this statement.
        foreach (var option in options)
        {
            string target = DelimitedName(option.ObjectName);
            foreach (var table in tables.References)
            {
                string exposed = table.Alias is null
                    ? DelimitedName(table.SchemaObject)
                    : Identifier.EncodeIdentifier(table.Alias.Value);
                AddHints(table, option.TableHints, exposed, target);
            }
        }
    }

    private sealed class TableReferences : TSqlFragmentVisitor
    {
        internal List<NamedTableReference> References { get; } = [];

        public override void Visit(NamedTableReference node) => References.Add(node);
    }

    private static string DelimitedName(SchemaObjectName name) =>
        string.Join(".", name.Identifiers.Select(part => Identifier.EncodeIdentifier(part.Value)));

    private void AddHints(
        NamedTableReference table,
        IList<TableHint> hints,
        string? exposed = null,
        string? target = null
    )
    {
        foreach (var hint in hints)
        {
            switch (hint)
            {
                case IndexTableHint index:
                    foreach (var operand in index.IndexValues)
                    {
                        AddOperand(operand);
                    }
                    break;
                case ForceSeekTableHint seek:
                    AddOperand(seek.IndexValue);
                    break;
            }
        }

        void AddOperand(IdentifierOrValueExpression? operand)
        {
            if (operand?.Identifier is { } name)
            {
                _hints.Add(new(table.SchemaObject, name.Value, null, exposed, target));
            }
            else if (
                operand?.ValueExpression is IntegerLiteral literal
                && int.TryParse(literal.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int id)
            )
            {
                _hints.Add(new(table.SchemaObject, null, id, exposed, target));
            }
        }
    }

    internal static int? FindDependentIndex(
        DbConnection connection,
        DbTransaction? transaction,
        IEnumerable<Dependency> dependencies
    )
    {
        // A catalog dependency or an unreadable definition already prevents the drop.
        var known = dependencies.FirstOrDefault(row => row.Definition is null);
        if (known is not null)
        {
            return known.Pos;
        }

        foreach (var module in dependencies.GroupBy(row => row.ModuleId))
        {
            var first = module.First();
            var parser = new TSql170Parser(first.QuotedIdentifier);
            using var reader = new StringReader(first.Definition!);
            var tree = parser.Parse(reader, out var errors);
            if (errors.Count != 0)
            {
                return first.Pos;
            }
            var visitor = new MssqlIndexHint();
            tree.Accept(visitor);
            var owners = module.Select(row => row.OwnerId).Distinct().ToArray();
            foreach (var hint in visitor._hints)
            {
                // SQL Server compares identifiers. A binding can point to the owner or its synonym.
                // If the catalog cannot bind the table (e.g. a CTE), retain every matching candidate.
                var matches = connection.Query<(int OwnerId, int IndexId, int? ReferencedId)>(
                    """
                    SELECT i.object_id, i.index_id, d.referenced_id FROM sys.indexes i
                    LEFT JOIN sys.sql_expression_dependencies d ON d.referencing_id = @ModuleId
                        AND d.referenced_class = 1 AND d.referenced_entity_name = @Name
                        -- A same-named table in another statement cannot bind a CTE reference here.
                        AND @Name COLLATE CATALOG_DEFAULT NOT IN @CteNames
                        AND d.referenced_schema_name IS NOT DISTINCT FROM NULLIF(@Schema, N'')
                        AND d.referenced_database_name IS NOT DISTINCT FROM NULLIF(@Database, N'')
                        AND d.referenced_server_name IS NOT DISTINCT FROM NULLIF(@Server, N'')
                    WHERE i.object_id IN @Owners AND (i.name = @IndexName OR i.index_id = @IndexId)
                      AND @Exposed COLLATE CATALOG_DEFAULT IS NOT DISTINCT FROM @Target
                    """,
                    new
                    {
                        first.ModuleId,
                        Owners = owners,
                        CteNames = visitor._inScopeCtes.GetValueOrDefault(hint.Table, []),
                        hint.IndexName,
                        hint.IndexId,
                        hint.Exposed,
                        hint.Target,
                        Name = hint.Table.BaseIdentifier.Value,
                        Schema = hint.Table.SchemaIdentifier?.Value,
                        Database = hint.Table.DatabaseIdentifier?.Value,
                        Server = hint.Table.ServerIdentifier?.Value,
                    },
                    transaction
                );
                var dependency = module.FirstOrDefault(row =>
                    matches.Any(match =>
                        row.OwnerId == match.OwnerId
                        && row.IndexId == match.IndexId
                        && (match.ReferencedId is null || match.ReferencedId == row.ReferencedId)
                    )
                );
                if (dependency is not null)
                {
                    return dependency.Pos;
                }
            }
        }
        return null;
    }
}
