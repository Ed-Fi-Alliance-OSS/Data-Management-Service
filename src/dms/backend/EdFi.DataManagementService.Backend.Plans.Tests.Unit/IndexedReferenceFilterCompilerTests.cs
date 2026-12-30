// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Plans.Tests.Unit;

[TestFixture(SqlDialect.Pgsql)]
[TestFixture(SqlDialect.Mssql)]
public class Given_Reference_Filters_Of_The_Authoritative_Ds52_Model(SqlDialect dialect)
{
    private MappingSet _mappingSet = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp() => _mappingSet = Ds52FixtureHelper.BuildAndCompile(dialect).MappingSet;

    [TestCase("CourseTranscript", "StudentAcademicRecord")]
    [TestCase("Grade", "StudentSectionAssociation")]
    public void It_answers_a_filter_without_an_index_of_its_own_in_the_referenced_resource(
        string resource,
        string referencedResource
    )
    {
        StudentFilterOf(_mappingSet, resource)
            .IndexedReference.Should()
            .Be(
                new IndexedReferenceColumn(
                    new DbColumnName($"{referencedResource}_DocumentId"),
                    new DbTableName(new DbSchemaName("edfi"), referencedResource),
                    new DbColumnName("Student_StudentUniqueId")
                )
            );
    }

    [Test]
    public void It_reads_the_column_of_the_resource_when_that_one_is_indexed() =>
        StudentFilterOf(_mappingSet, "StudentSectionAssociation").IndexedReference.Should().BeNull();

    /// <summary>
    /// The rewritten filter selects the same rows only because the copy in the root row cannot differ from
    /// the referenced row: a foreign key over the document id and the copied identity ties the two together.
    /// </summary>
    [Test]
    public void It_only_follows_references_whose_copied_identity_a_foreign_key_keeps_equal()
    {
        var rewritten = _mappingSet
            .QueryCapabilitiesByResource.SelectMany(resource =>
                resource
                    .Value.SupportedFieldsByQueryField.Values.Select(static field => field.Target)
                    .OfType<RelationalQueryFieldTarget.RootColumn>()
                    .Where(static target => target.IndexedReference is not null)
                    .Select(target =>
                        (
                            _mappingSet.GetConcreteResourceModelOrThrow(resource.Key).RelationalModel.Root,
                            Target: target
                        )
                    )
            )
            .ToArray();

        rewritten.Should().NotBeEmpty();

        foreach (var (root, target) in rewritten)
        {
            var reference = target.IndexedReference!;
            var documentIdPair = (reference.ReferenceColumn, new DbColumnName("DocumentId"));
            var identityPair = (StorageColumn(root, target.Column), reference.Column);

            root.Constraints.OfType<TableConstraint.ForeignKey>()
                .Where(foreignKey => foreignKey.TargetTable == reference.Table)
                .Select(static foreignKey => foreignKey.Columns.Zip(foreignKey.TargetColumns).ToArray())
                .Should()
                .Contain(
                    pairs => pairs.Contains(documentIdPair) && pairs.Contains(identityPair),
                    $"{root.Table}.{target.Column.Value} is answered in {reference.Table}"
                );
        }
    }

    private static RelationalQueryFieldTarget.RootColumn StudentFilterOf(
        MappingSet mappingSet,
        string resource
    ) =>
        mappingSet
            .QueryCapabilitiesByResource[new QualifiedResourceName("Ed-Fi", resource)]
            .SupportedFieldsByQueryField["studentUniqueId"]
            .Target.Should()
            .BeOfType<RelationalQueryFieldTarget.RootColumn>()
            .Subject;

    private static DbColumnName StorageColumn(DbTableModel table, DbColumnName column) =>
        table.Columns.First(candidate => candidate.ColumnName == column).Storage
            is ColumnStorage.UnifiedAlias alias
            ? alias.CanonicalColumn
            : column;
}
