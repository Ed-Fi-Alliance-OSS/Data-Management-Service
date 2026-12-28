// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.RegularExpressions;
using EdFi.DataManagementService.Backend;
using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Measurement;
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
        MappingSet mappingSet = new MappingSetCompiler().Compile(
            DdlPipelineHelpers.BuildDdlForDialect(schema, dialect).ModelSet
        );

        _inputs = await new PerfTrackedChangeStatementCompiler(
            mappingSet,
            PerfTrackedChangeIndexSeedContract.Full
        ).CompileAsync();
        _commands = _inputs.ToDictionary(input => input.ShapeId, input => input.Command);
    }

    [Test]
    public void It_compiles_every_matrix_shape_once_with_its_strategy()
    {
        _inputs.Should().HaveCount(248);
        _inputs
            .Select(input => input.ShapeId)
            .Should()
            .Equal(
                PerfTrackedChangeIndexScenarios
                    .ViewCells.Select(cell => cell.Id)
                    .Concat(PerfTrackedChangeIndexScenarios.EndpointShapes.Select(shape => shape.Id))
            );
        _inputs
            .Skip(8)
            .Select(input => input.AuthorizationStrategyName)
            .Should()
            .Equal(
                PerfTrackedChangeIndexScenarios.EndpointShapes.Select(shape =>
                    shape.Cell.Resource.AuthorizationStrategyName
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

        foreach (PerfTrackedChangeEndpointShape shape in PerfTrackedChangeIndexScenarios.EndpointShapes)
        {
            RelationalCommand command = _commands[shape.Id];
            (long? min, long? max) = bounds[shape.Cell.Window.ToString()];

            Value(command, "@MinChangeVersion").Should().Be(min, shape.Id);
            Value(command, "@MaxChangeVersion").Should().Be(max, shape.Id);
            command.CommandText.Contains(">= @MinChangeVersion").Should().Be(min is not null, shape.Id);
            command.CommandText.Contains("<= @MaxChangeVersion").Should().Be(max is not null, shape.Id);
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
        foreach (PerfTrackedChangeEndpointCell cell in PerfTrackedChangeIndexScenarios.EndpointCells)
        {
            string page = _commands[$"{cell.Id}-Page"].CommandText;
            string count = _commands[$"{cell.Id}-Count"].CommandText;

            page.Should().Contain("ORDER BY").And.Contain("@Limit").And.NotContain("__TotalCount");
            count.Should().Contain("__TotalCount").And.NotContain("ORDER BY").And.NotContain("@Limit");
            Value(_commands[$"{cell.Id}-Page"], "@Limit").Should().Be(500L);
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

    private static object? Value(RelationalCommand command, string parameterName) =>
        command.Parameters.SingleOrDefault(parameter => parameter.Name == parameterName)?.Value;

    private static IEnumerable<long> ClaimIds(object? value) =>
        value is long id ? [id] : value.Should().BeAssignableTo<IEnumerable<long>>().Subject;

    [GeneratedRegex(@"@\w+")]
    private static partial Regex ParameterMarker();
}
