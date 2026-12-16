// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text;
using System.Text.Json.Nodes;
using static EdFi.DataManagementService.Backend.RelationalModel.Build.RelationalModelStableIdentityHelper;
using static EdFi.DataManagementService.Backend.RelationalModel.Constraints.ConstraintDerivationHelpers;
using static EdFi.DataManagementService.Backend.RelationalModel.Schema.RelationalModelSetSchemaHelpers;

namespace EdFi.DataManagementService.Backend.RelationalModel.SetPasses;

/// <summary>
/// Derives extension tables (<c>_ext</c>) from resource-extension schemas and aligns them to base scopes.
/// </summary>
public sealed class ExtensionTableDerivationPass : IRelationalModelSetPass
{
    private const string ExtensionPropertyName = "_ext";

    /// <summary>
    /// Immutable context threaded through the recursive schema walk. Groups parameters that remain
    /// constant for the lifetime of a single extension-table derivation.
    /// </summary>
    private sealed record ExtensionWalkContext(
        RelationalModelBuilderContext BuilderContext,
        INameOverrideProvider OverrideProvider,
        string ResourceLabel,
        ProjectSchemaInfo ExtensionProject,
        string BaseRootBaseName,
        string ExtensionRootBaseName,
        IReadOnlyDictionary<string, DbTableModel> BaseTablesByScope,
        IReadOnlySet<string> SharedBaseTableScopes,
        Dictionary<string, ExtensionTableBuilder> ExtensionTablesByScope,
        HashSet<string> IdentityPaths,
        IReadOnlySet<string> ReferenceIdentityPaths,
        IReadOnlySet<string> ReferenceObjectPaths,
        HashSet<string> UsedDescriptorPaths,
        List<DescriptorEdgeSource> DescriptorEdgeSources
    );

    /// <summary>
    /// Executes extension table derivation across all resource-extension schemas.
    /// </summary>
    /// <param name="context">The shared set-level builder context.</param>
    public void Execute(RelationalModelSetBuilderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var concreteResourceSchemas = context.EnumerateConcreteResourceSchemasInNameOrder().ToArray();
        HashSet<QualifiedResourceName> excludedStandaloneResources = [];
        var baseResourcesByName = SetPassHelpers.BuildExtensionBaseResourceLookup(
            context,
            static (index, model) => new ResourceEntry(index, model),
            excludedStandaloneResources
        );
        Dictionary<string, JsonObject> apiSchemaRootsByProjectEndpoint = new(StringComparer.Ordinal);

        foreach (var resourceContext in concreteResourceSchemas)
        {
            if (!IsResourceExtension(resourceContext))
            {
                continue;
            }

            var resource = new QualifiedResourceName(
                resourceContext.Project.ProjectSchema.ProjectName,
                resourceContext.ResourceName
            );

            if (!resourceContext.Project.ProjectSchema.IsExtensionProject)
            {
                throw new InvalidOperationException(
                    $"Resource extension '{FormatResource(resource)}' "
                        + "must be defined in an extension project."
                );
            }

            var baseEntry = ResolveBaseResourceForExtension(
                resourceContext.ResourceName,
                resource,
                baseResourcesByName,
                static entry => entry.Model.ResourceKey.Resource,
                excludedStandaloneResources
            );
            var baseModel = context.ConcreteResourcesInNameOrder[baseEntry.Index];
            var baseSchemaContext = concreteResourceSchemas[baseEntry.Index];

            var baseOverrideContext = context.GetOrCreateResourceBuilderContext(baseSchemaContext);
            var extensionOverrideContext = context.GetOrCreateResourceBuilderContext(resourceContext);
            var overrideProvider = new CompositeNameOverrideProvider(
                extensionOverrideContext,
                baseOverrideContext
            );
            var extensionContext = BuildExtensionContext(
                context,
                resourceContext,
                apiSchemaRootsByProjectEndpoint
            );

            var extensionResult = DeriveExtensionTables(
                extensionContext,
                overrideProvider,
                $"{resource.ProjectName}:{resource.ResourceName}",
                baseModel.RelationalModel,
                resourceContext.Project.ProjectSchema,
                context.DialectRules
            );

            if (extensionResult.Tables.Count == 0 && extensionResult.DescriptorEdgeSources.Count == 0)
            {
                continue;
            }

            var updatedModel = MergeExtensionTables(baseModel.RelationalModel, extensionResult);
            context.ConcreteResourcesInNameOrder[baseEntry.Index] = baseModel with
            {
                RelationalModel = updatedModel,
            };
        }
    }

    /// <summary>
    /// Builds a relational model builder context for a resource extension using the extension project's schema
    /// and descriptor-path inventory.
    /// </summary>
    private static RelationalModelBuilderContext BuildExtensionContext(
        RelationalModelSetBuilderContext context,
        ConcreteResourceSchemaContext resourceContext,
        IDictionary<string, JsonObject> apiSchemaRootsByProjectEndpoint
    )
    {
        var projectSchema = resourceContext.Project.ProjectSchema;
        var apiSchemaRoot = GetApiSchemaRoot(
            apiSchemaRootsByProjectEndpoint,
            projectSchema.ProjectEndpointName,
            resourceContext.Project.EffectiveProject.ProjectSchema,
            cloneProjectSchema: true
        );

        var resourceKey = new QualifiedResourceName(projectSchema.ProjectName, resourceContext.ResourceName);
        var descriptorPaths = context.GetExtensionDescriptorPathsForResource(resourceKey);

        var builderContext = new RelationalModelBuilderContext
        {
            ApiSchemaRoot = apiSchemaRoot,
            ResourceEndpointName = resourceContext.ResourceEndpointName,
            DescriptorPathSource = DescriptorPathSource.Precomputed,
            DescriptorPathsByJsonPath = descriptorPaths,
            OverrideCollisionDetector = context.OverrideCollisionDetector,
        };

        new ExtractInputsStep().Execute(builderContext);
        ClearInheritedBaseContracts(builderContext);
        new ValidateJsonSchemaStep().Execute(builderContext);

        return builderContext;
    }

    /// <summary>
    /// Extension-table derivation walks only the extension payload under <c>jsonSchemaForInsert</c>, so
    /// inherited base identity and array-uniqueness contracts are not applicable in this context.
    /// </summary>
    private static void ClearInheritedBaseContracts(RelationalModelBuilderContext builderContext)
    {
        builderContext.IdentityJsonPaths = Array.Empty<JsonPathExpression>();
        builderContext.ArrayUniquenessConstraints = Array.Empty<ArrayUniquenessConstraintInput>();
    }

