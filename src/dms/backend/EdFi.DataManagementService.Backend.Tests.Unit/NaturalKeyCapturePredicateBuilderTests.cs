// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Text.RegularExpressions;
using EdFi.DataManagementService.Backend.Composite;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Core.External.Model;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

/// <summary>
/// Builds natural-key capture predicates over the compiled DS 5.2 mapping set. The identity values below
/// cover every binding shape the capture writes: a scalar own key (School), an own descriptor part and an
/// abstract reference target (Program), key-unified target columns fed by one reference path (Section), and
/// descriptor parts inside referenced identities (Grade).
/// </summary>
internal static class NaturalKeyCaptureTestIdentities
{
    public static readonly QualifiedResourceName School = new("Ed-Fi", "School");
    public static readonly QualifiedResourceName Program = new("Ed-Fi", "Program");
    public static readonly QualifiedResourceName Section = new("Ed-Fi", "Section");
    public static readonly QualifiedResourceName Grade = new("Ed-Fi", "Grade");

    public static DocumentIdentity SchoolIdentity(string schoolId = "255901") =>
        Identity(("$.schoolId", schoolId));

    public static DocumentIdentity ProgramIdentity(
        string programName = "Robotics",
        string programTypeDescriptor = "uri://ed-fi.org/ProgramTypeDescriptor#STEM",
        string educationOrganizationId = "255901"
    ) =>
        Identity(
            ("$.educationOrganizationReference.educationOrganizationId", educationOrganizationId),
            ("$.programName", programName),
            ("$.programTypeDescriptor", programTypeDescriptor)
        );

    public static DocumentIdentity SectionIdentity() =>
        Identity(
            ("$.courseOfferingReference.localCourseCode", "ALG-1"),
            ("$.courseOfferingReference.schoolId", "255901"),
            ("$.courseOfferingReference.schoolYear", "2026"),
            ("$.courseOfferingReference.sessionName", "Fall"),
            ("$.sectionIdentifier", "S-1")
        );

    public static DocumentIdentity GradeIdentity() =>
        Identity(
            ("$.gradeTypeDescriptor", "uri://ed-fi.org/GradeTypeDescriptor#Final"),
            (
                "$.gradingPeriodReference.gradingPeriodDescriptor",
                "uri://ed-fi.org/GradingPeriodDescriptor#First"
            ),
            ("$.gradingPeriodReference.gradingPeriodName", "GP-1"),
            ("$.gradingPeriodReference.schoolId", "255901"),
            ("$.gradingPeriodReference.schoolYear", "2026"),
            ("$.studentSectionAssociationReference.beginDate", "2026-08-20"),
            ("$.studentSectionAssociationReference.localCourseCode", "ALG-1"),
            ("$.studentSectionAssociationReference.schoolId", "255901"),
            ("$.studentSectionAssociationReference.schoolYear", "2026"),
            ("$.studentSectionAssociationReference.sectionIdentifier", "S-1"),
            ("$.studentSectionAssociationReference.sessionName", "Fall"),
            ("$.studentSectionAssociationReference.studentUniqueId", "604824")
        );

    public static DocumentIdentity Identity(params (string Path, string Value)[] elements) =>
        new([
            .. elements.Select(element => new DocumentIdentityElement(
                new JsonPath(element.Path),
                element.Value
            )),
        ]);

    public static (RelationalCommand Predicate, RelationalCommand? LookupSource) BuildTarget(
        MappingSet mappingSet,
        QualifiedResourceName resource,
        DocumentIdentity identity
    ) =>
        RelationalWriteTargetLookupSupport.BuildNaturalKeyCaptureTarget(
            mappingSet,
            mappingSet.WritePlansByResource[resource],
            identity
        );

    /// <summary>
    /// The capture target as one command: the predicate's text, with every parameter in the order the capture
    /// statement binds them, the lookup source's first and then the predicate's.
    /// </summary>
    public static RelationalCommand Build(
        MappingSet mappingSet,
        QualifiedResourceName resource,
        DocumentIdentity identity
    )
    {
        var (predicate, lookupSource) = BuildTarget(mappingSet, resource, identity);

        return new RelationalCommand(
            predicate.CommandText,
            [.. lookupSource?.Parameters ?? [], .. predicate.Parameters]
        );
    }
}

[TestFixture]
public class Given_The_Natural_Key_Capture_Predicate_Builder
{
    private const string PgsqlNoMatch = """d."DocumentId" IS NULL AND d."ResourceKeyId" = @resourceKeyId""";
    private const string MssqlNoMatch = "d.[DocumentId] IS NULL AND d.[ResourceKeyId] = @resourceKeyId";

    /// <summary>The SQL Server predicate whenever the key holds a lookup: the root is read in the source.</summary>
    private const string MssqlLinkedPredicate =
        "d.[DocumentId] = nk.[DocumentId] AND d.[ResourceKeyId] = @resourceKeyId";

    private static MappingSet MappingSet(SqlDialect dialect) => NaturalKeyLookupTestMappingSets.Ds52(dialect);

