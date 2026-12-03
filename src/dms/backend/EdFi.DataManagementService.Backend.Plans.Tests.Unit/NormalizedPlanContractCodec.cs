// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.RelationalModel.Schema;
using ExternalPlans = EdFi.DataManagementService.Backend.External.Plans;

namespace EdFi.DataManagementService.Backend.Plans.Tests.Unit;

internal static class NormalizedPlanContractCodec
{
    // The keyset temp-table names the dialect conventions use, PostgreSQL first.
    private static readonly string[] SupportedKeysetTempTableNamesInDeterministicOrder =
    [
        .. new[] { SqlDialect.Pgsql, SqlDialect.Mssql }
            .Select(ExternalPlans.KeysetTableConventions.GetKeysetTableContract)
            .Select(static contract => contract.Table)
            .OfType<ExternalPlans.SqlRelationRef.TempTable>()
            .Select(static table => table.Name),
    ];

    public static ResourceWritePlanDto Encode(ExternalPlans.ResourceWritePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        return new ResourceWritePlanDto(
            Resource: EncodeQualifiedResourceName(plan.Model.Resource),
            TablePlansInDependencyOrder: plan.TablePlansInDependencyOrder.Select(
                tablePlan => new TableWritePlanDto(
                    Table: EncodeTableName(tablePlan.TableModel.Table),
                    InsertSql: tablePlan.InsertSql,
                    UpdateSql: tablePlan.UpdateSql,
                    DeleteByParentSql: tablePlan.DeleteByParentSql,
                    BulkInsertBatching: new BulkInsertBatchingInfoDto(
                        tablePlan.BulkInsertBatching.MaxRowsPerBatch,
                        tablePlan.BulkInsertBatching.ParametersPerRow,
                        tablePlan.BulkInsertBatching.MaxParametersPerCommand
                    ),
                    ColumnBindings: tablePlan.ColumnBindings.Select(binding => new WriteColumnBindingDto(
                        ColumnName: binding.Column.ColumnName.Value,
                        Source: EncodeWriteValueSource(binding.Source),
                        ParameterName: binding.ParameterName
                    )),
                    KeyUnificationPlans: tablePlan.KeyUnificationPlans.Select(
                        keyUnificationPlan => new KeyUnificationWritePlanDto(
                            CanonicalColumnName: keyUnificationPlan.CanonicalColumn.Value,
                            CanonicalBindingIndex: keyUnificationPlan.CanonicalBindingIndex,
                            MembersInOrder: keyUnificationPlan.MembersInOrder.Select(
                                EncodeKeyUnificationMember
                            )
                        )
                    ),
                    CollectionMergePlan: CollectionMergePlanDto.Encode(tablePlan.CollectionMergePlan),
                    CollectionKeyPreallocationPlan: tablePlan.CollectionKeyPreallocationPlan is null
                        ? null
                        : new CollectionKeyPreallocationPlanDto(
                            ColumnName: tablePlan.CollectionKeyPreallocationPlan.ColumnName.Value,
                            BindingIndex: tablePlan.CollectionKeyPreallocationPlan.BindingIndex
                        )
                )
            )
        );
    }

    public static ResourceReadPlanDto Encode(ExternalPlans.ResourceReadPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        return new ResourceReadPlanDto(
            Resource: EncodeQualifiedResourceName(plan.Model.Resource),
            KeysetTable: EncodeKeysetTable(plan.KeysetTable),
            TablePlansInDependencyOrder: plan.TablePlansInDependencyOrder.Select(
                tablePlan => new TableReadPlanDto(
                    Table: EncodeTableName(tablePlan.TableModel.Table),
                    SelectByKeysetSql: tablePlan.SelectByKeysetSql,
                    SelectBySingleDocumentSql: tablePlan.SelectBySingleDocumentSql
                )
            ),
            ReferenceIdentityProjectionPlansInDependencyOrder: plan.ReferenceIdentityProjectionPlansInDependencyOrder.Select(
                tablePlan => new ReferenceIdentityProjectionTablePlanDto(
                    Table: EncodeTableName(tablePlan.Table),
                    BindingsInOrder: tablePlan.BindingsInOrder.Select(
                        binding => new ReferenceIdentityProjectionBindingDto(
                            IsIdentityComponent: binding.IsIdentityComponent,
                            ReferenceObjectPath: binding.ReferenceObjectPath.Canonical,
                            TargetResource: EncodeQualifiedResourceName(binding.TargetResource),
                            FkColumnOrdinal: binding.FkColumnOrdinal,
                            IdentityFieldOrdinalsInOrder: binding.IdentityFieldOrdinalsInOrder.Select(
                                fieldOrdinal => new ReferenceIdentityProjectionFieldOrdinalDto(
                                    ReferenceJsonPath: fieldOrdinal.ReferenceJsonPath.Canonical,
                                    ColumnOrdinal: fieldOrdinal.ColumnOrdinal,
                                    ScalarType: EncodeScalarType(fieldOrdinal.ScalarType)
                                )
                            )
                        )
                    )
                )
            ),
            DescriptorProjectionPlansInOrder: plan.DescriptorProjectionPlansInOrder.Select(
                descriptorProjectionPlan => new DescriptorProjectionPlanDto(
                    SelectByKeysetSql: descriptorProjectionPlan.SelectByKeysetSql,
                    ResultShape: new DescriptorProjectionResultShapeDto(
                        descriptorProjectionPlan.ResultShape.DescriptorIdOrdinal,
                        descriptorProjectionPlan.ResultShape.UriOrdinal
                    ),
                    SourcesInOrder: descriptorProjectionPlan.SourcesInOrder.Select(
                        source => new DescriptorProjectionSourceDto(
                            DescriptorValuePath: source.DescriptorValuePath.Canonical,
                            Table: EncodeTableName(source.Table),
                            DescriptorResource: EncodeQualifiedResourceName(source.DescriptorResource),
                            DescriptorIdColumnOrdinal: source.DescriptorIdColumnOrdinal
                        )
                    ),
                    SelectBySingleDocumentSql: descriptorProjectionPlan.SelectBySingleDocumentSql
                )
            ),
            DocumentReferenceLookup: plan.DocumentReferenceLookup is null
                ? null
                : new DocumentReferenceLookupPlanDto(
                    SelectByKeysetSql: plan.DocumentReferenceLookup.SelectByKeysetSql,
                    ResultShape: new DocumentReferenceLookupResultShapeDto(
                        plan.DocumentReferenceLookup.ResultShape.DocumentIdOrdinal,
                        plan.DocumentReferenceLookup.ResultShape.DocumentUuidOrdinal,
                        plan.DocumentReferenceLookup.ResultShape.ResourceKeyIdOrdinal
                    ),
                    SourcesInOrder: plan.DocumentReferenceLookup.SourcesInOrder.Select(
                        source => new DocumentReferenceLookupSourceDto(
                            Table: EncodeTableName(source.Table),
                            FkColumn: source.FkColumn.Value
                        )
                    ),
                    SelectBySingleDocumentSql: plan.DocumentReferenceLookup.SelectBySingleDocumentSql
                )
        );
    }

    /// <summary>
    /// Encodes a compiled page plan.
    /// </summary>
    /// <param name="plan">The compiled plan.</param>
    /// <param name="candidateMode">
    /// The mode the plan was compiled in, supplied by the caller that compiled it. Null declares
    /// traditional paging. The mode is not inferred from the role inventory: inferring it would let a
    /// traditional plan that lost its paging roles encode as a valid unpaged candidate plan, which is
    /// the defect the discriminator exists to catch. The declaration is validated against the plan's
    /// roles here rather than only on decode, because canonical-JSON and hash callers never decode:
    /// a plan declared as a mode it was not compiled in would otherwise be hashed into a golden.
    /// </param>
    public static PageDocumentIdSqlPlanDto Encode(
        ExternalPlans.PageDocumentIdSqlPlan plan,
        PageCandidateModeDto? candidateMode = null
    )
    {
        ArgumentNullException.ThrowIfNull(plan);

        ValidateCandidateModeRoleInventory(
            plan.PageParametersInOrder,
            candidateMode,
            nameof(PageDocumentIdSqlPlanDto.PageParametersInOrder)
        );
        ValidateTotalCountMatchesCandidateMode(plan.TotalCountSql, candidateMode, nameof(plan));

        return new PageDocumentIdSqlPlanDto(
            CandidateMode: candidateMode,
            PageDocumentIdSql: plan.PageDocumentIdSql,
            TotalCountSql: plan.TotalCountSql,
            PageParametersInOrder: plan.PageParametersInOrder.Select(parameter => new QuerySqlParameterDto(
                Role: EncodeQuerySqlParameterRole(parameter.Role),
                ParameterName: parameter.ParameterName,
                Binding: EncodeQuerySqlParameterBinding(parameter.Binding)
            )),
            TotalCountParametersInOrder: plan.TotalCountParametersInOrder is null
                ? null
                : plan.TotalCountParametersInOrder.Value.Select(parameter => new QuerySqlParameterDto(
                    Role: EncodeQuerySqlParameterRole(parameter.Role),
                    ParameterName: parameter.ParameterName,
                    Binding: EncodeQuerySqlParameterBinding(parameter.Binding)
                ))
        );
    }