    /// <summary>
    /// Derives extension tables and descriptor edge sources from a resource extension schema.
    /// </summary>
    private static ExtensionDerivationResult DeriveExtensionTables(
        RelationalModelBuilderContext extensionContext,
        INameOverrideProvider overrideProvider,
        string resourceLabel,
        RelationalResourceModel baseModel,
        ProjectSchemaInfo extensionProject,
        ISqlDialectRules dialectRules
    )
    {
        var jsonSchemaForInsert = extensionContext.JsonSchemaForInsert
            ?? throw new InvalidOperationException(
                "JsonSchemaForInsert must be provided before deriving extension tables."
            );

        if (jsonSchemaForInsert is not JsonObject rootSchema)
        {
            throw new InvalidOperationException("Json schema root must be an object.");
        }

        JsonSchemaUnsupportedKeywordValidator.Validate(rootSchema, "$");

        var baseRootBaseName = baseModel.Root.Table.Name;
        var extensionRootBaseName = $"{baseRootBaseName}Extension";
        var baseTablesByScope = baseModel.TablesInDependencyOrder.ToDictionary(
            table => table.JsonScope.Canonical,
            StringComparer.Ordinal
        );
        var extensionTablesByScope = new Dictionary<string, ExtensionTableBuilder>(StringComparer.Ordinal);
        var referenceObjectPaths = BuildReferenceObjectPathSet(extensionContext.DocumentReferenceMappings);
        var sharedBaseTableScopes = FindSharedBaseTableScopes(
            rootSchema,
            extensionProject,
            referenceObjectPaths
        );

        var identityPaths = new HashSet<string>(
            extensionContext.IdentityJsonPaths.Select(path => path.Canonical),
            StringComparer.Ordinal
        );
        var referenceIdentityPaths = RelationalModelSetSchemaHelpers.BuildReferenceIdentityPathSet(
            extensionContext.DocumentReferenceMappings
        );
        var usedDescriptorPaths = new HashSet<string>(StringComparer.Ordinal);
        List<DescriptorEdgeSource> descriptorEdgeSources = [];

        var walkContext = new ExtensionWalkContext(
            extensionContext,
            overrideProvider,
            resourceLabel,
            extensionProject,
            baseRootBaseName,
            extensionRootBaseName,
            baseTablesByScope,
            sharedBaseTableScopes,
            extensionTablesByScope,
            identityPaths,
            referenceIdentityPaths,
            referenceObjectPaths,
            usedDescriptorPaths,
            descriptorEdgeSources
        );

        WalkSchema(rootSchema, tableBuilder: null, [], [], "$", hasOptionalAncestor: false, walkContext);

        EnsureAllDescriptorPathsUsed(extensionContext, usedDescriptorPaths);

        var orderedTables = extensionTablesByScope
            .Values.Select(builder => builder.Build())
            .OrderBy(table => SetPassHelpers.CountArrayDepth(table.JsonScope))
            .ThenBy(table => table.JsonScope.Canonical, StringComparer.Ordinal)
            .ToArray();

        ThrowIfDuplicateExtensionTableNames(orderedTables, resourceLabel, dialectRules);

        return new ExtensionDerivationResult(orderedTables, descriptorEdgeSources.ToArray());
    }

    /// <summary>
    /// Fails when two extension scopes of one resource extension derive the same physical table name, before
    /// later passes index the resource's tables by name. All of them are in the extension project's schema.
    /// Names are compared after identifier shortening, as the dialect creates them. SQL Server's default
    /// collations compare names without case, so names that differ only in case also collide there;
    /// PostgreSQL's quoted names stay distinct. Shortening hashes the whole derived name, so over-limit names
    /// that differ only in case get different hash suffixes and do not collide on either engine. A collision
    /// is reported under the first derived name in table order, with each scope whose derived name differs
    /// from it.
    /// </summary>
    private static void ThrowIfDuplicateExtensionTableNames(
        IReadOnlyList<DbTableModel> tables,
        string resourceLabel,
        ISqlDialectRules dialectRules
    )
    {
        var nameComparer =
            dialectRules.Dialect == SqlDialect.Mssql
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;
        var duplicates = tables
            .GroupBy(table => dialectRules.ShortenIdentifier(table.Table.Name), nameComparer)
            .Where(group => group.Count() > 1)
            .Select(group => (Name: group.First().Table.Name, Tables: group))
            .OrderBy(duplicate => duplicate.Name, StringComparer.Ordinal)
            .Select(duplicate =>
                $"table '{duplicate.Tables.First().Table.Schema.Value}.{duplicate.Name}' for scopes "
                + string.Join(
                    ", ",
                    duplicate
                        .Tables.OrderBy(table => table.JsonScope.Canonical, StringComparer.Ordinal)
                        .Select(table =>
                            string.Equals(table.Table.Name, duplicate.Name, StringComparison.Ordinal)
                                ? $"'{table.JsonScope.Canonical}'"
                                : $"'{table.JsonScope.Canonical}' (as '{table.Table.Name}')"
                        )
                )
            )
            .ToArray();

        if (duplicates.Length == 0)
        {
            return;
        }

        throw new InvalidOperationException(
            $"Resource extension '{resourceLabel}' derives duplicate extension table names: "
                + string.Join("; ", duplicates)
                + "."
        );
    }

