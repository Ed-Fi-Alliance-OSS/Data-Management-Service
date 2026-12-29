// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json;
using System.Text.RegularExpressions;
using EdFi.DataManagementService.Backend;
using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Results;
using FluentAssertions;

namespace EdFi.DataManagementService.Performance.Harness.Tests.Unit.Measurement;

[TestFixture(SqlDialect.Pgsql)]
[TestFixture(SqlDialect.Mssql)]
public partial class Given_The_Compiled_Tracked_Change_Index_Statements(SqlDialect dialect)
{
    private const string Student = "EducationOrganizationIdToStudentDocumentIdIncludingDeletes";
    private const string Contact = "EducationOrganizationIdToContactDocumentIdIncludingDeletes";
    private const string Staff = "EducationOrganizationIdToStaffDocumentIdIncludingDeletes";
    private const string Responsibility = "EducationOrganizationIdToStudentDocumentIdDeletedResponsibility";

    private PerfTrackedChangeStatementCompiler _compiler = null!;
    private MappingSet _mappingSet = null!;
    private IReadOnlyList<PerfTrackedChangeStatementInput> _inputs = null!;
    private Dictionary<string, RelationalCommand> _commands = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        EffectiveSchemaSet schema = EffectiveSchemaFixtureLoader.LoadFromFixtureDirectory(
            FixturePathResolver.ResolveRepositoryRelativePath(
                AppContext.BaseDirectory,
                PerfTrackedChangeIndexInputs.BaselineFixtureDirectory
            )
        );
        _mappingSet = new MappingSetCompiler().Compile(
            DdlPipelineHelpers.BuildDdlForDialect(schema, dialect).ModelSet
        );

