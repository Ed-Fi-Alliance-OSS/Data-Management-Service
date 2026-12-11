// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Buffers;
using System.Text;
using System.Text.Json;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;

namespace EdFi.DataManagementService.Backend.Plans.Tests.Unit;

internal static class MappingSetManifestJsonEmitter
{
    // Explicit \n keeps fixture output stable across platforms.
    private static readonly JsonWriterOptions _writerOptions = new() { Indented = true, NewLine = "\n" };

    public static string Emit(IReadOnlyList<MappingSet> mappingSets)
    {
        ArgumentNullException.ThrowIfNull(mappingSets);

        var orderedMappingSets = mappingSets
            .OrderBy(mappingSet => mappingSet.Key.EffectiveSchemaHash, StringComparer.Ordinal)
            .ThenBy(
                mappingSet => PlanManifestConventions.ToManifestDialect(mappingSet.Key.Dialect),
                StringComparer.Ordinal
            )
            .ThenBy(mappingSet => mappingSet.Key.RelationalMappingVersion, StringComparer.Ordinal)
            .ToArray();

        var buffer = new ArrayBufferWriter<byte>();

        using (var writer = new Utf8JsonWriter(buffer, _writerOptions))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("mapping_sets");
            writer.WriteStartArray();

            foreach (var mappingSet in orderedMappingSets)
            {
                WriteMappingSet(writer, mappingSet);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan) + "\n";
    }