    [TestCase(
        SqlDialect.Pgsql,
        """d."DocumentId" = (SELECT root."DocumentId" FROM "edfi"."School" root WHERE root."SchoolId" = @nk1) AND d."ResourceKeyId" = @resourceKeyId"""
    )]
    [TestCase(
        SqlDialect.Mssql,
        "d.[DocumentId] = (SELECT root.[DocumentId] FROM [edfi].[School] root WHERE root.[SchoolId] = @nk1) AND d.[ResourceKeyId] = @resourceKeyId"
    )]
    public void It_captures_a_scalar_own_natural_key(SqlDialect dialect, string expectedSql)
    {
        var mappingSet = MappingSet(dialect);

        var command = NaturalKeyCaptureTestIdentities.Build(
            mappingSet,
            NaturalKeyCaptureTestIdentities.School,
            NaturalKeyCaptureTestIdentities.SchoolIdentity()
        );

        command.CommandText.Should().Be(expectedSql);
        NaturalKeyCaptureTestIdentities
            .BuildTarget(
                mappingSet,
                NaturalKeyCaptureTestIdentities.School,
                NaturalKeyCaptureTestIdentities.SchoolIdentity()
            )
            .LookupSource.Should()
            .BeNull("a key of scalars only keeps the inline predicate on both engines");
        command
            .Parameters.Select(parameter => (parameter.Name, parameter.Value))
            .Should()
            .Equal(
                ("@nk1", (object?)255901L),
                ("@resourceKeyId", mappingSet.ResourceKeyIdByResource[NaturalKeyCaptureTestIdentities.School])
            );
    }

    [TestCase(
        SqlDialect.Pgsql,
        """d."DocumentId" = (SELECT root."DocumentId" FROM "edfi"."Program" root WHERE root."EducationOrganization_DocumentId" = (SELECT t1."DocumentId" FROM "edfi"."EducationOrganizationIdentity" t1 WHERE t1."EducationOrganizationId" = @nk1) AND root."ProgramName" = @nk2 AND root."ProgramTypeDescriptor_DescriptorId" = (SELECT x1."DescriptorId" FROM "dms"."Descriptor" x1 WHERE lower((x1."Namespace" || '#' || x1."CodeValue") COLLATE "pg_c_utf8") = lower(@nk3 COLLATE "pg_c_utf8") AND x1."ResourceKeyId" = CAST({0} AS smallint))) AND d."ResourceKeyId" = @resourceKeyId"""
    )]
    [TestCase(
        SqlDialect.Mssql,
        MssqlLinkedPredicate,
        """
        (SELECT (SELECT t1.[DocumentId] FROM [edfi].[EducationOrganizationIdentity] t1 WHERE t1.[EducationOrganizationId] = @nk1) AS [Id]) k1
        CROSS APPLY (SELECT (SELECT x1.[DescriptorId] FROM [dms].[Descriptor] x1 WHERE x1.[UriLowered] = LOWER(@nk3 COLLATE SQL_Latin1_General_CP1_CI_AS) AND x1.[ResourceKeyId] = CAST({0} AS smallint)) AS [Id]) k2
        CROSS APPLY (SELECT (SELECT root.[DocumentId] FROM [edfi].[Program] root WHERE root.[EducationOrganization_DocumentId] = k1.[Id] AND root.[ProgramName] = @nk2 AND root.[ProgramTypeDescriptor_DescriptorId] = k2.[Id]) AS [DocumentId]) nk
        """
    )]
    public void It_captures_an_own_descriptor_part_and_an_abstract_reference_target(
        SqlDialect dialect,
        string expectedSqlFormat,
        string? expectedSourceFormat = null
    )
    {
        var mappingSet = MappingSet(dialect);
        var descriptorResourceKeyId = mappingSet.ResourceKeyIdByResource[
            NaturalKeyLookupTestMappingSets.ProgramTypeDescriptor
        ];

        var target = NaturalKeyCaptureTestIdentities.BuildTarget(
            mappingSet,
            NaturalKeyCaptureTestIdentities.Program,
            NaturalKeyCaptureTestIdentities.ProgramIdentity()
        );
        var command = NaturalKeyCaptureTestIdentities.Build(
            mappingSet,
            NaturalKeyCaptureTestIdentities.Program,
            NaturalKeyCaptureTestIdentities.ProgramIdentity()
        );

        target.Predicate.CommandText.Should().Be(string.Format(expectedSqlFormat, descriptorResourceKeyId));
        (target.LookupSource?.CommandText)
            .Should()
            .Be(
                expectedSourceFormat is null
                    ? null
                    : string.Format(expectedSourceFormat, descriptorResourceKeyId)
            );
        command
            .Parameters.Select(parameter => parameter.Value)
            .Should()
            .Equal(
                255901L,
                "Robotics",
                "uri://ed-fi.org/ProgramTypeDescriptor#STEM",
                mappingSet.ResourceKeyIdByResource[NaturalKeyCaptureTestIdentities.Program]
            );
    }

