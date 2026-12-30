// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.RegularExpressions;
using EdFi.DataManagementService.Backend.Composite;
using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Core.External.Model;
using FluentAssertions;
using Npgsql;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Plans.Tests.Unit;

/// <summary>
/// PostgreSQL hydration creates no keyset temp table. Over the compiled DS 5.2
/// <c>StudentSchoolAssociation</c> plan (child tables, descriptor projections over several tables, and a
/// document-reference lookup over several tables) these pin the properties the carrier design rests on:
/// the selecting statement sets the transaction-local carrier before any keyset reader, a zero-size page
/// keeps that statement, the page keyset array is bound exactly when a batch reads it, no batch issues DDL,
/// and the single-document batch without the fast path replaces every compiled keyset relation.
/// </summary>
[TestFixture]
public class Given_Postgresql_Hydration_Batches_Without_A_Keyset_Temp_Table
{
    private const string Ds52FixturePath =
        "../Fixtures/authoritative/ds-5.2/inputs/ds-5.2-api-schema-authoritative.json";

    private const string SetCarrier = "set_config('dms.page_keyset'";
    private const string ReadCarrier = "current_setting('dms.page_keyset'";
    private const string SelectedKeysFromAggregate =
        "unnest(CAST(string_to_array(c.keyset, ',') AS bigint[])";

    private const string FencePrefix = "SELECT d.\"DocumentId\", d.\"ContentVersion\" FROM ";

    private static readonly QualifiedResourceName _resource = new("Ed-Fi", "StudentSchoolAssociation");

    private static readonly Regex _arrayToken = new(
        "@page_document_ids(?![A-Za-z0-9_])",
        RegexOptions.CultureInvariant
    );

    private static readonly Regex _ddl = new(
        @"\b(CREATE|DROP|ANALYZE|TRUNCATE)\b|\bINSERT\s+INTO\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    private static readonly string _guard = PgsqlCompositeTargetCarrier
        .Instance
        .CapturedTargetPresentPredicate;

    private static ResourceReadPlan _plan = null!;
    private static string _pageRelation = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _plan = new MappingSetCompiler()
            .Compile(RuntimePlanFixtureModelSetBuilder.Build(Ds52FixturePath, SqlDialect.Pgsql))
            .ReadPlansByResource[_resource];
        _pageRelation = Render(_plan.KeysetTable.Table);
    }

    // ---------- set before read ----------

    [TestCaseSource(nameof(QueryBatches))]
    public void It_sets_the_carrier_in_the_first_statement_before_every_keyset_reader(QueryBatch queryBatch)
    {
        var batch = queryBatch.Build(_plan);
        var statements = Statements(batch);

        statements[0].Should().StartWith("WITH page_ids AS (");
        statements[0].Should().Contain(SetCarrier);
        statements[0].Should().Contain(SelectedKeysFromAggregate, "selected keys come from selection");
        statements[0].Should().NotContain(ReadCarrier);
        statements[0].Should().NotContain("SELECT d.");
        statements[0].Should().NotContain(_pageRelation);
        CountOf(batch, SetCarrier).Should().Be(1);
        batch
            .IndexOf(ReadCarrier, StringComparison.Ordinal)
            .Should()
            .BeGreaterThan(batch.IndexOf(SetCarrier, StringComparison.Ordinal));

        statements
            .Skip(1)
            .Count(statement => statement.Contains(_pageRelation))
            .Should()
            .Be(queryBatch.ExpectedReaders(_plan));
        statements.Skip(1).Should().OnlyContain(statement => !statement.Contains(SetCarrier));
    }

    [TestCaseSource(nameof(QueryBatches))]
    public void It_returns_one_result_set_per_statement_at_unchanged_positions(QueryBatch queryBatch)
    {
        if (queryBatch.Kind is not BatchKind.Build)
        {
            Assert.Pass("GetResultSetCount describes the standalone hydration batch.");
        }

        Statements(queryBatch.Build(_plan))
            .Should()
            .HaveCount(HydrationExecutor.GetResultSetCount(_plan, queryBatch.Keyset(_plan), Options()));
    }

    // ---------- zero-size and empty pages ----------

    [TestCaseSource(nameof(ZeroSizePairs))]
    public void It_keeps_the_selecting_statement_for_a_zero_size_page(QueryBatch sized, QueryBatch zeroSized)
    {
        var sizedStatements = Statements(sized.Build(_plan));
        var zeroStatements = Statements(zeroSized.Build(_plan));

        zeroStatements.Should().HaveCount(sizedStatements.Count);
        zeroStatements[0].Should().Contain(SetCarrier);
        zeroStatements[0].Should().Contain(" WHERE 1 = 0\n)\nSELECT u.");
        Tail(zeroStatements[0]).Should().Be(Tail(sizedStatements[0]));
        zeroStatements.Skip(1).Should().Equal(sizedStatements.Skip(1));
    }