    public static ExternalPlans.ResourceWritePlan Decode(
        ResourceWritePlanDto dto,
        RelationalResourceModel model
    )
    {
        ArgumentNullException.ThrowIfNull(dto);
        ArgumentNullException.ThrowIfNull(model);

        ValidateResourceMatchesModel(dto.Resource, model.Resource, nameof(dto.Resource));

        var tablesByName = BuildTableLookup(model);
        var decodedTablePlans = new ExternalPlans.TableWritePlan[dto.TablePlansInDependencyOrder.Length];

        for (
            var tablePlanIndex = 0;
            tablePlanIndex < dto.TablePlansInDependencyOrder.Length;
            tablePlanIndex++
        )
        {
            var tablePlanDto = dto.TablePlansInDependencyOrder[tablePlanIndex];
            var tablePlanArgument =
                $"{nameof(ResourceWritePlanDto.TablePlansInDependencyOrder)}[{tablePlanIndex}]";
            var tableModel = ResolveTableModel(tablePlanDto.Table, tablesByName, tablePlanArgument);
            var columnsByName = BuildColumnLookup(tableModel);

            var decodedColumnBindings = new ExternalPlans.WriteColumnBinding[
                tablePlanDto.ColumnBindings.Length
            ];

            for (
                var columnBindingIndex = 0;
                columnBindingIndex < tablePlanDto.ColumnBindings.Length;
                columnBindingIndex++
            )
            {
                var columnBindingDto = tablePlanDto.ColumnBindings[columnBindingIndex];
                var columnBindingArgument =
                    $"{tablePlanArgument}.{nameof(TableWritePlanDto.ColumnBindings)}[{columnBindingIndex}]";
                var columnModel = ResolveColumnModel(
                    columnBindingDto.ColumnName,
                    tableModel,
                    columnsByName,
                    $"{columnBindingArgument}.{nameof(WriteColumnBindingDto.ColumnName)}"
                );

                var source = DecodeWriteValueSource(
                    columnBindingDto.Source,
                    model,
                    tableModel,
                    columnModel,
                    $"{columnBindingArgument}.{nameof(WriteColumnBindingDto.Source)}"
                );

                var parameterNameArgument =
                    $"{columnBindingArgument}.{nameof(WriteColumnBindingDto.ParameterName)}";

                PlanSqlWriterExtensions.ValidateBareParameterName(
                    columnBindingDto.ParameterName,
                    parameterNameArgument
                );

                decodedColumnBindings[columnBindingIndex] = new ExternalPlans.WriteColumnBinding(
                    Column: columnModel,
                    Source: source,
                    ParameterName: columnBindingDto.ParameterName
                );
            }

            ValidateUniqueParameterNames(
                decodedColumnBindings.Select(static binding => binding.ParameterName),
                nameof(TableWritePlanDto.ColumnBindings),
                $"table '{FormatTableName(tableModel.Table)}'"
            );

            var decodedKeyUnificationPlans = DecodeKeyUnificationPlans(
                tablePlanDto,
                model,
                tableModel,
                columnsByName,
                decodedColumnBindings.Length,
                tablePlanArgument
            );

            ValidateCollectionTablePlanShape(tablePlanDto, tableModel, tablePlanArgument);

            var decodedCollectionMergePlan = DecodeCollectionMergePlan(
                tablePlanDto,
                decodedColumnBindings.Length,
                tablePlanArgument
            );

            decodedTablePlans[tablePlanIndex] = new ExternalPlans.TableWritePlan(
                TableModel: tableModel,
                InsertSql: tablePlanDto.InsertSql,
                UpdateSql: tablePlanDto.UpdateSql,
                DeleteByParentSql: tablePlanDto.DeleteByParentSql,
                BulkInsertBatching: new ExternalPlans.BulkInsertBatchingInfo(
                    MaxRowsPerBatch: tablePlanDto.BulkInsertBatching.MaxRowsPerBatch,
                    ParametersPerRow: tablePlanDto.BulkInsertBatching.ParametersPerRow,
                    MaxParametersPerCommand: tablePlanDto.BulkInsertBatching.MaxParametersPerCommand
                ),
                ColumnBindings: decodedColumnBindings,
                KeyUnificationPlans: decodedKeyUnificationPlans,
                CollectionMergePlan: decodedCollectionMergePlan,
                CollectionKeyPreallocationPlan: DecodeCollectionKeyPreallocationPlan(
                    tablePlanDto,
                    tableModel,
                    columnsByName,
                    decodedColumnBindings.Length,
                    tablePlanArgument
                )
            );
        }

        return new ExternalPlans.ResourceWritePlan(model, decodedTablePlans);
    }

    private static void ValidateCollectionTablePlanShape(
        TableWritePlanDto tablePlanDto,
        DbTableModel tableModel,
        string tablePlanArgument
    )
    {
        var tableKind = tableModel.IdentityMetadata.TableKind;

        if (
            tableKind is not DbTableKind.Collection and not DbTableKind.ExtensionCollection
            || tablePlanDto.CollectionMergePlan is not null
        )
        {
            return;
        }

        var detail = tablePlanDto.DeleteByParentSql is null
            ? $"Neither {nameof(TableWritePlanDto.CollectionMergePlan)} nor {nameof(TableWritePlanDto.DeleteByParentSql)} was provided."
            : $"{nameof(TableWritePlanDto.DeleteByParentSql)} cannot replace {nameof(TableWritePlanDto.CollectionMergePlan)} for persisted collection tables.";

        throw new ArgumentException(
            $"{tablePlanArgument} targets {nameof(DbTableModel.IdentityMetadata)}.{nameof(DbTableIdentityMetadata.TableKind)} '{tableKind}', which requires {nameof(TableWritePlanDto.CollectionMergePlan)}. {detail}",
            nameof(tablePlanDto)
        );
    }

    private static ExternalPlans.CollectionMergePlan? DecodeCollectionMergePlan(
        TableWritePlanDto tablePlanDto,
        int bindingCount,
        string tablePlanArgument
    )
    {
        if (tablePlanDto.CollectionMergePlan is null)
        {
            return null;
        }

        if (tablePlanDto.DeleteByParentSql is not null)
        {
            throw new ArgumentException(
                $"{nameof(TableWritePlanDto.CollectionMergePlan)} requires {nameof(TableWritePlanDto.DeleteByParentSql)} to be null.",
                nameof(tablePlanDto)
            );
        }

        var planArgument = $"{tablePlanArgument}.{nameof(TableWritePlanDto.CollectionMergePlan)}";
        return tablePlanDto.CollectionMergePlan.Decode(bindingCount, planArgument);
    }

    private static ExternalPlans.CollectionKeyPreallocationPlan? DecodeCollectionKeyPreallocationPlan(
        TableWritePlanDto tablePlanDto,
        DbTableModel tableModel,
        IReadOnlyDictionary<DbColumnName, DbColumnModel> columnsByName,
        int bindingCount,
        string tablePlanArgument
    )
    {
        if (tablePlanDto.CollectionKeyPreallocationPlan is null)
        {
            return null;
        }

        var planDto = tablePlanDto.CollectionKeyPreallocationPlan;
        var planArgument = $"{tablePlanArgument}.{nameof(TableWritePlanDto.CollectionKeyPreallocationPlan)}";

        var columnModel = ResolveColumnModel(
            planDto.ColumnName,
            tableModel,
            columnsByName,
            $"{planArgument}.{nameof(CollectionKeyPreallocationPlanDto.ColumnName)}"
        );

        if (columnModel.Kind is not ColumnKind.CollectionKey)
        {
            throw new ArgumentException(
                $"{planArgument}.{nameof(CollectionKeyPreallocationPlanDto.ColumnName)} must resolve to a {nameof(ColumnKind.CollectionKey)} column.",
                nameof(tablePlanDto)
            );
        }

        if (planDto.BindingIndex < 0 || planDto.BindingIndex >= bindingCount)
        {
            throw new ArgumentOutOfRangeException(
                $"{planArgument}.{nameof(CollectionKeyPreallocationPlanDto.BindingIndex)}",
                $"{planArgument}.{nameof(CollectionKeyPreallocationPlanDto.BindingIndex)} is out of range. Expected a value between 0 and {bindingCount - 1}."
            );
        }

        return new ExternalPlans.CollectionKeyPreallocationPlan(
            ColumnName: columnModel.ColumnName,
            BindingIndex: planDto.BindingIndex
        );
    }

    public static ExternalPlans.ResourceReadPlan Decode(
        ResourceReadPlanDto dto,
        RelationalResourceModel model
    )
    {
        ArgumentNullException.ThrowIfNull(dto);
        ArgumentNullException.ThrowIfNull(model);

        ValidateResourceMatchesModel(dto.Resource, model.Resource, nameof(dto.Resource));

        var tablesByName = BuildTableLookup(model);
        var tablePlans = DecodeTableReadPlans(dto, tablesByName);
        var referenceIdentityProjectionPlans = DecodeReferenceIdentityProjectionPlans(dto, tablesByName);
        var descriptorProjectionPlans = DecodeDescriptorProjectionPlans(dto, tablesByName);
        var documentReferenceLookup = DecodeDocumentReferenceLookup(dto, tablesByName);

        var tempTableNameArgument =
            $"{nameof(ResourceReadPlanDto.KeysetTable)}.{nameof(KeysetTableContractDto.TempTableName)}";
        var documentIdColumnNameArgument =
            $"{nameof(ResourceReadPlanDto.KeysetTable)}.{nameof(KeysetTableContractDto.DocumentIdColumnName)}";

        var keysetRelation = DecodeKeysetRelation(dto.KeysetTable, tempTableNameArgument);

        var keysetDocumentIdColumnName = ValidateSupportedKeysetDocumentIdColumnName(
            dto.KeysetTable.DocumentIdColumnName,
            documentIdColumnNameArgument
        );

        var readPlan = new ExternalPlans.ResourceReadPlan(
            Model: model,
            KeysetTable: new ExternalPlans.KeysetTableContract(
                Table: keysetRelation,
                DocumentIdColumnName: new DbColumnName(keysetDocumentIdColumnName)
            ),
            TablePlansInDependencyOrder: tablePlans,
            ReferenceIdentityProjectionPlansInDependencyOrder: referenceIdentityProjectionPlans,
            DescriptorProjectionPlansInOrder: descriptorProjectionPlans,
            DocumentReferenceLookup: documentReferenceLookup
        );

        ReadPlanProjectionContractValidator.ValidateOrThrow(
            readPlan,
            reason => new InvalidOperationException(
                $"Decoded read plan for resource '{FormatResourceName(model.Resource)}' has invalid projection metadata. {reason}."
            )
        );

        return readPlan;
    }

    public static ExternalPlans.PageDocumentIdSqlPlan Decode(PageDocumentIdSqlPlanDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);

        var decodedPageParameters = DecodeQueryParameters(
            dto.PageParametersInOrder,
            nameof(PageDocumentIdSqlPlanDto.PageParametersInOrder)
        );

        ValidateUniqueParameterNames(
            decodedPageParameters.Select(static parameter => parameter.ParameterName),
            nameof(PageDocumentIdSqlPlanDto.PageParametersInOrder),
            "page query plan"
        );
        ValidateCandidateModeRoleInventory(
            decodedPageParameters,
            dto.CandidateMode,
            nameof(PageDocumentIdSqlPlanDto.PageParametersInOrder)
        );
        ValidateTotalCountMatchesCandidateMode(dto.TotalCountSql, dto.CandidateMode, nameof(dto));

        ExternalPlans.QuerySqlParameter[]? decodedTotalCountParameters;

        if (dto.TotalCountSql is null)
        {
            if (dto.TotalCountParametersInOrder is not null)
            {
                throw new ArgumentException(
                    $"{nameof(PageDocumentIdSqlPlanDto.TotalCountParametersInOrder)} must be null when {nameof(PageDocumentIdSqlPlanDto.TotalCountSql)} is null.",
                    nameof(dto)
                );
            }

            decodedTotalCountParameters = null;
        }
        else
        {
            if (dto.TotalCountParametersInOrder is null)
            {
                throw new ArgumentException(
                    $"{nameof(PageDocumentIdSqlPlanDto.TotalCountParametersInOrder)} is required when {nameof(PageDocumentIdSqlPlanDto.TotalCountSql)} is provided.",
                    nameof(dto)
                );
            }

            decodedTotalCountParameters = DecodeQueryParameters(
                dto.TotalCountParametersInOrder.Value,
                nameof(PageDocumentIdSqlPlanDto.TotalCountParametersInOrder)
            );
            ValidateUniqueParameterNames(
                decodedTotalCountParameters.Select(static parameter => parameter.ParameterName),
                nameof(PageDocumentIdSqlPlanDto.TotalCountParametersInOrder),
                "total-count query plan"
            );
            ValidateFilterOnlyRoleInventory(
                decodedTotalCountParameters,
                nameof(PageDocumentIdSqlPlanDto.TotalCountParametersInOrder)
            );
        }