    [TestCase(
        SqlDialect.Pgsql,
        """d."DocumentId" = (SELECT root."DocumentId" FROM "edfi"."Section" root WHERE root."CourseOffering_DocumentId" = (SELECT t1."DocumentId" FROM "edfi"."CourseOffering" t1 WHERE t1."LocalCourseCode" = @nk1 AND t1."SchoolId_Unified" = @nk2 AND t1."Session_SchoolYear" = @nk3 AND t1."Session_SessionName" = @nk4) AND root."SectionIdentifier" = @nk5) AND d."ResourceKeyId" = @resourceKeyId"""
    )]
    [TestCase(
        SqlDialect.Mssql,
        MssqlLinkedPredicate,
        """
        (SELECT (SELECT t1.[DocumentId] FROM [edfi].[CourseOffering] t1 WHERE t1.[LocalCourseCode] = @nk1 AND t1.[SchoolId_Unified] = @nk2 AND t1.[Session_SchoolYear] = @nk3 AND t1.[Session_SessionName] = @nk4) AS [Id]) k1
        CROSS APPLY (SELECT (SELECT root.[DocumentId] FROM [edfi].[Section] root WHERE root.[CourseOffering_DocumentId] = k1.[Id] AND root.[SectionIdentifier] = @nk5) AS [DocumentId]) nk
        """
    )]
    public void It_captures_a_reference_once_and_writes_a_key_unified_target_column_once(
        SqlDialect dialect,
        string expectedSql,
        string? expectedSource = null
    )
    {
        // CourseOffering's schoolReference.schoolId and sessionReference.schoolId share SchoolId_Unified, and
        // Section feeds both from $.courseOfferingReference.schoolId.
        var target = NaturalKeyCaptureTestIdentities.BuildTarget(
            MappingSet(dialect),
            NaturalKeyCaptureTestIdentities.Section,
            NaturalKeyCaptureTestIdentities.SectionIdentity()
        );
        var command = NaturalKeyCaptureTestIdentities.Build(
            MappingSet(dialect),
            NaturalKeyCaptureTestIdentities.Section,
            NaturalKeyCaptureTestIdentities.SectionIdentity()
        );

        target.Predicate.CommandText.Should().Be(expectedSql);
        (target.LookupSource?.CommandText).Should().Be(expectedSource);
        command
            .Parameters.Take(5)
            .Select(parameter => parameter.Value)
            .Should()
            .Equal("ALG-1", 255901L, 2026, "Fall", "S-1");
    }

    [TestCase(
        SqlDialect.Pgsql,
        """d."DocumentId" = (SELECT root."DocumentId" FROM "edfi"."Grade" root WHERE root."GradeTypeDescriptor_DescriptorId" = (SELECT x1."DescriptorId" FROM "dms"."Descriptor" x1 WHERE lower((x1."Namespace" || '#' || x1."CodeValue") COLLATE "pg_c_utf8") = lower(@nk1 COLLATE "pg_c_utf8") AND x1."ResourceKeyId" = CAST({0} AS smallint)) AND root."GradingPeriodGradingPeriod_DocumentId" = (SELECT t1."DocumentId" FROM "edfi"."GradingPeriod" t1 WHERE t1."GradingPeriodDescriptor_DescriptorId" = (SELECT x2."DescriptorId" FROM "dms"."Descriptor" x2 WHERE lower((x2."Namespace" || '#' || x2."CodeValue") COLLATE "pg_c_utf8") = lower(@nk2 COLLATE "pg_c_utf8") AND x2."ResourceKeyId" = CAST({1} AS smallint)) AND t1."GradingPeriodName" = @nk3 AND t1."School_SchoolId" = @nk4 AND t1."SchoolYear_SchoolYear" = @nk5) AND root."StudentSectionAssociation_DocumentId" = (SELECT t2."DocumentId" FROM "edfi"."StudentSectionAssociation" t2 WHERE t2."BeginDate" = @nk6 AND t2."Section_LocalCourseCode" = @nk7 AND t2."Section_SchoolId" = @nk8 AND t2."Section_SchoolYear" = @nk9 AND t2."Section_SectionIdentifier" = @nk10 AND t2."Section_SessionName" = @nk11 AND t2."Student_StudentUniqueId" = @nk12)) AND d."ResourceKeyId" = @resourceKeyId"""
    )]
    [TestCase(
        SqlDialect.Mssql,
        MssqlLinkedPredicate,
        """
        (SELECT (SELECT x1.[DescriptorId] FROM [dms].[Descriptor] x1 WHERE x1.[UriLowered] = LOWER(@nk1 COLLATE SQL_Latin1_General_CP1_CI_AS) AND x1.[ResourceKeyId] = CAST({0} AS smallint)) AS [Id]) k1
        CROSS APPLY (SELECT (SELECT x2.[DescriptorId] FROM [dms].[Descriptor] x2 WHERE x2.[UriLowered] = LOWER(@nk2 COLLATE SQL_Latin1_General_CP1_CI_AS) AND x2.[ResourceKeyId] = CAST({1} AS smallint)) AS [Id]) k2
        CROSS APPLY (SELECT (SELECT t1.[DocumentId] FROM [edfi].[GradingPeriod] t1 WHERE t1.[GradingPeriodDescriptor_DescriptorId] = k2.[Id] AND t1.[GradingPeriodName] = @nk3 AND t1.[School_SchoolId] = @nk4 AND t1.[SchoolYear_SchoolYear] = @nk5) AS [Id]) k3
        CROSS APPLY (SELECT (SELECT t2.[DocumentId] FROM [edfi].[StudentSectionAssociation] t2 WHERE t2.[BeginDate] = @nk6 AND t2.[Section_LocalCourseCode] = @nk7 AND t2.[Section_SchoolId] = @nk8 AND t2.[Section_SchoolYear] = @nk9 AND t2.[Section_SectionIdentifier] = @nk10 AND t2.[Section_SessionName] = @nk11 AND t2.[Student_StudentUniqueId] = @nk12) AS [Id]) k4
        CROSS APPLY (SELECT (SELECT root.[DocumentId] FROM [edfi].[Grade] root WHERE root.[GradeTypeDescriptor_DescriptorId] = k1.[Id] AND root.[GradingPeriodGradingPeriod_DocumentId] = k3.[Id] AND root.[StudentSectionAssociation_DocumentId] = k4.[Id]) AS [DocumentId]) nk
        """
    )]
    public void It_resolves_descriptor_parts_inside_referenced_identities_to_descriptor_ids(
        SqlDialect dialect,
        string expectedSqlFormat,
        string? expectedSourceFormat = null
    )
    {
        var mappingSet = MappingSet(dialect);
        object[] descriptorResourceKeyIds =
        [
            mappingSet.ResourceKeyIdByResource[new QualifiedResourceName("Ed-Fi", "GradeTypeDescriptor")],
            mappingSet.ResourceKeyIdByResource[new QualifiedResourceName("Ed-Fi", "GradingPeriodDescriptor")],
        ];

        var target = NaturalKeyCaptureTestIdentities.BuildTarget(
            mappingSet,
            NaturalKeyCaptureTestIdentities.Grade,
            NaturalKeyCaptureTestIdentities.GradeIdentity()
        );
        var command = NaturalKeyCaptureTestIdentities.Build(
            mappingSet,
            NaturalKeyCaptureTestIdentities.Grade,
            NaturalKeyCaptureTestIdentities.GradeIdentity()
        );

        // On SQL Server the descriptor inside the GradingPeriod reference (k2) is linked before GradingPeriod
        // (k3), which reads it.
        target
            .Predicate.CommandText.Should()
            .Be(string.Format(expectedSqlFormat, descriptorResourceKeyIds));
        (target.LookupSource?.CommandText)
            .Should()
            .Be(
                expectedSourceFormat is null
                    ? null
                    : string.Format(expectedSourceFormat, descriptorResourceKeyIds)
            );
        command.Parameters[5].Value.Should().Be(new DateOnly(2026, 8, 20));
    }

