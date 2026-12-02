// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Plans;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

internal static class NamespaceAuthorizationCommandTestData
{
    public static readonly string LongProposedNamespace = "uri://ed-fi.org/" + new string('n', 239);

    private static readonly DbTableName _rootTable = new(new DbSchemaName("edfi"), "GradebookEntry");
    private static readonly DbColumnName _namespaceColumn = new("Namespace");
    private static readonly string[] _prefixes = ["uri://ed-fi.org/", "uri://gbisd.edu/"];

    /// <summary>
    /// The command a PUT's namespace authorization issues: a stored and a proposed check, with the dialect's
    /// prefix parameterization.
    /// </summary>
    public static RelationalCommand BuildCommand(SqlDialect dialect, string? proposedNamespace, bool isWrite)
    {
        NamespaceAuthorizationCheckSpec[] checks =
        [
            new(0, NamespaceAuthorizationCheckValueSource.Stored, _rootTable, _namespaceColumn),
            new(1, NamespaceAuthorizationCheckValueSource.Proposed, _rootTable, _namespaceColumn),
        ];
        var prefixParameterization = NamespacePrefixParameterizationFactory.Create(
            dialect,
            _prefixes,
            NamespaceAuthorizationSqlSpecDefaults.NamespacePrefixesParameterName
        );
        var sqlPlan = new NamespaceAuthorizationSqlCompiler(dialect).Compile(
            new NamespaceAuthorizationSqlSpec(
                checks,
                prefixParameterization,
                NamespaceAuthorizationSqlSpecDefaults.DocumentIdParameterName,
                NamespaceAuthorizationSqlSpecDefaults.ProposedNamespaceParameterName
            )
        );

        return NamespaceAuthorizationExecutor.BuildCommand(
            sqlPlan,
            new NamespaceAuthorizationExecutionRequest(
                NaturalKeyLookupTestMappingSets.Ds52(dialect),
                DocumentId: 345L,
                proposedNamespace,
                checks,
                prefixParameterization,
                isWrite
            )
        );
    }

    public static IEnumerable<string?> ProposedNamespaces() => [null, "", LongProposedNamespace];
}

/// <summary>
/// On SQL Server writes, the namespace prefix patterns and the proposed namespace declare
/// <c>nvarchar(max)</c> whatever their values, so a write's authorization batch reuses one cached plan.
/// </summary>
[TestFixture]
[Parallelizable]
public class Given_Mssql_Namespace_Authorization_Write_Parameters
{
    private static readonly (SqlDbType, int, byte, byte) _nvarcharMax = (SqlDbType.NVarChar, -1, 0, 0);

    [TestCaseSource(
        typeof(NamespaceAuthorizationCommandTestData),
        nameof(NamespaceAuthorizationCommandTestData.ProposedNamespaces)
    )]
    public void It_declares_the_proposed_namespace_as_nvarchar_max(string? proposedNamespace)
    {
        var command = NamespaceAuthorizationCommandTestData.BuildCommand(
            SqlDialect.Mssql,
            proposedNamespace,
            isWrite: true
        );

        var proposed = command.Parameters.Single(parameter => parameter.Name == "@proposedNamespace");
        MssqlParameterDeclarationTestSupport.Declaration(proposed).Should().Be(_nvarcharMax);
        proposed.Value.Should().Be(proposedNamespace);
    }

    [Test]
    public void It_declares_every_prefix_pattern_as_nvarchar_max()
    {
        var declarations = MssqlParameterDeclarationTestSupport.Declarations(
            NamespaceAuthorizationCommandTestData.BuildCommand(SqlDialect.Mssql, "uri://ed-fi.org/a", true)
        );

        declarations
            .Where(declaration => declaration.Key.StartsWith("@namespacePrefixes_", StringComparison.Ordinal))
            .Select(declaration => declaration.Value)
            .Should()
            .HaveCount(2)
            .And.AllBeEquivalentTo(_nvarcharMax);
    }

    [Test]
    public void It_leaves_the_document_id_to_sql_client_inference()
    {
        var command = NamespaceAuthorizationCommandTestData.BuildCommand(
            SqlDialect.Mssql,
            "uri://ed-fi.org/a",
            isWrite: true
        );

        command
            .Parameters.Single(parameter => parameter.Name == "@documentId")
            .ConfigureParameter.Should()
            .BeNull();
    }
}

/// <summary>
/// GET-by-ID uses the same command builder but keeps its declarations: the ticket leaves read paths
/// unchanged, so only a write request opts into the SQL Server declarations.
/// </summary>
[TestFixture]
[Parallelizable]
public class Given_Mssql_Namespace_Authorization_Read_Parameters
{
    [Test]
    public void It_adds_no_configurator_to_the_prefix_patterns()
    {
        var command = NamespaceAuthorizationCommandTestData.BuildCommand(
            SqlDialect.Mssql,
            proposedNamespace: null,
            isWrite: false
        );

        command
            .Parameters.Where(parameter => parameter.Name != "@proposedNamespace")
            .Should()
            .HaveCount(3)
            .And.OnlyContain(parameter => parameter.ConfigureParameter == null);
    }

    [TestCaseSource(
        typeof(NamespaceAuthorizationCommandTestData),
        nameof(NamespaceAuthorizationCommandTestData.ProposedNamespaces)
    )]
    public void It_only_types_the_proposed_namespace_as_a_string(string? proposedNamespace)
    {
        var command = NamespaceAuthorizationCommandTestData.BuildCommand(
            SqlDialect.Mssql,
            proposedNamespace,
            isWrite: false
        );
        var proposed = command.Parameters.Single(parameter => parameter.Name == "@proposedNamespace");
        var onlyTyped = new SqlParameter
        {
            ParameterName = proposed.Name,
            Value = (object?)proposedNamespace ?? DBNull.Value,
            DbType = DbType.String,
        };

        MssqlParameterDeclarationTestSupport
            .Declaration(proposed)
            .Should()
            .Be((onlyTyped.SqlDbType, onlyTyped.Size, onlyTyped.Precision, onlyTyped.Scale));
    }
}

/// <summary>
/// PostgreSQL binds a write's namespace parameters exactly as before: the proposed namespace is only typed as
/// a string (for 42P08), and the prefixes stay one text array.
/// </summary>
[TestFixture]
[Parallelizable]
public class Given_Postgresql_Namespace_Authorization_Write_Parameters
{
    [TestCaseSource(
        typeof(NamespaceAuthorizationCommandTestData),
        nameof(NamespaceAuthorizationCommandTestData.ProposedNamespaces)
    )]
    public void It_binds_every_parameter_as_a_read_does(string? proposedNamespace)
    {
        var write = NamespaceAuthorizationCommandTestData.BuildCommand(
            SqlDialect.Pgsql,
            proposedNamespace,
            isWrite: true
        );
        var read = NamespaceAuthorizationCommandTestData.BuildCommand(
            SqlDialect.Pgsql,
            proposedNamespace,
            isWrite: false
        );

        // The PostgreSQL prefixes bind as a new string[] per command, so compare structurally.
        write
            .Parameters.Select(parameter => MssqlParameterDeclarationTestSupport.DescribeNpgsql(parameter))
            .Should()
            .BeEquivalentTo(
                read.Parameters.Select(parameter =>
                    MssqlParameterDeclarationTestSupport.DescribeNpgsql(parameter)
                ),
                options => options.WithStrictOrdering()
            );
        MssqlParameterDeclarationTestSupport
            .DescribeNpgsql(write.Parameters.Single(parameter => parameter.Name == "@proposedNamespace"))
            .Item1.Should()
            .Be(DbType.String);
    }
}
