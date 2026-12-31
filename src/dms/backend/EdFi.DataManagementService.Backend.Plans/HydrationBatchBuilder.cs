// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Core.External.Model;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace EdFi.DataManagementService.Backend.Plans;

/// <summary>
/// Assembles a multi-statement SQL batch from a <see cref="ResourceReadPlan"/>
/// and <see cref="PageKeysetSpec"/> for single-command multi-result hydration.
/// </summary>
/// <remarks>
/// The keyset batch emits result sets in a deterministic sequence:
/// <list type="number">
/// <item>
/// Selected page keyset ids, for a <see cref="PageKeysetSpec.Query"/> keyset only. Always present for
/// that keyset, with no rows when the selection was empty, so the positions below do not move with
/// selection size.
/// </item>
/// <item>Optional <c>TotalCount</c> (single row, single column)</item>
/// <item><c>dms.Document</c> metadata and root timestamp joined to the page keyset</item>
/// <item>Root table rows (from <c>TablePlansInDependencyOrder[0]</c>)</item>
/// <item>Child table rows (from <c>TablePlansInDependencyOrder[1..n]</c>)</item>
/// <item>Descriptor URI rows (from <c>DescriptorProjectionPlansInOrder[0..n]</c>)</item>
/// <item>
/// Optional document-reference auxiliary lookup rows (when
/// <see cref="ResourceReadPlan.DocumentReferenceLookup"/> is non-null)
/// </item>
/// </list>
/// When the dialect supports single-document hydration and that fast path is enabled for
/// <see cref="PageKeysetSpec.Single"/>, the batch skips keyset materialization and starts with
/// document metadata, followed by the same table, descriptor, and document-reference result-set sequence.
/// <para>
/// SQL Server materializes the keyset into a temp table. PostgreSQL creates no table: a query keyset's
/// selecting statement stores the selected ids in the transaction-local carrier setting, and every keyset
/// reader joins a relation over the bound <c>bigint[]</c> or, when that array is <c>NULL</c>, the carrier.
/// </para>
/// </remarks>
public static class HydrationBatchBuilder
{
    private static readonly ConditionalWeakTable<
        ResourceReadPlan,
        ConcurrentDictionary<SingleDocumentBatchCacheKey, Lazy<string>>
    > _singleDocumentBatchCache = new();

    private readonly record struct SingleDocumentBatchCacheKey(
        SqlDialect Dialect,
        bool IncludeDescriptorProjection,
        bool IncludeDocumentReferenceLookup,
        bool IncludeVersionFences
    )
    {
        public static SingleDocumentBatchCacheKey From(
            IPlanSqlDialect planDialect,
            HydrationExecutionOptions executionOptions,
            bool includeVersionFences
        ) =>
            new(
                planDialect.Dialect,
                executionOptions.IncludeDescriptorProjection,
                executionOptions.IncludeDocumentReferenceLookup,
                includeVersionFences
            );
    }

    /// <summary>
    /// Builds the complete SQL batch command text.
    /// </summary>
    /// <param name="plan">The compiled resource read plan.</param>
    /// <param name="keyset">The page keyset specification.</param>
    /// <param name="dialect">The SQL dialect.</param>
    /// <returns>The assembled SQL command text.</returns>
    public static string Build(ResourceReadPlan plan, PageKeysetSpec keyset, SqlDialect dialect) =>
        Build(plan, keyset, dialect, new HydrationExecutionOptions(IncludeDescriptorProjection: true));

    /// <summary>
    /// Builds the complete SQL batch command text.
    /// </summary>
    /// <param name="plan">The compiled resource read plan.</param>
    /// <param name="keyset">The page keyset specification.</param>
    /// <param name="dialect">The SQL dialect.</param>
    /// <param name="executionOptions">Controls optional projection work in the batch.</param>
    /// <returns>The assembled SQL command text.</returns>
    public static string Build(
        ResourceReadPlan plan,
        PageKeysetSpec keyset,
        SqlDialect dialect,
        HydrationExecutionOptions executionOptions
    ) => Build(plan, keyset, dialect, executionOptions, includeVersionFences: false);

    /// <summary>
    /// Builds standalone hydration with document-only version selects before owner metadata and
    /// after all representation queries. Session-scoped write batches keep their existing shape.
    /// </summary>
    internal static string BuildConsistent(
        ResourceReadPlan plan,
        PageKeysetSpec keyset,
        SqlDialect dialect,
        HydrationExecutionOptions executionOptions
    ) => Build(plan, keyset, dialect, executionOptions, includeVersionFences: true);

    private static string Build(
        ResourceReadPlan plan,
        PageKeysetSpec keyset,
        SqlDialect dialect,
        HydrationExecutionOptions executionOptions,
        bool includeVersionFences
    )
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(keyset);

        var sqlDialect = SqlDialectFactory.Create(dialect);
        var planDialect = PlanSqlDialectFactory.Create(dialect);

        if (ShouldUseSingleDocumentBatch(keyset, planDialect, executionOptions))
        {
            return GetOrBuildSingleDocumentBatch(
                plan,
                planDialect,
                sqlDialect,
                executionOptions,
                includeVersionFences
            );
        }

        var writer = new SqlWriter(sqlDialect);