    [Test]
    public void It_writes_only_scalar_equality_subselects_and_never_uses_batch_lookup_parameter_names(
        [Values(SqlDialect.Pgsql, SqlDialect.Mssql)] SqlDialect dialect
    )
    {
        var mappingSet = MappingSet(dialect);
        (QualifiedResourceName Resource, DocumentIdentity Identity)[] keys =
        [
            (NaturalKeyCaptureTestIdentities.School, NaturalKeyCaptureTestIdentities.SchoolIdentity()),
            (NaturalKeyCaptureTestIdentities.Program, NaturalKeyCaptureTestIdentities.ProgramIdentity()),
            (NaturalKeyCaptureTestIdentities.Section, NaturalKeyCaptureTestIdentities.SectionIdentity()),
            (NaturalKeyCaptureTestIdentities.Grade, NaturalKeyCaptureTestIdentities.GradeIdentity()),
        ];

        foreach (var (resource, identity) in keys)
        {
            var (predicate, lookupSource) = NaturalKeyCaptureTestIdentities.BuildTarget(
                mappingSet,
                resource,
                identity
            );

            // The SQL Server lookup chain joins its links with CROSS APPLY, never with JOIN.
            foreach (var command in new[] { predicate, lookupSource }.OfType<RelationalCommand>())
            {
                foreach (
                    var forbidden in new[] { " TOP ", " LIMIT ", " IN ", " IN(", "EXISTS", " JOIN ", "@g" }
                )
                {
                    command.CommandText.Should().NotContainEquivalentOf(forbidden);
                }

                command
                    .Parameters.Select(parameter => parameter.Name)
                    .Should()
                    .OnlyContain(name => name.StartsWith("@nk") || name == "@resourceKeyId");
            }
        }
    }

    [Test]
    public void It_matches_nothing_and_binds_no_value_when_a_scalar_exceeds_its_column(
        [Values(SqlDialect.Pgsql, SqlDialect.Mssql)] SqlDialect dialect
    )
    {
        var target = NaturalKeyCaptureTestIdentities.BuildTarget(
            MappingSet(dialect),
            NaturalKeyCaptureTestIdentities.Program,
            NaturalKeyCaptureTestIdentities.ProgramIdentity(programName: new string('p', 61))
        );

        AssertNoMatch(dialect, target);
    }

    [Test]
    public void It_matches_nothing_and_binds_no_value_when_a_descriptor_uri_cannot_be_stored(
        [Values(SqlDialect.Pgsql, SqlDialect.Mssql)] SqlDialect dialect
    )
    {
        var target = NaturalKeyCaptureTestIdentities.BuildTarget(
            MappingSet(dialect),
            NaturalKeyCaptureTestIdentities.Program,
            NaturalKeyCaptureTestIdentities.ProgramIdentity(
                programTypeDescriptor: "uri://ed-fi.org/ProgramTypeDescriptor#"
                    + new string('x', NaturalKeyLookupLimits.MaxMssqlDescriptorUriProbeLength)
            )
        );

        AssertNoMatch(dialect, target);
    }

    [Test]
    public void It_matches_nothing_on_postgresql_when_a_value_contains_nul()
    {
        var target = NaturalKeyCaptureTestIdentities.BuildTarget(
            MappingSet(SqlDialect.Pgsql),
            NaturalKeyCaptureTestIdentities.Program,
            NaturalKeyCaptureTestIdentities.ProgramIdentity(programName: "Robo\0tics")
        );

        AssertNoMatch(SqlDialect.Pgsql, target);
    }