        return new ExternalPlans.PageDocumentIdSqlPlan(
            PageDocumentIdSql: dto.PageDocumentIdSql,
            TotalCountSql: dto.TotalCountSql,
            PageParametersInOrder: decodedPageParameters,
            TotalCountParametersInOrder: decodedTotalCountParameters
        );
    }

    private static ExternalPlans.QuerySqlParameter[] DecodeQueryParameters(
        IReadOnlyList<QuerySqlParameterDto> parametersInOrder,
        string argumentName
    )
    {
        var decodedParameters = new ExternalPlans.QuerySqlParameter[parametersInOrder.Count];

        for (var index = 0; index < parametersInOrder.Count; index++)
        {
            var parameter = parametersInOrder[index];
            var parameterNameArgument =
                $"{argumentName}[{index}].{nameof(QuerySqlParameterDto.ParameterName)}";

            PlanSqlWriterExtensions.ValidateBareParameterName(parameter.ParameterName, parameterNameArgument);

            decodedParameters[index] = new ExternalPlans.QuerySqlParameter(
                Role: DecodeQuerySqlParameterRole(parameter.Role),
                ParameterName: parameter.ParameterName,
                Binding: DecodeQuerySqlParameterBinding(
                    parameter.Binding,
                    $"{argumentName}[{index}].{nameof(QuerySqlParameterDto.Binding)}"
                )
            );
        }

        return decodedParameters;
    }

    private static IReadOnlyList<ExternalPlans.TableReadPlan> DecodeTableReadPlans(
        ResourceReadPlanDto dto,
        IReadOnlyDictionary<DbTableName, DbTableModel> tablesByName
    )
    {
        var decoded = new ExternalPlans.TableReadPlan[dto.TablePlansInDependencyOrder.Length];

        for (var index = 0; index < dto.TablePlansInDependencyOrder.Length; index++)
        {
            var tablePlanDto = dto.TablePlansInDependencyOrder[index];
            var tablePlanArgument = $"{nameof(ResourceReadPlanDto.TablePlansInDependencyOrder)}[{index}]";
            var tableModel = ResolveTableModel(tablePlanDto.Table, tablesByName, tablePlanArgument);

            decoded[index] = new ExternalPlans.TableReadPlan(
                tableModel,
                tablePlanDto.SelectByKeysetSql,
                tablePlanDto.SelectBySingleDocumentSql
            );
        }

        return decoded;
    }

    private static IReadOnlyList<ExternalPlans.ReferenceIdentityProjectionTablePlan> DecodeReferenceIdentityProjectionPlans(
        ResourceReadPlanDto dto,
        IReadOnlyDictionary<DbTableName, DbTableModel> tablesByName
    )
    {
        var decoded = new ExternalPlans.ReferenceIdentityProjectionTablePlan[
            dto.ReferenceIdentityProjectionPlansInDependencyOrder.Length
        ];

        for (
            var tablePlanIndex = 0;
            tablePlanIndex < dto.ReferenceIdentityProjectionPlansInDependencyOrder.Length;
            tablePlanIndex++
        )
        {
            var tablePlanDto = dto.ReferenceIdentityProjectionPlansInDependencyOrder[tablePlanIndex];
            var tablePlanArgument =
                $"{nameof(ResourceReadPlanDto.ReferenceIdentityProjectionPlansInDependencyOrder)}[{tablePlanIndex}]";
            var tableModel = ResolveTableModel(tablePlanDto.Table, tablesByName, tablePlanArgument);

            var bindings = new ExternalPlans.ReferenceIdentityProjectionBinding[
                tablePlanDto.BindingsInOrder.Length
            ];

            for (var bindingIndex = 0; bindingIndex < tablePlanDto.BindingsInOrder.Length; bindingIndex++)
            {
                var bindingDto = tablePlanDto.BindingsInOrder[bindingIndex];
                var bindingArgument =
                    $"{tablePlanArgument}.{nameof(ReferenceIdentityProjectionTablePlanDto.BindingsInOrder)}[{bindingIndex}]";

                var fkOrdinalArgument =
                    $"{bindingArgument}.{nameof(ReferenceIdentityProjectionBindingDto.FkColumnOrdinal)}";

                var fkColumnOrdinal = ValidateOrdinal(
                    bindingDto.FkColumnOrdinal,
                    tableModel.Columns.Count,
                    fkOrdinalArgument,
                    $"FK column ordinal on table '{FormatTableName(tableModel.Table)}'"
                );

                var referenceObjectPathArgument =
                    $"{bindingArgument}.{nameof(ReferenceIdentityProjectionBindingDto.ReferenceObjectPath)}";
                var referenceObjectPath = CompileJsonPath(
                    bindingDto.ReferenceObjectPath,
                    referenceObjectPathArgument
                );

                var targetResource = DecodeQualifiedResourceName(bindingDto.TargetResource);

                var fieldOrdinals = new ExternalPlans.ReferenceIdentityProjectionFieldOrdinal[
                    bindingDto.IdentityFieldOrdinalsInOrder.Length
                ];

                for (
                    var fieldIndex = 0;
                    fieldIndex < bindingDto.IdentityFieldOrdinalsInOrder.Length;
                    fieldIndex++
                )
                {
                    var fieldDto = bindingDto.IdentityFieldOrdinalsInOrder[fieldIndex];
                    var fieldArgument =
                        $"{bindingArgument}.{nameof(ReferenceIdentityProjectionBindingDto.IdentityFieldOrdinalsInOrder)}[{fieldIndex}]";

                    var columnOrdinalArgument =
                        $"{fieldArgument}.{nameof(ReferenceIdentityProjectionFieldOrdinalDto.ColumnOrdinal)}";
                    var columnOrdinal = ValidateOrdinal(
                        fieldDto.ColumnOrdinal,
                        tableModel.Columns.Count,
                        columnOrdinalArgument,
                        $"reference identity field ordinal on table '{FormatTableName(tableModel.Table)}'"
                    );

                    var referenceJsonPathArgument =
                        $"{fieldArgument}.{nameof(ReferenceIdentityProjectionFieldOrdinalDto.ReferenceJsonPath)}";
                    var referenceJsonPath = CompileJsonPath(
                        fieldDto.ReferenceJsonPath,
                        referenceJsonPathArgument
                    );

                    fieldOrdinals[fieldIndex] = new ExternalPlans.ReferenceIdentityProjectionFieldOrdinal(
                        ReferenceJsonPath: referenceJsonPath,
                        ColumnOrdinal: columnOrdinal,
                        ScalarType: DecodeScalarType(
                            fieldDto.ScalarType,
                            $"{fieldArgument}.{nameof(ReferenceIdentityProjectionFieldOrdinalDto.ScalarType)}"
                        )
                    );
                }

                bindings[bindingIndex] = new ExternalPlans.ReferenceIdentityProjectionBinding(
                    IsIdentityComponent: bindingDto.IsIdentityComponent,
                    ReferenceObjectPath: referenceObjectPath,
                    TargetResource: targetResource,
                    FkColumnOrdinal: fkColumnOrdinal,
                    IdentityFieldOrdinalsInOrder: fieldOrdinals
                );
            }

            decoded[tablePlanIndex] = new ExternalPlans.ReferenceIdentityProjectionTablePlan(
                Table: tableModel.Table,
                BindingsInOrder: bindings
            );
        }

        return decoded;
    }

    private static IReadOnlyList<ExternalPlans.DescriptorProjectionPlan> DecodeDescriptorProjectionPlans(
        ResourceReadPlanDto dto,
        IReadOnlyDictionary<DbTableName, DbTableModel> tablesByName
    )
    {
        var decoded = new ExternalPlans.DescriptorProjectionPlan[dto.DescriptorProjectionPlansInOrder.Length];

        for (var planIndex = 0; planIndex < dto.DescriptorProjectionPlansInOrder.Length; planIndex++)
        {
            var planDto = dto.DescriptorProjectionPlansInOrder[planIndex];
            var planArgument = $"{nameof(ResourceReadPlanDto.DescriptorProjectionPlansInOrder)}[{planIndex}]";
            var resultShapeDto = planDto.ResultShape;

            if (resultShapeDto is null)
            {
                throw new ArgumentNullException(
                    $"{planArgument}.{nameof(DescriptorProjectionPlanDto.ResultShape)}"
                );
            }

            var resultShape = new ExternalPlans.DescriptorProjectionResultShape(
                DescriptorIdOrdinal: ValidateNonNegative(
                    resultShapeDto.DescriptorIdOrdinal,
                    $"{planArgument}.{nameof(DescriptorProjectionPlanDto.ResultShape)}.{nameof(DescriptorProjectionResultShapeDto.DescriptorIdOrdinal)}",
                    "descriptor result-shape descriptor-id ordinal"
                ),
                UriOrdinal: ValidateNonNegative(
                    resultShapeDto.UriOrdinal,
                    $"{planArgument}.{nameof(DescriptorProjectionPlanDto.ResultShape)}.{nameof(DescriptorProjectionResultShapeDto.UriOrdinal)}",
                    "descriptor result-shape URI ordinal"
                )
            );

            var sources = new ExternalPlans.DescriptorProjectionSource[planDto.SourcesInOrder.Length];

            for (var sourceIndex = 0; sourceIndex < planDto.SourcesInOrder.Length; sourceIndex++)
            {
                var sourceDto = planDto.SourcesInOrder[sourceIndex];
                var sourceArgument =
                    $"{planArgument}.{nameof(DescriptorProjectionPlanDto.SourcesInOrder)}[{sourceIndex}]";
                var tableModel = ResolveTableModel(
                    sourceDto.Table,
                    tablesByName,
                    $"{sourceArgument}.{nameof(DescriptorProjectionSourceDto.Table)}"
                );

                var descriptorIdColumnOrdinalArgument =
                    $"{sourceArgument}.{nameof(DescriptorProjectionSourceDto.DescriptorIdColumnOrdinal)}";

                var descriptorIdColumnOrdinal = ValidateOrdinal(
                    sourceDto.DescriptorIdColumnOrdinal,
                    tableModel.Columns.Count,
                    descriptorIdColumnOrdinalArgument,
                    $"descriptor-id column ordinal on table '{FormatTableName(tableModel.Table)}'"
                );

                var descriptorValuePathArgument =
                    $"{sourceArgument}.{nameof(DescriptorProjectionSourceDto.DescriptorValuePath)}";
                var descriptorValuePath = CompileJsonPath(
                    sourceDto.DescriptorValuePath,
                    descriptorValuePathArgument
                );

                var descriptorResource = DecodeQualifiedResourceName(sourceDto.DescriptorResource);

                sources[sourceIndex] = new ExternalPlans.DescriptorProjectionSource(
                    DescriptorValuePath: descriptorValuePath,
                    Table: tableModel.Table,
                    DescriptorResource: descriptorResource,
                    DescriptorIdColumnOrdinal: descriptorIdColumnOrdinal
                );
            }

            decoded[planIndex] = new ExternalPlans.DescriptorProjectionPlan(
                SelectByKeysetSql: planDto.SelectByKeysetSql,
                ResultShape: resultShape,
                SourcesInOrder: sources,
                SelectBySingleDocumentSql: planDto.SelectBySingleDocumentSql
            );
        }

        return decoded;
    }

    private static ExternalPlans.DocumentReferenceLookupPlan? DecodeDocumentReferenceLookup(
        ResourceReadPlanDto dto,
        IReadOnlyDictionary<DbTableName, DbTableModel> tablesByName
    )
    {
        var lookupDto = dto.DocumentReferenceLookup;

        if (lookupDto is null)
        {
            return null;
        }

        var planArgument = nameof(ResourceReadPlanDto.DocumentReferenceLookup);
        var resultShapeDto = lookupDto.ResultShape;

        if (resultShapeDto is null)
        {
            throw new ArgumentNullException(
                $"{planArgument}.{nameof(DocumentReferenceLookupPlanDto.ResultShape)}"
            );
        }

        var resultShape = new ExternalPlans.DocumentReferenceLookupResultShape(
            DocumentIdOrdinal: ValidateNonNegative(
                resultShapeDto.DocumentIdOrdinal,
                $"{planArgument}.{nameof(DocumentReferenceLookupPlanDto.ResultShape)}.{nameof(DocumentReferenceLookupResultShapeDto.DocumentIdOrdinal)}",
                "document-reference lookup DocumentId ordinal"
            ),
            DocumentUuidOrdinal: ValidateNonNegative(
                resultShapeDto.DocumentUuidOrdinal,
                $"{planArgument}.{nameof(DocumentReferenceLookupPlanDto.ResultShape)}.{nameof(DocumentReferenceLookupResultShapeDto.DocumentUuidOrdinal)}",
                "document-reference lookup DocumentUuid ordinal"
            ),
            ResourceKeyIdOrdinal: ValidateNonNegative(
                resultShapeDto.ResourceKeyIdOrdinal,
                $"{planArgument}.{nameof(DocumentReferenceLookupPlanDto.ResultShape)}.{nameof(DocumentReferenceLookupResultShapeDto.ResourceKeyIdOrdinal)}",
                "document-reference lookup ResourceKeyId ordinal"
            )
        );

        var sources = new ExternalPlans.DocumentReferenceLookupSource[lookupDto.SourcesInOrder.Length];

        for (var sourceIndex = 0; sourceIndex < lookupDto.SourcesInOrder.Length; sourceIndex++)
        {
            var sourceDto = lookupDto.SourcesInOrder[sourceIndex];
            var sourceArgument =
                $"{planArgument}.{nameof(DocumentReferenceLookupPlanDto.SourcesInOrder)}[{sourceIndex}]";
            var tableModel = ResolveTableModel(
                sourceDto.Table,
                tablesByName,
                $"{sourceArgument}.{nameof(DocumentReferenceLookupSourceDto.Table)}"
            );

            sources[sourceIndex] = new ExternalPlans.DocumentReferenceLookupSource(
                Table: tableModel.Table,
                FkColumn: new DbColumnName(sourceDto.FkColumn)
            );
        }

        return new ExternalPlans.DocumentReferenceLookupPlan(
            SelectByKeysetSql: lookupDto.SelectByKeysetSql,
            ResultShape: resultShape,
            SourcesInOrder: sources,
            SelectBySingleDocumentSql: lookupDto.SelectBySingleDocumentSql
        );
    }

    private static IReadOnlyList<ExternalPlans.KeyUnificationWritePlan> DecodeKeyUnificationPlans(
        TableWritePlanDto tablePlanDto,
        RelationalResourceModel model,
        DbTableModel tableModel,
        IReadOnlyDictionary<DbColumnName, DbColumnModel> columnsByName,
        int columnBindingCount,
        string tablePlanArgument
    )
    {
        var decodedPlans = new ExternalPlans.KeyUnificationWritePlan[tablePlanDto.KeyUnificationPlans.Length];

        for (var keyPlanIndex = 0; keyPlanIndex < tablePlanDto.KeyUnificationPlans.Length; keyPlanIndex++)
        {
            var keyPlanDto = tablePlanDto.KeyUnificationPlans[keyPlanIndex];
            var keyPlanArgument =
                $"{tablePlanArgument}.{nameof(TableWritePlanDto.KeyUnificationPlans)}[{keyPlanIndex}]";

            var canonicalColumnModel = ResolveColumnModel(
                keyPlanDto.CanonicalColumnName,
                tableModel,
                columnsByName,
                $"{keyPlanArgument}.{nameof(KeyUnificationWritePlanDto.CanonicalColumnName)}"
            );

            var canonicalBindingIndexArgument =
                $"{keyPlanArgument}.{nameof(KeyUnificationWritePlanDto.CanonicalBindingIndex)}";

            var canonicalBindingIndex = ValidateBindingIndex(
                keyPlanDto.CanonicalBindingIndex,
                columnBindingCount,
                canonicalBindingIndexArgument,
                "canonical binding index"
            );

            var members = new ExternalPlans.KeyUnificationMemberWritePlan[keyPlanDto.MembersInOrder.Length];

            for (var memberIndex = 0; memberIndex < keyPlanDto.MembersInOrder.Length; memberIndex++)
            {
                var memberDto = keyPlanDto.MembersInOrder[memberIndex];
                var memberArgument =
                    $"{keyPlanArgument}.{nameof(KeyUnificationWritePlanDto.MembersInOrder)}[{memberIndex}]";

                var memberPathColumnModel = ResolveColumnModel(
                    memberDto.MemberPathColumnName,
                    tableModel,
                    columnsByName,
                    $"{memberArgument}.{nameof(KeyUnificationMemberWritePlanDto.MemberPathColumnName)}"
                );

                DbColumnName? presenceColumnName = null;

                if (memberDto.PresenceColumnName is not null)
                {
                    presenceColumnName = ResolveColumnModel(
                        memberDto.PresenceColumnName,
                        tableModel,
                        columnsByName,
                        $"{memberArgument}.{nameof(KeyUnificationMemberWritePlanDto.PresenceColumnName)}"
                    ).ColumnName;
                }

                if (memberDto.PresenceBindingIndex is not null && memberDto.PresenceColumnName is null)
                {
                    throw new ArgumentException(
                        "Presence binding index requires a presence column name.",
                        $"{memberArgument}.{nameof(KeyUnificationMemberWritePlanDto.PresenceBindingIndex)}"
                    );
                }

                int? presenceBindingIndex = null;

                if (memberDto.PresenceBindingIndex is not null)
                {
                    var presenceBindingArgument =
                        $"{memberArgument}.{nameof(KeyUnificationMemberWritePlanDto.PresenceBindingIndex)}";

                    presenceBindingIndex = ValidateBindingIndex(
                        memberDto.PresenceBindingIndex.Value,
                        columnBindingCount,
                        presenceBindingArgument,
                        "presence binding index"
                    );
                }

                var relativePath = CompileJsonPath(
                    memberDto.RelativePath,
                    $"{memberArgument}.{nameof(KeyUnificationMemberWritePlanDto.RelativePath)}"
                );

                members[memberIndex] = memberDto switch
                {
                    KeyUnificationMemberWritePlanDto.ScalarMember scalarMember =>
                        new ExternalPlans.KeyUnificationMemberWritePlan.ScalarMember(
                            MemberPathColumn: memberPathColumnModel.ColumnName,
                            RelativePath: relativePath,
                            ScalarType: DecodeScalarType(
                                scalarMember.ScalarType,
                                $"{memberArgument}.{nameof(KeyUnificationMemberWritePlanDto.ScalarMember.ScalarType)}"
                            ),
                            PresenceColumn: presenceColumnName,
                            PresenceBindingIndex: presenceBindingIndex,
                            PresenceIsSynthetic: memberDto.PresenceIsSynthetic
                        ),
                    KeyUnificationMemberWritePlanDto.DescriptorMember descriptorMember =>
                        new ExternalPlans.KeyUnificationMemberWritePlan.DescriptorMember(
                            MemberPathColumn: memberPathColumnModel.ColumnName,
                            RelativePath: relativePath,
                            DescriptorResource: DecodeQualifiedResourceName(
                                descriptorMember.DescriptorResource
                            ),
                            PresenceColumn: presenceColumnName,
                            PresenceBindingIndex: presenceBindingIndex,
                            PresenceIsSynthetic: memberDto.PresenceIsSynthetic
                        ),
                    KeyUnificationMemberWritePlanDto.ReferenceDerivedMember referenceDerivedMember =>
                        DecodeReferenceDerivedKeyUnificationMember(
                            referenceDerivedMember,
                            model,
                            tableModel,
                            memberPathColumnModel,
                            relativePath,
                            presenceColumnName,
                            presenceBindingIndex,
                            memberDto.PresenceIsSynthetic,
                            memberArgument
                        ),
                    _ => throw new ArgumentOutOfRangeException(
                        nameof(tablePlanDto),
                        memberDto.GetType().Name,
                        "Unsupported key-unification member DTO kind."
                    ),
                };
            }

            decodedPlans[keyPlanIndex] = new ExternalPlans.KeyUnificationWritePlan(
                CanonicalColumn: canonicalColumnModel.ColumnName,
                CanonicalBindingIndex: canonicalBindingIndex,
                MembersInOrder: members
            );
        }

        return decodedPlans;
    }

    private static ExternalPlans.WriteValueSource DecodeWriteValueSource(
        WriteValueSourceDto sourceDto,
        RelationalResourceModel model,
        DbTableModel tableModel,
        DbColumnModel columnModel,
        string argumentName
    )
    {
        ArgumentNullException.ThrowIfNull(sourceDto);

        return sourceDto switch
        {
            WriteValueSourceDto.DocumentId => new ExternalPlans.WriteValueSource.DocumentId(),
            WriteValueSourceDto.ParentKeyPart parentKeyPart =>
                new ExternalPlans.WriteValueSource.ParentKeyPart(
                    ValidateNonNegative(
                        parentKeyPart.Index,
                        $"{argumentName}.{nameof(WriteValueSourceDto.ParentKeyPart.Index)}",
                        "parent key part index"
                    )
                ),
            WriteValueSourceDto.Ordinal => new ExternalPlans.WriteValueSource.Ordinal(),
            WriteValueSourceDto.Scalar scalar => new ExternalPlans.WriteValueSource.Scalar(
                RelativePath: CompileJsonPath(
                    scalar.RelativePath,
                    $"{argumentName}.{nameof(WriteValueSourceDto.Scalar.RelativePath)}"
                ),
                Type: DecodeScalarType(
                    scalar.ScalarType,
                    $"{argumentName}.{nameof(WriteValueSourceDto.Scalar.ScalarType)}"
                )
            ),
            WriteValueSourceDto.DocumentReference documentReference => DecodeDocumentReferenceSource(
                documentReference,
                model,
                tableModel,
                columnModel,
                argumentName
            ),
            WriteValueSourceDto.ReferenceDerived referenceDerived => DecodeReferenceDerivedWriteSource(
                referenceDerived,
                model,
                tableModel,
                columnModel,
                argumentName
            ),
            WriteValueSourceDto.DescriptorReference descriptorReference =>
                new ExternalPlans.WriteValueSource.DescriptorReference(
                    DescriptorResource: DecodeQualifiedResourceName(descriptorReference.DescriptorResource),
                    RelativePath: CompileJsonPath(
                        descriptorReference.RelativePath,
                        $"{argumentName}.{nameof(WriteValueSourceDto.DescriptorReference.RelativePath)}"
                    ),
                    DescriptorValuePath: descriptorReference.DescriptorValuePath is null
                        ? null
                        : CompileJsonPath(
                            descriptorReference.DescriptorValuePath,
                            $"{argumentName}.{nameof(WriteValueSourceDto.DescriptorReference.DescriptorValuePath)}"
                        )
                ),
            WriteValueSourceDto.Precomputed => new ExternalPlans.WriteValueSource.Precomputed(),
            _ => throw new ArgumentOutOfRangeException(
                nameof(sourceDto),
                sourceDto.GetType().Name,
                "Unsupported write value source DTO kind."
            ),
        };
    }

    private static ExternalPlans.WriteValueSource.DocumentReference DecodeDocumentReferenceSource(
        WriteValueSourceDto.DocumentReference source,
        RelationalResourceModel model,
        DbTableModel tableModel,
        DbColumnModel columnModel,
        string argumentName
    )
    {
        var binding = ResolveDocumentReferenceBindingByIndex(model, source.BindingIndex, argumentName);

        if (binding.Table != tableModel.Table || binding.FkColumn != columnModel.ColumnName)
        {
            throw new InvalidOperationException(
                $"Document-reference binding index '{source.BindingIndex}' points to "
                    + $"'{FormatTableName(binding.Table)}.{binding.FkColumn.Value}', but "
                    + $"'{argumentName}' targets '{FormatTableName(tableModel.Table)}.{columnModel.ColumnName.Value}'."
            );
        }

        var columnPath = columnModel.SourceJsonPath?.Canonical;

        if (columnPath is null)
        {
            throw new InvalidOperationException(
                $"Column '{columnModel.ColumnName.Value}' on table '{FormatTableName(tableModel.Table)}' "
                    + $"has no source JSONPath to validate document-reference binding index "
                    + $"'{source.BindingIndex}'."
            );
        }

        if (!string.Equals(columnPath, binding.ReferenceObjectPath.Canonical, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Document-reference binding index '{source.BindingIndex}' has reference-object path "
                    + $"'{binding.ReferenceObjectPath.Canonical}', but bound column path was '{columnPath}'."
            );
        }

        return new ExternalPlans.WriteValueSource.DocumentReference(source.BindingIndex);
    }

    private static ExternalPlans.WriteValueSource.ReferenceDerived DecodeReferenceDerivedWriteSource(
        WriteValueSourceDto.ReferenceDerived source,
        RelationalResourceModel model,
        DbTableModel tableModel,
        DbColumnModel columnModel,
        string argumentName
    )
    {
        var (referenceSource, logicalFieldGroup, identityBinding) = DecodeReferenceDerivedSource(
            source.ReferenceSource,
            model,
            argumentName
        );

        ValidateReferenceDerivedBindingColumn(
            identityBinding,
            logicalFieldGroup,
            tableModel,
            columnModel,
            argumentName
        );

        return new ExternalPlans.WriteValueSource.ReferenceDerived(referenceSource);
    }

    private static ExternalPlans.KeyUnificationMemberWritePlan.ReferenceDerivedMember DecodeReferenceDerivedKeyUnificationMember(
        KeyUnificationMemberWritePlanDto.ReferenceDerivedMember memberDto,
        RelationalResourceModel model,
        DbTableModel tableModel,
        DbColumnModel memberPathColumnModel,
        JsonPathExpression relativePath,
        DbColumnName? presenceColumnName,
        int? presenceBindingIndex,
        bool presenceIsSynthetic,
        string argumentName
    )
    {
        var (referenceSource, logicalFieldGroup, identityBinding) = DecodeReferenceDerivedSource(
            memberDto.ReferenceSource,
            model,
            $"{argumentName}.{nameof(KeyUnificationMemberWritePlanDto.ReferenceDerivedMember.ReferenceSource)}"
        );

        ValidateReferenceDerivedMemberColumn(
            identityBinding,
            logicalFieldGroup,
            tableModel,
            memberPathColumnModel,
            relativePath,
            argumentName
        );

        return new ExternalPlans.KeyUnificationMemberWritePlan.ReferenceDerivedMember(
            MemberPathColumn: memberPathColumnModel.ColumnName,
            RelativePath: relativePath,
            ReferenceSource: referenceSource,
            PresenceColumn: presenceColumnName,
            PresenceBindingIndex: presenceBindingIndex,
            PresenceIsSynthetic: presenceIsSynthetic
        );
    }

    private static (
        ExternalPlans.ReferenceDerivedValueSourceMetadata ReferenceSource,
        DocumentReferenceFieldGroup LogicalFieldGroup,
        ReferenceIdentityBinding IdentityBinding
    ) DecodeReferenceDerivedSource(
        ReferenceDerivedValueSourceDto sourceDto,
        RelationalResourceModel model,
        string argumentName
    )
    {
        ArgumentNullException.ThrowIfNull(sourceDto);

        var bindingIndexArgument = $"{argumentName}.{nameof(ReferenceDerivedValueSourceDto.BindingIndex)}";
        var binding = ResolveDocumentReferenceBindingByIndex(
            model,
            sourceDto.BindingIndex,
            bindingIndexArgument
        );
        var referenceObjectPathArgument =
            $"{argumentName}.{nameof(ReferenceDerivedValueSourceDto.ReferenceObjectPath)}";
        var referenceObjectPath = CompileJsonPath(sourceDto.ReferenceObjectPath, referenceObjectPathArgument);

        if (
            !string.Equals(
                binding.ReferenceObjectPath.Canonical,
                referenceObjectPath.Canonical,
                StringComparison.Ordinal
            )
        )
        {
            throw new InvalidOperationException(
                $"Reference-derived source binding index '{sourceDto.BindingIndex}' requires reference-object path "
                    + $"'{binding.ReferenceObjectPath.Canonical}', but '{argumentName}' provided "
                    + $"'{referenceObjectPath.Canonical}'."
            );
        }

        var identityJsonPathArgument =
            $"{argumentName}.{nameof(ReferenceDerivedValueSourceDto.IdentityJsonPath)}";
        var identityJsonPath = CompileJsonPath(sourceDto.IdentityJsonPath, identityJsonPathArgument);
        var referenceJsonPathArgument =
            $"{argumentName}.{nameof(ReferenceDerivedValueSourceDto.ReferenceJsonPath)}";
        var referenceJsonPath = CompileJsonPath(sourceDto.ReferenceJsonPath, referenceJsonPathArgument);
        var logicalFieldGroups = binding.GetLogicalFieldGroups();
        var logicalFieldGroup = logicalFieldGroups.SingleOrDefault(group =>
            string.Equals(
                group.ReferenceJsonPath.Canonical,
                referenceJsonPath.Canonical,
                StringComparison.Ordinal
            )
        );

        if (logicalFieldGroup is null)
        {
            var logicalFields = string.Join(
                ", ",
                logicalFieldGroups.Select(static group => $"'{group.ReferenceJsonPath.Canonical}'")
            );

            throw new InvalidOperationException(
                $"Reference-derived source binding index '{sourceDto.BindingIndex}' for reference "
                    + $"'{binding.ReferenceObjectPath.Canonical}' does not contain logical member "
                    + $"'{referenceJsonPath.Canonical}'. Available logical members: "
                    + $"{(logicalFields.Length == 0 ? "<none>" : logicalFields)}."
            );
        }

        var identityBinding = binding.IdentityBindings.SingleOrDefault(identityBinding =>
            string.Equals(
                identityBinding.ReferenceJsonPath.Canonical,
                referenceJsonPath.Canonical,
                StringComparison.Ordinal
            )
            && string.Equals(
                identityBinding.IdentityJsonPath.Canonical,
                identityJsonPath.Canonical,
                StringComparison.Ordinal
            )
        );

        if (identityBinding is null)
        {
            var identityPaths = binding
                .IdentityBindings.Where(identityBinding =>
                    string.Equals(
                        identityBinding.ReferenceJsonPath.Canonical,
                        referenceJsonPath.Canonical,
                        StringComparison.Ordinal
                    )
                )
                .Select(identityBinding => $"'{identityBinding.IdentityJsonPath.Canonical}'")
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            throw new InvalidOperationException(
                $"Reference-derived source binding index '{sourceDto.BindingIndex}' for reference "
                    + $"'{binding.ReferenceObjectPath.Canonical}' logical member "
                    + $"'{referenceJsonPath.Canonical}' does not contain identity path "
                    + $"'{identityJsonPath.Canonical}'. Available identity path(s): "
                    + $"{(identityPaths.Length == 0 ? "<none>" : string.Join(", ", identityPaths))}."
            );
        }

        return (
            new ExternalPlans.ReferenceDerivedValueSourceMetadata(
                BindingIndex: sourceDto.BindingIndex,
                ReferenceObjectPath: referenceObjectPath,
                IdentityJsonPath: identityJsonPath,
                ReferenceJsonPath: referenceJsonPath
            ),
            logicalFieldGroup,
            identityBinding
        );
    }

    private static void ValidateReferenceDerivedBindingColumn(
        ReferenceIdentityBinding identityBinding,
        DocumentReferenceFieldGroup logicalFieldGroup,
        DbTableModel tableModel,
        DbColumnModel columnModel,
        string argumentName
    )
    {
        if (logicalFieldGroup.Table != tableModel.Table)
        {
            throw new InvalidOperationException(
                $"Reference-derived source '{argumentName}' targets table '{FormatTableName(tableModel.Table)}', "
                    + $"but binding metadata requires '{FormatTableName(logicalFieldGroup.Table)}'."
            );
        }

        ValidateReferenceDerivedColumnPath(
            logicalFieldGroup.ReferenceJsonPath,
            tableModel,
            columnModel,
            argumentName
        );

        if (!identityBinding.Column.Equals(columnModel.ColumnName))
        {
            throw new InvalidOperationException(
                $"Reference-derived source '{argumentName}' targets column '{columnModel.ColumnName.Value}' on "
                    + $"table '{FormatTableName(tableModel.Table)}', but identity path "
                    + $"'{identityBinding.IdentityJsonPath.Canonical}' for logical field "
                    + $"'{logicalFieldGroup.ReferenceJsonPath.Canonical}' on reference "
                    + $"'{logicalFieldGroup.ReferenceObjectPath.Canonical}' binds column "
                    + $"'{identityBinding.Column.Value}'."
            );
        }
    }

    private static void ValidateReferenceDerivedMemberColumn(
        ReferenceIdentityBinding identityBinding,
        DocumentReferenceFieldGroup logicalFieldGroup,
        DbTableModel tableModel,
        DbColumnModel memberPathColumnModel,
        JsonPathExpression relativePath,
        string argumentName
    )
    {
        ValidateReferenceDerivedBindingColumn(
            identityBinding,
            logicalFieldGroup,
            tableModel,
            memberPathColumnModel,
            argumentName
        );

        var expectedRelativePath = WritePlanJsonPathConventions.DeriveScopeRelativePath(
            tableModel.JsonScope,
            logicalFieldGroup.ReferenceJsonPath
        );

        if (!string.Equals(relativePath.Canonical, expectedRelativePath.Canonical, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Reference-derived member '{argumentName}' has relative path '{relativePath.Canonical}', but "
                    + $"logical field '{logicalFieldGroup.ReferenceJsonPath.Canonical}' on table "
                    + $"'{FormatTableName(tableModel.Table)}' requires '{expectedRelativePath.Canonical}'."
            );
        }
    }

    private static void ValidateReferenceDerivedColumnPath(
        JsonPathExpression referenceJsonPath,
        DbTableModel tableModel,
        DbColumnModel columnModel,
        string argumentName
    )
    {
        var columnPath = columnModel.SourceJsonPath?.Canonical;

        if (columnPath is null)
        {
            throw new InvalidOperationException(
                $"Column '{columnModel.ColumnName.Value}' on table '{FormatTableName(tableModel.Table)}' has no "
                    + $"source JSONPath to validate reference-derived source '{argumentName}'."
            );
        }

        if (!string.Equals(columnPath, referenceJsonPath.Canonical, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Reference-derived source '{argumentName}' targets logical field "
                    + $"'{referenceJsonPath.Canonical}', but column '{columnModel.ColumnName.Value}' on table "
                    + $"'{FormatTableName(tableModel.Table)}' is bound to '{columnPath}'."
            );
        }
    }

    private static ReferenceDerivedValueSourceDto EncodeReferenceDerivedSource(
        ExternalPlans.ReferenceDerivedValueSourceMetadata source
    )
    {
        return ReferenceDerivedValueSourceJson.Encode(source);
    }

    private static WriteValueSourceDto EncodeWriteValueSource(ExternalPlans.WriteValueSource source)
    {
        return source switch
        {
            ExternalPlans.WriteValueSource.DocumentId => new WriteValueSourceDto.DocumentId(),
            ExternalPlans.WriteValueSource.ParentKeyPart parentKeyPart =>
                new WriteValueSourceDto.ParentKeyPart(parentKeyPart.Index),
            ExternalPlans.WriteValueSource.Ordinal => new WriteValueSourceDto.Ordinal(),
            ExternalPlans.WriteValueSource.Scalar scalar => new WriteValueSourceDto.Scalar(
                RelativePath: scalar.RelativePath.Canonical,
                ScalarType: EncodeScalarType(scalar.Type)
            ),
            ExternalPlans.WriteValueSource.DocumentReference documentReference =>
                new WriteValueSourceDto.DocumentReference(documentReference.BindingIndex),
            ExternalPlans.WriteValueSource.ReferenceDerived referenceDerived =>
                new WriteValueSourceDto.ReferenceDerived(
                    EncodeReferenceDerivedSource(referenceDerived.ReferenceSource)
                ),
            ExternalPlans.WriteValueSource.DescriptorReference descriptorReference =>
                new WriteValueSourceDto.DescriptorReference(
                    DescriptorResource: EncodeQualifiedResourceName(descriptorReference.DescriptorResource),
                    RelativePath: descriptorReference.RelativePath.Canonical,
                    DescriptorValuePath: descriptorReference.DescriptorValuePath?.Canonical
                ),
            ExternalPlans.WriteValueSource.Precomputed => new WriteValueSourceDto.Precomputed(),
            _ => throw new ArgumentOutOfRangeException(
                nameof(source),
                source.GetType().Name,
                "Unsupported write value source kind."
            ),
        };
    }

    private static KeyUnificationMemberWritePlanDto EncodeKeyUnificationMember(
        ExternalPlans.KeyUnificationMemberWritePlan member
    )
    {
        return member switch
        {
            ExternalPlans.KeyUnificationMemberWritePlan.ScalarMember scalarMember =>
                new KeyUnificationMemberWritePlanDto.ScalarMember(
                    MemberPathColumnName: scalarMember.MemberPathColumn.Value,
                    RelativePath: scalarMember.RelativePath.Canonical,
                    ScalarType: EncodeScalarType(scalarMember.ScalarType),
                    PresenceColumnName: scalarMember.PresenceColumn?.Value,
                    PresenceBindingIndex: scalarMember.PresenceBindingIndex,
                    PresenceIsSynthetic: scalarMember.PresenceIsSynthetic
                ),
            ExternalPlans.KeyUnificationMemberWritePlan.DescriptorMember descriptorMember =>
                new KeyUnificationMemberWritePlanDto.DescriptorMember(
                    MemberPathColumnName: descriptorMember.MemberPathColumn.Value,
                    RelativePath: descriptorMember.RelativePath.Canonical,
                    DescriptorResource: EncodeQualifiedResourceName(descriptorMember.DescriptorResource),
                    PresenceColumnName: descriptorMember.PresenceColumn?.Value,
                    PresenceBindingIndex: descriptorMember.PresenceBindingIndex,
                    PresenceIsSynthetic: descriptorMember.PresenceIsSynthetic
                ),
            ExternalPlans.KeyUnificationMemberWritePlan.ReferenceDerivedMember referenceDerivedMember =>
                new KeyUnificationMemberWritePlanDto.ReferenceDerivedMember(
                    MemberPathColumnName: referenceDerivedMember.MemberPathColumn.Value,
                    RelativePath: referenceDerivedMember.RelativePath.Canonical,
                    ReferenceSource: EncodeReferenceDerivedSource(referenceDerivedMember.ReferenceSource),
                    PresenceColumnName: referenceDerivedMember.PresenceColumn?.Value,
                    PresenceBindingIndex: referenceDerivedMember.PresenceBindingIndex,
                    PresenceIsSynthetic: referenceDerivedMember.PresenceIsSynthetic
                ),
            _ => throw new ArgumentOutOfRangeException(
                nameof(member),
                member.GetType().Name,
                "Unsupported key-unification member kind."
            ),
        };
    }

    private static QuerySqlParameterRoleDto EncodeQuerySqlParameterRole(
        ExternalPlans.QuerySqlParameterRole role
    )
    {
        return role switch
        {
            ExternalPlans.QuerySqlParameterRole.Filter => QuerySqlParameterRoleDto.Filter,
            ExternalPlans.QuerySqlParameterRole.Offset => QuerySqlParameterRoleDto.Offset,
            ExternalPlans.QuerySqlParameterRole.Limit => QuerySqlParameterRoleDto.Limit,
            ExternalPlans.QuerySqlParameterRole.CursorInclusiveMinimum =>
                QuerySqlParameterRoleDto.CursorInclusiveMinimum,
            ExternalPlans.QuerySqlParameterRole.CursorInclusiveMaximum =>
                QuerySqlParameterRoleDto.CursorInclusiveMaximum,
            ExternalPlans.QuerySqlParameterRole.PageSize => QuerySqlParameterRoleDto.PageSize,
            ExternalPlans.QuerySqlParameterRole.PartitionCount => QuerySqlParameterRoleDto.PartitionCount,
            ExternalPlans.QuerySqlParameterRole.MinimumPartitionSize =>
                QuerySqlParameterRoleDto.MinimumPartitionSize,
            _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unsupported query role."),
        };
    }

    private static ExternalPlans.QuerySqlParameterRole DecodeQuerySqlParameterRole(
        QuerySqlParameterRoleDto role
    )
    {
        return role switch
        {
            QuerySqlParameterRoleDto.Filter => ExternalPlans.QuerySqlParameterRole.Filter,
            QuerySqlParameterRoleDto.Offset => ExternalPlans.QuerySqlParameterRole.Offset,
            QuerySqlParameterRoleDto.Limit => ExternalPlans.QuerySqlParameterRole.Limit,
            QuerySqlParameterRoleDto.CursorInclusiveMinimum => ExternalPlans
                .QuerySqlParameterRole
                .CursorInclusiveMinimum,
            QuerySqlParameterRoleDto.CursorInclusiveMaximum => ExternalPlans
                .QuerySqlParameterRole
                .CursorInclusiveMaximum,
            QuerySqlParameterRoleDto.PageSize => ExternalPlans.QuerySqlParameterRole.PageSize,
            QuerySqlParameterRoleDto.PartitionCount => ExternalPlans.QuerySqlParameterRole.PartitionCount,
            QuerySqlParameterRoleDto.MinimumPartitionSize => ExternalPlans
                .QuerySqlParameterRole
                .MinimumPartitionSize,
            _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unsupported query role DTO."),
        };
    }

    private static QuerySqlParameterBindingDto? EncodeQuerySqlParameterBinding(
        ExternalPlans.QuerySqlParameterBinding binding
    )
    {
        ArgumentNullException.ThrowIfNull(binding);

        if (binding == ExternalPlans.QuerySqlParameterBinding.Scalar)
        {
            return null;
        }

        return new QuerySqlParameterBindingDto(
            Kind: EncodeQuerySqlParameterBindingKind(binding.Kind),
            StructuredTypeName: binding.StructuredTypeName,
            StructuredColumnName: binding.StructuredColumnName,
            StringContract: binding.StringContract is { } stringContract
                ? new QuerySqlStringContractDto(stringContract.MaxLength)
                : null
        );
    }

    private static ExternalPlans.QuerySqlParameterBinding DecodeQuerySqlParameterBinding(
        QuerySqlParameterBindingDto? binding,
        string argumentName
    )
    {
        if (binding is null)
        {
            return ExternalPlans.QuerySqlParameterBinding.Scalar;
        }

        var decodedKind = DecodeQuerySqlParameterBindingKind(binding.Kind);

        return decodedKind switch
        {
            ExternalPlans.QuerySqlParameterBindingKind.Scalar => binding.StringContract is { } stringContract
                ? ExternalPlans.QuerySqlParameterBinding.CreateString(stringContract.MaxLength)
                : ExternalPlans.QuerySqlParameterBinding.Scalar,
            ExternalPlans.QuerySqlParameterBindingKind.PgsqlArray => ExternalPlans
                .QuerySqlParameterBinding
                .PgsqlArray,
            ExternalPlans.QuerySqlParameterBindingKind.MssqlStructured =>
                ExternalPlans.QuerySqlParameterBinding.CreateMssqlStructured(
                    RequireNonEmpty(
                        binding.StructuredTypeName!,
                        $"{argumentName}.{nameof(QuerySqlParameterBindingDto.StructuredTypeName)}"
                    ),
                    RequireNonEmpty(
                        binding.StructuredColumnName!,
                        $"{argumentName}.{nameof(QuerySqlParameterBindingDto.StructuredColumnName)}"
                    )
                ),
            _ => throw new ArgumentOutOfRangeException(
                argumentName,
                decodedKind,
                "Unsupported query parameter binding kind."
            ),
        };
    }

    private static QuerySqlParameterBindingKindDto EncodeQuerySqlParameterBindingKind(
        ExternalPlans.QuerySqlParameterBindingKind kind
    )
    {
        return kind switch
        {
            ExternalPlans.QuerySqlParameterBindingKind.Scalar => QuerySqlParameterBindingKindDto.Scalar,
            ExternalPlans.QuerySqlParameterBindingKind.PgsqlArray =>
                QuerySqlParameterBindingKindDto.PgsqlArray,
            ExternalPlans.QuerySqlParameterBindingKind.MssqlStructured =>
                QuerySqlParameterBindingKindDto.MssqlStructured,
            _ => throw new ArgumentOutOfRangeException(
                nameof(kind),
                kind,
                "Unsupported query parameter binding kind."
            ),
        };
    }

    private static ExternalPlans.QuerySqlParameterBindingKind DecodeQuerySqlParameterBindingKind(
        QuerySqlParameterBindingKindDto kind
    )
    {
        return kind switch
        {
            QuerySqlParameterBindingKindDto.Scalar => ExternalPlans.QuerySqlParameterBindingKind.Scalar,
            QuerySqlParameterBindingKindDto.PgsqlArray => ExternalPlans
                .QuerySqlParameterBindingKind
                .PgsqlArray,
            QuerySqlParameterBindingKindDto.MssqlStructured => ExternalPlans
                .QuerySqlParameterBindingKind
                .MssqlStructured,
            _ => throw new ArgumentOutOfRangeException(
                nameof(kind),
                kind,
                "Unsupported query parameter binding kind DTO."
            ),
        };
    }

    private static RelationalScalarTypeDto EncodeScalarType(RelationalScalarType scalarType)
    {
        return new RelationalScalarTypeDto(
            Kind: EncodeScalarKind(scalarType.Kind),
            MaxLength: scalarType.MaxLength,
            DecimalPrecision: scalarType.Decimal?.Precision,
            DecimalScale: scalarType.Decimal?.Scale
        );
    }

    private static RelationalScalarType DecodeScalarType(
        RelationalScalarTypeDto scalarType,
        string argumentName
    )
    {
        ArgumentNullException.ThrowIfNull(scalarType);

        if ((scalarType.DecimalPrecision is null) != (scalarType.DecimalScale is null))
        {
            throw new ArgumentException(
                "Decimal precision and scale must be provided together or both omitted.",
                argumentName
            );
        }

        return new RelationalScalarType(
            Kind: DecodeScalarKind(scalarType.Kind),
            MaxLength: scalarType.MaxLength,
            Decimal: scalarType.DecimalPrecision is null
                ? null
                : (scalarType.DecimalPrecision.Value, scalarType.DecimalScale!.Value)
        );
    }

    private static NormalizedScalarKind EncodeScalarKind(ScalarKind kind)
    {
        return kind switch
        {
            ScalarKind.String => NormalizedScalarKind.String,
            ScalarKind.Int32 => NormalizedScalarKind.Int32,
            ScalarKind.Int64 => NormalizedScalarKind.Int64,
            ScalarKind.Decimal => NormalizedScalarKind.Decimal,
            ScalarKind.Boolean => NormalizedScalarKind.Boolean,
            ScalarKind.Date => NormalizedScalarKind.Date,
            ScalarKind.DateTime => NormalizedScalarKind.DateTime,
            ScalarKind.Time => NormalizedScalarKind.Time,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported scalar kind."),
        };
    }

    private static ScalarKind DecodeScalarKind(NormalizedScalarKind kind)
    {
        return kind switch
        {
            NormalizedScalarKind.String => ScalarKind.String,
            NormalizedScalarKind.Int32 => ScalarKind.Int32,
            NormalizedScalarKind.Int64 => ScalarKind.Int64,
            NormalizedScalarKind.Decimal => ScalarKind.Decimal,
            NormalizedScalarKind.Boolean => ScalarKind.Boolean,
            NormalizedScalarKind.Date => ScalarKind.Date,
            NormalizedScalarKind.DateTime => ScalarKind.DateTime,
            NormalizedScalarKind.Time => ScalarKind.Time,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported scalar kind DTO."),
        };
    }

    private static QualifiedResourceNameDto EncodeQualifiedResourceName(QualifiedResourceName value)
    {
        return new QualifiedResourceNameDto(value.ProjectName, value.ResourceName);
    }

    private static QualifiedResourceName DecodeQualifiedResourceName(QualifiedResourceNameDto value)
    {
        ArgumentNullException.ThrowIfNull(value);

        return new QualifiedResourceName(
            ProjectName: RequireNonEmpty(value.ProjectName, nameof(QualifiedResourceNameDto.ProjectName)),
            ResourceName: RequireNonEmpty(value.ResourceName, nameof(QualifiedResourceNameDto.ResourceName))
        );
    }

    private static DbTableNameDto EncodeTableName(DbTableName tableName)
    {
        return new DbTableNameDto(tableName.Schema.Value, tableName.Name);
    }

    private static DbTableName DecodeTableName(DbTableNameDto tableName, string argumentName)
    {
        ArgumentNullException.ThrowIfNull(tableName);

        var schema = RequireNonEmpty(tableName.Schema, $"{argumentName}.{nameof(DbTableNameDto.Schema)}");
        var name = RequireNonEmpty(tableName.Name, $"{argumentName}.{nameof(DbTableNameDto.Name)}");

        return new DbTableName(new DbSchemaName(schema), name);
    }

    private static JsonPathExpression CompileJsonPath(string value, string argumentName)
    {
        try
        {
            return JsonPathExpressionCompiler.Compile(RequireNonEmpty(value, argumentName));
        }
        catch (ArgumentException exception) when (exception.ParamName == "jsonPath")
        {
            throw new ArgumentException($"Invalid canonical JSONPath '{value}'.", argumentName, exception);
        }
    }

    private static void ValidateResourceMatchesModel(
        QualifiedResourceNameDto dtoResource,
        QualifiedResourceName modelResource,
        string argumentName
    )
    {
        var decodedResource = DecodeQualifiedResourceName(dtoResource);

        if (decodedResource != modelResource)
        {
            throw new ArgumentException(
                $"DTO resource '{FormatResourceName(decodedResource)}' does not match model "
                    + $"resource '{FormatResourceName(modelResource)}'.",
                argumentName
            );
        }
    }

    private static IReadOnlyDictionary<DbTableName, DbTableModel> BuildTableLookup(
        RelationalResourceModel model
    )
    {
        var tablesByName = new Dictionary<DbTableName, DbTableModel> { [model.Root.Table] = model.Root };

        foreach (var tableModel in model.TablesInDependencyOrder)
        {
            tablesByName.TryAdd(tableModel.Table, tableModel);
        }

        return tablesByName;
    }

    private static IReadOnlyDictionary<DbColumnName, DbColumnModel> BuildColumnLookup(DbTableModel tableModel)
    {
        var columnsByName = new Dictionary<DbColumnName, DbColumnModel>(tableModel.Columns.Count);

        foreach (var columnModel in tableModel.Columns)
        {
            if (!columnsByName.TryAdd(columnModel.ColumnName, columnModel))
            {
                throw new InvalidOperationException(
                    $"Table '{FormatTableName(tableModel.Table)}' has duplicate column name "
                        + $"'{columnModel.ColumnName.Value}' in the relational model."
                );
            }
        }

        return columnsByName;
    }

    private static DbTableModel ResolveTableModel(
        DbTableNameDto table,
        IReadOnlyDictionary<DbTableName, DbTableModel> tablesByName,
        string argumentName
    )
    {
        var tableName = DecodeTableName(table, argumentName);

        if (tablesByName.TryGetValue(tableName, out var tableModel))
        {
            return tableModel;
        }

        throw new ArgumentException(
            $"Unknown table '{FormatTableName(tableName)}' referenced by '{argumentName}'.",
            argumentName
        );
    }

    private static DbColumnModel ResolveColumnModel(
        string columnName,
        DbTableModel tableModel,
        IReadOnlyDictionary<DbColumnName, DbColumnModel> columnsByName,
        string argumentName
    )
    {
        var nonEmptyColumnName = RequireNonEmpty(columnName, argumentName);
        var dbColumnName = new DbColumnName(nonEmptyColumnName);

        if (columnsByName.TryGetValue(dbColumnName, out var columnModel))
        {
            return columnModel;
        }

        throw new ArgumentException(
            $"Unknown column '{nonEmptyColumnName}' on table '{FormatTableName(tableModel.Table)}' "
                + $"referenced by '{argumentName}'.",
            argumentName
        );
    }

    private static DocumentReferenceBinding ResolveDocumentReferenceBindingByIndex(
        RelationalResourceModel model,
        int bindingIndex,
        string context
    )
    {
        if ((uint)bindingIndex >= (uint)model.DocumentReferenceBindings.Count)
        {
            throw new ArgumentOutOfRangeException(
                "bindingIndex",
                bindingIndex,
                $"Document-reference binding index '{bindingIndex}' at '{context}' is out of range "
                    + $"for '{nameof(RelationalResourceModel.DocumentReferenceBindings)}' "
                    + $"(count: {model.DocumentReferenceBindings.Count})."
            );
        }

        return model.DocumentReferenceBindings[bindingIndex];
    }

    private static int ValidateOrdinal(int ordinal, int count, string argumentName, string context)
    {
        if ((uint)ordinal >= (uint)count)
        {
            throw new ArgumentOutOfRangeException(
                argumentName,
                ordinal,
                $"Ordinal '{ordinal}' for {context} is out of range (count: {count})."
            );
        }

        return ordinal;
    }

    private static int ValidateBindingIndex(int bindingIndex, int count, string argumentName, string context)
    {
        if ((uint)bindingIndex >= (uint)count)
        {
            throw new ArgumentOutOfRangeException(
                argumentName,
                bindingIndex,
                $"Binding index '{bindingIndex}' for {context} is out of range (count: {count})."
            );
        }

        return bindingIndex;
    }

    private static int ValidateNonNegative(int value, string argumentName, string context)
    {
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(
                argumentName,
                value,
                $"Value for {context} cannot be negative."
            );
        }

        return value;
    }

    private static void ValidateUniqueParameterNames(
        IEnumerable<string> parameterNames,
        string argumentName,
        string context
    )
    {
        var duplicateGroups = parameterNames
            .GroupBy(static name => name, StringComparer.OrdinalIgnoreCase)
            .Where(static group => group.Count() > 1)
            .Select(static group => group.OrderBy(static name => name, StringComparer.Ordinal).ToArray())
            .OrderBy(static group => group[0], StringComparer.OrdinalIgnoreCase)
            .ThenBy(static group => group[0], StringComparer.Ordinal)
            .ToArray();

        if (duplicateGroups.Length == 0)
        {
            return;
        }

        var formattedDuplicateGroups = string.Join(
            ", ",
            duplicateGroups.Select(static group =>
                $"[{string.Join(", ", group.Select(static name => $"'{name}'"))}]"
            )
        );

        throw new ArgumentException(
            $"Duplicate parameter names are not allowed (case-insensitive) in {context}. "
                + $"Colliding names: [{formattedDuplicateGroups}].",
            argumentName
        );
    }

    /// <summary>
    /// Validates that a page plan's role inventory is exactly the trailing sequence its declared
    /// candidate mode requires, preceded only by filter roles.
    /// </summary>
    /// <remarks>
    /// Positional rather than counted, so a plan whose paging roles appear out of order, before a
    /// filter, or duplicated is rejected rather than silently accepted. The declared mode is what makes
    /// the filters-only inventory of an unpaged candidate plan distinguishable from a traditional plan
    /// that lost its paging roles.
    /// </remarks>
    private static void ValidateCandidateModeRoleInventory(
        IReadOnlyList<ExternalPlans.QuerySqlParameter> parametersInOrder,
        PageCandidateModeDto? candidateMode,
        string argumentName
    )
    {
        ExternalPlans.QuerySqlParameterRole[] expectedTrailingRoles = candidateMode switch
        {
            null => [ExternalPlans.QuerySqlParameterRole.Offset, ExternalPlans.QuerySqlParameterRole.Limit],
            PageCandidateModeDto.Cursor =>
            [
                ExternalPlans.QuerySqlParameterRole.CursorInclusiveMinimum,
                ExternalPlans.QuerySqlParameterRole.CursorInclusiveMaximum,
                ExternalPlans.QuerySqlParameterRole.PageSize,
            ],
            PageCandidateModeDto.UnpagedCandidates => [],
            _ => throw new ArgumentOutOfRangeException(
                nameof(candidateMode),
                candidateMode,
                "Unsupported page candidate mode DTO."
            ),
        };

        var observedRoles = parametersInOrder.Select(static parameter => parameter.Role).ToArray();
        var filterCount = observedRoles.Length - expectedTrailingRoles.Length;
        var isValid =
            filterCount >= 0
            && observedRoles
                .Take(filterCount)
                .All(static role => role is ExternalPlans.QuerySqlParameterRole.Filter)
            && observedRoles.Skip(filterCount).SequenceEqual(expectedTrailingRoles);

        if (isValid)
        {
            return;
        }

        var expectedDescription =
            expectedTrailingRoles.Length == 0
                ? "filter roles only"
                : $"filter roles followed by [{string.Join(", ", expectedTrailingRoles)}]";

        throw new ArgumentException(
            $"Query plan parameters for candidate mode '{candidateMode?.ToString() ?? "Traditional"}' "
                + $"must be {expectedDescription}. "
                + $"Observed roles in order: [{string.Join(", ", observedRoles)}].",
            argumentName
        );
    }

    /// <summary>
    /// Validates that total-count SQL appears only on a traditional plan.
    /// </summary>
    /// <remarks>
    /// The count inventory's own validation is role-based and therefore mode-blind, so without this a
    /// cursor or unpaged candidate plan carrying count SQL would satisfy every other rule. Only
    /// traditional paging computes a count: a cursor page must add no count query, and the unpaged
    /// candidate relation is counted by the partition consumer that wraps it, not by the plan.
    /// </remarks>
    private static void ValidateTotalCountMatchesCandidateMode(
        string? totalCountSql,
        PageCandidateModeDto? candidateMode,
        string argumentName
    )
    {
        if (candidateMode is not { } nontraditionalMode || totalCountSql is null)
        {
            return;
        }

        throw new ArgumentException(
            $"{nameof(PageDocumentIdSqlPlanDto.TotalCountSql)} is only valid for traditional paging, "
                + $"but candidate mode '{nontraditionalMode}' was declared.",
            argumentName
        );
    }

    private static void ValidateFilterOnlyRoleInventory(
        IReadOnlyList<ExternalPlans.QuerySqlParameter> parametersInOrder,
        string argumentName
    )
    {
        var invalidRoleCounts = parametersInOrder
            .Where(static parameter => parameter.Role is not ExternalPlans.QuerySqlParameterRole.Filter)
            .GroupBy(static parameter => parameter.Role)
            .Select(static group => $"{group.Key}={group.Count()}")
            .OrderBy(static summary => summary, StringComparer.Ordinal)
            .ToArray();

        if (invalidRoleCounts.Length == 0)
        {
            return;
        }

        throw new ArgumentException(
            "Total-count query plan parameters may only include Filter role entries. "
                + $"Observed non-filter counts: {string.Join(", ", invalidRoleCounts)}.",
            argumentName
        );
    }

    private static string RequireNonEmpty(string value, string argumentName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Value cannot be null or whitespace.", argumentName);
        }

        return value;
    }

    private static string ValidateSupportedKeysetTempTableName(string value, string argumentName)
    {
        var keysetTempTableName = RequireNonEmpty(value, argumentName);

        foreach (var supportedKeysetTempTableName in SupportedKeysetTempTableNamesInDeterministicOrder)
        {
            if (string.Equals(keysetTempTableName, supportedKeysetTempTableName, StringComparison.Ordinal))
            {
                return keysetTempTableName;
            }
        }

        var supportedNames = string.Join(
            " and ",
            SupportedKeysetTempTableNamesInDeterministicOrder.Select(static name => $"'{name}'")
        );

        throw new ArgumentException(
            $"Unsupported keyset temp table name '{keysetTempTableName}'. "
                + $"Supported names are {supportedNames}.",
            argumentName
        );
    }

    private static KeysetTableContractDto EncodeKeysetTable(ExternalPlans.KeysetTableContract keysetTable)
    {
        return keysetTable.Table switch
        {
            ExternalPlans.SqlRelationRef.TempTable tempTable => new KeysetTableContractDto(
                tempTable.Name,
                keysetTable.DocumentIdColumnName.Value
            ),
            ExternalPlans.SqlRelationRef.PgsqlPageKeyset pageKeyset => new KeysetTableContractDto(
                TempTableName: null,
                keysetTable.DocumentIdColumnName.Value,
                pageKeyset.DocumentIdsParameterName,
                pageKeyset.CarrierSettingName
            ),
            _ => throw new ArgumentException(
                $"Keyset relation '{keysetTable.Table.GetType().Name}' is not a compiled read-plan keyset.",
                nameof(keysetTable)
            ),
        };
    }

    /// <summary>
    /// Decodes the keyset relation: a supported keyset temp table, or the PostgreSQL page keyset relation
    /// with exactly the conventional array parameter and carrier setting names.
    /// </summary>
    private static ExternalPlans.SqlRelationRef DecodeKeysetRelation(
        KeysetTableContractDto dto,
        string tempTableNameArgument
    )
    {
        if (dto.PgsqlDocumentIdsParameterName is null && dto.PgsqlCarrierSettingName is null)
        {
            return new ExternalPlans.SqlRelationRef.TempTable(
                ValidateSupportedKeysetTempTableName(dto.TempTableName!, tempTableNameArgument)
            );
        }

        if (dto.TempTableName is not null)
        {
            throw new ArgumentException(
                "A keyset relation names either a keyset temp table or a PostgreSQL page keyset, not both.",
                tempTableNameArgument
            );
        }

        if (
            !string.Equals(
                dto.PgsqlDocumentIdsParameterName,
                ExternalPlans.KeysetTableConventions.PgsqlDocumentIdsParameterName,
                StringComparison.Ordinal
            )
            || !string.Equals(
                dto.PgsqlCarrierSettingName,
                ExternalPlans.KeysetTableConventions.PgsqlCarrierSettingName,
                StringComparison.Ordinal
            )
        )
        {
            throw new ArgumentException(
                $"Unsupported PostgreSQL page keyset relation (parameter '{dto.PgsqlDocumentIdsParameterName}', "
                    + $"carrier setting '{dto.PgsqlCarrierSettingName}'). Supported is parameter "
                    + $"'{ExternalPlans.KeysetTableConventions.PgsqlDocumentIdsParameterName}' with carrier setting "
                    + $"'{ExternalPlans.KeysetTableConventions.PgsqlCarrierSettingName}'.",
                nameof(dto)
            );
        }

        return new ExternalPlans.SqlRelationRef.PgsqlPageKeyset(
            dto.PgsqlDocumentIdsParameterName!,
            dto.PgsqlCarrierSettingName!
        );
    }

    private static string ValidateSupportedKeysetDocumentIdColumnName(string value, string argumentName)
    {
        const string supportedColumnName = "DocumentId";

        var keysetDocumentIdColumnName = RequireNonEmpty(value, argumentName);

        if (string.Equals(keysetDocumentIdColumnName, supportedColumnName, StringComparison.Ordinal))
        {
            return keysetDocumentIdColumnName;
        }

        throw new ArgumentException(
            $"Unsupported keyset DocumentId column name '{keysetDocumentIdColumnName}'. "
                + $"Supported names are '{supportedColumnName}'.",
            argumentName
        );
    }

    private static string FormatTableName(DbTableName tableName)
    {
        return $"{tableName.Schema.Value}.{tableName.Name}";
    }

    private static string FormatResourceName(QualifiedResourceName resourceName)
    {
        return $"{resourceName.ProjectName}.{resourceName.ResourceName}";
    }
}
