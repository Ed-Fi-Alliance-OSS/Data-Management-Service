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
public class Given_PlanSqlWriterExtensions
{
    private SqlWriter _writer = null!;

    [SetUp]
    public void Setup()
    {
        _writer = new SqlWriter(SqlDialectFactory.Create(SqlDialect.Pgsql));
    }

    [TestCase("offset")]
    [TestCase("_offset")]
    [TestCase("offset1")]
    [TestCase("OffsetName")]
    public void It_should_append_prefixed_parameter_placeholders_for_valid_bare_parameter_names(
        string bareName
    )
    {
        _writer.Append("SELECT ").AppendParameter(bareName);

        _writer.ToString().Should().Be($"SELECT @{bareName}");
    }

    [TestCase("")]
    [TestCase(" ")]
    [TestCase("@offset")]
    [TestCase("1offset")]
    [TestCase("offset-name")]
    public void It_should_reject_invalid_bare_parameter_names(string bareName)
    {
        var act = () => _writer.AppendParameter(bareName);

        act.Should().Throw<ArgumentException>().WithParameterName("bareName");
    }

    [TestCase("")]
    [TestCase(" ")]
    public void It_should_reject_whitespace_bare_parameter_names_with_specific_validation_message(
        string bareName
    )
    {
        var act = () => PlanSqlWriterExtensions.ValidateBareParameterName(bareName, "customName");

        act.Should()
            .Throw<ArgumentException>()
            .WithMessage("Parameter name cannot be null or whitespace.*")
            .WithParameterName("customName");
    }

    [Test]
    public void It_should_emit_multiline_where_with_uppercase_keywords_and_canonical_indentation()
    {
        _writer
            .AppendLine("SELECT r.\"DocumentId\"")
            .AppendLine("FROM \"edfi\".\"StudentSchoolAssociation\" r")
            .AppendWhereClause(["  r.\"SchoolId\" = @schoolId  ", "r.\"SchoolYear\" >= @schoolYear"])
            .AppendLine("ORDER BY r.\"DocumentId\" ASC");

        var sql = _writer.ToString();

        sql.Should()
            .Be(
                """
                SELECT r."DocumentId"
                FROM "edfi"."StudentSchoolAssociation" r
                WHERE
                    (r."SchoolId" = @schoolId)
                    AND (r."SchoolYear" >= @schoolYear)
                ORDER BY r."DocumentId" ASC

                """
            );
        sql.Should().NotContain("\r");
        sql.Split('\n').Should().OnlyContain(line => line.Length == 0 || !line.EndsWith(' '));
    }

    [TestCase("r.\"SchoolId\" = @schoolId\nAND r.\"SchoolYear\" >= @schoolYear")]
    [TestCase("r.\"SchoolId\" = @schoolId\r\nAND r.\"SchoolYear\" >= @schoolYear")]
    [TestCase("\r")]
    [TestCase("\n")]
    public void It_should_reject_predicates_with_line_break_characters(string predicate)
    {
        var act = () => _writer.AppendWhereClause([predicate]);

        act.Should()
            .Throw<ArgumentException>()
            .WithMessage("*Predicate at index 0 cannot contain carriage return or newline characters.*")
            .WithParameterName("predicates");
    }

    [Test]
    public void It_should_not_append_where_when_no_predicates_are_supplied()
    {
        _writer.AppendLine("SELECT 1");
        _writer.AppendWhereClause([]);

        _writer.ToString().Should().Be("SELECT 1\n");
    }

    [TestCase(SqlDialect.Pgsql, "page", "\"page\"")]
    [TestCase(SqlDialect.Mssql, "#page", "[#page]")]
    public void It_should_emit_temp_table_relations_without_schema_qualification(
        SqlDialect dialect,
        string tempTableName,
        string expectedSql
    )
    {
        var writer = new SqlWriter(SqlDialectFactory.Create(dialect));

        writer.Append("FROM ").AppendRelation(new SqlRelationRef.TempTable(tempTableName));

        writer.ToString().Should().Be($"FROM {expectedSql}");
    }