    [Test]
    public void It_matches_nothing_when_a_referenced_identity_value_does_not_parse(
        [Values(SqlDialect.Pgsql, SqlDialect.Mssql)] SqlDialect dialect
    )
    {
        var target = NaturalKeyCaptureTestIdentities.BuildTarget(
            MappingSet(dialect),
            NaturalKeyCaptureTestIdentities.Program,
            NaturalKeyCaptureTestIdentities.ProgramIdentity(educationOrganizationId: "not-a-number")
        );

        AssertNoMatch(dialect, target);
    }

    [Test]
    public void It_rejects_an_identity_missing_an_own_key_path()
    {
        var act = () =>
            NaturalKeyCaptureTestIdentities.Build(
                MappingSet(SqlDialect.Pgsql),
                NaturalKeyCaptureTestIdentities.Program,
                NaturalKeyCaptureTestIdentities.Identity(
                    ("$.educationOrganizationReference.educationOrganizationId", "255901"),
                    ("$.programName", "Robotics")
                )
            );

        act.Should().Throw<InvalidOperationException>().WithMessage("*$.programTypeDescriptor*");
    }

    [Test]
    public void It_rejects_an_identity_with_an_extra_path()
    {
        var act = () =>
            NaturalKeyCaptureTestIdentities.Build(
                MappingSet(SqlDialect.Mssql),
                NaturalKeyCaptureTestIdentities.School,
                NaturalKeyCaptureTestIdentities.Identity(("$.schoolId", "255901"), ("$.extra", "1"))
            );

        act.Should().Throw<InvalidOperationException>().WithMessage("*$.extra*");
    }

    [Test]
    public void It_keeps_its_text_through_the_composite_statement_rewriter(
        [Values(SqlDialect.Pgsql, SqlDialect.Mssql)] SqlDialect dialect
    )
    {
        var (predicate, lookupSource) = NaturalKeyCaptureTestIdentities.BuildTarget(
            MappingSet(dialect),
            NaturalKeyCaptureTestIdentities.Grade,
            NaturalKeyCaptureTestIdentities.GradeIdentity()
        );
        var allocator = new RelationalCompositeParameterAllocator();

        (lookupSource is null).Should().Be(dialect == SqlDialect.Pgsql);

        // The source and the predicate are rewritten separately at one ordinal, as the capture does, so their
        // parameters must be disjoint and each must reference every parameter it declares.
        foreach (var command in new[] { lookupSource, predicate }.OfType<RelationalCommand>())
        {
            var rewritten = RelationalCompositeStatementRewriter.Rewrite(
                command,
                allocator,
                statementOrdinal: 0
            );

            // @nk1 and @nk10..@nk12 share a prefix; each token must rename to its own issued name.
            rewritten.Sql.Should().Be(Regex.Replace(command.CommandText, @"@(\w+)", "@$1_s0"));
            rewritten
                .Parameters.Select(parameter => parameter.Value)
                .Should()
                .Equal(command.Parameters.Select(parameter => parameter.Value));
        }
    }

    private static void AssertNoMatch(
        SqlDialect dialect,
        (RelationalCommand Predicate, RelationalCommand? LookupSource) target
    )
    {
        target.Predicate.CommandText.Should().Be(dialect == SqlDialect.Pgsql ? PgsqlNoMatch : MssqlNoMatch);
        target.Predicate.Parameters.Select(parameter => parameter.Name).Should().Equal("@resourceKeyId");
        target.LookupSource.Should().BeNull("a key no stored row can hold emits no lookups");
    }
}

/// <summary>
/// Pins the whole POST capture statement the composite first phase emits, through the production helper on a
/// sealed builder. The predicate pins above stop short of the rewrite and the carrier around the predicate.
/// </summary>
[TestFixture]
public class Given_The_Natural_Key_Capture_Statement
{
    private static string CaptureStatementSql(
        SqlDialect dialect,
        QualifiedResourceName resource,
        DocumentIdentity identity
    )
    {
        var mappingSet = NaturalKeyLookupTestMappingSets.Ds52(dialect);
        var builder = new RelationalCompositeCommandBuilder(
            IRelationalCompositeCommandDialect.Create(dialect)
        );
        var ordinal = RelationalWriteTargetLookupSupport.AppendNaturalKeyCaptureTarget(
            builder,
            mappingSet,
            mappingSet.WritePlansByResource[resource],
            identity
        );

        return builder.Seal().StatementsInOrder.Single(statement => statement.Ordinal == ordinal).Sql;
    }

    [Test]
    public void It_emits_the_sql_server_capture_statement_for_a_scalar_key_byte_for_byte()
    {
        CaptureStatementSql(
                SqlDialect.Mssql,
                NaturalKeyCaptureTestIdentities.School,
                NaturalKeyCaptureTestIdentities.SchoolIdentity()
            )
            .Should()
            .Be(
                """
                SELECT
                    @dms_composite_target_documentid = d.[DocumentId],
                    @dms_composite_target_contentversion = d.[ContentVersion],
                    @dms_composite_target_documentuuid = d.[DocumentUuid]
                FROM [dms].[Document] d WITH (UPDLOCK, ROWLOCK)
                WHERE d.[DocumentId] = (SELECT root.[DocumentId] FROM [edfi].[School] root WHERE root.[SchoolId] = @nk1_s0) AND d.[ResourceKeyId] = @resourceKeyId_s0;

                SELECT
                    @dms_composite_target_documentid AS [DocumentId],
                    @dms_composite_target_contentversion AS [ContentVersion],
                    @dms_composite_target_documentuuid AS [DocumentUuid];
                """
            );
    }