    private static void WriteMappingSet(Utf8JsonWriter writer, MappingSet mappingSet)
    {
        writer.WriteStartObject();

        writer.WritePropertyName("mapping_set_key");
        writer.WriteStartObject();
        writer.WriteString("effective_schema_hash", mappingSet.Key.EffectiveSchemaHash);
        writer.WriteString("dialect", PlanManifestConventions.ToManifestDialect(mappingSet.Key.Dialect));
        writer.WriteString("relational_mapping_version", mappingSet.Key.RelationalMappingVersion);
        writer.WriteEndObject();

        writer.WritePropertyName("resources");
        writer.WriteStartArray();

        foreach (var resource in GetResourcesInNameOrder(mappingSet))
        {
            ResourceWritePlan? writePlan = mappingSet.WritePlansByResource.TryGetValue(
                resource,
                out var writePlanCandidate
            )
                ? writePlanCandidate
                : null;
            ResourceReadPlan? readPlan = mappingSet.ReadPlansByResource.TryGetValue(
                resource,
                out var readPlanCandidate
            )
                ? readPlanCandidate
                : null;

            writer.WriteStartObject();
            writer.WritePropertyName("resource");
            WriteQualifiedResourceName(writer, resource);

            writer.WritePropertyName("write_plan");
            WriteWritePlanOrNull(writer, writePlan);

            writer.WritePropertyName("read_plan");
            WriteReadPlanOrNull(writer, readPlan);

            writer.WritePropertyName("query_capability");
            WriteQueryCapabilityDiagnosticSummary(writer, GetQueryCapabilityOrThrow(mappingSet, resource));

            writer.WritePropertyName("descriptor_query_capability");
            WriteDescriptorQueryCapabilityDiagnosticSummaryOrNull(writer, mappingSet, resource);

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static IEnumerable<QualifiedResourceName> GetResourcesInNameOrder(MappingSet mappingSet)
    {
        return mappingSet
            .Model.ConcreteResourcesInNameOrder.Select(resource => resource.ResourceKey.Resource)
            .OrderBy(resource => resource.ProjectName, StringComparer.Ordinal)
            .ThenBy(resource => resource.ResourceName, StringComparer.Ordinal);
    }

    private static void WriteWritePlanOrNull(Utf8JsonWriter writer, ResourceWritePlan? writePlan)
    {
        if (writePlan is null)
        {
            writer.WriteNullValue();
            return;
        }

        WriteWritePlan(writer, writePlan);
    }

    private static void WriteWritePlan(Utf8JsonWriter writer, ResourceWritePlan writePlan)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("table_plans_in_dependency_order");
        writer.WriteStartArray();

        foreach (var tablePlan in writePlan.TablePlansInDependencyOrder)
        {
            WriteWriteTablePlan(writer, tablePlan);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteWriteTablePlan(Utf8JsonWriter writer, TableWritePlan tablePlan)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("table");
        WriteTableName(writer, tablePlan.TableModel.Table);
        writer.WriteString(
            "insert_sql_sha256",
            PlanManifestConventions.ComputeNormalizedSha256(tablePlan.InsertSql)
        );

        if (tablePlan.UpdateSql is null)
        {
            writer.WriteNull("update_sql_sha256");
        }
        else
        {
            writer.WriteString(
                "update_sql_sha256",
                PlanManifestConventions.ComputeNormalizedSha256(tablePlan.UpdateSql)
            );
        }

        if (tablePlan.DeleteByParentSql is null)
        {
            writer.WriteNull("delete_by_parent_sql_sha256");
        }
        else
        {
            writer.WriteString(
                "delete_by_parent_sql_sha256",
                PlanManifestConventions.ComputeNormalizedSha256(tablePlan.DeleteByParentSql)
            );
        }

        writer.WritePropertyName("collection_merge_plan");

        if (tablePlan.CollectionMergePlan is null)
        {
            writer.WriteNullValue();
        }
        else
        {
            CollectionMergePlanDto.Encode(tablePlan.CollectionMergePlan)!.WriteManifestSummaryJson(writer);
        }

        writer.WritePropertyName("bulk_insert_batching");
        writer.WriteStartObject();
        writer.WriteNumber("max_rows_per_batch", tablePlan.BulkInsertBatching.MaxRowsPerBatch);
        writer.WriteNumber("parameters_per_row", tablePlan.BulkInsertBatching.ParametersPerRow);
        writer.WriteNumber(
            "max_parameters_per_command",
            tablePlan.BulkInsertBatching.MaxParametersPerCommand
        );
        writer.WriteEndObject();

        writer.WritePropertyName("column_bindings_in_order");
        writer.WriteStartArray();

        foreach (var binding in tablePlan.ColumnBindings)
        {
            writer.WriteStartObject();
            writer.WriteString("column_name", binding.Column.ColumnName.Value);
            writer.WriteString("column_kind", ToColumnKindToken(binding.Column.Kind));
            writer.WriteString("parameter_name", binding.ParameterName);
            writer.WritePropertyName("write_value_source");
            WriteWriteValueSource(writer, binding.Source);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        if (tablePlan.CollectionKeyPreallocationPlan is not null)
        {
            writer.WritePropertyName("collection_key_preallocation_plan");
            writer.WriteStartObject();
            writer.WriteString("column_name", tablePlan.CollectionKeyPreallocationPlan.ColumnName.Value);
            writer.WriteNumber("binding_index", tablePlan.CollectionKeyPreallocationPlan.BindingIndex);
            writer.WriteEndObject();
        }

        writer.WritePropertyName("key_unification_plans");
        writer.WriteStartArray();

        foreach (var keyUnificationPlan in tablePlan.KeyUnificationPlans)
        {
            writer.WriteStartObject();
            writer.WriteString("canonical_column_name", keyUnificationPlan.CanonicalColumn.Value);
            writer.WriteNumber("canonical_binding_index", keyUnificationPlan.CanonicalBindingIndex);
            writer.WritePropertyName("members_in_order");
            writer.WriteStartArray();

            foreach (var member in keyUnificationPlan.MembersInOrder)
            {
                WriteKeyUnificationMember(writer, member);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteReadPlanOrNull(Utf8JsonWriter writer, ResourceReadPlan? readPlan)
    {
        if (readPlan is null)
        {
            writer.WriteNullValue();
            return;
        }

        WriteReadPlanDiagnosticSummary(writer, readPlan);
    }

    private static void WriteReadPlanDiagnosticSummary(Utf8JsonWriter writer, ResourceReadPlan readPlan)
    {
        writer.WriteStartObject();

        // The manifest is diagnostic-only; the normalized plan codec remains authoritative.
        writer.WritePropertyName("keyset_table");
        writer.WriteStartObject();
        switch (readPlan.KeysetTable.Table)
        {
            case SqlRelationRef.TempTable tempTable:
                writer.WriteString("temp_table_name", tempTable.Name);
                break;
            case SqlRelationRef.PgsqlPageKeyset pageKeyset:
                writer.WriteString("relation_kind", "pgsql_page_keyset");
                writer.WriteString("document_ids_parameter_name", pageKeyset.DocumentIdsParameterName);
                writer.WriteString("carrier_setting_name", pageKeyset.CarrierSettingName);
                break;
            default:
                throw new InvalidOperationException(
                    $"Keyset relation '{readPlan.KeysetTable.Table.GetType().Name}' is not a compiled read-plan keyset."
                );
        }
        writer.WriteString("document_id_column_name", readPlan.KeysetTable.DocumentIdColumnName.Value);
        writer.WriteEndObject();

        writer.WritePropertyName("table_plans_in_dependency_order");
        writer.WriteStartArray();

        foreach (var tablePlan in readPlan.TablePlansInDependencyOrder)
        {
            WriteReadTablePlanDiagnosticSummary(writer, tablePlan);
        }

        writer.WriteEndArray();
        writer.WritePropertyName("reference_identity_projection_plans_in_dependency_order");
        writer.WriteStartArray();

        foreach (var projectionTablePlan in readPlan.ReferenceIdentityProjectionPlansInDependencyOrder)
        {
            WriteReferenceIdentityProjectionTablePlanDiagnosticSummary(writer, projectionTablePlan);
        }

        writer.WriteEndArray();

        writer.WritePropertyName("descriptor_projection_plans_in_order");
        writer.WriteStartArray();

        foreach (var descriptorProjectionPlan in readPlan.DescriptorProjectionPlansInOrder)
        {
            WriteDescriptorProjectionPlanDiagnosticSummary(writer, descriptorProjectionPlan);
        }

        writer.WriteEndArray();

        writer.WriteEndObject();
    }

    private static RelationalQueryCapability GetQueryCapabilityOrThrow(
        MappingSet mappingSet,
        QualifiedResourceName resource
    )
    {
        if (mappingSet.QueryCapabilitiesByResource.TryGetValue(resource, out var queryCapability))
        {
            return queryCapability;
        }

        throw new InvalidOperationException(
            $"Mapping set manifest emission failed for resource '{resource.ProjectName}.{resource.ResourceName}' in mapping set "
                + $"'{FormatMappingSetKey(mappingSet.Key)}': compiled relational GET-many capability metadata is required for "
                + "every concrete resource, but no entry was found. This indicates an internal compilation/selection bug."
        );
    }

    private static void WriteDescriptorQueryCapabilityDiagnosticSummaryOrNull(
        Utf8JsonWriter writer,
        MappingSet mappingSet,
        QualifiedResourceName resource
    )
    {
        if (!mappingSet.TryGetDescriptorResourceModel(resource, out _))
        {
            writer.WriteNullValue();
            return;
        }

        WriteDescriptorQueryCapabilityDiagnosticSummary(
            writer,
            GetDescriptorQueryCapabilityOrThrow(mappingSet, resource)
        );
    }

    private static DescriptorQueryCapability GetDescriptorQueryCapabilityOrThrow(
        MappingSet mappingSet,
        QualifiedResourceName resource
    )
    {
        if (mappingSet.DescriptorQueryCapabilitiesByResource.TryGetValue(resource, out var queryCapability))
        {
            return queryCapability;
        }

        throw new InvalidOperationException(
            $"Mapping set manifest emission failed for resource '{resource.ProjectName}.{resource.ResourceName}' in mapping set "
                + $"'{FormatMappingSetKey(mappingSet.Key)}': compiled descriptor query capability metadata is required for "
                + "every SharedDescriptorTable resource, but no entry was found. This indicates an internal compilation/selection bug."
        );
    }

    private static void WriteQueryCapabilityDiagnosticSummary(
        Utf8JsonWriter writer,
        RelationalQueryCapability queryCapability
    )
    {
        writer.WriteStartObject();
        writer.WritePropertyName("support");
        WriteQuerySupport(writer, queryCapability.Support);

        writer.WritePropertyName("supported_fields_in_query_field_order");
        writer.WriteStartArray();

        foreach (
            var supportedField in queryCapability.SupportedFieldsByQueryField.Values.OrderBy(
                static field => field.QueryFieldName,
                StringComparer.Ordinal
            )
        )
        {
            writer.WriteStartObject();
            writer.WriteString("query_field_name", supportedField.QueryFieldName);
            writer.WriteString("json_path", supportedField.Path.Path.Canonical);
            writer.WriteString("api_schema_type", supportedField.Path.Type);
            writer.WritePropertyName("target");
            WriteQueryFieldTarget(writer, supportedField.Target);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();

        writer.WritePropertyName("unsupported_fields_in_query_field_order");
        writer.WriteStartArray();

        foreach (
            var unsupportedField in queryCapability.UnsupportedFieldsByQueryField.Values.OrderBy(
                static field => field.QueryFieldName,
                StringComparer.Ordinal
            )
        )
        {
            writer.WriteStartObject();
            writer.WriteString("query_field_name", unsupportedField.QueryFieldName);
            writer.WriteString("failure_kind", ToQueryFieldFailureKindToken(unsupportedField.FailureKind));
            writer.WritePropertyName("paths_in_order");
            writer.WriteStartArray();

            foreach (var path in unsupportedField.Paths)
            {
                writer.WriteStartObject();
                writer.WriteString("json_path", path.Path.Canonical);
                writer.WriteString("api_schema_type", path.Type);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteDescriptorQueryCapabilityDiagnosticSummary(
        Utf8JsonWriter writer,
        DescriptorQueryCapability queryCapability
    )
    {
        writer.WriteStartObject();
        writer.WritePropertyName("support");
        WriteDescriptorQuerySupport(writer, queryCapability.Support);

        writer.WritePropertyName("supported_fields_in_query_field_order");
        writer.WriteStartArray();

        foreach (
            var supportedField in queryCapability.SupportedFieldsByQueryField.Values.OrderBy(
                static field => field.QueryFieldName,
                StringComparer.Ordinal
            )
        )
        {
            writer.WriteStartObject();
            writer.WriteString("query_field_name", supportedField.QueryFieldName);
            writer.WritePropertyName("target");
            WriteDescriptorQueryFieldTarget(writer, supportedField.Target);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteReadTablePlanDiagnosticSummary(Utf8JsonWriter writer, TableReadPlan tablePlan)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("table");
        WriteTableName(writer, tablePlan.TableModel.Table);
        writer.WriteString(
            "select_by_keyset_sql_sha256",
            PlanManifestConventions.ComputeNormalizedSha256(tablePlan.SelectByKeysetSql)
        );
        WriteNullableNormalizedSqlHash(
            writer,
            "select_by_single_document_sql_sha256",
            tablePlan.SelectBySingleDocumentSql
        );

        writer.WritePropertyName("select_list_columns_in_order");
        writer.WriteStartArray();

        foreach (var columnName in GetDiagnosticSelectListColumnsInOrder(tablePlan))
        {
            writer.WriteStringValue(columnName);
        }

        writer.WriteEndArray();

        writer.WritePropertyName("order_by_key_columns_in_order");
        writer.WriteStartArray();

        foreach (var orderByKeyColumn in GetDiagnosticOrderByKeyColumnsInOrder(tablePlan))
        {
            writer.WriteStringValue(orderByKeyColumn);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteQuerySupport(Utf8JsonWriter writer, RelationalQuerySupport support)
    {
        writer.WriteStartObject();

        switch (support)
        {
            case RelationalQuerySupport.Supported:
                writer.WriteString("kind", "supported");
                writer.WriteNull("omission_kind");
                writer.WriteNull("reason");
                break;

            case RelationalQuerySupport.Omitted omitted:
                writer.WriteString("kind", "omitted");
                writer.WriteString("omission_kind", ToOmissionKindToken(omitted.Omission.Kind));
                writer.WriteString("reason", omitted.Omission.Reason);
                break;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(support),
                    support.GetType().Name,
                    "Unsupported relational query support state."
                );
        }

        writer.WriteEndObject();
    }

    private static void WriteDescriptorQuerySupport(Utf8JsonWriter writer, DescriptorQuerySupport support)
    {
        writer.WriteStartObject();

        switch (support)
        {
            case DescriptorQuerySupport.Supported:
                writer.WriteString("kind", "supported");
                writer.WriteNull("omission_kind");
                writer.WriteNull("reason");
                break;

            case DescriptorQuerySupport.Omitted omitted:
                writer.WriteString("kind", "omitted");
                writer.WriteString(
                    "omission_kind",
                    ToDescriptorQueryCapabilityOmissionKindToken(omitted.Omission.Kind)
                );
                writer.WriteString("reason", omitted.Omission.Reason);
                break;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(support),
                    support.GetType().Name,
                    "Unsupported descriptor query support state."
                );
        }

        writer.WriteEndObject();
    }

    private static void WriteQueryFieldTarget(Utf8JsonWriter writer, RelationalQueryFieldTarget target)
    {
        writer.WriteStartObject();

        switch (target)
        {
            case RelationalQueryFieldTarget.RootColumn rootColumn:
                writer.WriteString("kind", "root_column");
                writer.WriteString("column_name", rootColumn.Column.Value);
                break;

            case RelationalQueryFieldTarget.DocumentUuid:
                writer.WriteString("kind", "document_uuid");
                writer.WriteNull("column_name");
                break;

            case RelationalQueryFieldTarget.DescriptorIdColumn descriptorIdColumn:
                writer.WriteString("kind", "descriptor_id_column");
                writer.WriteString("column_name", descriptorIdColumn.Column.Value);
                writer.WritePropertyName("descriptor_resource");
                WriteQualifiedResourceName(writer, descriptorIdColumn.DescriptorResource);
                break;

            case RelationalQueryFieldTarget.CollectionColumn collectionColumn:
                writer.WriteString("kind", "collection_column");
                writer.WriteString("column_name", collectionColumn.Column.Value);
                writer.WritePropertyName("table");
                WriteTableName(writer, collectionColumn.CollectionTable);
                writer.WriteString("root_locator_column", collectionColumn.RootLocatorColumn.Value);
                writer.WritePropertyName("descriptor_resource");

                if (collectionColumn.DescriptorResource is { } descriptorResource)
                {
                    WriteQualifiedResourceName(writer, descriptorResource);
                }
                else
                {
                    writer.WriteNullValue();
                }

                break;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(target),
                    target.GetType().Name,
                    "Unsupported relational query field target."
                );
        }

        writer.WriteEndObject();
    }

    private static void WriteDescriptorQueryFieldTarget(
        Utf8JsonWriter writer,
        DescriptorQueryFieldTarget target
    )
    {
        writer.WriteStartObject();

        switch (target)
        {
            case DescriptorQueryFieldTarget.DocumentUuid:
                writer.WriteString("kind", "document_uuid");
                writer.WriteNull("column_name");
                break;

            case DescriptorQueryFieldTarget.Namespace descriptorNamespace:
                writer.WriteString("kind", "namespace");
                writer.WriteString("column_name", descriptorNamespace.Column.Value);
                break;

            case DescriptorQueryFieldTarget.CodeValue codeValue:
                writer.WriteString("kind", "code_value");
                writer.WriteString("column_name", codeValue.Column.Value);
                break;

            case DescriptorQueryFieldTarget.ShortDescription shortDescription:
                writer.WriteString("kind", "short_description");
                writer.WriteString("column_name", shortDescription.Column.Value);
                break;

            case DescriptorQueryFieldTarget.Description description:
                writer.WriteString("kind", "description");
                writer.WriteString("column_name", description.Column.Value);
                break;

            case DescriptorQueryFieldTarget.EffectiveBeginDate effectiveBeginDate:
                writer.WriteString("kind", "effective_begin_date");
                writer.WriteString("column_name", effectiveBeginDate.Column.Value);
                break;

            case DescriptorQueryFieldTarget.EffectiveEndDate effectiveEndDate:
                writer.WriteString("kind", "effective_end_date");
                writer.WriteString("column_name", effectiveEndDate.Column.Value);
                break;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(target),
                    target.GetType().Name,
                    "Unsupported descriptor query field target."
                );
        }

        writer.WriteEndObject();
    }

    private static void WriteQualifiedResourceName(Utf8JsonWriter writer, QualifiedResourceName resource)
    {
        writer.WriteStartObject();
        writer.WriteString("project_name", resource.ProjectName);
        writer.WriteString("resource_name", resource.ResourceName);
        writer.WriteEndObject();
    }

    private static void WriteTableName(Utf8JsonWriter writer, DbTableName tableName)
    {
        writer.WriteStartObject();
        writer.WriteString("schema", tableName.Schema.Value);
        writer.WriteString("name", tableName.Name);
        writer.WriteEndObject();
    }

    private static string ToOmissionKindToken(RelationalQueryCapabilityOmissionKind omissionKind)
    {
        return omissionKind switch
        {
            RelationalQueryCapabilityOmissionKind.DescriptorResource => "descriptor_resource",
            RelationalQueryCapabilityOmissionKind.UnsupportedQueryFields => "unsupported_query_fields",
            _ => throw new ArgumentOutOfRangeException(
                nameof(omissionKind),
                omissionKind,
                "Unsupported relational query omission kind."
            ),
        };
    }

    private static string ToDescriptorQueryCapabilityOmissionKindToken(
        DescriptorQueryCapabilityOmissionKind omissionKind
    )
    {
        return omissionKind switch
        {
            DescriptorQueryCapabilityOmissionKind.ApiSchemaMismatch => "api_schema_mismatch",
            _ => throw new ArgumentOutOfRangeException(
                nameof(omissionKind),
                omissionKind,
                "Unsupported descriptor query omission kind."
            ),
        };
    }

    private static string ToQueryFieldFailureKindToken(RelationalQueryFieldFailureKind failureKind)
    {
        return failureKind switch
        {
            RelationalQueryFieldFailureKind.MultiPath => "multi_path",
            RelationalQueryFieldFailureKind.ArrayCrossing => "array_crossing",
            RelationalQueryFieldFailureKind.NonRootTable => "non_root_table",
            RelationalQueryFieldFailureKind.UnmappedPath => "unmapped_path",
            RelationalQueryFieldFailureKind.AmbiguousRootTarget => "ambiguous_root_target",
            RelationalQueryFieldFailureKind.IdentificationCodeCollectionUnresolved =>
                "identification_code_collection_unresolved",
            _ => throw new ArgumentOutOfRangeException(
                nameof(failureKind),
                failureKind,
                "Unsupported relational query field failure kind."
            ),
        };
    }

    private static IReadOnlyList<string> GetDiagnosticSelectListColumnsInOrder(TableReadPlan tablePlan)
    {
        return ReadPlanSqlShape.ExtractSelectedColumnNames(tablePlan.SelectByKeysetSql).ToArray();
    }

    private static IReadOnlyList<string> GetDiagnosticOrderByKeyColumnsInOrder(TableReadPlan tablePlan)
    {
        return ReadPlanSqlShape.ExtractOrderByColumnNames(tablePlan.SelectByKeysetSql).ToArray();
    }

    private static void WriteReferenceIdentityProjectionTablePlanDiagnosticSummary(
        Utf8JsonWriter writer,
        ReferenceIdentityProjectionTablePlan projectionTablePlan
    )
    {
        writer.WriteStartObject();
        writer.WritePropertyName("table");
        WriteTableName(writer, projectionTablePlan.Table);

        writer.WritePropertyName("bindings_in_order");
        writer.WriteStartArray();

        foreach (var binding in projectionTablePlan.BindingsInOrder)
        {
            writer.WriteStartObject();
            writer.WriteBoolean("is_identity_component", binding.IsIdentityComponent);
            writer.WriteString("reference_object_path", binding.ReferenceObjectPath.Canonical);
            writer.WritePropertyName("target_resource");
            WriteQualifiedResourceName(writer, binding.TargetResource);
            writer.WriteNumber("fk_column_ordinal", binding.FkColumnOrdinal);

            writer.WritePropertyName("identity_field_ordinals_in_order");
            writer.WriteStartArray();

            foreach (var fieldOrdinal in binding.IdentityFieldOrdinalsInOrder)
            {
                writer.WriteStartObject();
                writer.WriteString("reference_json_path", fieldOrdinal.ReferenceJsonPath.Canonical);
                writer.WriteNumber("column_ordinal", fieldOrdinal.ColumnOrdinal);
                writer.WriteString("scalar_kind", ToScalarKindToken(fieldOrdinal.ScalarType.Kind));
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteDescriptorProjectionPlanDiagnosticSummary(
        Utf8JsonWriter writer,
        DescriptorProjectionPlan descriptorProjectionPlan
    )
    {
        writer.WriteStartObject();
        writer.WriteString(
            "select_by_keyset_sql_sha256",
            PlanManifestConventions.ComputeNormalizedSha256(descriptorProjectionPlan.SelectByKeysetSql)
        );
        WriteNullableNormalizedSqlHash(
            writer,
            "select_by_single_document_sql_sha256",
            descriptorProjectionPlan.SelectBySingleDocumentSql
        );

        writer.WritePropertyName("result_shape");
        writer.WriteStartObject();
        writer.WriteNumber("descriptor_id_ordinal", descriptorProjectionPlan.ResultShape.DescriptorIdOrdinal);
        writer.WriteNumber("uri_ordinal", descriptorProjectionPlan.ResultShape.UriOrdinal);
        writer.WriteEndObject();

        writer.WritePropertyName("sources_in_order");
        writer.WriteStartArray();

        foreach (var source in descriptorProjectionPlan.SourcesInOrder)
        {
            writer.WriteStartObject();
            writer.WriteString("descriptor_value_path", source.DescriptorValuePath.Canonical);
            writer.WritePropertyName("table");
            WriteTableName(writer, source.Table);
            writer.WritePropertyName("descriptor_resource");
            WriteQualifiedResourceName(writer, source.DescriptorResource);
            writer.WriteNumber("descriptor_id_column_ordinal", source.DescriptorIdColumnOrdinal);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteNullableNormalizedSqlHash(
        Utf8JsonWriter writer,
        string propertyName,
        string? sql
    )
    {
        if (sql is null)
        {
            writer.WriteNull(propertyName);
            return;
        }

        writer.WriteString(propertyName, PlanManifestConventions.ComputeNormalizedSha256(sql));
    }

    private static void WriteWriteValueSource(Utf8JsonWriter writer, WriteValueSource valueSource)
    {
        writer.WriteStartObject();

        switch (valueSource)
        {
            case WriteValueSource.DocumentId:
                writer.WriteString("kind", "document_id");
                break;

            case WriteValueSource.ParentKeyPart parentKeyPart:
                writer.WriteString("kind", "parent_key_part");
                writer.WriteNumber("index", parentKeyPart.Index);
                break;

            case WriteValueSource.Ordinal:
                writer.WriteString("kind", "ordinal");
                break;

            case WriteValueSource.Scalar scalar:
                writer.WriteString("kind", "scalar");
                writer.WriteString("relative_path", scalar.RelativePath.Canonical);
                writer.WriteString("scalar_kind", ToScalarKindToken(scalar.Type.Kind));
                break;

            case WriteValueSource.DocumentReference documentReference:
                writer.WriteString("kind", "document_reference");
                writer.WriteNumber("binding_index", documentReference.BindingIndex);
                break;

            case WriteValueSource.ReferenceDerived referenceDerived:
                writer.WriteString("kind", "reference_derived");
                writer.WritePropertyName("reference_source");
                ReferenceDerivedValueSourceJson.Write(writer, referenceDerived.ReferenceSource);
                break;

            case WriteValueSource.DescriptorReference descriptorReference:
                writer.WriteString("kind", "descriptor_reference");
                writer.WritePropertyName("descriptor_resource");
                WriteQualifiedResourceName(writer, descriptorReference.DescriptorResource);
                writer.WriteString("relative_path", descriptorReference.RelativePath.Canonical);

                if (descriptorReference.DescriptorValuePath is null)
                {
                    writer.WriteNull("descriptor_value_path");
                }
                else
                {
                    writer.WriteString(
                        "descriptor_value_path",
                        descriptorReference.DescriptorValuePath.Value.Canonical
                    );
                }

                break;

            case WriteValueSource.Precomputed:
                writer.WriteString("kind", "precomputed");
                break;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(valueSource),
                    valueSource.GetType().Name,
                    "Unsupported write value source."
                );
        }

        writer.WriteEndObject();
    }

    private static void WriteKeyUnificationMember(Utf8JsonWriter writer, KeyUnificationMemberWritePlan member)
    {
        writer.WriteStartObject();

        switch (member)
        {
            case KeyUnificationMemberWritePlan.ScalarMember scalar:
                writer.WriteString("kind", "scalar");
                writer.WriteString("member_path_column_name", scalar.MemberPathColumn.Value);
                writer.WriteString("relative_path", scalar.RelativePath.Canonical);
                WriteNullableString(writer, "presence_column_name", scalar.PresenceColumn?.Value);
                WriteNullableInt(writer, "presence_binding_index", scalar.PresenceBindingIndex);
                writer.WriteBoolean("presence_is_synthetic", scalar.PresenceIsSynthetic);
                writer.WriteString("scalar_kind", ToScalarKindToken(scalar.ScalarType.Kind));
                break;

            case KeyUnificationMemberWritePlan.DescriptorMember descriptor:
                writer.WriteString("kind", "descriptor");
                writer.WriteString("member_path_column_name", descriptor.MemberPathColumn.Value);
                writer.WriteString("relative_path", descriptor.RelativePath.Canonical);
                WriteNullableString(writer, "presence_column_name", descriptor.PresenceColumn?.Value);
                WriteNullableInt(writer, "presence_binding_index", descriptor.PresenceBindingIndex);
                writer.WriteBoolean("presence_is_synthetic", descriptor.PresenceIsSynthetic);
                writer.WritePropertyName("descriptor_resource");
                WriteQualifiedResourceName(writer, descriptor.DescriptorResource);
                break;

            case KeyUnificationMemberWritePlan.ReferenceDerivedMember referenceDerived:
                writer.WriteString("kind", "reference_derived");
                writer.WriteString("member_path_column_name", referenceDerived.MemberPathColumn.Value);
                writer.WriteString("relative_path", referenceDerived.RelativePath.Canonical);
                WriteNullableString(writer, "presence_column_name", referenceDerived.PresenceColumn?.Value);
                WriteNullableInt(writer, "presence_binding_index", referenceDerived.PresenceBindingIndex);
                writer.WriteBoolean("presence_is_synthetic", referenceDerived.PresenceIsSynthetic);
                writer.WritePropertyName("reference_source");
                ReferenceDerivedValueSourceJson.Write(writer, referenceDerived.ReferenceSource);
                break;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(member),
                    member.GetType().Name,
                    "Unsupported key-unification member plan."
                );
        }

        writer.WriteEndObject();
    }

    private static string FormatMappingSetKey(MappingSetKey key)
    {
        return $"{key.EffectiveSchemaHash}/{key.Dialect}/{key.RelationalMappingVersion}";
    }

    private static void WriteNullableInt(Utf8JsonWriter writer, string propertyName, int? value)
    {
        if (value is null)
        {
            writer.WriteNull(propertyName);
        }
        else
        {
            writer.WriteNumber(propertyName, value.Value);
        }
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string propertyName, string? value)
    {
        if (value is null)
        {
            writer.WriteNull(propertyName);
        }
        else
        {
            writer.WriteString(propertyName, value);
        }
    }

    private static string ToColumnKindToken(ColumnKind columnKind)
    {
        return columnKind switch
        {
            ColumnKind.Scalar => "scalar",
            ColumnKind.DocumentFk => "document_fk",
            ColumnKind.DescriptorFk => "descriptor_fk",
            ColumnKind.Ordinal => "ordinal",
            ColumnKind.CollectionKey => "collection_key",
            ColumnKind.ParentKeyPart => "parent_key_part",
            _ => throw new ArgumentOutOfRangeException(
                nameof(columnKind),
                columnKind,
                "Unsupported column kind."
            ),
        };
    }

    internal static string ToScalarKindToken(ScalarKind scalarKind)
    {
        return scalarKind switch
        {
            ScalarKind.String => "string",
            ScalarKind.Int32 => "int32",
            ScalarKind.Int64 => "int64",
            ScalarKind.Decimal => "decimal",
            ScalarKind.Boolean => "boolean",
            ScalarKind.Date => "date",
            ScalarKind.DateTime => "date_time",
            ScalarKind.Time => "time",
            _ => throw new ArgumentOutOfRangeException(
                nameof(scalarKind),
                scalarKind,
                "Unsupported scalar kind."
            ),
        };
    }
}