    [TestCase(SqlDialect.Pgsql, "\"edfi\".\"Student\"")]
    [TestCase(SqlDialect.Mssql, "[edfi].[Student]")]
    public void It_should_emit_physical_tables_with_schema_qualification(
        SqlDialect dialect,
        string expectedSql
    )
    {
        var writer = new SqlWriter(SqlDialectFactory.Create(dialect));

        writer
            .Append("FROM ")
            .AppendRelation(
                new SqlRelationRef.PhysicalTable(new DbTableName(new DbSchemaName("edfi"), "Student"))
            );

        writer.ToString().Should().Be($"FROM {expectedSql}");
    }
}

[TestFixture]
public class Given_PlanSqlWriterExtensions_Keyset_Relations
{
    private const string PgsqlPageKeysetSql =
        "(SELECT u.\"DocumentId\", CASE WHEN CAST(@page_document_ids AS bigint[]) IS NULL THEN NULL "
        + "ELSE CAST(u.\"Ordinal\" - 1 AS int) END AS \"Ordinal\" "
        + "FROM unnest(COALESCE(CAST(@page_document_ids AS bigint[]), "
        + "CAST(string_to_array(current_setting('dms.page_keyset', true), ',') AS bigint[]))) "
        + "WITH ORDINALITY AS u(\"DocumentId\", \"Ordinal\"))";

    private const string PgsqlSingleDocumentKeysetSql =
        "(SELECT CAST(@DocumentId AS bigint) AS \"DocumentId\", CAST(NULL AS int) AS \"Ordinal\")";

    private const string CompositeGuardPredicateSql =
        "COALESCE(current_setting('dms.composite_target_documentid', true), '') <> ''";

    private const string PgsqlGuardedSingleDocumentKeysetSql =
        "(SELECT CAST(@DocumentId AS bigint) AS \"DocumentId\", CAST(NULL AS int) AS \"Ordinal\" WHERE "
        + CompositeGuardPredicateSql
        + ")";

    private const string MssqlJsonPageKeysetSql =
        "(SELECT kj.[DocumentId], CAST(NULL AS int) AS [Ordinal] FROM OPENJSON(@page_keyset) "
        + "WITH ([DocumentId] bigint '$.DocumentId') kj)";

    private static readonly SqlRelationRef.PgsqlPageKeyset _pgsqlPageKeyset = new(
        KeysetTableConventions.PgsqlDocumentIdsParameterName,
        KeysetTableConventions.PgsqlCarrierSettingName
    );

    private static readonly SqlRelationRef.PgsqlSingleDocumentKeyset _pgsqlSingleDocumentKeyset = new(
        "DocumentId",
        GuardPredicateSql: null
    );

    private static readonly SqlRelationRef.PgsqlSingleDocumentKeyset _pgsqlGuardedSingleDocumentKeyset = new(
        "DocumentId",
        CompositeGuardPredicateSql
    );

    private static readonly SqlRelationRef.MssqlJsonPageKeyset _mssqlJsonPageKeyset = new(
        KeysetTableConventions.MssqlCarrierVariableName
    );

    [Test]
    public void It_should_render_the_pgsql_page_keyset_as_a_derived_relation_over_the_array_or_the_carrier()
    {
        Render(SqlDialect.Pgsql, _pgsqlPageKeyset).Should().Be(PgsqlPageKeysetSql);
    }

    [Test]
    public void It_should_render_the_pgsql_single_document_keyset_from_the_document_id_parameter()
    {
        Render(SqlDialect.Pgsql, _pgsqlSingleDocumentKeyset).Should().Be(PgsqlSingleDocumentKeysetSql);
    }

    [Test]
    public void It_should_read_the_pgsql_single_document_id_only_under_the_guard_predicate()
    {
        Render(SqlDialect.Pgsql, _pgsqlGuardedSingleDocumentKeyset)
            .Should()
            .Be(PgsqlGuardedSingleDocumentKeysetSql);
    }