    [Test]
    public void It_emits_the_postgresql_capture_statement_for_a_scalar_key_byte_for_byte()
    {
        CaptureStatementSql(
                SqlDialect.Pgsql,
                NaturalKeyCaptureTestIdentities.School,
                NaturalKeyCaptureTestIdentities.SchoolIdentity()
            )
            .Should()
            .Be(
                PgsqlCaptureStatement(
                    """d."DocumentId" = (SELECT root."DocumentId" FROM "edfi"."School" root WHERE root."SchoolId" = @nk1_s0) AND d."ResourceKeyId" = @resourceKeyId_s0"""
                )
            );
    }

    [Test]
    public void It_emits_the_postgresql_capture_statement_for_a_reference_and_descriptor_key_byte_for_byte()
    {
        var mappingSet = NaturalKeyLookupTestMappingSets.Ds52(SqlDialect.Pgsql);
        var descriptorResourceKeyId = mappingSet.ResourceKeyIdByResource[
            NaturalKeyLookupTestMappingSets.ProgramTypeDescriptor
        ];

        CaptureStatementSql(
                SqlDialect.Pgsql,
                NaturalKeyCaptureTestIdentities.Program,
                NaturalKeyCaptureTestIdentities.ProgramIdentity()
            )
            .Should()
            .Be(
                PgsqlCaptureStatement(
                    $"""d."DocumentId" = (SELECT root."DocumentId" FROM "edfi"."Program" root WHERE root."EducationOrganization_DocumentId" = (SELECT t1."DocumentId" FROM "edfi"."EducationOrganizationIdentity" t1 WHERE t1."EducationOrganizationId" = @nk1_s0) AND root."ProgramName" = @nk2_s0 AND root."ProgramTypeDescriptor_DescriptorId" = (SELECT x1."DescriptorId" FROM "dms"."Descriptor" x1 WHERE lower((x1."Namespace" || '#' || x1."CodeValue") COLLATE "pg_c_utf8") = lower(@nk3_s0 COLLATE "pg_c_utf8") AND x1."ResourceKeyId" = CAST({descriptorResourceKeyId} AS smallint))) AND d."ResourceKeyId" = @resourceKeyId_s0"""
                )
            );
    }

    /// <summary>
    /// Criterion 7: the SQL Server capture resolves every lookup inside its one statement, so it reads one
    /// snapshot under RCSI. A form that assigned the lookups to variables in statements of their own ahead of
    /// the capture, <c>SET @v = (SELECT ... FROM ...)</c>, would put a <c>SELECT</c> and a <c>FROM</c> in the
    /// command text before the capture's assignment select, which this test refuses.
    /// </summary>
    [Test]
    public void It_resolves_every_sql_server_lookup_inside_the_one_capture_statement()
    {
        var mappingSet = NaturalKeyLookupTestMappingSets.Ds52(SqlDialect.Mssql);
        var builder = new RelationalCompositeCommandBuilder(
            IRelationalCompositeCommandDialect.Create(SqlDialect.Mssql)
        );
        RelationalWriteTargetLookupSupport.AppendNaturalKeyCaptureTarget(
            builder,
            mappingSet,
            mappingSet.WritePlansByResource[NaturalKeyCaptureTestIdentities.Grade],
            NaturalKeyCaptureTestIdentities.GradeIdentity()
        );

        var sealedCommand = builder.Seal();

        var capture = sealedCommand.StatementsInOrder.Should().ContainSingle().Subject;
        capture.ResultSetCount.Should().Be(1);
        capture.ResultShape.Should().Be(RelationalCompositeResultShape.Rows);

        var commandText = sealedCommand.Command.CommandText;
        var assignmentStart = commandText.IndexOf(
            "SELECT\n    @dms_composite_target_documentid = d.[DocumentId]",
            StringComparison.Ordinal
        );
        assignmentStart.Should().BePositive();
        var assignmentEnd = commandText.IndexOf(';', assignmentStart);
        var assignmentSelect = commandText[assignmentStart..assignmentEnd];

        Regex.Matches(assignmentSelect, Regex.Escape("[dms].[Descriptor]")).Should().HaveCount(2);
        assignmentSelect
            .Should()
            .Contain("[edfi].[GradingPeriod]")
            .And.Contain("[edfi].[StudentSectionAssociation]")
            .And.Contain("[edfi].[Grade]")
            .And.Contain("[dms].[Document] d")
            .And.EndWith("OPTION (FORCE ORDER)");

        // Only the option prologue and the carrier declaration come before the capture.
        var beforeCapture = commandText[..assignmentStart];
        beforeCapture.Should().NotContainEquivalentOf("SELECT");
        beforeCapture.Should().NotContainEquivalentOf("FROM");
        beforeCapture.Should().Contain("DECLARE @dms_composite_target_documentid");
    }

