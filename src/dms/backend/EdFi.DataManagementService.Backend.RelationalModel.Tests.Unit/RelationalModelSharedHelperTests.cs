// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.RelationalModel.Tests.Unit;

[TestFixture]
public class Given_Relational_Model_Shared_Helpers
{
    /// <summary>
    /// It should match prefix segments for nested array scopes.
    /// </summary>
    [Test]
    public void It_should_match_prefix_segments_for_nested_array_scopes()
    {
        var prefix = JsonPathExpressionCompiler.Compile("$.addresses[*]");
        var path = JsonPathExpressionCompiler.Compile("$.addresses[*].periods[*].beginDate");

        RelationalModelSetSchemaHelpers.IsPrefixOf(prefix.Segments, path.Segments).Should().BeTrue();
    }

    /// <summary>
    /// It should reject mismatched prefix segments.
    /// </summary>
    [Test]
    public void It_should_reject_mismatched_prefix_segments()
    {
        var prefix = JsonPathExpressionCompiler.Compile("$.addresses[*]");
        var path = JsonPathExpressionCompiler.Compile("$.contacts[*].periods[*].beginDate");

        RelationalModelSetSchemaHelpers.IsPrefixOf(prefix.Segments, path.Segments).Should().BeFalse();
    }

    /// <summary>
    /// It should derive scope-relative semantic identity paths.
    /// </summary>
    [Test]
    public void It_should_derive_scope_relative_semantic_identity_paths()
    {
        var jsonScope = JsonPathExpressionCompiler.Compile("$.addresses[*]");
        var path = JsonPathExpressionCompiler.Compile("$.addresses[*].schoolReference.schoolId");

        RelationalModelSetSchemaHelpers
            .DeriveScopeRelativeSemanticIdentityPath(jsonScope, path)
            .Canonical.Should()
            .Be("$.schoolReference.schoolId");
    }