        _compiler = new PerfTrackedChangeStatementCompiler(
            _mappingSet,
            PerfTrackedChangeIndexSeedContract.Full
        );
        _inputs = await _compiler.CompileAsync();
        _commands = _inputs.ToDictionary(input => input.ShapeId, input => input.Command);
    }

    [Test]
    public void It_compiles_every_matrix_shape_once_with_its_strategy()
    {
        _inputs.Should().HaveCount(268);
        _inputs.Select(input => input.ShapeId).Should().Equal(PerfTrackedChangeIndexScenarios.ShapeIds);
        _inputs
            .Skip(8)
            .Select(input => input.AuthorizationStrategyName)
            .Should()
            .Equal(
                PerfTrackedChangeIndexScenarios
                    .EndpointShapes.Select(shape => shape.Cell.Resource.AuthorizationStrategyName)
                    .Concat(
                        PerfTrackedChangeIndexScenarios.DescriptorControlShapes.Select(shape =>
                            shape.Cell.AuthorizationStrategyName
                        )
                    )
            );
    }

    [Test]
    public void It_binds_every_parameter_a_statement_references()
    {
        foreach (PerfTrackedChangeStatementInput input in _inputs)
        {
            IEnumerable<string> referenced = ParameterMarker()
                .Matches(input.Command.CommandText)
                .Select(match => match.Value)
                .Distinct();
            IEnumerable<string> bound = input.Command.Parameters.Select(parameter => parameter.Name);

            // A count ignores paging, but production binds it to the batch both statements run in.
            string[] unreferenced = input.ShapeId.EndsWith("-Count", StringComparison.Ordinal)
                ? ["@Limit", "@Offset"]
                : [];
            bound.Should().BeEquivalentTo(referenced.Concat(unreferenced), input.ShapeId);
        }
    }

    [Test]
    public void It_stores_every_statement_with_the_types_and_values_it_sends()
    {
        PerfReadConfiguration configuration =
            dialect is SqlDialect.Pgsql ? ReadDecisions.Postgresql : ReadDecisions.Mssql160;
        foreach (PerfTrackedChangeStatementInput input in _inputs)
        {
            PerfShapeArtifactHeader header = PerfShapeArtifact.Header(
                "run",
                configuration,
                input.ShapeId,
                input.Command
            );

            header.Sql.Should().Be(input.Command.CommandText, input.ShapeId);
            JsonElement stored = JsonSerializer
                .SerializeToElement(header, PerfShapeArtifact.Json)
                .GetProperty("parameters");
            stored
                .EnumerateArray()
                .Select(parameter => parameter.GetProperty("name").GetString())
                .Should()
                .Equal(input.Command.Parameters.Select(parameter => parameter.Name), input.ShapeId);
            foreach (
                (JsonElement parameter, RelationalParameter given) in stored
                    .EnumerateArray()
                    .Zip(input.Command.Parameters)
            )
            {
                object? value = parameter
                    .GetProperty("value")
                    .Deserialize(given.Value!.GetType(), PerfShapeArtifact.Json);
                value.Should().BeEquivalentTo(given.Value, input.ShapeId);
                parameter.GetProperty("valueType").GetString().Should().Be(given.Value.GetType().Name);
                // A PostgreSQL parameter that declared a type would have been refused.
                parameter
                    .GetProperty("sqlDbType")
                    .ValueKind.Should()
                    .Be(dialect is SqlDialect.Pgsql ? JsonValueKind.Null : JsonValueKind.String);
            }
        }
    }

    [Test]
    public void It_emits_only_the_bounds_each_window_supplies()
    {
        Dictionary<string, (long? Min, long? Max)> bounds = new()
        {
            ["NoBounds"] = (null, null),
            ["MinOnly"] = (5_000_001, null),
            ["MaxOnly"] = (null, 5_000_000),
            ["BothFull"] = (1, 10_000_000),
            ["BothNarrow"] = (9_900_001, 10_000_000),
        };

        IEnumerable<(string Id, PerfChangeVersionWindow Window)> shapes =
        [
            .. PerfTrackedChangeIndexScenarios.EndpointShapes.Select(shape => (shape.Id, shape.Cell.Window)),
            .. PerfTrackedChangeIndexScenarios.DescriptorControlShapes.Select(shape =>
                (shape.Id, shape.Cell.Window)
            ),
        ];
        foreach ((string id, PerfChangeVersionWindow window) in shapes)
        {
            RelationalCommand command = _commands[id];
            (long? min, long? max) = bounds[window.ToString()];

            Value(command, "@MinChangeVersion").Should().Be(min, id);
            Value(command, "@MaxChangeVersion").Should().Be(max, id);
            command.CommandText.Contains(">= @MinChangeVersion").Should().Be(min is not null, id);
            command.CommandText.Contains("<= @MaxChangeVersion").Should().Be(max is not null, id);
        }
    }

    [Test]
    public void It_varies_only_bound_values_between_full_and_narrow_windows_and_between_cardinalities()
    {
        foreach (string id in _commands.Keys.Where(id => id.Contains("-BothFull-")))
        {
            _commands[id.Replace("-BothFull-", "-BothNarrow-")]
                .CommandText.Should()
                .Be(_commands[id].CommandText);
        }

        string claim =
            dialect is SqlDialect.Pgsql
                ? "@ClaimEducationOrganizationIds"
                : "@ClaimEducationOrganizationIds_0";
        foreach (string id in _commands.Keys.Where(id => id.Contains("-SingleSubject")))
        {
            RelationalCommand single = _commands[id];
            RelationalCommand district = _commands[id.Replace("-SingleSubject", "-District")];

            district.CommandText.Should().Be(single.CommandText);
            ClaimIds(Value(single, claim)).Should().Equal(255_901_001L);
            ClaimIds(Value(district, claim)).Should().Equal(255_901L);
        }
    }

    [Test]
    public void It_separates_the_page_statement_from_the_count_statement()
    {
        foreach (
            string cellId in PerfTrackedChangeIndexScenarios
                .EndpointCells.Select(cell => cell.Id)
                .Concat(PerfTrackedChangeIndexScenarios.DescriptorControlCells.Select(cell => cell.Id))
        )
        {
            string page = _commands[$"{cellId}-Page"].CommandText;
            string count = _commands[$"{cellId}-Count"].CommandText;

            page.Should().Contain("ORDER BY").And.Contain("@Limit").And.NotContain("__TotalCount");
            count.Should().Contain("__TotalCount").And.NotContain("ORDER BY").And.NotContain("@Limit");
            Value(_commands[$"{cellId}-Page"], "@Limit").Should().Be(500L);
        }
    }

    [Test]
    public void It_reads_one_descriptor_type_from_the_shared_history_in_every_control()
    {
        short gradeLevelKeyId = _mappingSet.ResourceKeyIdByResource[
            new QualifiedResourceName("Ed-Fi", "GradeLevelDescriptor")
        ];

        foreach (PerfDescriptorControlShape shape in PerfTrackedChangeIndexScenarios.DescriptorControlShapes)
        {
            RelationalCommand command = _commands[shape.Id];

            command
                .CommandText.Should()
                .Contain(Quote("tracked_changes_edfi", "Descriptor") + " c")
                .And.Contain($"LEFT JOIN {Quote("dms", "Descriptor")} live ON ")
                .And.Contain($"c.{Quote("ResourceKeyId")} = @ResourceKeyId")
                .And.Contain($"live.{Quote("DescriptorId")} IS NULL")
                .And.NotContain(Quote("auth"));
            Value(command, "@ResourceKeyId").Should().Be(gradeLevelKeyId);
        }
    }

    [Test]
    public void It_adds_only_the_namespace_predicate_to_a_namespace_authorized_control()
    {
        string column = $"c.{Quote("OldNamespace")}";
        string predicate =
            dialect is SqlDialect.Pgsql
                ? $"({column} IS NOT NULL AND ({column} LIKE ANY(@ReadChangesNamespacePrefix)))"
                : $"({column} IS NOT NULL AND ({column} LIKE @ReadChangesNamespacePrefix_0 ESCAPE '\\'))";

        foreach (
            string id in PerfTrackedChangeIndexScenarios
                .DescriptorControlShapes.Select(shape => shape.Id)
                .Where(id => id.Contains("-NamespaceBased-"))
        )
        {
            RelationalCommand authorized = _commands[id];
            RelationalCommand open = _commands[
                id.Replace("-NamespaceBased-", "-NoFurtherAuthorizationRequired-")
            ];

            WithoutWhitespace(authorized.CommandText)
                .Replace(WithoutWhitespace($"AND {predicate}"), "")
                .Should()
                .Be(WithoutWhitespace(open.CommandText))
                .And.NotBe(WithoutWhitespace(authorized.CommandText));
            object? pattern = authorized
                .Parameters.ExceptBy(open.Parameters.Select(parameter => parameter.Name), p => p.Name)
                .Should()
                .ContainSingle()
                .Which.Value;
            (pattern is string text ? [text] : (IEnumerable<string>)pattern!)
                .Should()
                .Equal("uri://ed-fi.org%");
        }
    }

    [Test]
    public async Task It_answers_descriptor_key_changes_with_zero_rows_and_no_statement()
    {
        foreach (PerfDescriptorControlCell cell in PerfTrackedChangeIndexScenarios.DescriptorControlCells)
        {
            TrackedChangeQueryResult result = await _compiler.QueryDescriptorKeyChangesAsync(cell);

            result.AuthorizationFailure.Should().BeNull(cell.Id);
            result.Items.Should().BeEmpty(cell.Id);
            result.TotalCount.Should().Be(0L, cell.Id);
        }
    }

    [TestCase("StudentSchoolAssociation", true, Student)]
    [TestCase("StudentContactAssociation", false, Student)]
    [TestCase("StaffEducationOrganizationAssignmentAssociation", true, Staff)]
    [TestCase("StaffEducationOrganizationEmploymentAssociation", true, Staff)]
    [TestCase("StudentEducationOrganizationResponsibilityAssociation", false, Responsibility)]
    [TestCase("Contact", false, Contact)]
    public void It_authorizes_every_statement_of_a_resource_through_its_strategys_views(
        string resourceName,
        bool probesEducationOrganizations,
        string personView
    )
    {
        PerfTrackedChangeEndpointShape[] shapes =
        [
            .. PerfTrackedChangeIndexScenarios.EndpointShapes.Where(shape =>
                shape.Cell.Resource.ResourceName == resourceName
            ),
        ];
        shapes.Should().HaveCount(40);

        foreach (PerfTrackedChangeEndpointShape shape in shapes)
        {
            string sql = _commands[shape.Id].CommandText;

            sql.Should().Contain(Quote("tracked_changes_edfi", resourceName) + " c");
            new[] { Student, Contact, Staff, Responsibility }
                .Where(view => sql.Contains(Quote("auth", view), StringComparison.Ordinal))
                .Should()
                .Equal([personView], shape.Id);
            sql.Contains(Quote("auth", "EducationOrganizationIdToEducationOrganizationId"))
                .Should()
                .Be(probesEducationOrganizations, shape.Id);
            // The recreated-resource anti-join belongs to /deletes, the grouped window to /keyChanges.
            bool isDeletes = shape.Cell.Endpoint is PerfTrackedChangeEndpoint.Deletes;
            sql.Contains(Quote("edfi", resourceName) + " live ON ").Should().Be(isDeletes, shape.Id);
            sql.Contains("WITH FilteredChanges AS (").Should().Be(!isDeletes, shape.Id);
        }
    }

    [TestCase(ReadChangesAuthViewKind.Student, Student, "Student_DocumentId")]
    [TestCase(ReadChangesAuthViewKind.Contact, Contact, "Contact_DocumentId")]
    [TestCase(ReadChangesAuthViewKind.Staff, Staff, "Staff_DocumentId")]
    [TestCase(ReadChangesAuthViewKind.StudentDeletedResponsibility, Responsibility, "Student_DocumentId")]
    public void It_probes_each_view_for_the_people_the_claim_reaches(
        ReadChangesAuthViewKind view,
        string viewName,
        string personColumn
    )
    {
        string sql = _commands[$"view-{view}-District"].CommandText;

        sql.Should()
            .Be(
                dialect is SqlDialect.Pgsql
                    ? $"SELECT COUNT(DISTINCT subjects.\"{personColumn}\") AS \"__SubjectCount\" FROM "
                        + $"(SELECT \"{personColumn}\" FROM \"auth\".\"{viewName}\" "
                        + "WHERE \"SourceEducationOrganizationId\" = ANY(@ClaimEducationOrganizationIds)) subjects"
                    : $"SELECT COUNT(DISTINCT subjects.[{personColumn}]) AS [__SubjectCount] FROM "
                        + $"(SELECT [{personColumn}] FROM [auth].[{viewName}] "
                        + "WHERE [SourceEducationOrganizationId] IN (@ClaimEducationOrganizationIds_0)) subjects"
            );
    }

    private string Quote(string schema, string name) =>
        SqlIdentifierQuoter.QuoteTableName(dialect, new DbTableName(new DbSchemaName(schema), name));

    private string Quote(string name) => SqlIdentifierQuoter.QuoteIdentifier(dialect, new DbColumnName(name));

    private static string WithoutWhitespace(string sql) =>
        string.Concat(sql.Where(character => !char.IsWhiteSpace(character)));

    private static object? Value(RelationalCommand command, string parameterName) =>
        command.Parameters.SingleOrDefault(parameter => parameter.Name == parameterName)?.Value;

    private static IEnumerable<long> ClaimIds(object? value) =>
        value is long id ? [id] : value.Should().BeAssignableTo<IEnumerable<long>>().Subject;

    [GeneratedRegex(@"@\w+")]
    private static partial Regex ParameterMarker();
}