    private static string PgsqlCaptureStatement(string predicateSql) => $"""
        WITH target AS (
            SELECT d."DocumentId", d."ContentVersion", d."DocumentUuid"
            FROM dms."Document" d
            WHERE {predicateSql}
            FOR UPDATE
        ),
        captured AS (
            SELECT set_config(
                'dms.composite_target_documentid',
                COALESCE((SELECT "DocumentId"::text FROM target), ''),
                true
            ) AS "CapturedToken"
        )
        SELECT
            (SELECT "DocumentId" FROM target) AS "DocumentId",
            (SELECT "ContentVersion" FROM target) AS "ContentVersion",
            (SELECT "DocumentUuid" FROM target) AS "DocumentUuid",
            (SELECT "CapturedToken" FROM captured) AS "CapturedToken";
        """;
}

/// <summary>
/// The capture predicate declares each <c>@nk</c> parameter on SQL Server from its key column or the
/// descriptor URI width, so the declarations do not vary with the request's values. A decimal key the column
/// cannot hold exactly stays a definite miss rather than being rounded into a match.
/// </summary>
[TestFixture]
[Parallelizable]
public class Given_The_Natural_Key_Capture_Predicate_Parameter_Declarations
{
    private const string KeyPath = "$.key";

    private static OwnNaturalKeyProbe ScalarKeyProbe(RelationalScalarType scalarType) =>
        new(
            NaturalKeyCaptureTestIdentities.School,
            new DbTableName(new DbSchemaName("edfi"), "School"),
            [
                new NaturalKeyProbeKeyColumn(
                    new JsonPathExpression(KeyPath, []),
                    new DbColumnName("Key"),
                    new NaturalKeyProbeKeyBinding.Scalar(scalarType)
                ),
            ],
            new DbColumnName("DocumentId")
        );

    /// <summary>Captures one scalar key on SQL Server, returning its parameter, or null for a definite miss.</summary>
    private static RelationalParameter? CaptureScalarKey(RelationalScalarType scalarType, string rawValue)
    {
        var builder = new NaturalKeyCapturePredicateBuilder(
            NaturalKeyLookupTestMappingSets.Ds52(SqlDialect.Mssql),
            [],
            ScalarKeyProbe(scalarType),
            NaturalKeyCaptureTestIdentities.Identity((KeyPath, rawValue))
        );

        if (builder.TryBuildRootSubselect(out _))
        {
            return builder.Parameters.Single();
        }

        builder.Parameters.Should().BeEmpty();
        return null;
    }

    [Test]
    public void It_declares_identity_strings_and_descriptor_uris_the_same_for_short_and_long_values()
    {
        var mappingSet = NaturalKeyLookupTestMappingSets.Ds52(SqlDialect.Mssql);
        var shortValues = NaturalKeyCaptureTestIdentities.Build(
            mappingSet,
            NaturalKeyCaptureTestIdentities.Program,
            NaturalKeyCaptureTestIdentities.ProgramIdentity(
                programName: "R",
                programTypeDescriptor: "uri://ed-fi.org/ProgramTypeDescriptor#S"
            )
        );
        var longValues = NaturalKeyCaptureTestIdentities.Build(
            mappingSet,
            NaturalKeyCaptureTestIdentities.Program,
            NaturalKeyCaptureTestIdentities.ProgramIdentity(
                programName: new string('p', 60),
                programTypeDescriptor: "uri://ed-fi.org/ProgramTypeDescriptor#" + new string('x', 3000)
            )
        );

        var declarations = MssqlParameterDeclarationTestSupport.Declarations(shortValues);

        MssqlParameterDeclarationTestSupport.Declarations(longValues).Should().Equal(declarations);
        declarations["@nk1"].Should().Be((SqlDbType.BigInt, 0, (byte)0, (byte)0));
        declarations["@nk2"].Should().Be((SqlDbType.NVarChar, 60, (byte)0, (byte)0));
        declarations["@nk3"]
            .Should()
            .Be(
                (
                    SqlDbType.NVarChar,
                    NaturalKeyLookupLimits.MaxMssqlDescriptorUriProbeLength,
                    (byte)0,
                    (byte)0
                )
            );
    }

    [TestCase("1.24", SqlDbType.Decimal, (byte)5, (byte)2)]
    [TestCase("2026-12-02T08:30:00Z", SqlDbType.DateTime2, (byte)0, (byte)7)]
    [TestCase("08:30:15", SqlDbType.Time, (byte)0, (byte)7)]
    public void It_declares_decimal_date_time_and_time_keys_from_their_columns(
        string rawValue,
        SqlDbType expectedType,
        byte expectedPrecision,
        byte expectedScale
    )
    {
        var scalarType = expectedType switch
        {
            SqlDbType.Decimal => new RelationalScalarType(ScalarKind.Decimal, Decimal: (5, 2)),
            SqlDbType.DateTime2 => new RelationalScalarType(ScalarKind.DateTime),
            _ => new RelationalScalarType(ScalarKind.Time),
        };

        var parameter = CaptureScalarKey(scalarType, rawValue);

        MssqlParameterDeclarationTestSupport
            .Declaration(parameter!)
            .Should()
            .Be((expectedType, 0, expectedPrecision, expectedScale));
    }

    [Test]
    public void It_misses_a_decimal_key_with_more_places_than_its_column_on_sql_server()
    {
        CaptureScalarKey(new RelationalScalarType(ScalarKind.Decimal, Decimal: (5, 2)), "1.239")
            .Should()
            .BeNull();
    }

