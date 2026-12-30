// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Plans;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Plans.Tests.Unit;

[TestFixture]
public class Given_MssqlPlanDialect
{
    private static readonly DbTableName RootTable = new(new DbSchemaName("edfi"), "School");
    private IPlanSqlDialect _dialect = null!;
    private SqlWriter _writer = null!;
    private KeysetTableContract _keyset = null!;

    [SetUp]
    public void Setup()
    {
        _dialect = PlanSqlDialectFactory.Create(SqlDialect.Mssql);
        _writer = new SqlWriter(SqlDialectFactory.Create(SqlDialect.Mssql));
        _keyset = KeysetTableConventions.GetKeysetTableContract(SqlDialect.Mssql);
    }

    [Test]
    public void It_should_report_single_document_hydration_support()
    {
        _dialect.Dialect.Should().Be(SqlDialect.Mssql);
        _dialect.DisplayName.Should().Be("SQL Server");
        _dialect.SupportsSingleDocumentHydration.Should().BeTrue();
    }

    [Test]
    public void It_should_emit_canonical_keyset_temp_table_ddl()
    {
        MssqlPlanDialect.AppendCreateKeysetTempTable(_writer, _keyset);

        _writer
            .ToString()
            .Should()
            .Be(
                """
                IF OBJECT_ID('tempdb..[#page]') IS NOT NULL
                    DROP TABLE [#page];
                CREATE TABLE [#page] ([DocumentId] bigint PRIMARY KEY, [Ordinal] int NULL);

                """
            );
    }

    [Test]
    public void It_should_refuse_a_keyset_whose_relation_is_not_the_page_temp_table()
    {
        // A physical table named #page is still the wrong relation: the type must match as well as the name.
        var physicalKeyset = _keyset with
        {
            Table = new SqlRelationRef.PhysicalTable(new DbTableName(new DbSchemaName("dbo"), "#page")),
        };

        var act = () => MssqlPlanDialect.AppendCreateKeysetTempTable(_writer, physicalKeyset);

        act.Should().Throw<InvalidOperationException>().WithMessage("*TempTable { Name = #page }*");
        _writer.ToString().Should().BeEmpty();
    }

    [Test]
    public void It_should_emit_canonical_document_metadata_select()
    {
        _dialect.AppendDocumentMetadataSelect(_writer, _keyset, RootTable);

        _writer
            .ToString()
            .Should()
            .Be(
                """
                SELECT
                    d.[DocumentId],
                    d.[DocumentUuid],
                    d.[ContentVersion],
                    r.[ContentLastModifiedAt],
                    d.[ResourceKeyId]
                FROM [#page] k
                INNER JOIN [dms].[Document] d WITH (FORCESEEK) ON d.[DocumentId] = k.[DocumentId]
                INNER JOIN [edfi].[School] r WITH (FORCESEEK) ON r.[DocumentId] = d.[DocumentId]
                ORDER BY COALESCE(k.[Ordinal], d.[DocumentId]), d.[DocumentId]
                OPTION (FORCE ORDER, LOOP JOIN);

                """
            );
    }

    [Test]
    public void It_should_emit_single_document_metadata_select()
    {
        _dialect.AppendSingleDocumentMetadataSelect(
            _writer,
            HydrationSqlConventions.SingleDocumentIdParameterName,
            RootTable
        );

        _writer
            .ToString()
            .Should()
            .Be(
                """
                SELECT
                    d.[DocumentId],
                    d.[DocumentUuid],
                    d.[ContentVersion],
                    r.[ContentLastModifiedAt],
                    d.[ResourceKeyId]
                FROM [dms].[Document] d
                INNER JOIN [edfi].[School] r ON r.[DocumentId] = d.[DocumentId]
                WHERE d.[DocumentId] = @DocumentId
                ORDER BY d.[DocumentId];

                """
            );
    }
}