        return BuildExistingKeysetBatch(
            plan,
            keyset,
            planDialect,
            writer,
            executionOptions,
            includeVersionFences: includeVersionFences
        );
    }

    /// <summary>
    /// Builds a metadata-only batch for an already-planned query page. The batch materializes the
    /// query keyset and returns only optional total count plus document metadata and the owning
    /// root timestamp for the selected candidates.
    /// </summary>
    public static string BuildCandidateMetadataBatch(
        ResourceReadPlan plan,
        PageKeysetSpec.Query keyset,
        SqlDialect dialect
    )
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(keyset);

        var sqlDialect = SqlDialectFactory.Create(dialect);
        var planDialect = PlanSqlDialectFactory.Create(dialect);
        var writer = new SqlWriter(sqlDialect);

        // The carrier relations expose the canonical id column whatever the keyset declares, so the
        // metadata joins that column. The selected-key result set keeps the declared one.
        var metadataKeyset = plan.KeysetTable with
        {
            DocumentIdColumnName = new DbColumnName(KeysetTableConventions.DocumentIdColumnNameValue),
        };

        // The selected keys are returned even though this batch's candidates come from the metadata
        // rows: the page's continuation boundary describes what selection chose, and a row deleted
        // between selection and the metadata select below would otherwise lower or erase it.
        if (planDialect.Dialect is SqlDialect.Pgsql)
        {
            AppendPgsqlQueryKeysetSelection(writer, plan.KeysetTable, keyset);
        }
        else
        {
            var carrier = ChooseMssqlCarrierName(keyset.Plan);
            metadataKeyset = metadataKeyset with { Table = new SqlRelationRef.MssqlJsonPageKeyset(carrier) };
            AppendMssqlCandidateKeysetSelection(writer, plan.KeysetTable, keyset, carrier);
        }

        writer.AppendLine();

        if (keyset.Plan.TotalCountSql is not null)
        {
            writer.AppendLine(PlanSqlStatementText.AsTerminatedStatement(keyset.Plan.TotalCountSql));
            writer.AppendLine();
        }

        planDialect.AppendDocumentMetadataSelect(writer, metadataKeyset, plan.Model.Root.Table);

        return writer.ToString();
    }

    /// <summary>
    /// Selects the SQL Server candidate page into a JSON batch variable, then returns the selected keys
    /// read back from it. The metadata select reads the same variable, so the batch writes no temp
    /// table and holds no table variable; the <c>DECLARE</c> and the assignment return no result set.
    /// </summary>
    /// <remarks>
    /// <paramref name="carrier"/> is chosen by <see cref="ChooseMssqlCarrierName"/>, so no planned parameter
    /// collides with this <c>DECLARE</c>. The id is written under the canonical JSON property the metadata
    /// relation reads, aliased from a declared id column of another name, and read back under the declared
    /// name, so all three agree and the selected-key result set keeps the caller's column.
    /// </remarks>
    private static void AppendMssqlCandidateKeysetSelection(
        SqlWriter writer,
        KeysetTableContract keyset,
        PageKeysetSpec.Query query,
        string carrier
    )
    {
        var carriesAnchor = CarriesSelectedAnchor(query);
        var idName = keyset.DocumentIdColumnName.Value;
        var id = writer.Dialect.QuoteIdentifier(idName);
        const string JsonIdName = KeysetTableConventions.DocumentIdColumnNameValue;
        var writtenId = string.Equals(idName, JsonIdName, StringComparison.Ordinal)
            ? id
            : $"{id} AS {writer.Dialect.QuoteIdentifier(JsonIdName)}";
        var anchor = writer.Dialect.QuoteIdentifier(HydrationSqlConventions.SelectedAnchorColumnName);
        var columns = carriesAnchor ? $"{writtenId}, {anchor}" : writtenId;
        var jsonColumns = $"{id} bigint '$.{JsonIdName}'";
        var keyColumns = $"k.{id}";

        if (carriesAnchor)
        {
            jsonColumns += $", {anchor} bigint '$.{HydrationSqlConventions.SelectedAnchorColumnName}'";
            keyColumns += $", k.{anchor}";
        }

        writer.Append("DECLARE ").AppendParameter(carrier).AppendLine(" nvarchar(max);");
        writer.AppendLine("WITH page_ids AS (");

        if (HasZeroPageSelectionSize(query))
        {
            // Same columns as any other page, so the selected-key result set keeps its shape.
            writer.Append($"SELECT CAST(NULL AS bigint) AS {id}");

            if (carriesAnchor)
            {
                writer.Append($", CAST(NULL AS bigint) AS {anchor}");
            }

            writer.AppendLine(" WHERE 1 = 0");
        }
        else
        {
            writer.AppendLine(PlanSqlStatementText.AsEmbeddableBody(query.Plan.PageDocumentIdSql));
        }

        writer
            .AppendLine(")")
            .Append("SELECT ")
            .AppendParameter(carrier)
            .Append($" = (SELECT {columns} FROM page_ids FOR JSON PATH)");

        if (!HasZeroPageSelectionSize(query))
        {
            AppendPageStatementOption(writer, query);
        }

        writer
            .AppendLine(";")
            .Append($"SELECT {keyColumns} FROM OPENJSON(")
            .AppendParameter(carrier)
            .AppendLine($") WITH ({jsonColumns}) k;");
    }

    /// <summary>
    /// The bare name of the SQL Server candidate batch's JSON carrier variable:
    /// <see cref="KeysetTableConventions.MssqlCarrierVariableName"/> when no planned page or total-count
    /// parameter takes it, otherwise the first free <c>&lt;carrier&gt;_&lt;n&gt;</c>, n ≥ 2. Names compare
    /// case-insensitively, as variable names follow the instance collation.
    /// </summary>
    private static string ChooseMssqlCarrierName(PageDocumentIdSqlPlan plan)
    {
        const string Default = KeysetTableConventions.MssqlCarrierVariableName;

        HashSet<string> taken = new(
            plan.PageParametersInOrder.Concat(plan.TotalCountParametersInOrder ?? [])
                .Select(static parameter => parameter.ParameterName),
            StringComparer.OrdinalIgnoreCase
        );

        if (!taken.Contains(Default))
        {
            return Default;
        }

        var suffix = 2;

        while (taken.Contains($"{Default}_{suffix}"))
        {
            suffix++;
        }

        return $"{Default}_{suffix}";
    }

    /// <summary>
    /// Builds the single-document hydration batch for a document id that is not client-known at build
    /// time. The id is still referenced through the single-document parameter token — callers
    /// co-batching this batch substitute that token with their captured-target expression.
    /// </summary>
    /// <remarks>
    /// <paramref name="keysetRowGuardPredicateSql"/> is consumed only by the keyset batch. On SQL Server
    /// it stops an absent id from inserting NULL into the keyset table instead of materializing no row;
    /// on PostgreSQL it guards the single-document keyset relation, so a false guard reads no row. The
    /// fast path discards it, because it is pure selects: an absent id compares as <c>= NULL</c> and
    /// yields zero rows on its own.
    /// </remarks>
    /// <param name="plan">The compiled resource read plan.</param>
    /// <param name="dialect">The SQL dialect.</param>
    /// <param name="executionOptions">Controls optional projection work in the batch.</param>
    /// <param name="keysetRowGuardPredicateSql">
    /// Raw predicate that is true only when the captured id exists, for example the composite
    /// carrier's captured-target-present predicate.
    /// </param>
    /// <returns>The assembled SQL command text.</returns>
    public static string BuildGuardedSingleDocumentBatch(
        ResourceReadPlan plan,
        SqlDialect dialect,
        HydrationExecutionOptions executionOptions,
        string keysetRowGuardPredicateSql
    )
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentException.ThrowIfNullOrWhiteSpace(keysetRowGuardPredicateSql);

        var sqlDialect = SqlDialectFactory.Create(dialect);
        var planDialect = PlanSqlDialectFactory.Create(dialect);
        var keyset = new PageKeysetSpec.Single(0);

        if (ShouldUseSingleDocumentBatch(keyset, planDialect, executionOptions))
        {
            // The fast path is pure selects, so an absent id yields zero-row result sets on its own.
            return GetOrBuildSingleDocumentBatch(plan, planDialect, sqlDialect, executionOptions);
        }

        var writer = new SqlWriter(sqlDialect);

        return BuildExistingKeysetBatch(
            plan,
            keyset,
            planDialect,
            writer,
            executionOptions,
            keysetRowGuardPredicateSql
        );
    }

    private static bool ShouldUseSingleDocumentBatch(
        PageKeysetSpec keyset,
        IPlanSqlDialect planDialect,
        HydrationExecutionOptions executionOptions
    ) =>
        planDialect.SupportsSingleDocumentHydration
        && keyset is PageKeysetSpec.Single
        && executionOptions.UseSingleDocumentFastPath;

    private static string GetOrBuildSingleDocumentBatch(
        ResourceReadPlan plan,
        IPlanSqlDialect planDialect,
        ISqlDialect sqlDialect,
        HydrationExecutionOptions executionOptions,
        bool includeVersionFences = false
    )
    {
        var cacheKey = SingleDocumentBatchCacheKey.From(planDialect, executionOptions, includeVersionFences);
        var cacheForPlan = _singleDocumentBatchCache.GetValue(plan, static _ => new ConcurrentDictionary<
            SingleDocumentBatchCacheKey,
            Lazy<string>
        >());
        var cachedBatch = cacheForPlan.GetOrAdd(
            cacheKey,
            static (key, state) =>
                new Lazy<string>(
                    () =>
                        BuildSingleDocumentBatch(
                            state.Plan,
                            state.PlanDialect,
                            new SqlWriter(state.SqlDialect),
                            key
                        ),
                    LazyThreadSafetyMode.ExecutionAndPublication
                ),
            (Plan: plan, PlanDialect: planDialect, SqlDialect: sqlDialect)
        );

        try
        {
            return cachedBatch.Value;
        }
        catch
        {
            cacheForPlan.TryRemove(cacheKey, out _);
            throw;
        }
    }

    private static string BuildExistingKeysetBatch(
        ResourceReadPlan plan,
        PageKeysetSpec keyset,
        IPlanSqlDialect planDialect,
        SqlWriter writer,
        HydrationExecutionOptions executionOptions,
        string? singleRowGuardPredicateSql = null,
        bool includeVersionFences = false
    )
    {
        if (planDialect.Dialect is SqlDialect.Pgsql)
        {
            return BuildPgsqlKeysetBatch(
                plan,
                keyset,
                planDialect,
                writer,
                executionOptions,
                singleRowGuardPredicateSql,
                includeVersionFences
            );
        }

        // 1. Create keyset temp table
        MssqlPlanDialect.AppendCreateKeysetTempTable(writer, plan.KeysetTable, CarriesSelectedAnchor(keyset));
        writer.AppendLine();

        // 2. Materialize keyset. A query keyset also returns the keys it inserted as the batch's first
        //    result set, which is what carries the selected-keyset boundary out of hydration.
        AppendKeysetMaterialization(writer, plan.KeysetTable, keyset, singleRowGuardPredicateSql);
        writer.AppendLine();

        // 3. Optional total count
        if (keyset is PageKeysetSpec.Query { Plan.TotalCountSql: not null } queryWithCount)
        {
            writer.AppendLine(PlanSqlStatementText.AsTerminatedStatement(queryWithCount.Plan.TotalCountSql));
            writer.AppendLine();
        }

        if (includeVersionFences)
        {
            AppendDocumentVersions(writer, plan.KeysetTable, singleDocument: false);
        }

        // 4. Document metadata select
        planDialect.AppendDocumentMetadataSelect(writer, plan.KeysetTable, plan.Model.Root.Table);
        writer.AppendLine();

        // 5. Table hydration selects in dependency order
        foreach (var tablePlan in plan.TablePlansInDependencyOrder)
        {
            writer.AppendLine(tablePlan.SelectByKeysetSql);
            writer.AppendLine();
        }

        // 6. Descriptor projection selects in deterministic plan order
        if (executionOptions.IncludeDescriptorProjection)
        {
            foreach (var descriptorPlan in plan.DescriptorProjectionPlansInOrder)
            {
                writer.AppendLine(
                    PlanSqlStatementText.AsTerminatedStatement(descriptorPlan.SelectByKeysetSql)
                );
                writer.AppendLine();
            }
        }

        // 7. Document-reference auxiliary lookup (gated by plan property AND the caller-supplied
        //    execution option — write-path callers that discard the lookup result opt out).
        if (
            executionOptions.IncludeDocumentReferenceLookup
            && plan.DocumentReferenceLookup is { } documentReferenceLookup
        )
        {
            writer.AppendLine(
                PlanSqlStatementText.AsTerminatedStatement(documentReferenceLookup.SelectByKeysetSql)
            );
            writer.AppendLine();
        }

        if (includeVersionFences)
        {
            AppendDocumentVersions(writer, plan.KeysetTable, singleDocument: false);
        }

        return writer.ToString();
    }

    /// <summary>
    /// Builds the PostgreSQL keyset batch, which creates no table. A query keyset's selecting statement
    /// stores the selected ids in the transaction-local carrier, ahead of every keyset reader; a selected
    /// page is read from its bound array; and a single document reads the single-document relation, which
    /// replaces every compiled occurrence of the page keyset relation.
    /// </summary>
    private static string BuildPgsqlKeysetBatch(
        ResourceReadPlan plan,
        PageKeysetSpec keyset,
        IPlanSqlDialect planDialect,
        SqlWriter writer,
        HydrationExecutionOptions executionOptions,
        string? singleRowGuardPredicateSql,
        bool includeVersionFences
    )
    {
        var pageKeyset = RequirePgsqlPageKeyset(plan.KeysetTable);

        // The keyset relations expose the canonical id column whatever the keyset declares, so the
        // metadata and version fences join that column. The selected-key result set keeps the declared one.
        var readerKeyset = plan.KeysetTable with
        {
            DocumentIdColumnName = new DbColumnName(KeysetTableConventions.DocumentIdColumnNameValue),
        };
        PgsqlSingleDocumentRelationSubstitution? singleDocumentSubstitution = null;

        switch (keyset)
        {
            case PageKeysetSpec.Query query:
                // 1. Select the page and set the carrier; the statement returns the selected keys.
                AppendPgsqlQueryKeysetSelection(writer, plan.KeysetTable, query);
                writer.AppendLine();

                // 2. Optional total count
                if (query.Plan.TotalCountSql is not null)
                {
                    writer.AppendLine(PlanSqlStatementText.AsTerminatedStatement(query.Plan.TotalCountSql));
                    writer.AppendLine();
                }
                break;

            // The readers read the bound array, so nothing is materialized.
            case PageKeysetSpec.SelectedPage:
                break;

            case PageKeysetSpec.Single:
                readerKeyset = readerKeyset with
                {
                    Table = new SqlRelationRef.PgsqlSingleDocumentKeyset(
                        HydrationSqlConventions.SingleDocumentIdParameterName,
                        singleRowGuardPredicateSql
                    ),
                };
                singleDocumentSubstitution = new PgsqlSingleDocumentRelationSubstitution(
                    RenderRelation(writer.Dialect, plan.KeysetTable.Table),
                    RenderRelation(writer.Dialect, readerKeyset.Table)
                );
                break;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(keyset),
                    keyset,
                    "Unexpected PageKeysetSpec variant."
                );
        }

        if (includeVersionFences)
        {
            // A selected page emits nothing ahead of the leading fence, so the fence opens the batch. It
            // starts at its first token, as the trailing fence does after the preceding ";", so both
            // fences are one statement text and PostgreSQL prepares one statement for the pair.
            AppendDocumentVersions(
                writer,
                readerKeyset,
                singleDocument: false,
                leadingBlankLine: keyset is not PageKeysetSpec.SelectedPage
            );
        }

        // 3. Document metadata select
        planDialect.AppendDocumentMetadataSelect(writer, readerKeyset, plan.Model.Root.Table);
        writer.AppendLine();

        // 4. Table hydration selects in dependency order
        for (
            var tablePlanIndex = 0;
            tablePlanIndex < plan.TablePlansInDependencyOrder.Length;
            tablePlanIndex++
        )
        {
            var tablePlan = plan.TablePlansInDependencyOrder[tablePlanIndex];
            writer.AppendLine(
                singleDocumentSubstitution is null
                    ? tablePlan.SelectByKeysetSql
                    : singleDocumentSubstitution.Apply(
                        tablePlan.SelectByKeysetSql,
                        expectedOccurrences: 1,
                        $"table read plan at index '{tablePlanIndex}' for table '{tablePlan.TableModel.Table}'"
                    )
            );
            writer.AppendLine();
        }

        // 5. Descriptor projection selects in deterministic plan order
        if (executionOptions.IncludeDescriptorProjection)
        {
            for (
                var descriptorPlanIndex = 0;
                descriptorPlanIndex < plan.DescriptorProjectionPlansInOrder.Length;
                descriptorPlanIndex++
            )
            {
                var descriptorPlan = plan.DescriptorProjectionPlansInOrder[descriptorPlanIndex];
                var planDescription = $"descriptor projection plan at index '{descriptorPlanIndex}'";
                var selectSql = singleDocumentSubstitution is null
                    ? descriptorPlan.SelectByKeysetSql
                    : singleDocumentSubstitution.Apply(
                        descriptorPlan.SelectByKeysetSql,
                        CountPgsqlDescriptorProjectionBranches(plan, planDescription, descriptorPlan),
                        planDescription
                    );
                writer.AppendLine(PlanSqlStatementText.AsTerminatedStatement(selectSql));
                writer.AppendLine();
            }
        }

        // 6. Document-reference auxiliary lookup (gated by plan property AND the caller-supplied
        //    execution option — write-path callers that discard the lookup result opt out).
        if (
            executionOptions.IncludeDocumentReferenceLookup
            && plan.DocumentReferenceLookup is { } documentReferenceLookup
        )
        {
            // The lookup groups its branches by source table on every dialect.
            var selectSql = singleDocumentSubstitution is null
                ? documentReferenceLookup.SelectByKeysetSql
                : singleDocumentSubstitution.Apply(
                    documentReferenceLookup.SelectByKeysetSql,
                    documentReferenceLookup
                        .SourcesInOrder.Select(static source => source.Table)
                        .Distinct()
                        .Count(),
                    "document-reference lookup plan"
                );
            writer.AppendLine(PlanSqlStatementText.AsTerminatedStatement(selectSql));
            writer.AppendLine();
        }

        if (includeVersionFences)
        {
            AppendDocumentVersions(writer, readerKeyset, singleDocument: false);
        }

        var batch = writer.ToString();

        if (singleDocumentSubstitution is not null && ReadsPgsqlKeysetArray(batch, pageKeyset))
        {
            throw new InvalidOperationException(
                "PostgreSQL single-document hydration still reads the page keyset array parameter "
                    + $"'@{pageKeyset.DocumentIdsParameterName}' after the single-document relation replaced "
                    + "every compiled page keyset relation."
            );
        }

        return batch;
    }

    /// <summary>
    /// The number of keyset joins the compiler emitted for a PostgreSQL descriptor projection: one branch
    /// per distinct source table and storage column. PostgreSQL keeps one branch per deduplicated source
    /// column rather than one per source table, and a unified-alias FK column shares its canonical
    /// column's branch.
    /// </summary>
    /// <remarks>
    /// A source's descriptor id ordinal indexes the hydration projection, which excludes the backend stamp
    /// columns, so it resolves against the hydration table plan's table model. The plan's
    /// <see cref="ResourceReadPlan.Model"/> keeps those columns and would shift the ordinal.
    /// </remarks>
    private static int CountPgsqlDescriptorProjectionBranches(
        ResourceReadPlan plan,
        string planDescription,
        DescriptorProjectionPlan descriptorPlan
    )
    {
        HashSet<(DbTableName Table, DbColumnName StorageColumn)> branches = [];

        foreach (var source in descriptorPlan.SourcesInOrder)
        {
            var tableModel = plan.TablePlansInDependencyOrder.FirstOrDefault(tablePlan =>
                tablePlan.TableModel.Table == source.Table
            )?.TableModel
                ?? throw new InvalidOperationException(
                    $"PostgreSQL single-document hydration could not find {planDescription} source table "
                        + $"'{source.Table}' among the hydration table plans."
                );

            if (
                source.DescriptorIdColumnOrdinal < 0
                || source.DescriptorIdColumnOrdinal >= tableModel.Columns.Count
            )
            {
                throw new InvalidOperationException(
                    $"PostgreSQL single-document hydration found {planDescription} source column ordinal "
                        + $"'{source.DescriptorIdColumnOrdinal}' outside table '{source.Table}'."
                );
            }

            var column = tableModel.Columns[source.DescriptorIdColumnOrdinal];
            branches.Add(
                (
                    source.Table,
                    column.Storage is ColumnStorage.UnifiedAlias unifiedAlias
                        ? unifiedAlias.CanonicalColumn
                        : column.ColumnName
                )
            );
        }

        return branches.Count;
    }

    /// <summary>
    /// Whether <paramref name="sql"/> executes the page keyset array parameter, matched as a whole token in
    /// any letter case, because the provider binds a parameter name whatever its case.
    /// </summary>
    /// <remarks>
    /// The guard predicate is caller-supplied SQL, so the parameter's name can appear there as inert text.
    /// As the composite statement rewriter does, this skips string literals, quoted identifiers, line and
    /// block comments, and dollar-quoted strings, and reports only an executable bind marker. It also
    /// honors backslash escapes in escape strings (<c>E'…'</c>), including segments that continue one on a
    /// later line without another <c>E</c>, and, as the rewriter does, does not read an <c>@</c> that
    /// follows another <c>@</c> (as in the <c>@@</c> operator) as a bind marker.
    /// </remarks>
    private static bool ReadsPgsqlKeysetArray(string sql, SqlRelationRef.PgsqlPageKeyset pageKeyset)
    {
        var marker = $"@{pageKeyset.DocumentIdsParameterName}";
        var index = 0;

        while (index < sql.Length)
        {
            var current = sql[index];
            var next = index + 1 < sql.Length ? sql[index + 1] : '\0';

            if (current == '\'' && IsEscapeStringPrefix(sql, index))
            {
                index = SkipEscapeString(sql, index);
            }
            else if (current is '\'' or '"')
            {
                index = SkipDelimited(sql, index, current);
            }
            else if (current == '-' && next == '-')
            {
                var lineEnd = sql.IndexOfAny(['\r', '\n'], index);
                index = lineEnd < 0 ? sql.Length : lineEnd;
            }
            else if (current == '/' && next == '*')
            {
                index = SkipBlockComment(sql, index);
            }
            else if (current == '$' && TryGetDollarQuoteDelimiter(sql, index, out var delimiter))
            {
                var closing = sql.IndexOf(delimiter, index + delimiter.Length, StringComparison.Ordinal);
                index = closing < 0 ? sql.Length : closing + delimiter.Length;
            }
            else if (
                current == '@'
                && (index == 0 || sql[index - 1] != '@')
                && string.Compare(sql, index, marker, 0, marker.Length, StringComparison.OrdinalIgnoreCase)
                    == 0
                && (index + marker.Length == sql.Length || !IsSqlNamePart(sql[index + marker.Length]))
            )
            {
                return true;
            }
            else
            {
                index++;
            }
        }

        return false;

        static int SkipDelimited(string sql, int start, char delimiter)
        {
            var index = start + 1;

            while (index < sql.Length)
            {
                if (sql[index] != delimiter)
                {
                    index++;
                }
                else if (index + 1 < sql.Length && sql[index + 1] == delimiter)
                {
                    index += 2;
                }
                else
                {
                    return index + 1;
                }
            }

            return sql.Length;
        }

        // An "E" or "e" that starts a token, directly before the quote, makes the literal an escape string.
        // One that ends a longer identifier, "$" included as in "a$E'x'", does not.
        static bool IsEscapeStringPrefix(string sql, int quote) =>
            quote > 0
            && sql[quote - 1] is 'E' or 'e'
            && (quote == 1 || !(IsSqlNamePart(sql[quote - 2]) || sql[quote - 2] == '$'));

        // An escape string runs through every segment that continues it on a later line.
        static int SkipEscapeString(string sql, int start)
        {
            var index = start + 1;

            while (index < sql.Length)
            {
                if (sql[index] == '\\')
                {
                    index += 2;
                }
                else if (sql[index] != '\'')
                {
                    index++;
                }
                else if (index + 1 < sql.Length && sql[index + 1] == '\'')
                {
                    index += 2;
                }
                else if (TryFindStringContinuation(sql, index + 1, out var continuation))
                {
                    index = continuation + 1;
                }
                else
                {
                    return index + 1;
                }
            }

            return sql.Length;
        }

        // PostgreSQL continues a string constant when only whitespace that holds at least one CR or LF, and
        // line comments, separate its closing quote from another quote. Space, tab, form feed and vertical
        // tab count as whitespace on either side of the newline, but none of them is a newline. This follows
        // "quotecontinue" in PostgreSQL's scan.l.
        static bool TryFindStringContinuation(string sql, int start, out int quote)
        {
            var sawNewline = false;
            var index = start;

            while (index < sql.Length)
            {
                var current = sql[index];

                if (current is '\n' or '\r')
                {
                    sawNewline = true;
                    index++;
                }
                else if (current is ' ' or '\t' or '\f' or '\v')
                {
                    index++;
                }
                else if (current == '-' && index + 1 < sql.Length && sql[index + 1] == '-')
                {
                    var lineEnd = sql.IndexOfAny(['\r', '\n'], index);

                    if (lineEnd < 0)
                    {
                        break;
                    }

                    index = lineEnd;
                }
                else
                {
                    quote = index;
                    return sawNewline && current == '\'';
                }
            }

            quote = -1;
            return false;
        }

        static int SkipBlockComment(string sql, int start)
        {
            var index = start;
            var depth = 0;

            while (index < sql.Length)
            {
                if (index + 1 < sql.Length && sql[index] == '/' && sql[index + 1] == '*')
                {
                    depth++;
                    index += 2;
                }
                else if (index + 1 < sql.Length && sql[index] == '*' && sql[index + 1] == '/')
                {
                    depth--;
                    index += 2;

                    if (depth == 0)
                    {
                        return index;
                    }
                }
                else
                {
                    index++;
                }
            }

            return sql.Length;
        }

        static bool TryGetDollarQuoteDelimiter(string sql, int start, out string delimiter)
        {
            delimiter = string.Empty;

            // A "$" that continues an identifier or a positional parameter ("a$t$", "$1") is part of
            // that token, so it cannot open a dollar-quoted string.
            if (start > 0 && (IsSqlNamePart(sql[start - 1]) || sql[start - 1] == '$'))
            {
                return false;
            }

            // The tag follows unquoted-identifier rules without "$": it may be empty, but cannot
            // start with a digit.
            if (start + 1 < sql.Length && char.IsDigit(sql[start + 1]))
            {
                return false;
            }

            var end = start + 1;

            while (end < sql.Length && IsSqlNamePart(sql[end]))
            {
                end++;
            }

            if (end < sql.Length && sql[end] == '$')
            {
                delimiter = sql[start..(end + 1)];
            }

            return delimiter.Length > 0;
        }

        static bool IsSqlNamePart(char value) => char.IsLetterOrDigit(value) || value == '_';
    }

    private static SqlRelationRef.PgsqlPageKeyset RequirePgsqlPageKeyset(KeysetTableContract keyset)
    {
        if (keyset.Table is not SqlRelationRef.PgsqlPageKeyset pageKeyset)
        {
            throw new InvalidOperationException(
                "PostgreSQL hydration requires the plan's keyset relation to be a "
                    + $"'{nameof(SqlRelationRef.PgsqlPageKeyset)}', not '{keyset.Table.GetType().Name}'."
            );
        }

        if (
            !string.Equals(
                pageKeyset.DocumentIdsParameterName,
                KeysetTableConventions.PgsqlDocumentIdsParameterName,
                StringComparison.Ordinal
            )
        )
        {
            throw new InvalidOperationException(
                "PostgreSQL hydration binds the page keyset array as "
                    + $"'@{KeysetTableConventions.PgsqlDocumentIdsParameterName}', but the plan's keyset relation "
                    + $"reads '@{pageKeyset.DocumentIdsParameterName}'."
            );
        }

        return pageKeyset;
    }

    private static string RenderRelation(ISqlDialect sqlDialect, SqlRelationRef relation) =>
        new SqlWriter(sqlDialect).AppendRelation(relation).ToString();

    /// <summary>
    /// Replaces the compiled page keyset relation text with the single-document relation text in one
    /// compiled reader, requiring exactly the number of joins the plan says the reader has. The page
    /// keyset text is rendered by the same relation renderer the compiler used, so it is byte-equal to
    /// every compiled occurrence.
    /// </summary>
    private sealed record PgsqlSingleDocumentRelationSubstitution(
        string PageKeysetRelationSql,
        string SingleDocumentRelationSql
    )
    {
        public string Apply(string compiledSql, int expectedOccurrences, string statementDescription)
        {
            var occurrences = CountOrdinalOccurrences(compiledSql, PageKeysetRelationSql);

            if (occurrences != expectedOccurrences)
            {
                throw new InvalidOperationException(
                    $"PostgreSQL single-document hydration expected {statementDescription} to join the page "
                        + $"keyset relation {expectedOccurrences} time(s), but found {occurrences}."
                );
            }

            return compiledSql.Replace(
                PageKeysetRelationSql,
                SingleDocumentRelationSql,
                StringComparison.Ordinal
            );
        }

        private static int CountOrdinalOccurrences(string text, string value)
        {
            var count = 0;

            for (
                var index = text.IndexOf(value, StringComparison.Ordinal);
                index >= 0;
                index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal)
            )
            {
                count++;
            }

            return count;
        }
    }

    /// <summary>
    /// Appends the PostgreSQL query keyset's selecting statement: it runs page selection once, stores
    /// the selected ids in the transaction-local carrier, and returns the selected keys (and anchors) as
    /// the batch's first result set. A zero-size page runs the same statement over an empty selection,
    /// so the carrier is cleared rather than left holding an earlier page's ids.
    /// </summary>
    /// <remarks>
    /// The aggregate has no <c>GROUP BY</c>, so it emits exactly one output row for any number of input
    /// rows, zero included: <c>set_config</c> runs once, before any later statement reads the carrier,
    /// and an empty page still clears it. The selected keys are read from the aggregate's own value
    /// rather than from the carrier, and the anchors are aggregated in the same <c>DocumentId</c> order,
    /// so the two arrays line up.
    /// </remarks>
    private static void AppendPgsqlQueryKeysetSelection(
        SqlWriter writer,
        KeysetTableContract keyset,
        PageKeysetSpec.Query query
    )
    {
        var pageKeyset = RequirePgsqlPageKeyset(keyset);
        PlanSqlWriterExtensions.ValidateCarrierSettingName(pageKeyset.CarrierSettingName, nameof(keyset));

        var carriesAnchor = CarriesSelectedAnchor(query);
        var id = writer.Dialect.QuoteIdentifier(keyset.DocumentIdColumnName.Value);
        var anchor = writer.Dialect.QuoteIdentifier(HydrationSqlConventions.SelectedAnchorColumnName);

        writer.AppendLine("WITH page_ids AS (");

        if (HasZeroPageSelectionSize(query))
        {
            // Same columns as any other page, so the selected-key result set has the shape the reader
            // expects, and the statement still runs to clear the carrier.
            writer.Append($"SELECT CAST(NULL AS bigint) AS {id}");

            if (carriesAnchor)
            {
                writer.Append($", CAST(NULL AS bigint) AS {anchor}");
            }

            writer.AppendLine(" WHERE 1 = 0");
        }
        else
        {
            writer.AppendLine(PlanSqlStatementText.AsEmbeddableBody(query.Plan.PageDocumentIdSql));
        }

        writer.AppendLine(")").Append($"SELECT u.{id}");

        if (carriesAnchor)
        {
            writer.Append($", u.{anchor}");
        }

        writer
            .AppendLine()
            .Append(
                $"FROM (SELECT set_config('{pageKeyset.CarrierSettingName}', "
                    + $"COALESCE(string_agg(CAST(p.{id} AS text), ',' ORDER BY p.{id}), ''), true) AS keyset"
            );

        if (carriesAnchor)
        {
            writer.Append($", array_agg(p.{anchor} ORDER BY p.{id}) AS anchors");
        }

        writer
            .AppendLine(" FROM page_ids p) c")
            .Append("CROSS JOIN LATERAL unnest(CAST(string_to_array(c.keyset, ',') AS bigint[])");

        if (carriesAnchor)
        {
            writer.Append(", c.anchors");
        }

        writer.Append($") AS u({id}");

        if (carriesAnchor)
        {
            writer.Append($", {anchor}");
        }

        writer.AppendLine(");");
    }

    private static string BuildSingleDocumentBatch(
        ResourceReadPlan plan,
        IPlanSqlDialect planDialect,
        SqlWriter writer,
        SingleDocumentBatchCacheKey cacheKey
    )
    {
        if (cacheKey.IncludeVersionFences)
        {
            AppendDocumentVersions(writer, plan.KeysetTable, singleDocument: true);
        }

        // 1. Document metadata select
        planDialect.AppendSingleDocumentMetadataSelect(
            writer,
            HydrationSqlConventions.SingleDocumentIdParameterName,
            plan.Model.Root.Table
        );
        writer.AppendLine();

        // 2. Table hydration selects in dependency order
        for (
            var tablePlanIndex = 0;
            tablePlanIndex < plan.TablePlansInDependencyOrder.Length;
            tablePlanIndex++
        )
        {
            var tablePlan = plan.TablePlansInDependencyOrder[tablePlanIndex];
            writer.AppendLine(
                PlanSqlStatementText.AsTerminatedStatement(
                    RequireSingleDocumentSql(
                        planDialect,
                        $"table read plan at index '{tablePlanIndex}' for table '{tablePlan.TableModel.Table}'",
                        tablePlan.SelectBySingleDocumentSql
                    )
                )
            );
            writer.AppendLine();
        }

        // 3. Descriptor projection selects in deterministic plan order
        if (cacheKey.IncludeDescriptorProjection)
        {
            for (
                var descriptorPlanIndex = 0;
                descriptorPlanIndex < plan.DescriptorProjectionPlansInOrder.Length;
                descriptorPlanIndex++
            )
            {
                writer.AppendLine(
                    PlanSqlStatementText.AsTerminatedStatement(
                        RequireSingleDocumentSql(
                            planDialect,
                            $"descriptor projection plan at index '{descriptorPlanIndex}'",
                            plan.DescriptorProjectionPlansInOrder[
                                descriptorPlanIndex
                            ].SelectBySingleDocumentSql
                        )
                    )
                );
                writer.AppendLine();
            }
        }

        // 4. Document-reference auxiliary lookup (gated by plan property AND the caller-supplied
        //    execution option — write-path callers that discard the lookup result opt out).
        if (
            cacheKey.IncludeDocumentReferenceLookup
            && plan.DocumentReferenceLookup is { } documentReferenceLookup
        )
        {
            writer.AppendLine(
                PlanSqlStatementText.AsTerminatedStatement(
                    RequireSingleDocumentSql(
                        planDialect,
                        "document-reference lookup plan",
                        documentReferenceLookup.SelectBySingleDocumentSql
                    )
                )
            );
            writer.AppendLine();
        }

        if (cacheKey.IncludeVersionFences)
        {
            AppendDocumentVersions(writer, plan.KeysetTable, singleDocument: true);
        }

        return writer.ToString();
    }

    /// <summary>
    /// Appends a version fence: the selected documents' ids and content versions.
    /// </summary>
    /// <param name="leadingBlankLine">
    /// Whether the fence opens with a blank line. Only the PostgreSQL selected-page batch, where the
    /// fence is the batch's first statement, omits it; every other batch keeps its text unchanged.
    /// </param>
    private static void AppendDocumentVersions(
        SqlWriter writer,
        KeysetTableContract keysetTable,
        bool singleDocument,
        bool leadingBlankLine = true
    )
    {
        string id = writer.Dialect.QuoteIdentifier("DocumentId");
        string version = writer.Dialect.QuoteIdentifier("ContentVersion");

        if (leadingBlankLine)
        {
            writer.AppendLine();
        }

        DbTableName documentTable = new(new("dms"), "Document");
        writer.Append($"SELECT d.{id}, d.{version} ");

        if (!singleDocument)
        {
            PageJoinSql.AppendFrom(
                writer,
                keysetTable,
                "k",
                documentTable,
                "d",
                new DbColumnName("DocumentId")
            );
            PageJoinSql.AppendEnd(writer);
            writer.AppendLine();
            return;
        }

        writer
            .Append("FROM ")
            .AppendTable(documentTable)
            .Append($" d WHERE d.{id} = ")
            .AppendParameter(HydrationSqlConventions.SingleDocumentIdParameterName);
        writer.AppendLine(";").AppendLine();
    }

    private static string RequireSingleDocumentSql(
        IPlanSqlDialect planDialect,
        string planDescription,
        string? sql
    )
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new InvalidOperationException(
                $"{planDialect.DisplayName} single-document hydration requires "
                    + $"{planDescription} to provide SelectBySingleDocumentSql."
            );
        }

        return sql;
    }

    /// <summary>
    /// Adds parameters to a <see cref="DbCommand"/> based on the keyset specification.
    /// </summary>
    /// <remarks>
    /// Provider-specific keyset bindings are chosen by the parameter type the command creates, not by
    /// the command's own type, so a command that wraps a provider command binds exactly as the command
    /// it wraps. A single-document keyset binds one untyped scalar on every provider.
    /// </remarks>
    /// <param name="command">The database command to add parameters to.</param>
    /// <param name="keyset">The page keyset specification.</param>
    public static void AddParameters(DbCommand command, PageKeysetSpec keyset) =>
        AddParameters(command, keyset, () => ResolveKeysetBindingDialect(command));

    /// <summary>
    /// Adds parameters to a <see cref="DbCommand"/> for a batch built for <paramref name="dialect"/>.
    /// </summary>
    /// <remarks>
    /// The dialect the batch was built for selects the keyset bindings, so a command whose parameters wrap
    /// a provider's parameters binds like that provider's command. A SQL Server query keyset binds only its
    /// planned parameters; a PostgreSQL one also binds the typed keyset array its readers read.
    /// </remarks>
    /// <param name="command">The database command to add parameters to.</param>
    /// <param name="keyset">The page keyset specification.</param>
    /// <param name="dialect">The dialect the batch was built for.</param>
    public static void AddParameters(DbCommand command, PageKeysetSpec keyset, SqlDialect dialect) =>
        AddParameters(command, keyset, () => dialect);

    private static void AddParameters(
        DbCommand command,
        PageKeysetSpec keyset,
        Func<SqlDialect> resolveKeysetBindingDialect
    )
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(keyset);

        switch (keyset)
        {
            case PageKeysetSpec.Single single:
                AddScalarParameter(
                    command,
                    HydrationSqlConventions.SingleDocumentIdParameterName,
                    single.DocumentId
                );
                break;

            case PageKeysetSpec.SelectedPage selectedPage:
                AddSelectedPageParameters(command, selectedPage, resolveKeysetBindingDialect());
                break;

            case PageKeysetSpec.Query query:
                // The keyset readers read the carrier through a NULL array. Its binding is created first,
                // so a plan that binds the array's name is refused before the command changes.
                var pgsqlKeysetBinding =
                    resolveKeysetBindingDialect() is SqlDialect.Pgsql
                        ? CreatePgsqlKeysetBinding(query)
                        : null;

                AddQueryParameters(command, query);

                if (pgsqlKeysetBinding is not null)
                {
                    AddPgsqlKeysetParameter(command, pgsqlKeysetBinding);
                }

                break;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(keyset),
                    keyset,
                    "Unexpected PageKeysetSpec variant."
                );
        }
    }

    /// <summary>
    /// Whether the keyset table and its materialization carry the continuation-anchor column.
    /// </summary>
    /// <remarks>
    /// Only a <c>ContentVersion</c>-anchored query keyset does. A <c>DocumentId</c>-anchored page needs
    /// no second column — the ids it already returns are its anchor — and no other keyset variant
    /// performs page selection at all, so every one of them emits the batch text it always has. The
    /// table DDL, the insert column list, and the returning clause all read this one predicate, because
    /// three separate decisions could disagree and name a column the keyset table does not have.
    /// <para>
    /// Public for the same reason, across the assembly boundary: every reader of a batch built here has
    /// to decide whether to expect the anchor column, and a reader that answered that question its own
    /// way would be a fourth decision able to drift from the three above. Both readers ask here — the
    /// hydration reader through <c>HydrationExecutor</c>, and the read-acceleration reader in the
    /// repository that consumes <see cref="BuildCandidateMetadataBatch" />.
    /// </para>
    /// </remarks>
    public static bool CarriesSelectedAnchor(PageKeysetSpec spec) =>
        spec is PageKeysetSpec.Query { OrderingMode: PageOrderingMode.ContentVersion };

    /// <summary>
    /// Materializes the SQL Server page keyset. A query keyset also returns the keys it inserted as a result set,
    /// which is what carries the page's continuation boundary out of hydration; the other keysets are
    /// handed the ids to materialize, so they perform no page selection and have no boundary to report.
    /// </summary>
    private static void AppendKeysetMaterialization(
        SqlWriter writer,
        KeysetTableContract keyset,
        PageKeysetSpec spec,
        string? singleRowGuardPredicateSql = null
    )
    {
        var quotedDocIdCol = writer.Dialect.QuoteIdentifier(keyset.DocumentIdColumnName.Value);
        var carriesAnchor = CarriesSelectedAnchor(spec);

        switch (spec)
        {
            case PageKeysetSpec.Single when singleRowGuardPredicateSql is not null:
                // Same INSERT ... SELECT ... WHERE shape as the empty-keyset materialization, so an
                // absent captured id materializes no row instead of inserting NULL.
                writer
                    .Append("INSERT INTO ")
                    .AppendRelation(keyset.Table)
                    .Append(" (")
                    .Append(quotedDocIdCol)
                    .AppendLine(")")
                    .Append("SELECT ")
                    .AppendParameter(HydrationSqlConventions.SingleDocumentIdParameterName)
                    .Append(" WHERE ")
                    .Append(singleRowGuardPredicateSql)
                    .AppendLine(";");
                break;

            case PageKeysetSpec.Single:
                writer
                    .Append("INSERT INTO ")
                    .AppendRelation(keyset.Table)
                    .Append(" (")
                    .Append(quotedDocIdCol)
                    .Append(") VALUES (")
                    .AppendParameter(HydrationSqlConventions.SingleDocumentIdParameterName)
                    .AppendLine(");");
                break;

            // A selected-page keyset supplies its own ids, so hydration reads no selected-id result set
            // for it and GetResultSetCount counts none.
            case PageKeysetSpec.SelectedPage { DocumentIds.Count: 0 }:
                AppendEmptyKeysetMaterialization(writer, keyset, quotedDocIdCol, returnSelectedIds: false);
                break;

            case PageKeysetSpec.SelectedPage:
                AppendMssqlSelectedPageKeysetMaterialization(writer, keyset, quotedDocIdCol);
                break;

            case PageKeysetSpec.Query query when HasZeroPageSelectionSize(query):
                AppendEmptyKeysetMaterialization(
                    writer,
                    keyset,
                    quotedDocIdCol,
                    returnSelectedIds: true,
                    carriesAnchor
                );
                break;

            case PageKeysetSpec.Query query:
                AppendQueryKeysetMaterialization(writer, keyset, query, quotedDocIdCol, carriesAnchor);
                break;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(spec),
                    spec,
                    "Unexpected PageKeysetSpec variant."
                );
        }
    }

    /// <summary>
    /// Materializes the planned page keyset, returning the keys it inserted so the page's continuation
    /// boundary describes what selection chose.
    /// </summary>
    /// <remarks>
    /// Under a <c>ContentVersion</c> anchor the embedded page-selection SQL already projects both
    /// <c>DocumentId</c> and the anchor, so this only has to carry both through the insert and the
    /// returning clause. Hydration can read no column this embedded SQL does not project, which is why
    /// the anchor rides out with the ids rather than being looked up after selection.
    /// </remarks>
    private static void AppendQueryKeysetMaterialization(
        SqlWriter writer,
        KeysetTableContract keyset,
        PageKeysetSpec.Query query,
        string quotedDocIdCol,
        bool carriesAnchor
    )
    {
        var quotedAnchorCol = writer.Dialect.QuoteIdentifier(
            HydrationSqlConventions.SelectedAnchorColumnName
        );
        var insertColumns = carriesAnchor ? $"{quotedDocIdCol}, {quotedAnchorCol}" : quotedDocIdCol;

        writer
            .AppendLine("WITH page_ids AS (")
            .AppendLine(PlanSqlStatementText.AsEmbeddableBody(query.Plan.PageDocumentIdSql))
            .AppendLine(")")
            .Append("INSERT INTO ")
            .AppendRelation(keyset.Table)
            .Append(" (")
            .Append(insertColumns)
            .AppendLine(")");
        MssqlPlanDialect.AppendKeysetSelectedIdOutputClause(writer, keyset, carriesAnchor);
        writer.Append("SELECT ").Append(insertColumns).Append(" FROM page_ids");
        AppendPageStatementOption(writer, query);
        writer.AppendLine(";");
    }

    private static void AppendPageStatementOption(SqlWriter writer, PageKeysetSpec.Query query)
    {
        if (query.Plan.PageStatementOptionSql is { } option)
        {
            writer.AppendLine().Append(option);
        }
    }

    /// <summary>
    /// Materializes no keyset row. Returns the (empty) selected-id result set only when
    /// <paramref name="returnSelectedIds"/> is set, so a zero-size query page occupies the same
    /// result-set positions as any other query keyset in the hydration batch, while a keyset whose
    /// reader has no position for that result set does not gain one it would never consume.
    /// </summary>
    private static void AppendEmptyKeysetMaterialization(
        SqlWriter writer,
        KeysetTableContract keyset,
        string quotedDocIdCol,
        bool returnSelectedIds,
        bool carriesAnchor = false
    )
    {
        var quotedAnchorCol = writer.Dialect.QuoteIdentifier(
            HydrationSqlConventions.SelectedAnchorColumnName
        );

        writer
            .Append("INSERT INTO ")
            .AppendRelation(keyset.Table)
            .Append(" (")
            .Append(carriesAnchor ? $"{quotedDocIdCol}, {quotedAnchorCol}" : quotedDocIdCol)
            .AppendLine(")");
        if (returnSelectedIds)
        {
            MssqlPlanDialect.AppendKeysetSelectedIdOutputClause(writer, keyset, carriesAnchor);
        }

        writer.Append("SELECT CAST(NULL AS bigint) AS ").Append(quotedDocIdCol);

        if (carriesAnchor)
        {
            // Same column count as any other anchored page, so a zero-size page's empty result set has
            // the shape the reader expects rather than a narrower one it would read the wrong ordinal
            // from.
            writer.Append(", CAST(NULL AS bigint) AS ").Append(quotedAnchorCol);
        }

        writer.AppendLine(" WHERE 1 = 0;");
    }

    private static void AppendMssqlSelectedPageKeysetMaterialization(
        SqlWriter writer,
        KeysetTableContract keyset,
        string quotedDocIdCol
    )
    {
        writer
            .Append("INSERT INTO ")
            .AppendRelation(keyset.Table)
            .Append(" (")
            .Append(quotedDocIdCol)
            .Append(", ")
            .AppendQuoted(HydrationSqlConventions.SelectedPageOrdinalColumnName)
            .AppendLine(")")
            .AppendLine("SELECT")
            .Append("    selected_document_ids.")
            .Append(quotedDocIdCol)
            .AppendLine(",")
            .Append("    selected_document_ids.")
            .AppendQuoted(HydrationSqlConventions.SelectedPageOrdinalColumnName)
            .AppendLine()
            .Append("FROM OPENJSON(")
            .AppendParameter(HydrationSqlConventions.SelectedPageDocumentIdsJsonParameterName)
            .AppendLine(")")
            .AppendLine("WITH (")
            .Append("    ")
            .Append(quotedDocIdCol)
            .AppendLine(" bigint '$.DocumentId',")
            .Append("    ")
            .AppendQuoted(HydrationSqlConventions.SelectedPageOrdinalColumnName)
            .AppendLine(" int '$.Ordinal'")
            .AppendLine(") selected_document_ids;");
    }

    /// <summary>
    /// Whether the planned page selection can select nothing because its size is zero. Traditional
    /// paging carries that size as a limit and cursor paging as a page size; both mean the same thing
    /// here, so both skip candidate selection entirely rather than executing it for zero rows.
    /// </summary>
    private static bool HasZeroPageSelectionSize(PageKeysetSpec.Query query)
    {
        foreach (var parameter in query.Plan.PageParametersInOrder)
        {
            if (parameter.Role is not QuerySqlParameterRole.Limit and not QuerySqlParameterRole.PageSize)
            {
                continue;
            }

            return query.ParameterValues.TryGetValue(parameter.ParameterName, out var pageSelectionSize)
                && IsZeroPageSelectionSizeValue(pageSelectionSize);
        }

        return false;
    }

    internal static bool IsZeroPageSelectionSizeValue(object? value)
    {
        return value switch
        {
            byte typedValue => typedValue == 0,
            sbyte typedValue => typedValue == 0,
            short typedValue => typedValue == 0,
            ushort typedValue => typedValue == 0,
            int typedValue => typedValue == 0,
            uint typedValue => typedValue == 0,
            long typedValue => typedValue == 0,
            ulong typedValue => typedValue == 0,
            _ => false,
        };
    }

    private static void AddQueryParameters(DbCommand command, PageKeysetSpec.Query query)
    {
        PlannedQueryParameterBinder.AddDbParameters(
            command,
            query.Plan,
            query.ParameterValues,
            "Hydration query keyset",
            "Hydration query keyset parameter",
            "Unsupported query-parameter binding kind."
        );
    }

    private static void AddSelectedPageParameters(
        DbCommand command,
        PageKeysetSpec.SelectedPage selectedPage,
        SqlDialect dialect
    )
    {
        if (dialect is SqlDialect.Mssql)
        {
            if (selectedPage.DocumentIds.Count > 0)
            {
                AddMssqlSelectedPageJsonParameter(command, selectedPage.DocumentIds);
            }

            return;
        }

        // Bound even when empty: the readers read an empty array as an empty page.
        AddPgsqlKeysetParameter(command, selectedPage);
    }

    /// <summary>
    /// The dialect whose keyset bindings <paramref name="command"/> takes, decided by the parameter type
    /// it creates. A decorator, profiler or test double that wraps a provider command creates that
    /// provider's parameters, so it is bound like the wrapped command; a command that creates neither
    /// provider's parameters is rejected rather than bound as either. The probe parameter is not added.
    /// </summary>
    private static SqlDialect ResolveKeysetBindingDialect(DbCommand command) =>
        command.CreateParameter() switch
        {
            SqlParameter => SqlDialect.Mssql,
            NpgsqlParameter => SqlDialect.Pgsql,
            var parameter => throw new InvalidOperationException(
                "Hydration keyset binding requires a command that creates a SqlParameter or an "
                    + $"NpgsqlParameter; the command created {parameter?.GetType().Name ?? "no parameter"}."
            ),
        };

    /// <summary>
    /// Creates the PostgreSQL page keyset array binding for a keyset batch: the typed <c>bigint[]</c>
    /// parameter every PostgreSQL keyset reader reads. A query keyset binds it <c>NULL</c>, so the readers
    /// read the carrier its selecting statement set; a selected page binds its ids in caller order, an
    /// empty page as an empty array. A single-document keyset binds no array. A query plan that binds a
    /// parameter of the array's name, in any case, is refused with <see cref="InvalidOperationException"/>.
    /// </summary>
    /// <param name="keyset">The page keyset specification.</param>
    /// <returns>The parameter name, value, and the configuration that types it.</returns>
    public static PgsqlKeysetParameterBinding CreatePgsqlKeysetBinding(PageKeysetSpec keyset) =>
        PgsqlKeysetParameterBinder.Create(keyset);

    /// <summary>
    /// Adds the typed keyset array. It is created as an <see cref="NpgsqlParameter"/> rather than through
    /// <see cref="DbCommand.CreateParameter"/>: a decorator's command may create wrapper parameters, which
    /// cannot carry the provider type, while its collection forwards a native parameter to the provider's.
    /// </summary>
    private static void AddPgsqlKeysetParameter(DbCommand command, PageKeysetSpec keyset)
    {
        AddPgsqlKeysetParameter(command, CreatePgsqlKeysetBinding(keyset));
    }

    private static void AddPgsqlKeysetParameter(DbCommand command, PgsqlKeysetParameterBinding binding)
    {
        var parameter = new NpgsqlParameter { ParameterName = binding.ParameterName, Value = binding.Value };
        binding.ConfigureParameter(parameter);
        command.Parameters.Add(parameter);
    }

    private static void AddMssqlSelectedPageJsonParameter(DbCommand command, IReadOnlyList<long> documentIds)
    {
        var dbParameter = command.CreateParameter();
        dbParameter.ParameterName = $"@{HydrationSqlConventions.SelectedPageDocumentIdsJsonParameterName}";
        dbParameter.Value = HydrationSqlConventions.SerializeSelectedPageDocumentIds(documentIds);

        if (dbParameter is not SqlParameter sqlParameter)
        {
            throw new InvalidOperationException(
                "SQL Server selected-page hydration binding requires a SqlParameter instance."
            );
        }

        sqlParameter.SqlDbType = SqlDbType.NVarChar;
        sqlParameter.Size = -1;

        command.Parameters.Add(sqlParameter);
    }

    private static void AddScalarParameter(DbCommand command, string bareName, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = $"@{bareName}";
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }
}