    // ---------- binding ----------

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(25)]
    [TestCase(500)]
    public void It_binds_a_selected_page_as_one_typed_array_in_caller_order(int size)
    {
        long[] documentIds = [.. Enumerable.Range(0, size).Select(static index => 10_000L - (3 * index))];
        using var command = new NpgsqlCommand();

        HydrationBatchBuilder.AddParameters(command, new PageKeysetSpec.SelectedPage(documentIds));

        var parameter = command.Parameters.Should().ContainSingle().Subject;
        parameter.ParameterName.Should().Be("@page_document_ids");
        parameter.NpgsqlDbType.Should().Be(HydrationBatchBuilderTestHelper.PgsqlBigintArrayDbType);
        parameter.Value.Should().BeOfType<long[]>().Which.Should().Equal(documentIds);
    }

    [TestCaseSource(nameof(QueryBatches))]
    public void It_binds_a_query_keyset_with_its_planned_parameters_and_one_typed_null_array(
        QueryBatch queryBatch
    )
    {
        var keyset = queryBatch.Keyset(_plan);
        using var command = new NpgsqlCommand();

        HydrationBatchBuilder.AddParameters(command, keyset);

        var planned = PlannedQueryParameterBinder
            .BindParameters(keyset.Plan, keyset.ParameterValues, "test", "test", "test")
            .Select(static binding => binding.Name);
        string[] expectedNames = [.. planned, "@page_document_ids"];
        command.Parameters.Select(static parameter => parameter.ParameterName).Should().Equal(expectedNames);
        var array = command.Parameters[^1];
        array.NpgsqlDbType.Should().Be(HydrationBatchBuilderTestHelper.PgsqlBigintArrayDbType);
        array.Value.Should().Be(DBNull.Value);
    }

    [Test]
    public void It_binds_only_the_document_id_for_a_single_document_keyset()
    {
        using var command = new NpgsqlCommand();

        HydrationBatchBuilder.AddParameters(command, new PageKeysetSpec.Single(42L));

        command.Parameters.Select(static parameter => parameter.ParameterName).Should().Equal("@DocumentId");
        var act = () => HydrationBatchBuilder.CreatePgsqlKeysetBinding(new PageKeysetSpec.Single(42L));
        act.Should().Throw<ArgumentException>();
    }

    [Test]
    public void It_binds_the_array_exactly_when_the_batch_reads_it_and_never_issues_ddl()
    {
        var checkedBatches = 0;

        foreach (var (description, keyset, batch) in AllBatchKinds())
        {
            using var command = new NpgsqlCommand();
            HydrationBatchBuilder.AddParameters(command, keyset);

            var bound = command.Parameters.Contains("@page_document_ids");
            var read = _arrayToken.IsMatch(batch);

            read.Should().Be(bound, description);
            bound.Should().Be(keyset is PageKeysetSpec.Query or PageKeysetSpec.SelectedPage, description);
            _ddl.IsMatch(batch).Should().BeFalse(description);
            checkedBatches++;
        }

        checkedBatches.Should().BeGreaterThan(100);
    }

    // ---------- selected-page version fences ----------

    [TestCaseSource(nameof(FencedSelectedPages))]
    public void It_opens_a_fenced_selected_page_batch_with_the_trailing_fence_text(
        long[] documentIds,
        HydrationExecutionOptions options
    )
    {
        var batch = HydrationBatchBuilder.BuildConsistent(
            _plan,
            new PageKeysetSpec.SelectedPage(documentIds),
            SqlDialect.Pgsql,
            options
        );

        char.IsWhiteSpace(batch[0]).Should().BeFalse("the leading fence is the batch's first statement");
        batch.Should().StartWith(FencePrefix);
        LeadingStatementText(batch)
            .Should()
            .Be(
                TrailingStatementText(batch),
                "PostgreSQL prepares one statement for both fences only when their texts are identical"
            );
    }

    [TestCaseSource(nameof(FencedSelectedPages))]
    public void It_keeps_the_result_sets_of_a_fenced_selected_page_batch(
        long[] documentIds,
        HydrationExecutionOptions options
    )
    {
        var keyset = new PageKeysetSpec.SelectedPage(documentIds);
        var fenced = Statements(
            HydrationBatchBuilder.BuildConsistent(_plan, keyset, SqlDialect.Pgsql, options)
        );
        var unfenced = Statements(HydrationBatchBuilder.Build(_plan, keyset, SqlDialect.Pgsql, options));
        var fence =
            $"{FencePrefix}{_pageRelation} k\nINNER JOIN \"dms\".\"Document\" d ON d.\"DocumentId\" = k.\"DocumentId\"";

        string[] expected = [fence, .. unfenced, fence];

        fenced.Should().Equal(expected);
        fenced.Should().HaveCount(HydrationExecutor.GetResultSetCount(_plan, keyset, options) + 2);
        HydrationBatchBuilder
            .BuildConsistent(_plan, new PageKeysetSpec.SelectedPage([]), SqlDialect.Pgsql, options)
            .Should()
            .Be(
                HydrationBatchBuilder.BuildConsistent(_plan, keyset, SqlDialect.Pgsql, options),
                "the page's ids are bound, never rendered"
            );
    }

    [TestCase(false)]
    [TestCase(true)]
    public void It_keeps_the_blank_line_ahead_of_a_single_document_batch_that_opens_with_a_fence(
        bool fastPath
    )
    {
        var batch = HydrationBatchBuilder.BuildConsistent(
            _plan,
            new PageKeysetSpec.Single(42L),
            SqlDialect.Pgsql,
            new HydrationExecutionOptions(
                IncludeDescriptorProjection: true,
                IncludeDocumentReferenceLookup: true,
                UseSingleDocumentFastPath: fastPath
            )
        );

        batch.Should().StartWith($"\n{FencePrefix}", "only the selected-page batch omits the blank line");
    }

    // ---------- single document without the fast path ----------

    [TestCase(true)]
    [TestCase(false)]
    public void It_replaces_every_compiled_keyset_relation_in_a_single_document_batch(bool guarded)
    {
        var options = Options();
        var batch = guarded
            ? HydrationBatchBuilder.BuildGuardedSingleDocumentBatch(_plan, SqlDialect.Pgsql, options, _guard)
            : HydrationBatchBuilder.Build(_plan, new PageKeysetSpec.Single(42L), SqlDialect.Pgsql, options);
        var singleRelation = Render(
            new SqlRelationRef.PgsqlSingleDocumentKeyset("DocumentId", guarded ? _guard : null)
        );
        var lookup = _plan.DocumentReferenceLookup!;
        var lookupSourceTables = lookup
            .SourcesInOrder.Select(static source => source.Table)
            .Distinct()
            .Count();
        var descriptorSourceTables = _plan
            .DescriptorProjectionPlansInOrder.SelectMany(static descriptorPlan =>
                descriptorPlan.SourcesInOrder
            )
            .Select(static source => source.Table)
            .Distinct()
            .Count();

        lookupSourceTables.Should().BeGreaterThan(1);
        descriptorSourceTables.Should().BeGreaterThan(1);
        CountOf(lookup.SelectByKeysetSql, _pageRelation).Should().Be(lookupSourceTables);
        _plan
            .DescriptorProjectionPlansInOrder.Sum(descriptorPlan =>
                CountOf(descriptorPlan.SelectByKeysetSql, _pageRelation)
            )
            .Should()
            .BeGreaterThanOrEqualTo(descriptorSourceTables);

        string[] readers =
        [
            .. _plan.TablePlansInDependencyOrder.Select(static tablePlan => tablePlan.SelectByKeysetSql),
            .. _plan.DescriptorProjectionPlansInOrder.Select(static descriptorPlan =>
                descriptorPlan.SelectByKeysetSql
            ),
            lookup.SelectByKeysetSql,
        ];

        foreach (var reader in readers)
        {
            batch
                .Should()
                .Contain(reader.Replace(_pageRelation, singleRelation, StringComparison.Ordinal).TrimEnd());
        }

        CountOf(batch, singleRelation).Should().Be(1 + readers.Sum(reader => CountOf(reader, _pageRelation)));
        batch.Should().NotContain(_pageRelation);
        batch.Should().NotContain("page_document_ids");
        batch.Should().NotContain("set_config");
        batch.Should().NotContain("dms.page_keyset");
        batch
            .Replace(singleRelation, string.Empty, StringComparison.Ordinal)
            .Should()
            .NotContain("@DocumentId");
        Statements(batch)
            .Should()
            .HaveCount(HydrationExecutor.GetResultSetCount(_plan, new PageKeysetSpec.Single(42L), options));
    }

    [TestCaseSource(nameof(CompositeGuards))]
    public void It_keeps_the_guarded_batch_rewritable_with_the_postgresql_composite_carrier(string guard)
    {
        var carrier = PgsqlCompositeTargetCarrier.Instance;
        var options = Options();
        var batch = HydrationBatchBuilder.BuildGuardedSingleDocumentBatch(
            _plan,
            SqlDialect.Pgsql,
            options,
            guard
        );
        var singleRelation =
            $"(SELECT CAST(@DocumentId AS bigint) AS \"DocumentId\", CAST(NULL AS int) AS \"Ordinal\" WHERE {guard})";
        // The carrier expression replaces every executable "@DocumentId", including one inside the guard.
        var substitutedGuard = guard.Replace(
            "@DocumentId",
            carrier.CapturedTargetIdExpression,
            StringComparison.Ordinal
        );
        var substitutedRelation =
            $"(SELECT CAST({carrier.CapturedTargetIdExpression} AS bigint) AS \"DocumentId\", CAST(NULL AS int) AS \"Ordinal\" WHERE {substitutedGuard})";
        var resultSetCount = HydrationExecutor.GetResultSetCount(
            _plan,
            new PageKeysetSpec.Single(0),
            options
        );

        var rewritten = RelationalCompositeStatementRewriter.Rewrite(
            new RelationalCommand(batch),
            new RelationalCompositeCommandBuilder(
                IRelationalCompositeCommandDialect.Create(SqlDialect.Pgsql)
            ).Allocator,
            0,
            RelationalCompositeStoredAuthorization.BuildCarrierSubstitutions(
                carrier,
                "DocumentId",
                carrier.CapturedTargetIdExpression
            )
        );

        CountOf(batch, singleRelation).Should().BeGreaterThan(1);
        batch.Should().NotContain(_pageRelation);
        Statements(batch).Should().HaveCount(resultSetCount);

        // A guard may name the keyset parameter inside a string literal or as the right operand of "@@".
        // Only those exact texts are masked, so an executable reference anywhere else in the guard would
        // still be caught.
        var executableSql = rewritten
            .Sql.Replace(QuotedKeysetParameterLiteral, "''", StringComparison.Ordinal)
            .Replace(DollarQuotedKeysetParameterLiteral, "''", StringComparison.Ordinal)
            .Replace(EscapeStringKeysetParameterLiteral, "''", StringComparison.Ordinal)
            .Replace(TextSearchMatchOnKeysetNamedColumn, "TRUE", StringComparison.Ordinal);

        rewritten.Parameters.Should().BeEmpty();
        executableSql.Should().NotContain("@");
        executableSql.Should().NotContain("page_document_ids").And.NotContain("set_config");
        rewritten.Sql.Should().NotContain("dms.page_keyset");
        CountOf(rewritten.Sql, substitutedRelation).Should().Be(CountOf(batch, singleRelation));
        Statements(rewritten.Sql).Should().HaveCount(resultSetCount);
    }

    [TestCaseSource(nameof(KeysetReadingGuardSuffixes))]
    public void It_rejects_a_guard_that_reads_the_page_keyset_array(string guardSuffix)
    {
        var act = () =>
            HydrationBatchBuilder.BuildGuardedSingleDocumentBatch(
                _plan,
                SqlDialect.Pgsql,
                Options(),
                $"{_guard} {guardSuffix}"
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*still reads the page keyset array parameter '@page_document_ids'*");
    }

    private static IEnumerable<TestCaseData> KeysetReadingGuardSuffixes()
    {
        yield return new TestCaseData("AND cardinality(@page_document_ids) > 0").SetArgDisplayNames(
            "direct reference"
        );

        // PostgreSQL binds a parameter whatever the case of its name, so this reads the keyset array too.
        yield return new TestCaseData("AND cardinality(@PAGE_DOCUMENT_IDS) > 0").SetArgDisplayNames(
            "direct reference in upper case"
        );

        // PostgreSQL reads "a$t$" as one identifier, so neither "$t$" opens a dollar-quoted string.
        yield return new TestCaseData(
            "AND EXISTS (\n    SELECT 1 AS a$t$\n    WHERE cardinality(@page_document_ids) > 0\n    ORDER BY a$t$\n)"
        ).SetArgDisplayNames("reference between identifiers ending in a dollar-quote tag");

        // Each E'\'' is one complete escape string, so the reference between them is executable. Read
        // with only doubled-quote escapes, the reference falls inside a literal.
        yield return new TestCaseData(
            @"AND E'\'' <> '' AND cardinality(@page_document_ids) > 0 AND E'\'' <> ''"
        ).SetArgDisplayNames("reference between escape strings holding an escaped quote");

        // Each continued escape string is one literal, so the reference between them is executable. Read
        // with the continuation as an ordinary literal, the reference falls inside a literal. The first
        // string puts a line comment between its segments.
        yield return new TestCaseData(
            $"AND length({EscapeStringContinuedAfterLineComment}) > 0 AND cardinality(@page_document_ids) > 0 "
                + $"AND length({EscapeStringContinuedOnNextLine}) > 0"
        ).SetArgDisplayNames("reference between escape strings continued on the next line");

        // The same, with a vertical tab before the joining newline, which PostgreSQL counts as whitespace.
        yield return new TestCaseData(
            $"AND length({EscapeStringContinuedAfterVerticalTab}) > 0 AND cardinality(@page_document_ids) > 0 "
                + $"AND length({EscapeStringContinuedOnNextLine}) > 0"
        ).SetArgDisplayNames("reference between escape strings continued after a vertical tab");

        // A vertical tab alone is no newline, so 'b\' is a separate ordinary literal and the reference after
        // it is executable. Read as a continuation, the reference would fall inside the escape string.
        yield return new TestCaseData(
            "AND E'a'\v'b\\' <> '' AND cardinality(@page_document_ids) > 0"
        ).SetArgDisplayNames("reference after an escape string and a vertical tab without a newline");

        // PostgreSQL reads "a$E" as one identifier, so the "E" before the quote prefixes nothing and 'x\' is
        // an ordinary literal that ends at its second quote. Read as an escape string, "\'" keeps the literal
        // open over the reference after it.
        yield return new TestCaseData(
            "AND a$E'x\\' <> '' AND cardinality(@page_document_ids) > 0"
        ).SetArgDisplayNames("reference after an ordinary literal behind an identifier ending in $E");
    }

    private const string QuotedKeysetParameterLiteral = "'@page_document_ids'";

    private const string DollarQuotedKeysetParameterLiteral = "$t$@page_document_ids$t$";

    // An escape string whose backslash-escaped quotes surround the parameter name. Read with only
    // doubled-quote escapes, it closes at the first "\'" and leaves the name outside the literal.
    private const string EscapeStringKeysetParameterLiteral = @"E'foo\'x@page_document_ids\'bar'";

    // A valid escape string with one backslash-escaped quote. Read with only doubled-quote escapes, it
    // closes at "\'" and its last quote opens a literal that runs into the next keyset reader's guard,
    // hiding that reader's "@DocumentId". Two escaped quotes, as above, rebalance and hide nothing.
    private const string EscapeStringWithOneEscapedQuote = @"E'a\'b'";

    // A valid escape string whose second segment, continued after a newline without another "E", holds
    // one backslash-escaped quote. PostgreSQL reads the continuation as part of the escape string. Read as
    // an ordinary literal, the segment closes at "\'" and its last quote opens a literal that runs into
    // the next keyset reader's guard, hiding that reader's "@DocumentId".
    private const string EscapeStringContinuedOnNextLine = "E'a'\n       'b\\'c'";

    // The same continuation with a line comment between the segments, which PostgreSQL also allows.
    private const string EscapeStringContinuedAfterLineComment = "E'a' -- note\n'b\\'c'";

    // The same continuation with a vertical tab before the newline, which PostgreSQL also allows.
    private const string EscapeStringContinuedAfterVerticalTab = "E'a'\v\n'b\\'c'";

    // "@@" is the text-search match operator; its right operand is the subquery's column, not a bind
    // marker. Every column reference resolves inside the EXISTS subquery.
    private const string TextSearchMatchOnKeysetNamedColumn =
        "EXISTS (SELECT 1 FROM (SELECT to_tsvector('simple', 'x') AS v, to_tsquery('simple', 'x') AS "
        + "page_document_ids) AS t WHERE t.v @@page_document_ids)";

    private static IEnumerable<TestCaseData> CompositeGuards()
    {
        var guard = PgsqlCompositeTargetCarrier.Instance.CapturedTargetPresentPredicate;
        var multilineGuard = guard.Replace(" <> ", "\n    <> ", StringComparison.Ordinal);

        if (!multilineGuard.Contains('\n'))
        {
            throw new InvalidOperationException("The composite guard no longer has a ' <> ' to split.");
        }

        yield return new TestCaseData(guard).SetArgDisplayNames("single-line guard");
        yield return new TestCaseData(multilineGuard).SetArgDisplayNames("multiline guard");
        yield return new TestCaseData(
            $"{guard} AND length({QuotedKeysetParameterLiteral}) > 0"
        ).SetArgDisplayNames("guard quoting the keyset parameter name");
        yield return new TestCaseData(
            $"{guard} AND length({DollarQuotedKeysetParameterLiteral}) > 0"
        ).SetArgDisplayNames("guard dollar-quoting the keyset parameter name");
        yield return new TestCaseData(
            $"{guard} AND length({EscapeStringKeysetParameterLiteral}) > 0"
        ).SetArgDisplayNames("guard naming the keyset parameter inside an escape string");
        yield return new TestCaseData(
            $"{guard} AND length({EscapeStringWithOneEscapedQuote}) > 0"
        ).SetArgDisplayNames("guard holding an escape string with one escaped quote");
        yield return new TestCaseData(
            $"{guard} AND length({EscapeStringContinuedOnNextLine}) > 0"
        ).SetArgDisplayNames("guard holding an escape string continued on the next line");
        yield return new TestCaseData(
            $"{guard} AND length({EscapeStringContinuedAfterVerticalTab}) > 0"
        ).SetArgDisplayNames("guard holding an escape string continued after a vertical tab");
        yield return new TestCaseData($"{guard} AND {TextSearchMatchOnKeysetNamedColumn}").SetArgDisplayNames(
            "guard matching a column named like the keyset parameter with @@"
        );
        yield return new TestCaseData($"{guard} AND {IdentifierEndingInDollarQuoteTag}").SetArgDisplayNames(
            "guard naming an identifier that ends in a dollar-quote tag"
        );

        // On PostgreSQL "[" opens no bracketed identifier, so both markers here are executable.
        yield return new TestCaseData(
            $"{guard} AND @DocumentId = ANY(ARRAY[@DocumentId])"
        ).SetArgDisplayNames("guard reading the document id inside an array constructor");
    }

    // PostgreSQL reads "a$t$" as one identifier. Every keyset reader repeats the guard, so a lexer that
    // opened a dollar quote at "$t$" would close it in the next reader and skip the "@DocumentId" between.
    private const string IdentifierEndingInDollarQuoteTag = "EXISTS (SELECT 1 AS a$t$)";

    [Test]
    public void It_fails_loudly_when_a_compiled_reader_lost_a_keyset_relation()
    {
        var tamperedTable = _plan with
        {
            TablePlansInDependencyOrder =
            [
                _plan.TablePlansInDependencyOrder[0] with
                {
                    SelectByKeysetSql = _plan
                        .TablePlansInDependencyOrder[0]
                        .SelectByKeysetSql.Replace(_pageRelation, "\"page\"", StringComparison.Ordinal),
                },
                .. _plan.TablePlansInDependencyOrder.Skip(1),
            ],
        };
        var lookupSql = _plan.DocumentReferenceLookup!.SelectByKeysetSql;
        var firstJoin = lookupSql.IndexOf(_pageRelation, StringComparison.Ordinal);
        var tamperedLookup = _plan with
        {
            DocumentReferenceLookup = _plan.DocumentReferenceLookup with
            {
                SelectByKeysetSql = string.Concat(
                    lookupSql.AsSpan(0, firstJoin),
                    "\"page\"",
                    lookupSql.AsSpan(firstJoin + _pageRelation.Length)
                ),
            },
        };

        var tableAct = () =>
            HydrationBatchBuilder.BuildGuardedSingleDocumentBatch(
                tamperedTable,
                SqlDialect.Pgsql,
                Options(),
                _guard
            );
        var lookupAct = () =>
            HydrationBatchBuilder.BuildGuardedSingleDocumentBatch(
                tamperedLookup,
                SqlDialect.Pgsql,
                Options(),
                _guard
            );

        tableAct
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*table read plan at index '0'*1 time(s), but found 0.");
        lookupAct
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*document-reference lookup plan*but found*");
    }

    // ---------- helpers ----------

    public enum BatchKind
    {
        Build,
        Consistent,
        Candidate,
    }

    public sealed record QueryBatch(
        string Name,
        BatchKind Kind,
        Func<ResourceReadPlan, PageKeysetSpec.Query> Keyset
    )
    {
        public string Build(ResourceReadPlan plan) =>
            Kind switch
            {
                BatchKind.Build => HydrationBatchBuilder.Build(
                    plan,
                    Keyset(plan),
                    SqlDialect.Pgsql,
                    Options()
                ),
                BatchKind.Consistent => HydrationBatchBuilder.BuildConsistent(
                    plan,
                    Keyset(plan),
                    SqlDialect.Pgsql,
                    Options()
                ),
                _ => HydrationBatchBuilder.BuildCandidateMetadataBatch(plan, Keyset(plan), SqlDialect.Pgsql),
            };

        public int ExpectedReaders(ResourceReadPlan plan) =>
            Kind switch
            {
                BatchKind.Candidate => 1,
                _ => 1
                    + plan.TablePlansInDependencyOrder.Length
                    + plan.DescriptorProjectionPlansInOrder.Length
                    + (plan.DocumentReferenceLookup is null ? 0 : 1)
                    + (Kind is BatchKind.Consistent ? 2 : 0),
            };

        public override string ToString() => $"{Name}.{Kind}";
    }

    private static readonly (
        string Name,
        Func<ResourceReadPlan, PageKeysetSpec.Query> Keyset
    )[] _queryKeysets =
    [
        ("traditional.documentid.count.limit25", plan =>
            Traditional(plan, PageOrderingMode.DocumentId, true, 25L)
        ),
        ("traditional.documentid.nocount.limit25", plan =>
            Traditional(plan, PageOrderingMode.DocumentId, false, 25L)
        ),
        ("traditional.contentversion.count.limit500", plan =>
            Traditional(plan, PageOrderingMode.ContentVersion, true, 500L)
        ),
        ("traditional.documentid.count.limit0", plan =>
            Traditional(plan, PageOrderingMode.DocumentId, true, 0L)
        ),
        ("cursor.documentid.pagesize25", plan => Cursor(plan, PageOrderingMode.DocumentId, 25L)),
        ("cursor.contentversion.pagesize25", plan => Cursor(plan, PageOrderingMode.ContentVersion, 25L)),
        ("cursor.documentid.pagesize0", plan => Cursor(plan, PageOrderingMode.DocumentId, 0L)),
        ("cursor.contentversion.pagesize0", plan => Cursor(plan, PageOrderingMode.ContentVersion, 0L)),
    ];

    private static IEnumerable<QueryBatch> QueryBatches() =>
        from keyset in _queryKeysets
        from kind in Enum.GetValues<BatchKind>()
        select new QueryBatch(keyset.Name, kind, keyset.Keyset);

    private static IEnumerable<TestCaseData> ZeroSizePairs()
    {
        (string Sized, string Zero)[] pairs =
        [
            ("traditional.documentid.count.limit25", "traditional.documentid.count.limit0"),
            ("cursor.documentid.pagesize25", "cursor.documentid.pagesize0"),
            ("cursor.contentversion.pagesize25", "cursor.contentversion.pagesize0"),
        ];

        foreach (var (sized, zero) in pairs)
        {
            foreach (var kind in Enum.GetValues<BatchKind>())
            {
                yield return new TestCaseData(
                    new QueryBatch(sized, kind, _queryKeysets.Single(keyset => keyset.Name == sized).Keyset),
                    new QueryBatch(zero, kind, _queryKeysets.Single(keyset => keyset.Name == zero).Keyset)
                ).SetArgDisplayNames($"{zero}.{kind}");
            }
        }
    }

    private static IEnumerable<(string Description, PageKeysetSpec Keyset, string Batch)> AllBatchKinds()
    {
        PageKeysetSpec[] keysets =
        [
            new PageKeysetSpec.Single(42L),
            new PageKeysetSpec.SelectedPage([]),
            new PageKeysetSpec.SelectedPage([30L, 10L, 20L]),
            Traditional(_plan, PageOrderingMode.DocumentId, true, 25L),
            Cursor(_plan, PageOrderingMode.ContentVersion, 0L),
        ];

        foreach (var keyset in keysets)
        {
            foreach (var fastPath in new[] { false, true })
            {
                foreach (var descriptors in new[] { false, true })
                {
                    foreach (var references in new[] { false, true })
                    {
                        var options = new HydrationExecutionOptions(descriptors, references, fastPath);
                        var description =
                            $"{keyset.GetType().Name}.fastpath-{fastPath}.descriptors-{descriptors}.references-{references}";

                        yield return (
                            $"{description}.build",
                            keyset,
                            HydrationBatchBuilder.Build(_plan, keyset, SqlDialect.Pgsql, options)
                        );
                        yield return (
                            $"{description}.consistent",
                            keyset,
                            HydrationBatchBuilder.BuildConsistent(_plan, keyset, SqlDialect.Pgsql, options)
                        );

                        if (keyset is PageKeysetSpec.Single)
                        {
                            yield return (
                                $"{description}.guarded",
                                keyset,
                                HydrationBatchBuilder.BuildGuardedSingleDocumentBatch(
                                    _plan,
                                    SqlDialect.Pgsql,
                                    options,
                                    _guard
                                )
                            );
                        }

                        if (keyset is PageKeysetSpec.Query query)
                        {
                            yield return (
                                $"{description}.candidate",
                                keyset,
                                HydrationBatchBuilder.BuildCandidateMetadataBatch(
                                    _plan,
                                    query,
                                    SqlDialect.Pgsql
                                )
                            );
                        }
                    }
                }
            }
        }
    }

    private static HydrationExecutionOptions Options() =>
        new(
            IncludeDescriptorProjection: true,
            IncludeDocumentReferenceLookup: true,
            UseSingleDocumentFastPath: false
        );

    private static IEnumerable<TestCaseData> FencedSelectedPages()
    {
        long[][] pages =
        [
            [],
            [30L, 10L, 20L],
        ];

        foreach (var documentIds in pages)
        {
            foreach (var descriptors in new[] { false, true })
            {
                foreach (var references in new[] { false, true })
                {
                    yield return new TestCaseData(
                        documentIds,
                        new HydrationExecutionOptions(
                            descriptors,
                            references,
                            UseSingleDocumentFastPath: false
                        )
                    ).SetArgDisplayNames(
                        $"ids-{documentIds.Length}",
                        $"descriptors-{descriptors}",
                        $"references-{references}"
                    );
                }
            }
        }
    }

    /// <summary>
    /// The batch's first statement exactly as written, through its terminating semicolon.
    /// </summary>
    private static string LeadingStatementText(string batch) =>
        batch[..(batch.IndexOf(';', StringComparison.Ordinal) + 1)];

    /// <summary>
    /// The batch's last statement from its first token through its terminating semicolon: the text a
    /// statement after a <c>;</c> is prepared with.
    /// </summary>
    private static string TrailingStatementText(string batch)
    {
        var end = batch.LastIndexOf(';');
        var start = batch.LastIndexOf(';', end - 1) + 1;

        return batch[start..(end + 1)].TrimStart();
    }

    private static List<string> Statements(string batch) =>
        [
            .. batch
                .Split(";\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(static statement => statement.Length > 0),
        ];

    private static string Tail(string selectingStatement) =>
        selectingStatement[selectingStatement.IndexOf(")\nSELECT u.", StringComparison.Ordinal)..];

    private static int CountOf(string text, string value) =>
        (text.Length - text.Replace(value, string.Empty, StringComparison.Ordinal).Length) / value.Length;

    private static string Render(SqlRelationRef relation) =>
        new SqlWriter(SqlDialectFactory.Create(SqlDialect.Pgsql)).AppendRelation(relation).ToString();

    private static PageKeysetSpec.Query Traditional(
        ResourceReadPlan plan,
        PageOrderingMode orderingMode,
        bool includeTotalCount,
        long limit
    ) =>
        CompileQuery(
            plan,
            new PageCandidateMode.Traditional(
                IncludeTotalCountSql: includeTotalCount,
                OrderingMode: orderingMode
            ),
            orderingMode,
            new Dictionary<string, object?>
            {
                [PageCandidateParameterNames.Offset] = 50L,
                [PageCandidateParameterNames.Limit] = limit,
            }
        );

    private static PageKeysetSpec.Query Cursor(
        ResourceReadPlan plan,
        PageOrderingMode orderingMode,
        long pageSize
    ) =>
        CompileQuery(
            plan,
            new PageCandidateMode.Cursor(OrderingMode: orderingMode),
            orderingMode,
            new Dictionary<string, object?>
            {
                [PageCandidateParameterNames.CursorInclusiveMinimum] = 100L,
                [PageCandidateParameterNames.CursorInclusiveMaximum] = 900L,
                [PageCandidateParameterNames.PageSize] = pageSize,
            }
        );

    private static PageKeysetSpec.Query CompileQuery(
        ResourceReadPlan plan,
        PageCandidateMode mode,
        PageOrderingMode orderingMode,
        IReadOnlyDictionary<string, object?> parameterValues
    ) =>
        new(
            new PageDocumentIdSqlCompiler(SqlDialect.Pgsql).Compile(
                new PageDocumentIdQuerySpec(
                    RootTable: plan.Model.Root.Table,
                    Predicates: [],
                    UnifiedAliasMappingsByColumn: new Dictionary<DbColumnName, ColumnStorage.UnifiedAlias>(),
                    Mode: mode
                )
            ),
            parameterValues,
            orderingMode
        );
}

/// <summary>
/// The single-document batch without the fast path counts each PostgreSQL descriptor projection's keyset
/// joins from its sources. Here backend stamp columns sit ahead of the descriptor columns in the resource
/// model, so the sources' hydration ordinals name different columns in the model than in the hydration
/// projection, and two sources share one canonical storage column, so the compiler emits one branch for
/// both. The batch must still build, replace every keyset relation, and read only the target document.
/// </summary>
[TestFixture]
public class Given_A_Postgresql_Single_Document_Batch_Over_Stamp_Shifted_Unified_Descriptor_Columns
    : WritePlanCompilerTestBase
{
    private const string SecondaryDescriptorColumn = "SchoolYearTypeDescriptorSecondary";
    private const string PrimaryDescriptorColumn = "SchoolYearTypeDescriptorPrimary";
    private const string CanonicalDescriptorColumn = "SchoolYearTypeDescriptorIdCanonical";
    private const string ProgramTypeDescriptorColumn = "ProgramTypeDescriptorId";

    private static readonly string _guard = PgsqlCompositeTargetCarrier
        .Instance
        .CapturedTargetPresentPredicate;

    private ResourceReadPlan _plan = null!;
    private string _pageRelation = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _plan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(CreateModel());
        _pageRelation = Render(_plan.KeysetTable.Table);
    }

    [Test]
    public void It_compiles_descriptor_sources_whose_model_ordinals_name_stamp_columns()
    {
        var descriptorPlan = _plan.DescriptorProjectionPlansInOrder.Should().ContainSingle().Subject;
        var hydrationColumns = _plan
            .TablePlansInDependencyOrder.Should()
            .ContainSingle()
            .Subject.TableModel.Columns;
        var modelColumns = _plan.Model.Root.Columns;

        descriptorPlan
            .SourcesInOrder.Select(source =>
                hydrationColumns[source.DescriptorIdColumnOrdinal].ColumnName.Value
            )
            .Should()
            .Equal(SecondaryDescriptorColumn, PrimaryDescriptorColumn, ProgramTypeDescriptorColumn);
        descriptorPlan
            .SourcesInOrder.Select(source => modelColumns[source.DescriptorIdColumnOrdinal].Kind)
            .Should()
            .BeSubsetOf([
                ColumnKind.MirroredContentVersion,
                ColumnKind.AuthoritativeContentLastModifiedAt,
                ColumnKind.AuthoritativeContentCreatedAt,
            ]);
        descriptorPlan
            .SourcesInOrder.Take(2)
            .Select(source => hydrationColumns[source.DescriptorIdColumnOrdinal].Storage)
            .Should()
            .AllSatisfy(storage =>
                storage
                    .Should()
                    .BeOfType<ColumnStorage.UnifiedAlias>()
                    .Which.CanonicalColumn.Value.Should()
                    .Be(CanonicalDescriptorColumn)
            );
        CountOf(descriptorPlan.SelectByKeysetSql, _pageRelation)
            .Should()
            .Be(2, "the two unified sources share one branch beside the stored source's branch");
    }

    [TestCase(true)]
    [TestCase(false)]
    public void It_builds_the_batch_and_replaces_every_keyset_relation(bool guarded)
    {
        var batch = Build(guarded);
        var singleRelation = Render(
            new SqlRelationRef.PgsqlSingleDocumentKeyset("DocumentId", guarded ? _guard : null)
        );
        var descriptorReader = _plan.DescriptorProjectionPlansInOrder.Single().SelectByKeysetSql;

        batch
            .Should()
            .Contain(
                descriptorReader.Replace(_pageRelation, singleRelation, StringComparison.Ordinal).TrimEnd()
            );
        CountOf(batch, singleRelation)
            .Should()
            .Be(1 + Readers().Sum(reader => CountOf(reader, _pageRelation)));
        batch.Should().NotContain(_pageRelation);
        batch.Should().NotContain("page_document_ids");
        batch.Should().NotContain("dms.page_keyset");
    }

    [Test]
    public void It_scopes_every_reader_of_the_rewritten_guarded_batch_to_the_captured_target()
    {
        var carrier = PgsqlCompositeTargetCarrier.Instance;
        var rewritten = RelationalCompositeStatementRewriter.Rewrite(
            new RelationalCommand(Build(guarded: true)),
            new RelationalCompositeCommandBuilder(
                IRelationalCompositeCommandDialect.Create(SqlDialect.Pgsql)
            ).Allocator,
            0,
            RelationalCompositeStoredAuthorization.BuildCarrierSubstitutions(
                carrier,
                "DocumentId",
                carrier.CapturedTargetIdExpression
            )
        );
        var targetRelation =
            $"(SELECT CAST({carrier.CapturedTargetIdExpression} AS bigint) AS \"DocumentId\", "
            + $"CAST(NULL AS int) AS \"Ordinal\" WHERE {carrier.CapturedTargetPresentPredicate})";
        var descriptorStatement = rewritten
            .Sql.Split(";\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Should()
            .ContainSingle(statement => statement.Contains("\"dms\".\"Descriptor\""))
            .Subject;

        rewritten.Parameters.Should().BeEmpty();
        rewritten.Sql.Should().NotContain("@");
        CountOf(rewritten.Sql, targetRelation)
            .Should()
            .Be(1 + Readers().Sum(reader => CountOf(reader, _pageRelation)));
        CountOf(descriptorStatement, targetRelation).Should().Be(2);
    }

    private string Build(bool guarded)
    {
        var options = new HydrationExecutionOptions(
            IncludeDescriptorProjection: true,
            IncludeDocumentReferenceLookup: true,
            UseSingleDocumentFastPath: false
        );

        return guarded
            ? HydrationBatchBuilder.BuildGuardedSingleDocumentBatch(_plan, SqlDialect.Pgsql, options, _guard)
            : HydrationBatchBuilder.Build(_plan, new PageKeysetSpec.Single(42L), SqlDialect.Pgsql, options);
    }

    private string[] Readers() =>
        [
            .. _plan.TablePlansInDependencyOrder.Select(static tablePlan => tablePlan.SelectByKeysetSql),
            .. _plan.DescriptorProjectionPlansInOrder.Select(static descriptorPlan =>
                descriptorPlan.SelectByKeysetSql
            ),
        ];

    private static int CountOf(string text, string value) =>
        (text.Length - text.Replace(value, string.Empty, StringComparison.Ordinal).Length) / value.Length;

    private static string Render(SqlRelationRef relation) =>
        new SqlWriter(SqlDialectFactory.Create(SqlDialect.Pgsql)).AppendRelation(relation).ToString();

    /// <summary>
    /// The key-unified root with its two unified descriptor members and one stored descriptor column, and
    /// the three backend stamp columns inserted ahead of the descriptor members.
    /// </summary>
    private static RelationalResourceModel CreateModel()
    {
        var model = CreateRootOnlyModelWithReferenceSitePresence();
        var schoolYearTypeDescriptor = new QualifiedResourceName("Ed-Fi", "SchoolYearTypeDescriptor");
        var programTypeDescriptor = new QualifiedResourceName("Ed-Fi", "ProgramTypeDescriptor");
        var programTypePath = CreatePath(
            "$.programTypeDescriptor",
            new JsonPathSegment.Property("programTypeDescriptor")
        );
        var columns = model.Root.Columns;

        var rootTable = model.Root with
        {
            Columns =
            [
                .. columns.TakeWhile(IsBeforeDescriptorMembers),
                StampColumn("ContentVersion", ColumnKind.MirroredContentVersion, ScalarKind.Int64),
                StampColumn(
                    "ContentLastModifiedAt",
                    ColumnKind.AuthoritativeContentLastModifiedAt,
                    ScalarKind.DateTime
                ),
                StampColumn(
                    "ContentCreatedAt",
                    ColumnKind.AuthoritativeContentCreatedAt,
                    ScalarKind.DateTime
                ),
                .. columns.SkipWhile(IsBeforeDescriptorMembers),
                new DbColumnModel(
                    ColumnName: new DbColumnName(ProgramTypeDescriptorColumn),
                    Kind: ColumnKind.DescriptorFk,
                    ScalarType: new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: true,
                    SourceJsonPath: programTypePath,
                    TargetResource: programTypeDescriptor
                ),
            ],
        };

        return model with
        {
            Root = rootTable,
            TablesInDependencyOrder = [rootTable],
            DescriptorEdgeSources =
            [
                new DescriptorEdgeSource(
                    IsIdentityComponent: false,
                    DescriptorValuePath: CreatePath(
                        "$.localSchoolYearTypeDescriptor",
                        new JsonPathSegment.Property("localSchoolYearTypeDescriptor")
                    ),
                    Table: rootTable.Table,
                    FkColumn: new DbColumnName(SecondaryDescriptorColumn),
                    DescriptorResource: schoolYearTypeDescriptor
                ),
                new DescriptorEdgeSource(
                    IsIdentityComponent: false,
                    DescriptorValuePath: CreatePath(
                        "$.schoolYearTypeDescriptor",
                        new JsonPathSegment.Property("schoolYearTypeDescriptor")
                    ),
                    Table: rootTable.Table,
                    FkColumn: new DbColumnName(PrimaryDescriptorColumn),
                    DescriptorResource: schoolYearTypeDescriptor
                ),
                new DescriptorEdgeSource(
                    IsIdentityComponent: false,
                    DescriptorValuePath: programTypePath,
                    Table: rootTable.Table,
                    FkColumn: new DbColumnName(ProgramTypeDescriptorColumn),
                    DescriptorResource: programTypeDescriptor
                ),
            ],
        };
    }

    private static bool IsBeforeDescriptorMembers(DbColumnModel column) =>
        column.ColumnName.Value != PrimaryDescriptorColumn;

    private static DbColumnModel StampColumn(string name, ColumnKind kind, ScalarKind scalarKind) =>
        new(
            ColumnName: new DbColumnName(name),
            Kind: kind,
            ScalarType: new RelationalScalarType(scalarKind),
            IsNullable: false,
            SourceJsonPath: null,
            TargetResource: null
        )
        {
            IsWritable = false,
        };
}