    [Test]
    public void It_should_render_the_mssql_json_page_keyset_over_the_carrier_variable()
    {
        Render(SqlDialect.Mssql, _mssqlJsonPageKeyset).Should().Be(MssqlJsonPageKeysetSql);
    }

    [Test]
    public void It_should_keep_the_pgsql_relations_parseable_by_line_oriented_and_replay_tooling()
    {
        foreach (
            var sql in new[]
            {
                Render(SqlDialect.Pgsql, _pgsqlPageKeyset),
                Render(SqlDialect.Pgsql, _pgsqlSingleDocumentKeyset),
                Render(SqlDialect.Pgsql, _pgsqlGuardedSingleDocumentKeyset),
            }
        )
        {
            sql.Should().NotContain("\n").And.NotContain("\r");
            sql.Should().NotContain(" ON ");
            sql.Should().NotContain("--").And.NotContain("/*").And.NotContain("$");
            sql.Should().NotContain("SELECT d.").And.NotContain("ContentLastModifiedAt");
        }

        Render(SqlDialect.Mssql, _mssqlJsonPageKeyset).Should().NotContain("\n").And.NotContain(" ON ");
    }

    [Test]
    public void It_should_refuse_to_render_a_keyset_relation_for_the_other_dialect()
    {
        Action pgsqlPageKeysetOnMssql = () => Render(SqlDialect.Mssql, _pgsqlPageKeyset);
        Action pgsqlSingleDocumentKeysetOnMssql = () => Render(SqlDialect.Mssql, _pgsqlSingleDocumentKeyset);
        Action mssqlJsonPageKeysetOnPgsql = () => Render(SqlDialect.Pgsql, _mssqlJsonPageKeyset);

        pgsqlPageKeysetOnMssql.Should().Throw<InvalidOperationException>().WithMessage("*PgsqlPageKeyset*");
        pgsqlSingleDocumentKeysetOnMssql
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*PgsqlSingleDocumentKeyset*");
        mssqlJsonPageKeysetOnPgsql
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*MssqlJsonPageKeyset*");
    }

    [TestCase("page document ids", "dms.page_keyset")]
    [TestCase("page_document_ids", "dms.page_keyset'")]
    [TestCase("page_document_ids", "page_keyset")]
    public void It_should_reject_unsafe_pgsql_page_keyset_names(
        string parameterName,
        string carrierSettingName
    )
    {
        var act = () =>
            Render(SqlDialect.Pgsql, new SqlRelationRef.PgsqlPageKeyset(parameterName, carrierSettingName));

        act.Should().Throw<ArgumentException>();
    }

    [TestCase(" ")]
    [TestCase("\n")]
    [TestCase("\r\n")]
    public void It_should_reject_a_blank_guard_predicate(string guardPredicateSql)
    {
        var act = () =>
            Render(
                SqlDialect.Pgsql,
                new SqlRelationRef.PgsqlSingleDocumentKeyset("DocumentId", guardPredicateSql)
            );

        act.Should().Throw<ArgumentException>();
    }

    [Test]
    public void It_should_keep_a_multi_line_guard_predicate_verbatim()
    {
        const string MultiLineGuard = "a = 1\n    OR b = 1";

        Render(SqlDialect.Pgsql, new SqlRelationRef.PgsqlSingleDocumentKeyset("DocumentId", MultiLineGuard))
            .Should()
            .Be(
                "(SELECT CAST(@DocumentId AS bigint) AS \"DocumentId\", CAST(NULL AS int) AS \"Ordinal\" WHERE "
                    + MultiLineGuard
                    + ")"
            );
    }

    [Test]
    public void It_should_reject_an_unsafe_mssql_carrier_variable_name()
    {
        var act = () => Render(SqlDialect.Mssql, new SqlRelationRef.MssqlJsonPageKeyset("@page_keyset"));

        act.Should().Throw<ArgumentException>();
    }

    private static string Render(SqlDialect dialect, SqlRelationRef relation)
    {
        var writer = new SqlWriter(SqlDialectFactory.Create(dialect));
        writer.AppendRelation(relation);
        return writer.ToString();
    }
}
