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
public class Given_PgsqlPlanDialect
{
    private static readonly DbTableName RootTable = new(new DbSchemaName("edfi"), "School");
    private PgsqlPlanDialect _dialect = null!;
    private SqlWriter _writer = null!;
    private KeysetTableContract _keyset = null!;

    [SetUp]
    public void Setup()
    {
        _dialect = new PgsqlPlanDialect();
        _writer = new SqlWriter(SqlDialectFactory.Create(SqlDialect.Pgsql));
        _keyset = KeysetTableConventions.GetKeysetTableContract(SqlDialect.Pgsql);
    }

    [Test]
    public void It_should_report_single_document_hydration_support()
    {
        _dialect.Dialect.Should().Be(SqlDialect.Pgsql);
        _dialect.DisplayName.Should().Be("PostgreSQL");
        _dialect.SupportsSingleDocumentHydration.Should().BeTrue();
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
                    d."DocumentId",
                    d."DocumentUuid",
                    d."ContentVersion",
                    r."ContentLastModifiedAt",
                    d."ResourceKeyId"
                FROM (SELECT u."DocumentId", CASE WHEN CAST(@page_document_ids AS bigint[]) IS NULL THEN NULL ELSE CAST(u."Ordinal" - 1 AS int) END AS "Ordinal" FROM unnest(COALESCE(CAST(@page_document_ids AS bigint[]), CAST(string_to_array(current_setting('dms.page_keyset', true), ',') AS bigint[]))) WITH ORDINALITY AS u("DocumentId", "Ordinal")) k
                INNER JOIN "dms"."Document" d ON d."DocumentId" = k."DocumentId"
                INNER JOIN "edfi"."School" r ON r."DocumentId" = d."DocumentId"
                ORDER BY COALESCE(k."Ordinal", d."DocumentId"), d."DocumentId"
                ;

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
                    d."DocumentId",
                    d."DocumentUuid",
                    d."ContentVersion",
                    r."ContentLastModifiedAt",
                    d."ResourceKeyId"
                FROM "dms"."Document" d
                INNER JOIN "edfi"."School" r ON r."DocumentId" = d."DocumentId"
                WHERE d."DocumentId" = @DocumentId
                ORDER BY d."DocumentId";

                """
            );
    }
}
