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
    public void It_should_refuse_to_emit_keyset_temp_table_ddl()
    {
        var act = () => _dialect.AppendCreateKeysetTempTable(_writer, _keyset);

        act.Should()
            .Throw<NotSupportedException>()
            .WithMessage(
                "PostgreSQL hydration creates no keyset temp table; the page keyset is a relation over the "
                    + "transaction-local carrier or a bound bigint[]."
            );
        _writer.ToString().Should().BeEmpty();
    }

    [TestCase(false)]
    [TestCase(true)]
    public void It_should_refuse_to_emit_selected_id_output_or_returning_clauses(bool includeAnchorColumn)
    {
        const string ExpectedMessage =
            "PostgreSQL returns the selected page keys from the selecting statement, not from an insert's "
            + "OUTPUT/RETURNING clause.";

        var output = () => _dialect.AppendKeysetSelectedIdOutputClause(_writer, _keyset, includeAnchorColumn);
        var returning = () =>
            _dialect.AppendKeysetSelectedIdReturningClause(_writer, _keyset, includeAnchorColumn);

        output.Should().Throw<NotSupportedException>().WithMessage(ExpectedMessage);
        returning.Should().Throw<NotSupportedException>().WithMessage(ExpectedMessage);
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
                    d."DocumentId",
                    d."DocumentUuid",
                    d."ContentVersion",
                    r."ContentLastModifiedAt",
                    d."ResourceKeyId"
                FROM "dms"."Document" d
                INNER JOIN "edfi"."School" r ON r."DocumentId" = d."DocumentId"
                INNER JOIN (SELECT u."DocumentId", CASE WHEN CAST(@page_document_ids AS bigint[]) IS NULL THEN NULL ELSE CAST(u."Ordinal" - 1 AS int) END AS "Ordinal" FROM unnest(COALESCE(CAST(@page_document_ids AS bigint[]), CAST(string_to_array(current_setting('dms.page_keyset', true), ',') AS bigint[]))) WITH ORDINALITY AS u("DocumentId", "Ordinal")) k ON d."DocumentId" = k."DocumentId"
                ORDER BY COALESCE(k."Ordinal", d."DocumentId"), d."DocumentId";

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