    [Test]
    public void It_binds_a_decimal_key_whose_extra_places_are_zeros()
    {
        var parameter = CaptureScalarKey(
            new RelationalScalarType(ScalarKind.Decimal, Decimal: (5, 2)),
            "1.240"
        );

        parameter!.Value.Should().Be(1.24m);
        MssqlParameterDeclarationTestSupport.BindSql(parameter).Value.ToString().Should().Be("1.24");
    }

    [TestCase("1.25", true)]
    [TestCase("100000000", false)]
    public void It_checks_exactness_at_scales_beyond_clr_decimal(string rawValue, bool expectBound)
    {
        // decimal(38,30) leaves eight integer digits, so nine cannot be held.
        var parameter = CaptureScalarKey(
            new RelationalScalarType(ScalarKind.Decimal, Decimal: (38, 30)),
            rawValue
        );

        if (expectBound)
        {
            MssqlParameterDeclarationTestSupport
                .Declaration(parameter!)
                .Should()
                .Be((SqlDbType.Decimal, 0, (byte)38, (byte)30));
        }
        else
        {
            parameter.Should().BeNull();
        }
    }
}

[TestFixture]
public class Given_The_Descriptor_Uri_Fold_Helpers
{
    [TestCase(
        SqlDialect.Pgsql,
        "lower((d.\"Namespace\" || '#' || d.\"CodeValue\") COLLATE \"pg_c_utf8\") = lower(@uri COLLATE \"pg_c_utf8\")"
    )]
    [TestCase(SqlDialect.Mssql, "d.[UriLowered] = LOWER(@uri COLLATE SQL_Latin1_General_CP1_CI_AS)")]
    public void It_keeps_the_live_fold_for_a_uri_parameter(SqlDialect dialect, string expectedSql)
    {
        NaturalKeyCapturePredicateBuilder
            .BuildDescriptorUriFoldPredicate(
                dialect,
                DescriptorProbeTarget.SharedDescriptorTable,
                "d",
                "@uri"
            )
            .Should()
            .Be(expectedSql);
    }

    [TestCase(SqlDialect.Pgsql, "(c.\"OldNamespace\" || '#' || c.\"OldCodeValue\")")]
    [TestCase(SqlDialect.Mssql, "(c.[OldNamespace] + N'#' + c.[OldCodeValue])")]
    public void It_reconstructs_a_tracked_descriptor_uri(SqlDialect dialect, string expectedSql)
    {
        NaturalKeyCapturePredicateBuilder
            .BuildTrackedDescriptorUri(dialect, "c", new("OldNamespace"), new("OldCodeValue"))
            .Should()
            .Be(expectedSql);
    }

    [TestCase(
        SqlDialect.Pgsql,
        "lower((d.\"Namespace\" || '#' || d.\"CodeValue\") COLLATE \"pg_c_utf8\") = lower((c.\"OldNamespace\" || '#' || c.\"OldCodeValue\") COLLATE \"pg_c_utf8\")"
    )]
    [TestCase(
        SqlDialect.Mssql,
        "d.[UriLowered] = LOWER((c.[OldNamespace] + N'#' + c.[OldCodeValue]) COLLATE SQL_Latin1_General_CP1_CI_AS)"
    )]
    public void It_folds_a_tracked_uri_against_the_live_descriptor_index(
        SqlDialect dialect,
        string expectedSql
    )
    {
        NaturalKeyCapturePredicateBuilder
            .BuildDescriptorUriFoldPredicate(
                dialect,
                DescriptorProbeTarget.SharedDescriptorTable,
                "d",
                NaturalKeyCapturePredicateBuilder.BuildTrackedDescriptorUri(
                    dialect,
                    "c",
                    new("OldNamespace"),
                    new("OldCodeValue")
                )
            )
            .Should()
            .Be(expectedSql);
    }

    [TestCase(
        SqlDialect.Pgsql,
        "lower((t.\"OldNamespace\" || '#' || t.\"OldCodeValue\") COLLATE \"pg_c_utf8\") = lower((c.\"OldKind_Namespace\" || '#' || c.\"OldKind_CodeValue\") COLLATE \"pg_c_utf8\")"
    )]
    [TestCase(
        SqlDialect.Mssql,
        "LOWER((t.[OldNamespace] + N'#' + t.[OldCodeValue]) COLLATE SQL_Latin1_General_CP1_CI_AS) = LOWER((c.[OldKind_Namespace] + N'#' + c.[OldKind_CodeValue]) COLLATE SQL_Latin1_General_CP1_CI_AS)"
    )]
    public void It_folds_two_tracked_uris_on_both_sides(SqlDialect dialect, string expectedSql)
    {
        NaturalKeyCapturePredicateBuilder
            .BuildTrackedDescriptorUriFoldPredicate(
                dialect,
                NaturalKeyCapturePredicateBuilder.BuildTrackedDescriptorUri(
                    dialect,
                    "t",
                    new("OldNamespace"),
                    new("OldCodeValue")
                ),
                NaturalKeyCapturePredicateBuilder.BuildTrackedDescriptorUri(
                    dialect,
                    "c",
                    new("OldKind_Namespace"),
                    new("OldKind_CodeValue")
                )
            )
            .Should()
            .Be(expectedSql);
    }
}