    /// <summary>
    /// It should reject scope-relative semantic identity paths outside the owning scope.
    /// </summary>
    [Test]
    public void It_should_reject_scope_relative_semantic_identity_paths_outside_the_owning_scope()
    {
        var jsonScope = JsonPathExpressionCompiler.Compile("$.addresses[*]");
        var path = JsonPathExpressionCompiler.Compile("$.contacts[*].schoolReference.schoolId");

        Action action = () =>
            RelationalModelSetSchemaHelpers.DeriveScopeRelativeSemanticIdentityPath(jsonScope, path);

        action
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot derive scope-relative semantic identity path for "
                    + "'$.contacts[*].schoolReference.schoolId': scope '$.addresses[*]' is not a prefix."
            );
    }

    /// <summary>
    /// It should reject scope-relative semantic identity paths that cross descendant arrays.
    /// </summary>
    [Test]
    public void It_should_reject_scope_relative_semantic_identity_paths_that_cross_descendant_arrays()
    {
        var jsonScope = JsonPathExpressionCompiler.Compile("$.addresses[*]");
        var path = JsonPathExpressionCompiler.Compile("$.addresses[*].periods[*].beginDate");

        Action action = () =>
            RelationalModelSetSchemaHelpers.DeriveScopeRelativeSemanticIdentityPath(jsonScope, path);

        action
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot derive scope-relative semantic identity path for "
                    + "'$.addresses[*].periods[*].beginDate' under scope '$.addresses[*]': "
                    + "stripped path contains '[*]'."
            );
    }

    /// <summary>
    /// It should assign expected scalar types for seeded key and locator columns.
    /// </summary>
    [Test]
    public void It_should_assign_expected_scalar_types_for_seeded_key_and_locator_columns()
    {
        var columns = RelationalModelSystemColumnFactory.BuildKeyColumns([
            new DbKeyColumn(RelationalNameConventions.DocumentIdColumnName, ColumnKind.ParentKeyPart),
            new DbKeyColumn(RelationalNameConventions.CollectionItemIdColumnName, ColumnKind.CollectionKey),
            new DbKeyColumn(
                RelationalNameConventions.ParentCollectionItemIdColumnName,
                ColumnKind.ParentKeyPart
            ),
            new DbKeyColumn(new DbColumnName("SchoolId"), ColumnKind.ParentKeyPart),
            new DbKeyColumn(RelationalNameConventions.OrdinalColumnName, ColumnKind.Ordinal),
        ]);

        columns
            .Select(column => (column.ColumnName.Value, column.ScalarType))
            .Should()
            .Equal(
                ("DocumentId", new RelationalScalarType(ScalarKind.Int64)),
                ("CollectionItemId", new RelationalScalarType(ScalarKind.Int64)),
                ("ParentCollectionItemId", new RelationalScalarType(ScalarKind.Int64)),
                ("SchoolId", new RelationalScalarType(ScalarKind.Int64)),
                ("Ordinal", new RelationalScalarType(ScalarKind.Int32))
            );
    }

    /// <summary>
    /// It should build stable-identity seeded columns for base and extension table kinds from shared metadata.
    /// </summary>
    [Test]
    public void It_should_build_stable_identity_seeded_columns_for_base_and_extension_table_kinds()
    {
        var baseCollectionColumns = RelationalModelStableIdentityHelper.BuildIdentityColumns(
            RelationalModelStableIdentityHelper.BuildCollectionTableIdentityMetadata(
                "School",
                isNestedCollection: true
            )
        );
        var collectionExtensionScopeColumns = RelationalModelStableIdentityHelper.BuildIdentityColumns(
            RelationalModelStableIdentityHelper.BuildCollectionExtensionScopeIdentityMetadata("School")
        );
        var extensionChildColumns = RelationalModelStableIdentityHelper.BuildIdentityColumns(
            RelationalModelStableIdentityHelper.BuildExtensionChildTableIdentityMetadata(
                "School",
                DbTableKind.CollectionExtensionScope
            )
        );

        baseCollectionColumns
            .Select(column => (column.ColumnName.Value, column.Kind, column.ScalarType))
            .Should()
            .Equal(
                ("CollectionItemId", ColumnKind.CollectionKey, new RelationalScalarType(ScalarKind.Int64)),
                ("School_DocumentId", ColumnKind.ParentKeyPart, new RelationalScalarType(ScalarKind.Int64)),
                (
                    "ParentCollectionItemId",
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64)
                ),
                ("Ordinal", ColumnKind.Ordinal, new RelationalScalarType(ScalarKind.Int32))
            );

        collectionExtensionScopeColumns
            .Select(column => (column.ColumnName.Value, column.Kind, column.ScalarType))
            .Should()
            .Equal(
                (
                    "BaseCollectionItemId",
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64)
                ),
                ("School_DocumentId", ColumnKind.ParentKeyPart, new RelationalScalarType(ScalarKind.Int64))
            );

        extensionChildColumns
            .Select(column => (column.ColumnName.Value, column.Kind, column.ScalarType))
            .Should()
            .Equal(
                ("CollectionItemId", ColumnKind.CollectionKey, new RelationalScalarType(ScalarKind.Int64)),
                ("School_DocumentId", ColumnKind.ParentKeyPart, new RelationalScalarType(ScalarKind.Int64)),
                (
                    "BaseCollectionItemId",
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64)
                ),
                ("Ordinal", ColumnKind.Ordinal, new RelationalScalarType(ScalarKind.Int32))
            );
    }

    /// <summary>
    /// It should build parent-scope FK columns and targets for root, collection, and extension parents.
    /// </summary>
    [Test]
    public void It_should_build_parent_scope_fk_columns_and_targets_for_root_collection_and_extension_parents()
    {
        var rootTable = CreateTable(
            "School",
            RelationalModelStableIdentityHelper.BuildRootTableIdentityMetadata()
        );
        var rootExtensionTable = CreateTable(
            "SchoolExtension",
            RelationalModelStableIdentityHelper.BuildRootExtensionTableIdentityMetadata()
        );
        var baseCollectionTable = CreateTable(
            "SchoolAddress",
            RelationalModelStableIdentityHelper.BuildCollectionTableIdentityMetadata(
                "School",
                isNestedCollection: false
            )
        );
        var nestedCollectionIdentity =
            RelationalModelStableIdentityHelper.BuildCollectionTableIdentityMetadata(
                "School",
                isNestedCollection: true
            );
        var alignedExtensionScopeTable = CreateTable(
            "SchoolExtensionAddress",
            RelationalModelStableIdentityHelper.BuildCollectionExtensionScopeIdentityMetadata("School")
        );
        var alignedExtensionChildIdentity =
            RelationalModelStableIdentityHelper.BuildExtensionChildTableIdentityMetadata(
                "School",
                DbTableKind.CollectionExtensionScope
            );

        RelationalModelStableIdentityHelper
            .BuildParentScopeForeignKeyColumns(baseCollectionTable.IdentityMetadata, rootTable)
            .Select(column => column.Value)
            .Should()
            .Equal("School_DocumentId");
        RelationalModelStableIdentityHelper
            .BuildParentScopeForeignKeyTargetColumns(rootTable)
            .Select(column => column.Value)
            .Should()
            .Equal("DocumentId");

        RelationalModelStableIdentityHelper
            .BuildParentScopeForeignKeyColumns(nestedCollectionIdentity, baseCollectionTable)
            .Select(column => column.Value)
            .Should()
            .Equal("ParentCollectionItemId", "School_DocumentId");
        RelationalModelStableIdentityHelper
            .BuildParentScopeForeignKeyTargetColumns(baseCollectionTable)
            .Select(column => column.Value)
            .Should()
            .Equal("CollectionItemId", "School_DocumentId");

        RelationalModelStableIdentityHelper
            .BuildParentScopeForeignKeyColumns(alignedExtensionChildIdentity, alignedExtensionScopeTable)
            .Select(column => column.Value)
            .Should()
            .Equal("BaseCollectionItemId", "School_DocumentId");
        RelationalModelStableIdentityHelper
            .BuildParentScopeForeignKeyTargetColumns(alignedExtensionScopeTable)
            .Select(column => column.Value)
            .Should()
            .Equal("BaseCollectionItemId", "School_DocumentId");

        RelationalModelStableIdentityHelper
            .BuildParentScopeForeignKeyColumns(rootExtensionTable.IdentityMetadata, rootTable)
            .Select(column => column.Value)
            .Should()
            .Equal("DocumentId");
        RelationalModelStableIdentityHelper
            .BuildParentScopeForeignKeyColumns(
                RelationalModelStableIdentityHelper.BuildExtensionChildTableIdentityMetadata(
                    "School",
                    DbTableKind.RootExtension
                ),
                rootExtensionTable
            )
            .Select(column => column.Value)
            .Should()
            .Equal("School_DocumentId");
        RelationalModelStableIdentityHelper
            .BuildParentScopeForeignKeyTargetColumns(rootExtensionTable)
            .Select(column => column.Value)
            .Should()
            .Equal("DocumentId");
    }

    /// <summary>
    /// It should read JSON Schema required properties with ordinal uniqueness.
    /// </summary>
    [Test]
    public void It_should_read_json_schema_required_properties_with_ordinal_uniqueness()
    {
        var schema = new JsonObject { ["required"] = new JsonArray("alpha", "beta", "alpha") };

        JsonSchemaRequirednessConventions
            .GetRequiredProperties(schema, "$.scope")
            .Should()
            .BeEquivalentTo("alpha", "beta");
    }

    /// <summary>
    /// It should reject malformed required arrays with a path-qualified diagnostic.
    /// </summary>
    [Test]
    public void It_should_reject_malformed_required_arrays_with_a_path_qualified_diagnostic()
    {
        var schema = new JsonObject { ["required"] = new JsonObject() };

        Action action = () => JsonSchemaRequirednessConventions.GetRequiredProperties(schema, "$.scope");

        action
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("Expected required to be an array at $.scope.required.");
    }

    /// <summary>
    /// It should reject malformed required entries with a path-qualified diagnostic.
    /// </summary>
    [Test]
    public void It_should_reject_malformed_required_entries_with_a_path_qualified_diagnostic()
    {
        var schema = new JsonObject { ["required"] = new JsonArray(17) };

        Action action = () => JsonSchemaRequirednessConventions.GetRequiredProperties(schema, "$.scope");

        action
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("Expected required entries to be strings at $.scope.required.");
    }

    /// <summary>
    /// It should read x-nullable booleans.
    /// </summary>
    [Test]
    public void It_should_read_x_nullable_booleans()
    {
        var nullableSchema = new JsonObject { ["x-nullable"] = true };
        var nonNullableSchema = new JsonObject();

        JsonSchemaRequirednessConventions.IsXNullable(nullableSchema, "$.field").Should().BeTrue();
        JsonSchemaRequirednessConventions.IsXNullable(nonNullableSchema, "$.field").Should().BeFalse();
    }

    /// <summary>
    /// It should reject malformed x-nullable values with a path-qualified diagnostic.
    /// </summary>
    [Test]
    public void It_should_reject_malformed_x_nullable_values_with_a_path_qualified_diagnostic()
    {
        var schema = new JsonObject { ["x-nullable"] = "true" };

        Action action = () => JsonSchemaRequirednessConventions.IsXNullable(schema, "$.field");

        action
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("Expected x-nullable to be a boolean at $.field.");
    }

    [Test]
    public void It_should_report_sorted_eligible_base_ambiguity_before_consulting_exclusions()
    {
        var resource = new QualifiedResourceName("Sample", "School");
        Dictionary<string, List<QualifiedResourceName>> baseResourcesByName = new(StringComparer.Ordinal)
        {
            ["School"] =
            [
                new QualifiedResourceName("Zeta", "School"),
                new QualifiedResourceName("Alpha", "School"),
            ],
        };
        IReadOnlySet<QualifiedResourceName> excludedResources = new HashSet<QualifiedResourceName>
        {
            new("Homograph", "School"),
        };

        Action act = () =>
            RelationalModelSetSchemaHelpers.ResolveBaseResourceForExtension(
                "School",
                resource,
                baseResourcesByName,
                static entry => entry,
                excludedResources
            );

        act.Should()
            .ThrowExactly<InvalidOperationException>()
            .Which.Message.Should()
            .Be(
                "Resource extension 'Sample:School' matched multiple concrete resources: Alpha:School, Zeta:School."
            );
    }

    [Test]
    public void It_should_report_sorted_qualified_standalone_base_candidates()
    {
        Dictionary<string, List<QualifiedResourceName>> baseResourcesByName = new(StringComparer.Ordinal);
        IReadOnlySet<QualifiedResourceName> excludedResources = new HashSet<QualifiedResourceName>
        {
            new("Zeta", "School"),
            new("Alpha", "School"),
            new("Other", "SchooL"),
        };

        Action act = () =>
            RelationalModelSetSchemaHelpers.ResolveBaseResourceForExtension(
                "School",
                new QualifiedResourceName("Sample", "School"),
                baseResourcesByName,
                static entry => entry,
                excludedResources
            );

        act.Should()
            .ThrowExactly<InvalidOperationException>()
            .Which.Message.Should()
            .Be(
                "Resource extension 'Sample:School' matches standalone extension-project resources: Alpha:School, Zeta:School. "
                    + "Standalone extension-project resources are unsupported as resource-extension bases. "
                    + "Select a core resource as the base."
            );
    }

    [Test]
    public void It_should_keep_the_missing_base_diagnostic_when_exclusion_evidence_is_omitted()
    {
        var resource = new QualifiedResourceName("Sample", "School");
        IReadOnlyDictionary<string, List<QualifiedResourceName>> baseResourcesByName = new Dictionary<
            string,
            List<QualifiedResourceName>
        >(StringComparer.Ordinal);

        Action act = () =>
            RelationalModelSetSchemaHelpers.ResolveBaseResourceForExtension(
                "School",
                resource,
                baseResourcesByName,
                static entry => entry
            );

        act.Should()
            .ThrowExactly<InvalidOperationException>()
            .Which.Message.Should()
            .Be("Resource extension 'Sample:School' did not match a concrete base resource.");
    }

    private static DbTableModel CreateTable(string tableName, DbTableIdentityMetadata identityMetadata)
    {
        return new DbTableModel(
            new DbTableName(new DbSchemaName("edfi"), tableName),
            JsonPathExpressionCompiler.Compile("$"),
            new TableKey("PK_" + tableName, []),
            RelationalModelStableIdentityHelper.BuildIdentityColumns(identityMetadata),
            []
        )
        {
            IdentityMetadata = identityMetadata,
        };
    }
}
