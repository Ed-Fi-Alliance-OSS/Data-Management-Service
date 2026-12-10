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
        int ReferencedId,
        int ModuleId,
        bool QuotedIdentifier,
        string? Definition
    );

    private sealed record Operand(SchemaObjectName Table, int IndexId, string? Exposed, string? Target);

    private readonly List<Operand> _hints = [];

    public override void Visit(NamedTableReference node) => AddHints(node, node.TableHints);

    // OPTION (TABLE HINT(...)) refers to the exposed table name or alias in this statement.
    public override void Visit(StatementWithCtesAndXmlNamespaces node)
    {
        var options = node.OptimizerHints.OfType<TableHintsOptimizerHint>().ToArray();
        if (options.Length == 0)
        {
            return;
        }
        var tables = new TableReferences();
        node.Accept(tables);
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
            if (
                operand?.ValueExpression is IntegerLiteral literal
                && int.TryParse(literal.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int id)
            )
            {
                _hints.Add(new(table.SchemaObject, id, exposed, target));
            }
        }
    }

    internal static int? FindDependentIndex(
        DbConnection connection,
        DbTransaction? transaction,
        IEnumerable<Dependency> dependencies
    )
    {
        // A catalog dependency, a named hint, or an unreadable definition already prevents the drop.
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
            foreach (var (table, indexId, exposed, target) in visitor._hints)
            {
                // Match the spelling used in the module to its catalog dependency under SQL Server's
                // identifier collation. The referenced object may be a synonym for the owning table.
                var references = connection.Query<int>(
                    """
                    SELECT DISTINCT referenced_id FROM sys.sql_expression_dependencies
                    WHERE referencing_id = @ModuleId AND referenced_class = 1 AND referenced_id IS NOT NULL
                      AND @Exposed IS NOT DISTINCT FROM @Target
                      AND referenced_entity_name = @Name
                      AND referenced_schema_name IS NOT DISTINCT FROM NULLIF(@Schema, N'')
                      AND referenced_database_name IS NOT DISTINCT FROM NULLIF(@Database, N'')
                      AND referenced_server_name IS NOT DISTINCT FROM NULLIF(@Server, N'')
                    """,
                    new
                    {
                        first.ModuleId,
                        Exposed = exposed,
                        Target = target,
                        Name = table.BaseIdentifier.Value,
                        Schema = table.SchemaIdentifier?.Value,
                        Database = table.DatabaseIdentifier?.Value,
                        Server = table.ServerIdentifier?.Value,
                    },
                    transaction
                );
                var dependency = module.FirstOrDefault(row =>
                    row.IndexId == indexId && references.Contains(row.ReferencedId)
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