    /// <summary>
    /// Finds the base table scopes that more than one extension site of the project maps to, such as
    /// <c>$</c> for <c>$._ext.{project}</c> and <c>$.classRanking._ext.{project}</c>. Site names must be known
    /// before the walk creates their tables, so this scan only locates sites, reading node kinds and project
    /// keys as the walk does: it skips nodes the walk would reject and leaves their diagnostics to the walk.
    /// </summary>
    private static HashSet<string> FindSharedBaseTableScopes(
        JsonObject rootSchema,
        ProjectSchemaInfo extensionProject,
        IReadOnlySet<string> referenceObjectPaths
    )
    {
        Dictionary<string, int> siteCountsByBaseTableScope = new(StringComparer.Ordinal);

        CountExtensionSites(
            rootSchema,
            [],
            extensionProject,
            referenceObjectPaths,
            siteCountsByBaseTableScope
        );

        return siteCountsByBaseTableScope
            .Where(entry => entry.Value > 1)
            .Select(entry => entry.Key)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Counts the project's extension sites under a schema node by the base table scope each maps to,
    /// following the same object properties, object array items and project subtrees as the walk, with
    /// node kinds resolved by the same convention, and skipping the reference links the walk skips.
    /// </summary>
    private static void CountExtensionSites(
        JsonObject schema,
        List<JsonPathSegment> pathSegments,
        ProjectSchemaInfo extensionProject,
        IReadOnlySet<string> referenceObjectPaths,
        Dictionary<string, int> siteCountsByBaseTableScope
    )
    {
        var schemaKind = JsonSchemaTraversalConventions.DetermineSchemaKind(schema);

        if (schemaKind == SchemaKind.Array)
        {
            if (
                schema["items"] is JsonObject itemsSchema
                && JsonSchemaTraversalConventions.DetermineSchemaKind(itemsSchema) == SchemaKind.Object
            )
            {
                CountExtensionSites(
                    itemsSchema,
                    [.. pathSegments, new JsonPathSegment.AnyArrayElement()],
                    extensionProject,
                    referenceObjectPaths,
                    siteCountsByBaseTableScope
                );
            }

            return;
        }

        if (schemaKind != SchemaKind.Object || schema["properties"] is not JsonObject propertiesObject)
        {
            return;
        }

        var scopePath = JsonPathExpressionCompiler.FromSegments(pathSegments).Canonical;

        foreach (var property in propertiesObject)
        {
            if (property.Value is not JsonObject propertySchema)
            {
                continue;
            }

            if (!string.Equals(property.Key, ExtensionPropertyName, StringComparison.Ordinal))
            {
                if (IsReferenceLink(referenceObjectPaths, scopePath, property.Key))
                {
                    continue;
                }

                CountExtensionSites(
                    propertySchema,
                    BuildPropertySegments(pathSegments, property.Key),
                    extensionProject,
                    referenceObjectPaths,
                    siteCountsByBaseTableScope
                );
                continue;
            }

            if (propertySchema["properties"] is not JsonObject projectKeysObject)
            {
                continue;
            }

            var projectKey = FindExtensionProjectKey(projectKeysObject, extensionProject);

            if (projectKey is null || projectKeysObject[projectKey] is not JsonObject projectSchema)
            {
                continue;
            }

            var baseTableScope = JsonPathExpressionCompiler
                .FromSegments(TrimToTableScope(StripExtensionRootPrefix(pathSegments, projectKey)))
                .Canonical;

            siteCountsByBaseTableScope[baseTableScope] =
                siteCountsByBaseTableScope.GetValueOrDefault(baseTableScope) + 1;

            CountExtensionSites(
                projectSchema,
                BuildPropertySegments(BuildPropertySegments(pathSegments, ExtensionPropertyName), projectKey),
                extensionProject,
                referenceObjectPaths,
                siteCountsByBaseTableScope
            );
        }
    }

    /// <summary>
    /// Whether a property is the <c>link</c> of a reference object, which extension derivation skips.
    /// </summary>
    private static bool IsReferenceLink(
        IReadOnlySet<string> referenceObjectPaths,
        string scopePath,
        string propertyKey
    ) =>
        string.Equals(propertyKey, "link", StringComparison.Ordinal)
        && referenceObjectPaths.Contains(scopePath);

    /// <summary>
    /// Merges derived extension tables and descriptor edge sources into the base resource model.
    /// </summary>
    private static RelationalResourceModel MergeExtensionTables(
        RelationalResourceModel baseModel,
        ExtensionDerivationResult extensionResult
    )
    {
        var existingTables = baseModel.TablesInDependencyOrder;
        var updatedTables = existingTables.Concat(extensionResult.Tables).ToArray();
        var updatedEdges = baseModel
            .DescriptorEdgeSources.Concat(extensionResult.DescriptorEdgeSources)
            .ToArray();

        return baseModel with
        {
            TablesInDependencyOrder = updatedTables,
            DescriptorEdgeSources = updatedEdges,
        };
    }

    /// <summary>
    /// Walks a schema node and dispatches to object/array handlers during extension table derivation.
    /// </summary>
    private static void WalkSchema(
        JsonObject schema,
        ExtensionTableBuilder? tableBuilder,
        List<JsonPathSegment> pathSegments,
        List<string> columnSegments,
        string schemaPath,
        bool hasOptionalAncestor,
        ExtensionWalkContext ctx
    )
    {
        var schemaKind = JsonSchemaTraversalConventions.DetermineSchemaKind(schema);

        switch (schemaKind)
        {
            case SchemaKind.Object:
                WalkObjectSchema(
                    schema,
                    tableBuilder,
                    pathSegments,
                    columnSegments,
                    schemaPath,
                    hasOptionalAncestor,
                    ctx
                );
                break;
            case SchemaKind.Array:
                WalkArraySchema(schema, tableBuilder, pathSegments, schemaPath, ctx);
                break;
            case SchemaKind.Scalar:
                var currentPath = JsonPathExpressionCompiler.FromSegments(pathSegments).Canonical;
                throw new InvalidOperationException($"Unexpected scalar schema at {currentPath}.");
            default:
                throw new InvalidOperationException("Unknown schema kind while deriving extension tables.");
        }
    }

    /// <summary>
    /// Walks an object schema node, adding scalar/descriptor columns and recursing into nested objects/arrays.
    /// </summary>
    private static void WalkObjectSchema(
        JsonObject schema,
        ExtensionTableBuilder? tableBuilder,
        List<JsonPathSegment> pathSegments,
        List<string> columnSegments,
        string schemaPath,
        bool hasOptionalAncestor,
        ExtensionWalkContext ctx
    )
    {
        if (!schema.TryGetPropertyValue("properties", out var propertiesNode) || propertiesNode is null)
        {
            return;
        }

        var scopePath = JsonPathExpressionCompiler.FromSegments(pathSegments).Canonical;

        if (propertiesNode is not JsonObject propertiesObject)
        {
            throw new InvalidOperationException($"Expected properties to be an object at {scopePath}.");
        }

        var requiredProperties = JsonSchemaRequirednessConventions.GetRequiredProperties(
            schema,
            pathSegments
        );

        foreach (var property in propertiesObject.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            if (property.Value is not JsonObject propertySchema)
            {
                var propertyPathForError = BuildPropertyPath(pathSegments, property.Key);

                throw new InvalidOperationException(
                    $"Expected property schema to be an object at {propertyPathForError}."
                );
            }

            if (string.Equals(property.Key, ExtensionPropertyName, StringComparison.Ordinal))
            {
                HandleExtensionProperty(propertySchema, pathSegments, schemaPath, ctx);
                continue;
            }

            if (IsReferenceLink(ctx.ReferenceObjectPaths, scopePath, property.Key))
            {
                continue;
            }

            var propertyPathSegments = BuildPropertySegments(pathSegments, property.Key);
            var propertyColumnSegments = BuildPropertyColumnSegments(columnSegments, property.Key);
            var propertyPath = JsonPathExpressionCompiler.FromSegments(propertyPathSegments);
            var propertySchemaPath = $"{schemaPath}.properties.{property.Key}";
            var isRequired = requiredProperties.Contains(property.Key);
            var isXNullable = JsonSchemaRequirednessConventions.IsXNullable(
                propertySchema,
                propertyPath.Canonical
            );
            var isOptional = !isRequired;
            var isNullable = hasOptionalAncestor || isOptional || isXNullable;
            var nextHasOptionalAncestor = hasOptionalAncestor || isOptional || isXNullable;

            JsonSchemaUnsupportedKeywordValidator.Validate(propertySchema, propertySchemaPath);

            var schemaKind = JsonSchemaTraversalConventions.DetermineSchemaKind(propertySchema);
            switch (schemaKind)
            {
                case SchemaKind.Object:
                case SchemaKind.Array:
                    WalkSchema(
                        propertySchema,
                        tableBuilder,
                        propertyPathSegments,
                        propertyColumnSegments,
                        propertySchemaPath,
                        nextHasOptionalAncestor,
                        ctx
                    );
                    break;
                case SchemaKind.Scalar:
                    if (tableBuilder is null)
                    {
                        if (ctx.BuilderContext.TryGetDescriptorPath(propertyPath, out _))
                        {
                            ctx.UsedDescriptorPaths.Add(propertyPath.Canonical);
                        }

                        continue;
                    }

                    AddScalarOrDescriptorColumn(
                        tableBuilder,
                        propertySchema,
                        propertyColumnSegments,
                        propertyPath,
                        isNullable,
                        ctx
                    );
                    break;
                default:
                    throw new InvalidOperationException($"Unknown schema kind at {propertyPath.Canonical}.");
            }
        }
    }

    /// <summary>
    /// Handles an <c>_ext</c> property by selecting the matching extension project subtree and walking it into
    /// an extension table aligned to the owning base scope. The project object is a materialized row, so its
    /// columns take requiredness from inside it, as references and child collection rows do: whether
    /// <c>_ext</c>, the project object or the enclosing objects are optional decides only whether the row
    /// exists.
    /// </summary>
    private static void HandleExtensionProperty(
        JsonObject extensionSchema,
        List<JsonPathSegment> owningScopeSegments,
        string schemaPath,
        ExtensionWalkContext ctx
    )
    {
        if (
            !extensionSchema.TryGetPropertyValue("properties", out var projectKeysNode)
            || projectKeysNode is null
        )
        {
            throw new InvalidOperationException(
                $"Expected extension site properties at {schemaPath}.properties.{ExtensionPropertyName}."
            );
        }

        if (projectKeysNode is not JsonObject projectKeysObject)
        {
            throw new InvalidOperationException(
                $"Expected extension site properties to be an object at {schemaPath}.properties.{ExtensionPropertyName}."
            );
        }

        var projectKey = ResolveExtensionProjectKey(projectKeysObject, ctx.ExtensionProject, schemaPath);

        if (!projectKeysObject.TryGetPropertyValue(projectKey, out var projectSchemaNode))
        {
            throw new InvalidOperationException(
                $"Extension project key '{projectKey}' not found at {schemaPath}.properties.{ExtensionPropertyName}."
            );
        }

        if (projectSchemaNode is null)
        {
            throw new InvalidOperationException(
                $"Expected extension project schema to be non-null at {schemaPath}.properties.{ExtensionPropertyName}.{projectKey}."
            );
        }

        if (projectSchemaNode is not JsonObject projectSchema)
        {
            throw new InvalidOperationException(
                $"Expected extension project schema to be an object at {schemaPath}.properties.{ExtensionPropertyName}.{projectKey}."
            );
        }

        var extensionPathSegments = BuildPropertySegments(owningScopeSegments, ExtensionPropertyName);
        var extensionPath = JsonPathExpressionCompiler.FromSegments(extensionPathSegments);
        var projectPathSegments = BuildPropertySegments(extensionPathSegments, projectKey);
        var projectPath = JsonPathExpressionCompiler.FromSegments(projectPathSegments);
        var projectSchemaPath = $"{schemaPath}.properties.{ExtensionPropertyName}.properties.{projectKey}";

        // These keywords govern only whether the row exists; they are still validated.
        _ = JsonSchemaRequirednessConventions.IsXNullable(extensionSchema, extensionPath.Canonical);
        _ = JsonSchemaRequirednessConventions.GetRequiredProperties(extensionSchema, extensionPathSegments);
        _ = JsonSchemaRequirednessConventions.IsXNullable(projectSchema, projectPath.Canonical);

        JsonSchemaUnsupportedKeywordValidator.Validate(projectSchema, projectSchemaPath);

        var extensionTableBuilder = GetOrCreateExtensionTableBuilder(
            owningScopeSegments,
            projectKey,
            projectPath,
            ctx.BaseRootBaseName,
            ctx.ExtensionRootBaseName,
            ctx.BaseTablesByScope,
            ctx.SharedBaseTableScopes,
            ctx.ExtensionTablesByScope,
            ctx.ExtensionProject,
            ctx.OverrideProvider,
            ctx.ResourceLabel,
            ctx.BuilderContext.OverrideCollisionDetector,
            string.IsNullOrWhiteSpace(ctx.BuilderContext.SuperclassResourceName)
                ? null
                : RelationalNameConventions.ToPascalCase(ctx.BuilderContext.SuperclassResourceName)
        );

        WalkSchema(
            projectSchema,
            extensionTableBuilder,
            projectPathSegments,
            [],
            projectSchemaPath,
            hasOptionalAncestor: false,
            ctx
        );
    }

    /// <summary>
    /// Walks an array schema, deriving child extension tables for array-of-object shapes and handling
    /// scalar/descriptor-array special cases.
    /// </summary>
    private static void WalkArraySchema(
        JsonObject schema,
        ExtensionTableBuilder? tableBuilder,
        List<JsonPathSegment> propertySegments,
        string schemaPath,
        ExtensionWalkContext ctx
    )
    {
        var arrayPath = JsonPathExpressionCompiler.FromSegments(propertySegments).Canonical;

        if (!schema.TryGetPropertyValue("items", out var itemsNode) || itemsNode is null)
        {
            throw new InvalidOperationException($"Array schema items must be an object at {arrayPath}.");
        }

        if (itemsNode is not JsonObject itemsSchema)
        {
            throw new InvalidOperationException($"Array schema items must be an object at {arrayPath}.");
        }

        var itemsSchemaPath = $"{schemaPath}.items";

        JsonSchemaUnsupportedKeywordValidator.Validate(itemsSchema, itemsSchemaPath);

        if (propertySegments.Count == 0 || propertySegments[^1] is not JsonPathSegment.Property property)
        {
            throw new InvalidOperationException("Array schema must be rooted at a property segment.");
        }

        List<JsonPathSegment> arraySegments = [.. propertySegments, new JsonPathSegment.AnyArrayElement()];
        var arrayPathExpression = JsonPathExpressionCompiler.FromSegments(arraySegments);
        var arrayScope = arrayPathExpression.Canonical;
        var defaultCollectionBaseName = RelationalNameConventions.ToCollectionBaseName(property.Name);
        var parentSuffix = tableBuilder is null
            ? string.Empty
            : string.Concat(tableBuilder.CollectionBaseNames);
        var hasOverride = ctx.OverrideProvider.TryGetNameOverride(
            arrayPathExpression,
            NameOverrideKind.Collection,
            out var overrideName
        );

        var itemsKind = JsonSchemaTraversalConventions.DetermineSchemaKind(itemsSchema);

        if (tableBuilder is null)
        {
            if (itemsKind == SchemaKind.Object)
            {
                WalkSchema(
                    itemsSchema,
                    tableBuilder: null,
                    arraySegments,
                    [],
                    itemsSchemaPath,
                    hasOptionalAncestor: false,
                    ctx
                );
                return;
            }

            if (itemsKind == SchemaKind.Scalar)
            {
                var elementPath = JsonPathExpressionCompiler.FromSegments(arraySegments);

                if (ctx.BuilderContext.TryGetDescriptorPath(elementPath, out _))
                {
                    ctx.UsedDescriptorPaths.Add(elementPath.Canonical);
                }
            }

            return;
        }

        var collectionBaseName = defaultCollectionBaseName;

        if (hasOverride)
        {
            var superclassBaseName = string.IsNullOrWhiteSpace(ctx.BuilderContext.SuperclassResourceName)
                ? null
                : RelationalNameConventions.ToPascalCase(ctx.BuilderContext.SuperclassResourceName);
            var includeSuperclass =
                !string.IsNullOrWhiteSpace(superclassBaseName)
                && !string.Equals(overrideName, defaultCollectionBaseName, StringComparison.Ordinal);
            var impliedPrefixes = RelationalModelSetSchemaHelpers.BuildCollectionOverridePrefixes(
                ctx.ExtensionRootBaseName,
                parentSuffix,
                ctx.BaseRootBaseName,
                includeSuperclass ? superclassBaseName : null
            );

            collectionBaseName = RelationalModelSetSchemaHelpers.ResolveCollectionOverrideBaseName(
                overrideName,
                impliedPrefixes,
                arrayPathExpression.Canonical,
                ctx.ResourceLabel
            );
        }

        if (itemsKind == SchemaKind.Object && HasExtensionProperty(itemsSchema))
        {
            WalkSchema(
                itemsSchema,
                tableBuilder: null,
                arraySegments,
                [],
                itemsSchemaPath,
                hasOptionalAncestor: false,
                ctx
            );
            return;
        }

        if (!ctx.ExtensionTablesByScope.TryGetValue(arrayScope, out var childTable))
        {
            childTable = CreateChildTableBuilder(
                tableBuilder,
                arraySegments,
                ctx.BaseRootBaseName,
                ctx.ExtensionRootBaseName,
                ctx.ExtensionProject,
                collectionBaseName,
                defaultCollectionBaseName,
                ctx.BuilderContext.OverrideCollisionDetector,
                ctx.ResourceLabel
            );
            ctx.ExtensionTablesByScope[arrayScope] = childTable;
        }

        switch (itemsKind)
        {
            case SchemaKind.Object:
                WalkSchema(
                    itemsSchema,
                    childTable,
                    arraySegments,
                    [],
                    itemsSchemaPath,
                    hasOptionalAncestor: false,
                    ctx
                );
                break;
            case SchemaKind.Scalar:
                AddDescriptorArrayColumn(childTable, itemsSchema, propertySegments, arraySegments, ctx);
                break;
            case SchemaKind.Array:
                throw new InvalidOperationException($"Array schema items must be an object at {arrayPath}.");
            default:
                throw new InvalidOperationException($"Unknown schema kind at {arrayPath}.");
        }
    }

    /// <summary>
    /// Gets an existing extension table builder for the given extension project scope or creates one aligned to
    /// the corresponding base table scope.
    /// </summary>
    private static ExtensionTableBuilder GetOrCreateExtensionTableBuilder(
        List<JsonPathSegment> owningScopeSegments,
        string projectKey,
        JsonPathExpression projectPath,
        string baseRootBaseName,
        string extensionRootBaseName,
        IReadOnlyDictionary<string, DbTableModel> baseTablesByScope,
        IReadOnlySet<string> sharedBaseTableScopes,
        Dictionary<string, ExtensionTableBuilder> extensionTablesByScope,
        ProjectSchemaInfo extensionProject,
        INameOverrideProvider overrideProvider,
        string resourceLabel,
        OverrideCollisionDetector? collisionDetector,
        string? superclassBaseName
    )
    {
        if (extensionTablesByScope.TryGetValue(projectPath.Canonical, out var existing))
        {
            return existing;
        }

        var baseScopeSegments = StripExtensionRootPrefix(owningScopeSegments, projectKey);
        var baseTableScopeSegments = TrimToTableScope(baseScopeSegments);
        var baseTableScope = JsonPathExpressionCompiler.FromSegments(baseTableScopeSegments).Canonical;

        if (!baseTablesByScope.TryGetValue(baseTableScope, out var baseTable))
        {
            throw new InvalidOperationException(
                $"Extension scope '{projectPath.Canonical}' maps to base scope '{baseTableScope}', "
                    + "but no base table was found for that scope."
            );
        }

        var (scopeCollectionBaseNames, scopeDefaultCollectionBaseNames) = BuildCollectionBaseNames(
            baseTableScopeSegments,
            overrideProvider,
            resourceLabel,
            baseRootBaseName,
            extensionRootBaseName,
            superclassBaseName
        );
        // Sites that share a table scope's key, such as $._ext.p and $.classRanking._ext.p, each add the
        // names of the objects they are inlined in. A lone site keeps the scope's name, as before such
        // sites could share a scope, so existing databases keep their tables.
        string[] inlinedObjectBaseNames = sharedBaseTableScopes.Contains(baseTableScope)
            ? BuildInlinedObjectBaseNames(baseScopeSegments, baseTableScopeSegments.Count)
            : [];
        string[] collectionBaseNames = [.. scopeCollectionBaseNames, .. inlinedObjectBaseNames];
        string[] defaultCollectionBaseNames = [.. scopeDefaultCollectionBaseNames, .. inlinedObjectBaseNames];
        var tableName = new DbTableName(
            extensionProject.PhysicalSchema,
            extensionRootBaseName + string.Concat(collectionBaseNames)
        );
        var isRootExtensionScope = baseTableScopeSegments.Count == 0;
        var tableKey = isRootExtensionScope
            ? BuildRootTableKey(tableName)
            : BuildCollectionAlignedScopeTableKey(tableName);
        var originalTableName = extensionRootBaseName + string.Concat(defaultCollectionBaseNames);
        var identityMetadata = isRootExtensionScope
            ? BuildRootExtensionTableIdentityMetadata()
            : BuildCollectionExtensionScopeIdentityMetadata(baseRootBaseName);
        var keyColumns = BuildIdentityColumns(identityMetadata);
        var originalColumns = BuildIdentityColumns(identityMetadata);
        var fkColumns = BuildParentScopeForeignKeyColumns(identityMetadata, baseTable);
        var fkName = ConstraintNaming.BuildForeignKeyName(tableName, baseTable.Table.Name);

        TableConstraint[] constraints =
        [
            new TableConstraint.ForeignKey(
                fkName,
                fkColumns,
                baseTable.Table,
                BuildParentScopeForeignKeyTargetColumns(baseTable),
                OnDelete: ReferentialAction.Cascade
            ),
        ];

        var table = new DbTableModel(tableName, projectPath, tableKey, keyColumns, constraints)
        {
            IdentityMetadata = identityMetadata,
        };
        collisionDetector?.RegisterTable(
            tableName,
            originalTableName,
            BuildTableOrigin(tableName, resourceLabel, projectPath)
        );

        for (var index = 0; index < keyColumns.Length; index++)
        {
            var finalColumn = keyColumns[index].ColumnName;
            var originalColumn = originalColumns[index].ColumnName;

            collisionDetector?.RegisterColumn(
                tableName,
                finalColumn,
                originalColumn.Value,
                BuildColumnOrigin(tableName, finalColumn, resourceLabel, projectPath)
            );
        }

        var builder = new ExtensionTableBuilder(table, collectionBaseNames, defaultCollectionBaseNames);

        extensionTablesByScope[projectPath.Canonical] = builder;

        return builder;
    }

    /// <summary>
    /// Creates a child extension table builder for an array-of-object extension property under a parent table.
    /// Extension child collections mirror core stable-key collection semantics while keeping extension-specific
    /// immediate parent locators for root-level and collection-aligned scopes.
    /// </summary>
    private static ExtensionTableBuilder CreateChildTableBuilder(
        ExtensionTableBuilder parent,
        List<JsonPathSegment> arraySegments,
        string baseRootBaseName,
        string extensionRootBaseName,
        ProjectSchemaInfo extensionProject,
        string collectionBaseName,
        string defaultCollectionBaseName,
        OverrideCollisionDetector? collisionDetector,
        string resourceLabel
    )
    {
        string[] collectionBaseNames = [.. parent.CollectionBaseNames, collectionBaseName];
        string[] defaultCollectionBaseNames =
        [
            .. parent.DefaultCollectionBaseNames,
            defaultCollectionBaseName,
        ];

        var tableName = new DbTableName(
            extensionProject.PhysicalSchema,
            extensionRootBaseName + string.Concat(collectionBaseNames)
        );
        var tableKey = BuildChildTableKey(tableName);
        var originalTableName = extensionRootBaseName + string.Concat(defaultCollectionBaseNames);
        var identityMetadata = BuildExtensionChildTableIdentityMetadata(
            baseRootBaseName,
            parent.Definition.IdentityMetadata.TableKind
        );
        var keyColumns = BuildIdentityColumns(identityMetadata);
        var originalColumns = BuildIdentityColumns(identityMetadata);
        var parentKeyColumns = BuildParentScopeForeignKeyColumns(identityMetadata, parent.Definition);
        var fkName = ConstraintNaming.BuildForeignKeyName(tableName, parent.Definition.Table.Name);

        TableConstraint[] constraints =
        [
            new TableConstraint.ForeignKey(
                fkName,
                parentKeyColumns,
                parent.Definition.Table,
                BuildParentScopeForeignKeyTargetColumns(parent.Definition),
                OnDelete: ReferentialAction.Cascade
            ),
        ];

        var jsonScope = JsonPathExpressionCompiler.FromSegments(arraySegments);
        var table = new DbTableModel(tableName, jsonScope, tableKey, keyColumns, constraints)
        {
            IdentityMetadata = identityMetadata,
        };

        collisionDetector?.RegisterTable(
            tableName,
            originalTableName,
            BuildTableOrigin(tableName, resourceLabel, jsonScope)
        );

        for (var index = 0; index < keyColumns.Length; index++)
        {
            var finalColumn = keyColumns[index].ColumnName;
            var originalColumn = originalColumns[index].ColumnName;

            collisionDetector?.RegisterColumn(
                tableName,
                finalColumn,
                originalColumn.Value,
                BuildColumnOrigin(tableName, finalColumn, resourceLabel, jsonScope)
            );
        }

        return new ExtensionTableBuilder(table, collectionBaseNames, defaultCollectionBaseNames);
    }

    /// <summary>
    /// Builds the ordered collection base names for a table scope from its property/array segments.
    /// </summary>
    private static (IReadOnlyList<string> Effective, IReadOnlyList<string> Default) BuildCollectionBaseNames(
        IReadOnlyList<JsonPathSegment> segments,
        INameOverrideProvider overrideProvider,
        string resourceLabel,
        string baseRootBaseName,
        string extensionRootBaseName,
        string? superclassBaseName
    )
    {
        List<string> effective = [];
        List<string> defaults = [];
        for (var index = 0; index < segments.Count - 1; index++)
        {
            if (
                segments[index] is JsonPathSegment.Property property
                && segments[index + 1] is JsonPathSegment.AnyArrayElement
            )
            {
                var defaultBaseName = RelationalNameConventions.ToCollectionBaseName(property.Name);
                var arraySegments = segments.Take(index + 2).ToArray();
                var arrayPath = JsonPathExpressionCompiler.FromSegments(arraySegments);
                var parentSuffix = string.Concat(effective);
                var hasOverride = overrideProvider.TryGetNameOverride(
                    arrayPath,
                    NameOverrideKind.Collection,
                    out var overrideName
                );

                var baseName = defaultBaseName;

                if (hasOverride)
                {
                    var includeSuperclass =
                        !string.IsNullOrWhiteSpace(superclassBaseName)
                        && !string.Equals(overrideName, defaultBaseName, StringComparison.Ordinal);
                    var impliedPrefixes = RelationalModelSetSchemaHelpers.BuildCollectionOverridePrefixes(
                        extensionRootBaseName,
                        parentSuffix,
                        baseRootBaseName,
                        includeSuperclass ? superclassBaseName : null
                    );

                    baseName = RelationalModelSetSchemaHelpers.ResolveCollectionOverrideBaseName(
                        overrideName,
                        impliedPrefixes,
                        arrayPath.Canonical,
                        resourceLabel
                    );
                }

                effective.Add(baseName);
                defaults.Add(defaultBaseName);
            }
        }

        return (effective.ToArray(), defaults.ToArray());
    }

    /// <summary>
    /// Builds collision-origin metadata for a derived extension table name.
    /// </summary>
    private static IdentifierCollisionOrigin BuildTableOrigin(
        DbTableName tableName,
        string resourceLabel,
        JsonPathExpression jsonScope
    )
    {
        var description = $"table {tableName.Schema.Value}.{tableName.Name}";

        return new IdentifierCollisionOrigin(description, resourceLabel, jsonScope.Canonical);
    }

    /// <summary>
    /// Builds collision-origin metadata for a derived extension column name.
    /// </summary>
    private static IdentifierCollisionOrigin BuildColumnOrigin(
        DbTableName tableName,
        DbColumnName columnName,
        string resourceLabel,
        JsonPathExpression jsonScope
    )
    {
        var description = $"column {tableName.Schema.Value}.{tableName.Name}.{columnName.Value}";

        return new IdentifierCollisionOrigin(description, resourceLabel, jsonScope.Canonical);
    }

    /// <summary>
    /// Strips the leading <c>_ext.{project}</c> prefix from a scope segment list when present.
    /// Nested extension sites already arrive rooted at the owning base scope and should pass through unchanged.
    /// </summary>
    private static IReadOnlyList<JsonPathSegment> StripExtensionRootPrefix(
        IReadOnlyList<JsonPathSegment> segments,
        string projectKey
    )
    {
        if (
            segments.Count >= 2
            && segments[0] is JsonPathSegment.Property { Name: ExtensionPropertyName }
            && segments[1] is JsonPathSegment.Property projectSegment
            && ExtensionProjectKeyComparer.Equals(projectSegment.Name, projectKey)
        )
        {
            return segments.Skip(2).ToArray();
        }

        if (segments.Count == 0)
        {
            return segments;
        }

        return segments;
    }

    /// <summary>
    /// Builds PascalCase name segments for the object properties between an owning table scope and an
    /// <c>_ext</c> site inlined into it, such as <c>ClassRanking</c> for <c>$.classRanking._ext.{project}</c>,
    /// that distinguish sites sharing that scope.
    /// </summary>
    private static string[] BuildInlinedObjectBaseNames(
        IReadOnlyList<JsonPathSegment> baseScopeSegments,
        int tableScopeSegmentCount
    )
    {
        return baseScopeSegments
            .Skip(tableScopeSegmentCount)
            .OfType<JsonPathSegment.Property>()
            .Select(property => RelationalNameConventions.ToPascalCase(property.Name))
            .ToArray();
    }

    /// <summary>
    /// Trims a segment list down to the nearest owning table scope (through the last array wildcard segment).
    /// </summary>
    private static IReadOnlyList<JsonPathSegment> TrimToTableScope(IReadOnlyList<JsonPathSegment> segments)
    {
        var lastArrayIndex = -1;

        for (var index = segments.Count - 1; index >= 0; index--)
        {
            if (segments[index] is JsonPathSegment.AnyArrayElement)
            {
                lastArrayIndex = index;
                break;
            }
        }

        if (lastArrayIndex < 0)
        {
            return [];
        }

        return segments.Take(lastArrayIndex + 1).ToArray();
    }

    /// <summary>
    /// Resolves which extension project key is present under an <c>_ext</c> object using endpoint name or
    /// project name matching.
    /// </summary>
    private static string ResolveExtensionProjectKey(
        JsonObject projectKeysObject,
        ProjectSchemaInfo extensionProject,
        string schemaPath
    ) =>
        FindExtensionProjectKey(projectKeysObject, extensionProject)
        ?? throw new InvalidOperationException(
            $"Extension project key '{extensionProject.ProjectEndpointName}' not found at "
                + $"{schemaPath}.properties.{ExtensionPropertyName}."
        );

    /// <summary>
    /// Finds the extension project's key under an <c>_ext</c> object, matching the endpoint name before the
    /// project name. Returns null when neither is present.
    /// </summary>
    private static string? FindExtensionProjectKey(
        JsonObject projectKeysObject,
        ProjectSchemaInfo extensionProject
    ) =>
        FindMatchingProjectKey(projectKeysObject, extensionProject.ProjectEndpointName)
        ?? FindMatchingProjectKey(projectKeysObject, extensionProject.ProjectName);

    /// <summary>
    /// Finds a matching project key in a <c>_ext</c> object using case-insensitive comparison.
    /// </summary>
    private static string? FindMatchingProjectKey(JsonObject projectKeysObject, string match) =>
        projectKeysObject
            .Where(entry => ExtensionProjectKeyComparer.Equals(entry.Key, match))
            .Select(entry => entry.Key)
            .FirstOrDefault();

    /// <summary>
    /// Builds a set of canonical reference object JSONPaths from the document reference mappings.
    /// </summary>
    private static HashSet<string> BuildReferenceObjectPathSet(
        IReadOnlyList<DocumentReferenceMapping> mappings
    )
    {
        HashSet<string> referenceObjectPaths = new(StringComparer.Ordinal);

        if (mappings.Count == 0)
        {
            return referenceObjectPaths;
        }

        foreach (var mapping in mappings)
        {
            referenceObjectPaths.Add(mapping.ReferenceObjectPath.Canonical);
        }

        return referenceObjectPaths;
    }

    /// <summary>
    /// Adds a descriptor FK column for an array whose items are scalar descriptor values.
    /// </summary>
    private static void AddDescriptorArrayColumn(
        ExtensionTableBuilder tableBuilder,
        JsonObject itemsSchema,
        List<JsonPathSegment> propertySegments,
        List<JsonPathSegment> arraySegments,
        ExtensionWalkContext ctx
    )
    {
        var elementPath = JsonPathExpressionCompiler.FromSegments(arraySegments);

        if (!ctx.BuilderContext.TryGetDescriptorPath(elementPath, out _))
        {
            var arrayPath = JsonPathExpressionCompiler.FromSegments(propertySegments).Canonical;

            throw new InvalidOperationException($"Array schema items must be an object at {arrayPath}.");
        }

        var columnSegments = BuildDescriptorArrayColumnSegments(propertySegments);
        var isNullable = JsonSchemaRequirednessConventions.IsXNullable(itemsSchema, elementPath.Canonical);

        AddScalarOrDescriptorColumn(tableBuilder, itemsSchema, columnSegments, elementPath, isNullable, ctx);
    }

    /// <summary>
    /// Returns true when the schema contains an <c>_ext</c> property under its properties object.
    /// </summary>
    private static bool HasExtensionProperty(JsonObject schema)
    {
        if (!schema.TryGetPropertyValue("properties", out var propertiesNode) || propertiesNode is null)
        {
            return false;
        }

        if (propertiesNode is not JsonObject propertiesObject)
        {
            throw new InvalidOperationException("Expected properties to be an object.");
        }

        return propertiesObject.ContainsKey(ExtensionPropertyName);
    }

    /// <summary>
    /// Adds either a scalar column or a bound descriptor FK column for the given schema node at the source path.
    /// </summary>
    private static void AddScalarOrDescriptorColumn(
        ExtensionTableBuilder tableBuilder,
        JsonObject schema,
        IReadOnlyList<string> columnSegments,
        JsonPathExpression sourcePath,
        bool isNullable,
        ExtensionWalkContext ctx
    )
    {
        if (ctx.ReferenceIdentityPaths.Contains(sourcePath.Canonical))
        {
            if (ctx.BuilderContext.TryGetDescriptorPath(sourcePath, out _))
            {
                ctx.UsedDescriptorPaths.Add(sourcePath.Canonical);
            }

            return;
        }

        if (ctx.BuilderContext.TryGetDescriptorPath(sourcePath, out var descriptorPathInfo))
        {
            var descriptorBaseName = ResolveColumnBaseName(
                ctx.OverrideProvider,
                sourcePath,
                columnSegments,
                out var originalDescriptorBaseName
            );
            var columnName = RelationalNameConventions.DescriptorIdColumnName(descriptorBaseName);
            var originalColumnName = RelationalNameConventions.DescriptorIdColumnName(
                originalDescriptorBaseName
            );
            var column = new DbColumnModel(
                columnName,
                ColumnKind.DescriptorFk,
                new RelationalScalarType(ScalarKind.Int32),
                isNullable,
                descriptorPathInfo.DescriptorValuePath,
                descriptorPathInfo.DescriptorResource
            );

            tableBuilder.AddColumn(
                column,
                originalColumnName.Value,
                BuildCollisionOrigin(
                    tableBuilder.Definition.Table,
                    columnName,
                    descriptorPathInfo.DescriptorValuePath,
                    ctx.ResourceLabel
                )
            );

            var isIdentityComponent = ctx.IdentityPaths.Contains(sourcePath.Canonical);
            ctx.DescriptorEdgeSources.Add(
                new DescriptorEdgeSource(
                    isIdentityComponent,
                    descriptorPathInfo.DescriptorValuePath,
                    tableBuilder.Definition.Table,
                    columnName,
                    descriptorPathInfo.DescriptorResource,
                    IsRequired: !isNullable,
                    IsRoleNamed: ReferenceRoleNameConventions.IsDescriptorRoleNamed(
                        descriptorPathInfo.DescriptorValuePath,
                        descriptorPathInfo.DescriptorResource
                    )
                )
            );

            ctx.UsedDescriptorPaths.Add(sourcePath.Canonical);
            return;
        }

        var scalarType = ResolveScalarType(schema, sourcePath, ctx.BuilderContext);
        var scalarBaseName = ResolveColumnBaseName(
            ctx.OverrideProvider,
            sourcePath,
            columnSegments,
            out var originalBaseName
        );
        var scalarColumn = new DbColumnModel(
            new DbColumnName(scalarBaseName),
            ColumnKind.Scalar,
            scalarType,
            isNullable,
            sourcePath,
            null
        );

        tableBuilder.AddColumn(
            scalarColumn,
            originalBaseName,
            BuildCollisionOrigin(
                tableBuilder.Definition.Table,
                scalarColumn.ColumnName,
                sourcePath,
                ctx.ResourceLabel
            )
        );
    }

    /// <summary>
    /// Resolves the base column name for an extension scalar property, applying a configured name override when present.
    /// </summary>
    private static string ResolveColumnBaseName(
        INameOverrideProvider overrideProvider,
        JsonPathExpression sourcePath,
        IReadOnlyList<string> columnSegments,
        out string originalBaseName
    )
    {
        originalBaseName = BuildColumnBaseName(columnSegments);

        return overrideProvider.TryGetNameOverride(sourcePath, NameOverrideKind.Column, out var overrideName)
            ? overrideName
            : originalBaseName;
    }

    /// <summary>
    /// Builds a collision-origin entry for a derived column used when reporting override collisions.
    /// </summary>
    private static IdentifierCollisionOrigin BuildCollisionOrigin(
        DbTableName tableName,
        DbColumnName columnName,
        JsonPathExpression sourcePath,
        string resourceLabel
    )
    {
        var description = $"column {tableName.Schema.Value}.{tableName.Name}.{columnName.Value}";

        return new IdentifierCollisionOrigin(description, resourceLabel, sourcePath.Canonical);
    }

    /// <summary>
    /// Resolves the relational scalar type for an extension schema node at the supplied path.
    /// </summary>
    private static RelationalScalarType ResolveScalarType(
        JsonObject schema,
        JsonPathExpression sourcePath,
        RelationalModelBuilderContext context
    )
    {
        var schemaType = GetSchemaType(schema, sourcePath.Canonical);

        return schemaType switch
        {
            "string" => ResolveStringType(schema, sourcePath, context),
            "integer" => ResolveIntegerType(schema, sourcePath),
            "number" => ResolveDecimalType(sourcePath, context),
            "boolean" => new RelationalScalarType(ScalarKind.Boolean),
            _ => throw new InvalidOperationException(
                $"Unsupported scalar type '{schemaType}' at {sourcePath.Canonical}."
            ),
        };
    }

    /// <summary>
    /// Resolves a string schema to a relational type, using format hints when present.
    /// </summary>
    private static RelationalScalarType ResolveStringType(
        JsonObject schema,
        JsonPathExpression sourcePath,
        RelationalModelBuilderContext context
    )
    {
        var format = GetOptionalString(schema, "format", sourcePath.Canonical);

        if (!string.IsNullOrWhiteSpace(format))
        {
            return format switch
            {
                "date" => new RelationalScalarType(ScalarKind.Date),
                "date-time" => new RelationalScalarType(ScalarKind.DateTime),
                "time" => new RelationalScalarType(ScalarKind.Time),
                _ => BuildStringType(schema, sourcePath, context),
            };
        }

        return BuildStringType(schema, sourcePath, context);
    }

    /// <summary>
    /// Resolves an unformatted string schema to a relational string type, enforcing max length when required.
    /// </summary>
    private static RelationalScalarType BuildStringType(
        JsonObject schema,
        JsonPathExpression sourcePath,
        RelationalModelBuilderContext context
    )
    {
        if (!schema.TryGetPropertyValue("maxLength", out var maxLengthNode) || maxLengthNode is null)
        {
            if (IsMaxLengthOmissionAllowed(sourcePath, context))
            {
                return new RelationalScalarType(ScalarKind.String);
            }

            throw new InvalidOperationException(
                $"String schema maxLength is required at {sourcePath.Canonical}. "
                    + "Set maxLength in MetaEd for string/sharedString."
            );
        }

        if (maxLengthNode is not JsonValue maxLengthValue)
        {
            throw new InvalidOperationException(
                $"Expected maxLength to be a number at {sourcePath.Canonical}."
            );
        }

        var maxLength = maxLengthValue.GetValue<int>();
        if (maxLength <= 0)
        {
            throw new InvalidOperationException(
                $"String schema maxLength must be positive at {sourcePath.Canonical}."
            );
        }

        return new RelationalScalarType(ScalarKind.String, maxLength);
    }

    /// <summary>
    /// Returns true when maxLength may be omitted for the given string path.
    /// </summary>
    private static bool IsMaxLengthOmissionAllowed(
        JsonPathExpression sourcePath,
        RelationalModelBuilderContext context
    )
    {
        return context.StringMaxLengthOmissionPaths.Contains(sourcePath.Canonical);
    }

    /// <summary>
    /// Resolves an integer schema to a 32-bit or 64-bit relational type based on format.
    /// </summary>
    private static RelationalScalarType ResolveIntegerType(JsonObject schema, JsonPathExpression sourcePath)
    {
        var format = GetOptionalString(schema, "format", sourcePath.Canonical);

        return format switch
        {
            "int64" => new RelationalScalarType(ScalarKind.Int64),
            _ => new RelationalScalarType(ScalarKind.Int32),
        };
    }

    /// <summary>
    /// Resolves a decimal schema to a relational decimal type using the required totalDigits/decimalPlaces
    /// metadata.
    /// </summary>
    private static RelationalScalarType ResolveDecimalType(
        JsonPathExpression sourcePath,
        RelationalModelBuilderContext context
    )
    {
        if (!context.TryGetDecimalPropertyValidationInfo(sourcePath, out var validationInfo))
        {
            throw new InvalidOperationException(
                $"Decimal property validation info is required for number properties at {sourcePath.Canonical}."
            );
        }

        if (validationInfo.TotalDigits is null || validationInfo.DecimalPlaces is null)
        {
            throw new InvalidOperationException(
                $"Decimal property validation info must include totalDigits and decimalPlaces at {sourcePath.Canonical}."
            );
        }

        if (validationInfo.TotalDigits <= 0 || validationInfo.DecimalPlaces < 0)
        {
            throw new InvalidOperationException(
                $"Decimal property validation info must be positive for {sourcePath.Canonical}."
            );
        }

        if (validationInfo.DecimalPlaces > validationInfo.TotalDigits)
        {
            throw new InvalidOperationException(
                $"Decimal places cannot exceed total digits for {sourcePath.Canonical}."
            );
        }

        return new RelationalScalarType(
            ScalarKind.Decimal,
            Decimal: (validationInfo.TotalDigits.Value, validationInfo.DecimalPlaces.Value)
        );
    }

    /// <summary>
    /// Returns the JSON Schema <c>type</c> for the node, throwing when missing or non-string.
    /// </summary>
    private static string GetSchemaType(JsonObject schema, string path)
    {
        if (!schema.TryGetPropertyValue("type", out var typeNode) || typeNode is null)
        {
            throw new InvalidOperationException($"Schema type must be specified at {path}.");
        }

        return typeNode switch
        {
            JsonValue jsonValue => jsonValue.GetValue<string>(),
            _ => throw new InvalidOperationException($"Expected type to be a string at {path}.type."),
        };
    }

    /// <summary>
    /// Reads an optional string-valued schema property, returning null when absent.
    /// </summary>
    private static string? GetOptionalString(JsonObject schema, string propertyName, string path)
    {
        if (!schema.TryGetPropertyValue(propertyName, out var valueNode) || valueNode is null)
        {
            return null;
        }

        return valueNode switch
        {
            JsonValue jsonValue => jsonValue.GetValue<string>(),
            _ => throw new InvalidOperationException(
                $"Expected {propertyName} to be a string at {path}.{propertyName}."
            ),
        };
    }

    /// <summary>
    /// Builds a deterministic column base name by PascalCasing each segment.
    /// </summary>
    private static string BuildColumnBaseName(IReadOnlyList<string> segments)
    {
        if (segments.Count == 0)
        {
            throw new InvalidOperationException("Column path must contain at least one segment.");
        }

        StringBuilder builder = new();

        foreach (var segment in segments)
        {
            builder.Append(RelationalNameConventions.ToPascalCase(segment));
        }

        return builder.ToString();
    }

    /// <summary>
    /// Builds column name segments for a descriptor array property.
    /// </summary>
    private static List<string> BuildDescriptorArrayColumnSegments(
        IReadOnlyList<JsonPathSegment> propertySegments
    )
    {
        if (propertySegments.Count == 0 || propertySegments[^1] is not JsonPathSegment.Property property)
        {
            throw new InvalidOperationException("Array schema must be rooted at a property segment.");
        }

        var singular = RelationalNameConventions.SingularizeCollectionSegment(property.Name);
        List<string> columnSegments = [singular];

        return columnSegments;
    }

    /// <summary>
    /// Builds a property path segment list by appending the property name to the current scope segments.
    /// </summary>
    private static List<JsonPathSegment> BuildPropertySegments(
        List<JsonPathSegment> pathSegments,
        string propertyName
    )
    {
        List<JsonPathSegment> propertySegments =
        [
            .. pathSegments,
            new JsonPathSegment.Property(propertyName),
        ];

        return propertySegments;
    }

    /// <summary>
    /// Builds column name segments by appending the property name to the current column segments.
    /// </summary>
    private static List<string> BuildPropertyColumnSegments(List<string> columnSegments, string propertyName)
    {
        List<string> propertyColumnSegments = [.. columnSegments, propertyName];

        return propertyColumnSegments;
    }

    /// <summary>
    /// Builds a canonical property JSONPath string for diagnostics.
    /// </summary>
    private static string BuildPropertyPath(List<JsonPathSegment> scopeSegments, string propertyName)
    {
        List<JsonPathSegment> propertySegments =
        [
            .. scopeSegments,
            new JsonPathSegment.Property(propertyName),
        ];

        return JsonPathExpressionCompiler.FromSegments(propertySegments).Canonical;
    }

    /// <summary>
    /// Validates that all descriptor paths were observed during schema traversal.
    /// </summary>
    private static void EnsureAllDescriptorPathsUsed(
        RelationalModelBuilderContext context,
        HashSet<string> usedDescriptorPaths
    )
    {
        if (context.DescriptorPathsByJsonPath.Count == 0)
        {
            return;
        }

        if (usedDescriptorPaths.Count == context.DescriptorPathsByJsonPath.Count)
        {
            return;
        }

        var missingPaths = context
            .DescriptorPathsByJsonPath.Keys.Where(path => !usedDescriptorPaths.Contains(path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        if (missingPaths.Length == 0)
        {
            return;
        }

        throw new InvalidOperationException(
            $"Descriptor paths were not found in JSON schema: {string.Join(", ", missingPaths)}."
        );
    }

    /// <summary>
    /// Builds the root table key for an extension table aligned to the base root scope.
    /// </summary>
    private static TableKey BuildRootTableKey(DbTableName tableName)
    {
        return new TableKey(
            ConstraintNaming.BuildPrimaryKeyName(tableName),
            [new DbKeyColumn(RelationalNameConventions.DocumentIdColumnName, ColumnKind.ParentKeyPart)]
        );
    }

    /// <summary>
    /// Builds the primary key for a collection-aligned extension scope table.
    /// </summary>
    private static TableKey BuildCollectionAlignedScopeTableKey(DbTableName tableName)
    {
        return new TableKey(
            ConstraintNaming.BuildPrimaryKeyName(tableName),
            [
                new DbKeyColumn(
                    RelationalNameConventions.BaseCollectionItemIdColumnName,
                    ColumnKind.ParentKeyPart
                ),
            ]
        );
    }

    /// <summary>
    /// Captures the derived extension table models and descriptor edge sources for an extension resource.
    /// </summary>
    private sealed record ExtensionDerivationResult(
        IReadOnlyList<DbTableModel> Tables,
        IReadOnlyList<DescriptorEdgeSource> DescriptorEdgeSources
    );

    /// <summary>
    /// Accumulates columns and constraints for a derived extension table.
    /// </summary>
    private sealed class ExtensionTableBuilder
    {
        private readonly TableColumnAccumulator _accumulator;

        /// <summary>
        /// Creates a builder for the supplied table definition and collection scope.
        /// </summary>
        public ExtensionTableBuilder(
            DbTableModel table,
            IReadOnlyList<string> collectionBaseNames,
            IReadOnlyList<string> defaultCollectionBaseNames
        )
        {
            _accumulator = new TableColumnAccumulator(table);
            CollectionBaseNames = collectionBaseNames;
            DefaultCollectionBaseNames = defaultCollectionBaseNames;
        }

        /// <summary>
        /// The current table definition for this builder.
        /// </summary>
        public DbTableModel Definition => _accumulator.Definition;

        /// <summary>
        /// The name chain (collection base names, then any inlined object names) used when constructing nested
        /// extension table names.
        /// </summary>
        public IReadOnlyList<string> CollectionBaseNames { get; }

        /// <summary>
        /// The default name chain used for pre-override collision detection.
        /// </summary>
        public IReadOnlyList<string> DefaultCollectionBaseNames { get; }

        /// <summary>
        /// Adds a column to the table being built.
        /// </summary>
        public void AddColumn(
            DbColumnModel column,
            string? originalName = null,
            IdentifierCollisionOrigin? origin = null
        )
        {
            _accumulator.AddColumn(column, originalName, origin);
        }

        /// <summary>
        /// Builds the final table model with accumulated columns and constraints.
        /// </summary>
        public DbTableModel Build()
        {
            return _accumulator.Build();
        }
    }
}
