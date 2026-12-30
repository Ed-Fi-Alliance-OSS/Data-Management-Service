// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Core.External.Model;

namespace EdFi.DataManagementService.Backend.Plans;

/// <summary>
/// Compiles root-table page queries that return <c>DocumentId</c> keysets for GET-by-query reads.
/// </summary>
/// <remarks>
/// Predicates over unified alias columns are rewritten to canonical storage columns and,
/// when required, include an explicit non-null presence gate.
/// </remarks>
public sealed class PageDocumentIdSqlCompiler(SqlDialect dialect)
{
    private const int CursorBoundCount = 2;
    private const string DocumentIdColumnName = "DocumentId";
    private const string ContentVersionColumnName = "ContentVersion";
    private const string DocumentUuidColumnName = "DocumentUuid";
    private const string MissingPresenceColumnSortValue = "";
    private static readonly string _rootAlias = PlanNamingConventions.GetFixedAlias(PlanSqlAliasRole.Root);
    private static readonly string _documentAlias = PlanNamingConventions.GetFixedAlias(
        PlanSqlAliasRole.Document
    );
    private static readonly string _collectionFilterAlias = PlanNamingConventions.GetFixedAlias(
        PlanSqlAliasRole.CollectionFilter
    );
    private static readonly string _referencedFilterAlias = PlanNamingConventions.GetFixedAlias(
        PlanSqlAliasRole.ReferencedFilter
    );
    private static readonly DbTableName _documentTable = new(new DbSchemaName("dms"), "Document");
    private static readonly DbColumnName _ownershipTokenColumn = new("CreatedByOwnershipTokenId");

    private abstract record OrderedPageAuthorizationAndFilter(int RawConfiguredIndex, int StableTieBreaker)
    {
        public sealed record Namespace(NamespaceAuthorizationCheckSpec Check, int StableTieBreaker)
            : OrderedPageAuthorizationAndFilter(Check.RawConfiguredIndex, StableTieBreaker);

        public sealed record CustomView(
            PageDocumentIdAuthorizationCustomViewCheck Check,
            int StableTieBreaker
        ) : OrderedPageAuthorizationAndFilter(Check.RawConfiguredIndex, StableTieBreaker);
    }

    private readonly SqlDialect _dialect = dialect;
    private readonly ISqlDialect _sqlDialect = SqlDialectFactory.Create(dialect);
    private readonly IPlanSqlDialect _planSqlDialect = PlanSqlDialectFactory.Create(dialect);

    /// <summary>
    /// Compiles page keyset SQL and total-count SQL for the supplied query specification.
    /// </summary>
    /// <param name="spec">The root-table query specification.</param>
    /// <returns>The compiled SQL plan.</returns>
    public PageDocumentIdSqlPlan Compile(PageDocumentIdQuerySpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(spec.Predicates);
        ArgumentNullException.ThrowIfNull(spec.UnifiedAliasMappingsByColumn);

        if (spec.Predicates.Any(predicate => predicate is null))
        {
            throw CreateNullPredicateEntryException();
        }

        var mode = spec.Mode ?? new PageCandidateMode.Traditional();
        var modeParameters = PageCandidateModeParameters.For(mode);

        ValidateModeParameterNames(modeParameters);

        var rewrittenPredicates = RewriteAndSortPredicates(
            spec.Predicates,
            spec.UnifiedAliasMappingsByColumn
        );
        var collectionExistsPredicates = NormalizeCollectionExistsPredicates(spec.CollectionExistsPredicates);
        var authorization = NormalizeAuthorization(spec.Authorization);
        var authorizationClaimParameterization = authorization?.ClaimEducationOrganizationIdParameterization;
        var namespacePrefixParameterization = authorization?.NamespacePrefixParameterization;
        var ownershipTokenParameterization = authorization?.OwnershipTokenParameterization;

        // One dms.Document join serves both consumers: the ?id= predicate reads DocumentUuid from it and
        // the ownership filter reads CreatedByOwnershipTokenId from it. The join is on the primary key, so
        // it never adds rows.
        var requiresDocumentJoin =
            rewrittenPredicates.Any(static predicate => predicate.Target is QueryPredicateTarget.DocumentUuid)
            || ownershipTokenParameterization is not null;
        var filterParametersInOrder = BuildFilterParametersInOrder(
            rewrittenPredicates,
            collectionExistsPredicates,
            authorizationClaimParameterization,
            namespacePrefixParameterization,
            ownershipTokenParameterization
        );
        var filterParameterNamesInOrder = filterParametersInOrder
            .Select(static parameter => parameter.ParameterName)
            .ToArray();
        ValidateFilterParameterNamesDoNotCollideWithModeParameters(
            filterParameterNamesInOrder,
            modeParameters
        );
        ValidateFilterParameterNamesAreUnique(filterParameterNamesInOrder);

        var pageSql = BuildPageDocumentIdSql(
            spec,
            mode,
            rewrittenPredicates,
            collectionExistsPredicates,
            authorization,
            authorizationClaimParameterization,
            requiresDocumentJoin
        );
        var includeTotalCountSql = mode is PageCandidateMode.Traditional { IncludeTotalCountSql: true };
        var totalCountSql = includeTotalCountSql
            ? BuildTotalCountSql(
                spec.RootTable,
                rewrittenPredicates,
                collectionExistsPredicates,
                authorization,
                authorizationClaimParameterization,
                requiresDocumentJoin
            )
            : null;
        var pageParametersInOrder = BuildPageParametersInOrder(filterParametersInOrder, modeParameters);
        var totalCountParametersInOrder = includeTotalCountSql
            ? BuildTotalCountParametersInOrder(filterParametersInOrder)
            : null;

        return new PageDocumentIdSqlPlan(
            pageSql,
            totalCountSql,
            pageParametersInOrder,
            totalCountParametersInOrder
        )
        {
            PageStatementOptionSql =
                _dialect is SqlDialect.Mssql ? MssqlPagePlanning.PageOptionSql(mode) : null,
        };
    }

    /// <summary>
    /// Rewrites predicates into canonical storage-column form and sorts by deterministic key.
    /// </summary>
    private static IReadOnlyList<RewrittenPredicate> RewriteAndSortPredicates(
        IReadOnlyList<QueryValuePredicate> predicates,
        IReadOnlyDictionary<DbColumnName, ColumnStorage.UnifiedAlias> aliasMappingsByColumn
    )
    {
        var rewrittenPredicates = predicates
            .Select(predicate => RewritePredicate(predicate, aliasMappingsByColumn))
            .OrderBy(predicate => GetTargetSortKey(predicate.Target), StringComparer.Ordinal)
            .ThenBy(
                predicate => predicate.PresenceColumn?.Value ?? MissingPresenceColumnSortValue,
                StringComparer.Ordinal
            )
            .ThenBy(predicate => predicate.CanonicalColumn.Value, StringComparer.Ordinal)
            .ThenBy(predicate => GetOperatorSortKey(predicate.Operator), StringComparer.Ordinal)
            .ThenBy(predicate => predicate.ParameterName, StringComparer.Ordinal)
            .ToArray();

        var startIndex = 0;
        while (startIndex < rewrittenPredicates.Length)
        {
            var endExclusiveIndex = startIndex + 1;

            while (
                endExclusiveIndex < rewrittenPredicates.Length
                && HasDuplicateSemanticKey(
                    rewrittenPredicates[startIndex],
                    rewrittenPredicates[endExclusiveIndex]
                )
            )
            {
                endExclusiveIndex++;
            }

            if (endExclusiveIndex - startIndex > 1)
            {
                throw CreateDuplicateSemanticPredicateException(
                    rewrittenPredicates,
                    startIndex,
                    endExclusiveIndex
                );
            }

            startIndex = endExclusiveIndex;
        }

        return rewrittenPredicates;
    }

    /// <summary>
    /// Validates collection filters and puts them, and the value predicates inside each, in deterministic
    /// order. A null or empty input yields no filter, so a spec without one compiles exactly as before.
    /// </summary>
    private static IReadOnlyList<QueryCollectionExistsPredicate> NormalizeCollectionExistsPredicates(
        IReadOnlyList<QueryCollectionExistsPredicate>? collectionExistsPredicates
    )
    {
        if (collectionExistsPredicates is null || collectionExistsPredicates.Count == 0)
        {
            return [];
        }

        var specPropertyName = nameof(PageDocumentIdQuerySpec.CollectionExistsPredicates);

        if (collectionExistsPredicates.Any(static collectionFilter => collectionFilter is null))
        {
            throw BuildArgumentException(
                $"{specPropertyName} must not contain null entries.",
                specPropertyName
            );
        }

        var normalized = collectionExistsPredicates
            .Select(collectionFilter =>
                NormalizeCollectionExistsPredicate(collectionFilter, specPropertyName)
            )
            .OrderBy(
                static collectionFilter => collectionFilter.CollectionTable.Schema.Value,
                StringComparer.Ordinal
            )
            .ThenBy(static collectionFilter => collectionFilter.CollectionTable.Name, StringComparer.Ordinal)
            .ToArray();

        // One filter per collection table keeps every predicate on a table testing the same row. Two
        // filters on one table would let each match a different element, which is not what a filter means.
        var repeatedTable = normalized
            .GroupBy(static collectionFilter => collectionFilter.CollectionTable)
            .FirstOrDefault(static group => group.Count() > 1);

        if (repeatedTable is not null)
        {
            throw BuildArgumentException(
                $"{specPropertyName} must contain at most one filter per collection table; "
                    + $"'{repeatedTable.Key}' has {repeatedTable.Count()}.",
                specPropertyName
            );
        }

        return normalized;
    }

    private static QueryCollectionExistsPredicate NormalizeCollectionExistsPredicate(
        QueryCollectionExistsPredicate collectionFilter,
        string specPropertyName
    )
    {
        if (collectionFilter.Predicates is null || collectionFilter.Predicates.Count == 0)
        {
            throw BuildArgumentException(
                $"The {specPropertyName} filter on '{collectionFilter.CollectionTable}' must contain at least one value predicate.",
                specPropertyName
            );
        }

        if (collectionFilter.Predicates.Any(static predicate => predicate is null))
        {
            throw BuildArgumentException(
                $"The {specPropertyName} filter on '{collectionFilter.CollectionTable}' must not contain null predicates.",
                specPropertyName
            );
        }

        foreach (var predicate in collectionFilter.Predicates)
        {
            PlanSqlWriterExtensions.ValidateBareParameterName(
                predicate.ParameterName,
                nameof(QueryCollectionValuePredicate.ParameterName)
            );
        }

        var sortedPredicates = collectionFilter
            .Predicates.OrderBy(static predicate => predicate.Column.Value, StringComparer.Ordinal)
            .ThenBy(static predicate => GetOperatorSortKey(predicate.Operator), StringComparer.Ordinal)
            .ThenBy(static predicate => predicate.ParameterName, StringComparer.Ordinal)
            .ToArray();

        for (var index = 1; index < sortedPredicates.Length; index++)
        {
            var previous = sortedPredicates[index - 1];
            var current = sortedPredicates[index];

            if (previous.Column == current.Column && previous.Operator == current.Operator)
            {
                throw new InvalidOperationException(
                    $"Duplicate collection predicate on '{collectionFilter.CollectionTable}' for semantic key "
                        + $"(column='{current.Column.Value}', operator='{GetOperatorSortKey(current.Operator)}'). "
                        + $"Colliding parameter names: [{FormatCollisionValues([previous.ParameterName, current.ParameterName])}]."
                );
            }
        }

        return collectionFilter with
        {
            Predicates = sortedPredicates,
        };
    }

    /// <summary>
    /// Rewrites a single predicate to its canonical storage-column representation.
    /// </summary>
    private static RewrittenPredicate RewritePredicate(
        QueryValuePredicate predicate,
        IReadOnlyDictionary<DbColumnName, ColumnStorage.UnifiedAlias> aliasMappingsByColumn
    )
    {
        PlanSqlWriterExtensions.ValidateBareParameterName(
            predicate.ParameterName,
            nameof(predicate.ParameterName)
        );

        if (predicate.Target is QueryPredicateTarget.DocumentUuid)
        {
            return new RewrittenPredicate(
                predicate.Target,
                new DbColumnName(DocumentUuidColumnName),
                new DbColumnName(DocumentUuidColumnName),
                null,
                predicate.Operator,
                predicate.ParameterName,
                predicate.StringContract
            );
        }

        if (predicate.Target is not QueryPredicateTarget.RootColumn(var originalColumn))
        {
            throw new InvalidOperationException(
                $"Unsupported query predicate target '{predicate.Target.GetType().Name}'."
            );
        }

        if (!aliasMappingsByColumn.TryGetValue(originalColumn, out var mapping))
        {
            return new RewrittenPredicate(
                predicate.Target,
                originalColumn,
                originalColumn,
                null,
                predicate.Operator,
                predicate.ParameterName,
                predicate.StringContract,
                predicate.IndexedReference
            );
        }

        return new RewrittenPredicate(
            predicate.Target,
            originalColumn,
            mapping.CanonicalColumn,
            mapping.PresenceColumn,
            predicate.Operator,
            predicate.ParameterName,
            predicate.StringContract,
            predicate.IndexedReference
        );
    }

    /// <summary>
    /// Ensures every mode-owned parameter name is a valid bare name and that the names are mutually
    /// distinct (case-insensitive).
    /// </summary>
    private static void ValidateModeParameterNames(IReadOnlyList<PageCandidateModeParameter> modeParameters)
    {
        foreach (var modeParameter in modeParameters)
        {
            PlanSqlWriterExtensions.ValidateBareParameterName(modeParameter.Name, modeParameter.PropertyName);
        }

        for (var index = 0; index < modeParameters.Count; index++)
        {
            for (var otherIndex = index + 1; otherIndex < modeParameters.Count; otherIndex++)
            {
                if (
                    string.Equals(
                        modeParameters[index].Name,
                        modeParameters[otherIndex].Name,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                {
                    throw CreateModeParameterCollisionException(
                        modeParameters[index],
                        modeParameters[otherIndex]
                    );
                }
            }
        }
    }

    /// <summary>
    /// Ensures no filter-parameter name equals a mode-owned parameter name (case-insensitive).
    /// </summary>
    /// <remarks>
    /// Keying the mode names requires them to be mutually distinct, which
    /// <see cref="ValidateModeParameterNames" /> has already established by the time this runs.
    /// </remarks>
    private static void ValidateFilterParameterNamesDoNotCollideWithModeParameters(
        IReadOnlyList<string> filterParameterNames,
        IReadOnlyList<PageCandidateModeParameter> modeParameters
    )
    {
        var modeParametersByName = modeParameters.ToDictionary(
            static modeParameter => modeParameter.Name,
            StringComparer.OrdinalIgnoreCase
        );
        var collidingFilterParameterName = filterParameterNames.FirstOrDefault(
            modeParametersByName.ContainsKey
        );

        if (collidingFilterParameterName is not null)
        {
            throw CreateFilterModeParameterCollisionException(
                collidingFilterParameterName,
                modeParametersByName[collidingFilterParameterName],
                nameof(PageDocumentIdQuerySpec.Predicates)
            );
        }
    }

    /// <summary>
    /// Ensures filter-parameter names are unique (case-insensitive).
    /// </summary>
    private static void ValidateFilterParameterNamesAreUnique(IReadOnlyList<string> filterParameterNames)
    {
        var duplicateGroups = filterParameterNames
            .GroupBy(static parameterName => parameterName, StringComparer.OrdinalIgnoreCase)
            .Where(static group => group.Count() > 1)
            .Select(static group =>
                group.OrderBy(static parameterName => parameterName, StringComparer.Ordinal).ToArray()
            )
            .OrderBy(static group => group[0], StringComparer.OrdinalIgnoreCase)
            .ThenBy(static group => group[0], StringComparer.Ordinal)
            .ToArray();

        if (duplicateGroups.Length == 0)
        {
            return;
        }

        throw CreateDuplicateFilterParameterNamesException(
            duplicateGroups,
            nameof(PageDocumentIdQuerySpec.Predicates)
        );
    }

    /// <summary>
    /// Builds deterministic filter-parameter metadata in canonical plan order.
    /// Executors bind parameters by name, so this ordering does not need to match placeholder appearance per dialect.
    /// </summary>
    private static IReadOnlyList<QuerySqlParameter> BuildFilterParametersInOrder(
        IReadOnlyList<RewrittenPredicate> predicates,
        IReadOnlyList<QueryCollectionExistsPredicate> collectionExistsPredicates,
        AuthorizationClaimEducationOrganizationIdParameterization? authorizationClaimParameterization,
        NamespacePrefixParameterization? namespacePrefixParameterization,
        OwnershipTokenParameterization? ownershipTokenParameterization
    )
    {
        List<QuerySqlParameter> filterParametersInOrder =
        [
            .. predicates.Select(static predicate =>
                CreateFilterParameter(predicate.ParameterName, predicate.StringContract)
            ),
            .. collectionExistsPredicates.SelectMany(static collectionFilter =>
                collectionFilter.Predicates.Select(static predicate =>
                    CreateFilterParameter(predicate.ParameterName, predicate.StringContract)
                )
            ),
        ];

        if (namespacePrefixParameterization is not null)
        {
            // SQL Server binds each escaped prefix pattern as its own scalar. A pattern is claim data,
            // lengthened by escaping and the appended wildcard, so it has no bounded contract; it is
            // declared unbounded rather than sized by its value. PostgreSQL binds one array instead.
            filterParametersInOrder.AddRange(
                NamespacePrefixSqlHelper
                    .BuildFilterParametersInOrder(namespacePrefixParameterization)
                    .Select(static parameter =>
                        parameter.Binding.Kind is QuerySqlParameterBindingKind.Scalar
                            ? parameter with
                            {
                                Binding = QuerySqlParameterBinding.CreateString(maxLength: null),
                            }
                            : parameter
                    )
            );
        }

        if (ownershipTokenParameterization is not null)
        {
            // Empty for an empty token list: the emitted predicate is then a constant that references no
            // parameter, and the inventory must not declare a parameter the SQL never mentions.
            filterParametersInOrder.AddRange(
                OwnershipTokenSqlHelper.BuildFilterParametersInOrder(ownershipTokenParameterization)
            );
        }

        if (authorizationClaimParameterization is not null)
        {
            filterParametersInOrder.AddRange(
                AuthorizationClaimEducationOrganizationIdSqlHelper.BuildFilterParametersInOrder(
                    authorizationClaimParameterization
                )
            );
        }

        return filterParametersInOrder;
    }

    private static QuerySqlParameter CreateFilterParameter(
        string parameterName,
        QuerySqlStringContract? stringContract
    ) =>
        new(
            QuerySqlParameterRole.Filter,
            parameterName,
            stringContract is not null
                ? QuerySqlParameterBinding.CreateString(stringContract.MaxLength)
                : null
        );

    /// <summary>
    /// Builds deterministic page-query parameter metadata in canonical plan order.
    /// </summary>
    private static IReadOnlyList<QuerySqlParameter> BuildPageParametersInOrder(
        IReadOnlyList<QuerySqlParameter> filterParametersInOrder,
        IReadOnlyList<PageCandidateModeParameter> modeParameters
    )
    {
        var boundModeParameters = modeParameters
            .Where(static modeParameter => modeParameter.IsBound)
            .ToArray();
        var pageParametersInOrder = new List<QuerySqlParameter>(
            filterParametersInOrder.Count + boundModeParameters.Length
        );

        pageParametersInOrder.AddRange(filterParametersInOrder);
        pageParametersInOrder.AddRange(
            boundModeParameters.Select(static modeParameter => new QuerySqlParameter(
                modeParameter.Role,
                modeParameter.Name
            ))
        );

        return pageParametersInOrder;
    }

    /// <summary>
    /// Builds deterministic total-count query parameter metadata in canonical plan order (filters only).
    /// </summary>
    private static IReadOnlyList<QuerySqlParameter> BuildTotalCountParametersInOrder(
        IReadOnlyList<QuerySqlParameter> filterParametersInOrder
    )
    {
        return [.. filterParametersInOrder];
    }

    private PageDocumentIdAuthorizationSpec? NormalizeAuthorization(
        PageDocumentIdAuthorizationSpec? authorization
    )
    {
        if (authorization is null)
        {
            return null;
        }

        ArgumentNullException.ThrowIfNull(authorization.Strategies);

        if (authorization.Strategies.Any(static strategy => strategy is null))
        {
            throw new ArgumentException(
                $"{nameof(PageDocumentIdAuthorizationSpec.Strategies)} must not contain null entries.",
                nameof(authorization)
            );
        }

        var normalizedStrategies = authorization.Strategies.ToArray();

        foreach (var strategy in normalizedStrategies)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(strategy.StrategyName);
            ArgumentNullException.ThrowIfNull(strategy.Subjects);

            if (strategy.Subjects.Any(static subject => subject is null))
            {
                throw new ArgumentException(
                    $"{nameof(PageDocumentIdAuthorizationStrategy.Subjects)} must not contain null entries.",
                    nameof(authorization)
                );
            }

            if (strategy.Subjects.Count == 0)
            {
                throw new ArgumentException(
                    $"Authorization strategy '{strategy.StrategyName}' requires at least one authorization subject.",
                    nameof(authorization)
                );
            }

            foreach (var subject in strategy.Subjects)
            {
                ArgumentNullException.ThrowIfNull(subject.AuthObject);
                ArgumentNullException.ThrowIfNull(subject.Contributors);
            }
        }

        if (
            authorization.NamespaceChecks is not null
            && authorization.NamespaceChecks.Any(static check => check is null)
        )
        {
            throw new ArgumentException(
                $"{nameof(PageDocumentIdAuthorizationSpec.NamespaceChecks)} must not contain null entries.",
                nameof(authorization)
            );
        }

        var normalizedNamespaceChecks = (authorization.NamespaceChecks ?? []).ToArray();

        var hasCustomViewChecks =
            authorization.CustomViewChecks is not null && authorization.CustomViewChecks.Count > 0;
        var hasOwnershipFilter = authorization.OwnershipTokenParameterization is not null;

        if (
            normalizedStrategies.Length == 0
            && normalizedNamespaceChecks.Length == 0
            && !hasCustomViewChecks
            && !hasOwnershipFilter
        )
        {
            return null;
        }

        if (authorization.OwnershipTokenParameterization is { } ownershipTokenParameterization)
        {
            OwnershipTokenParameterizationValidator.ValidateOrThrow(
                ownershipTokenParameterization,
                _dialect,
                nameof(PageDocumentIdAuthorizationSpec.OwnershipTokenParameterization),
                "Page document-id SQL compilation"
            );
        }

        if (normalizedStrategies.Length > 0)
        {
            ArgumentNullException.ThrowIfNull(authorization.ClaimEducationOrganizationIdParameterization);
            ValidateAuthorizationClaimParameterization(
                authorization.ClaimEducationOrganizationIdParameterization
            );
        }

        if (normalizedNamespaceChecks.Length > 0)
        {
            ArgumentNullException.ThrowIfNull(authorization.NamespacePrefixParameterization);
            NamespacePrefixParameterizationValidator.ValidateOrThrow(
                authorization.NamespacePrefixParameterization,
                _dialect,
                nameof(PageDocumentIdAuthorizationSpec.NamespacePrefixParameterization),
                "Page document-id SQL compilation"
            );
        }

        if (
            authorization.CustomViewChecks is not null
            && authorization.CustomViewChecks.Any(static c => c is null)
        )
        {
            throw new ArgumentException(
                $"{nameof(PageDocumentIdAuthorizationSpec.CustomViewChecks)} must not contain null entries.",
                nameof(authorization)
            );
        }

        return authorization with
        {
            Strategies = normalizedStrategies,
            NamespaceChecks = normalizedNamespaceChecks,
            CustomViewChecks = authorization.CustomViewChecks is null
                ? null
                : authorization.CustomViewChecks.ToArray(),
        };
    }

    private void ValidateAuthorizationClaimParameterization(
        AuthorizationClaimEducationOrganizationIdParameterization authorizationClaimParameterization
    )
    {
        AuthorizationClaimEducationOrganizationIdParameterizationValidator.ValidateOrThrow(
            authorizationClaimParameterization,
            _dialect,
            nameof(PageDocumentIdAuthorizationSpec.ClaimEducationOrganizationIdParameterization),
            "Page document-id SQL compilation"
        );
    }

    /// <summary>
    /// Emits canonical SQL for page-<c>DocumentId</c> selection.
    /// </summary>
    private string BuildPageDocumentIdSql(
        PageDocumentIdQuerySpec spec,
        PageCandidateMode mode,
        IReadOnlyList<RewrittenPredicate> predicates,
        IReadOnlyList<QueryCollectionExistsPredicate> collectionExistsPredicates,
        PageDocumentIdAuthorizationSpec? authorization,
        AuthorizationClaimEducationOrganizationIdParameterization? authorizationClaimParameterization,
        bool requiresDocumentJoin
    )
    {
        var writer = new SqlWriter(_sqlDialect);
        var cursor = mode as PageCandidateMode.Cursor;

        writer.Append("SELECT ");

        if (cursor is not null)
        {
            _planSqlDialect.AppendCursorSelectRowLimitPrefix(writer, cursor.PageSizeParameterName);
        }

        AppendCandidateProjectionSql(writer, mode);

        writer
            .AppendLine()
            .Append("FROM ")
            .AppendRelation(new SqlRelationRef.PhysicalTable(spec.RootTable))
            .AppendLine($" {_rootAlias}");

        AppendDocumentJoin(writer, requiresDocumentJoin);
        AppendWhereClause(
            writer,
            spec.RootTable,
            predicates,
            collectionExistsPredicates,
            authorization,
            authorizationClaimParameterization,
            cursor,
            MssqlPagePlanning.ReadsAllCandidates(mode)
        );

        // The unpaged candidate relation is deliberately unordered. Its consumer wraps it in a common
        // table expression and applies its own row numbering, and SQL Server rejects ORDER BY in a CTE
        // that has no TOP or OFFSET.
        if (mode is PageCandidateMode.UnpagedCandidates)
        {
            writer.AppendLine(";");

            return writer.ToString();
        }

        writer
            .Append($"ORDER BY {_rootAlias}.")
            .AppendQuoted(ResolveOrderingColumnName(mode))
            .AppendLine(" ASC");

        switch (mode)
        {
            case PageCandidateMode.Cursor cursorMode:
                _planSqlDialect.AppendCursorPagingClause(writer, cursorMode.PageSizeParameterName);
                break;

            case PageCandidateMode.Traditional traditionalMode:
                _planSqlDialect.AppendPagingClause(
                    writer,
                    traditionalMode.OffsetParameterName,
                    traditionalMode.LimitParameterName
                );
                break;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(mode),
                    mode.GetType().Name,
                    "Unsupported page candidate mode."
                );
        }

        writer.AppendLine(";");

        return writer.ToString();
    }

    /// <summary>
    /// Emits the candidate projection list, which is asymmetric by design.
    /// </summary>
    /// <remarks>
    /// A <c>DocumentId</c>-anchored mode projects <c>DocumentId</c> alone, exactly as before, so its
    /// emitted SQL is unchanged.
    /// <para>
    /// Under a <c>ContentVersion</c> anchor the two shapes differ, and the difference is load-bearing.
    /// The unpaged candidate relation projects the anchor alone: its consumer ranks and cuts boundaries
    /// on that column and hands the value back, so the anchor is the whole result. A page cannot do
    /// that. <c>DocumentId</c> feeds the keyset insert and every downstream hydration join, while
    /// <c>ContentVersion</c> is the continuation anchor, and hydration can only read columns this
    /// embedded SQL projects — so a page projects both. Projecting <c>DocumentId</c> alone would
    /// compile and then force a second lookup after selection to recover the anchor, which is the
    /// concurrent-delete stall cursor paging was designed against: a page whose rows are all deleted
    /// between selection and hydration must still report where it ended.
    /// </para>
    /// </remarks>
    private static void AppendCandidateProjectionSql(SqlWriter writer, PageCandidateMode mode)
    {
        if (ResolveOrderingMode(mode) is PageOrderingMode.DocumentId)
        {
            writer.Append($"{_rootAlias}.").AppendQuoted(DocumentIdColumnName);

            return;
        }

        if (mode is PageCandidateMode.UnpagedCandidates)
        {
            writer.Append($"{_rootAlias}.").AppendQuoted(ContentVersionColumnName);

            return;
        }

        writer
            .Append($"{_rootAlias}.")
            .AppendQuoted(DocumentIdColumnName)
            .Append($", {_rootAlias}.")
            .AppendQuoted(ContentVersionColumnName);
    }

    /// <summary>
    /// Resolves the anchor column of the supplied mode: the column page selection is ordered by, the
    /// column a cursor's bounds are compared against, and the column whose maximum anchors the
    /// continuation token issued for the page.
    /// </summary>
    /// <remarks>
    /// Every mode resolves through here, so ordering, bounds, and projection cannot name different
    /// columns for one plan. Core resolves which anchor a request gets; this only maps that choice to a
    /// column name.
    /// <para>
    /// <see cref="PartitionWindowSqlCompiler" /> resolves through here too, rather than repeating the
    /// mapping. It ranks and cuts boundaries over the single column an unpaged candidate relation
    /// projects, so a second mapping that drifted from this one would name a column that relation does
    /// not have.
    /// </para>
    /// </remarks>
    internal static string ResolveOrderingColumnName(PageCandidateMode mode) =>
        ResolveOrderingMode(mode) switch
        {
            PageOrderingMode.DocumentId => DocumentIdColumnName,
            PageOrderingMode.ContentVersion => ContentVersionColumnName,
            _ => throw new ArgumentOutOfRangeException(
                nameof(mode),
                ResolveOrderingMode(mode),
                "Unsupported page ordering mode."
            ),
        };

    /// <summary>
    /// Reads the anchor off whichever mode this is. Every candidate mode carries one.
    /// </summary>
    /// <remarks>
    /// Public because candidate planning asks the same question before this compiler ever runs, when it
    /// stamps the anchor onto the plan a partition-boundary statement is later compiled against. Asking
    /// here rather than keeping a copy beside the mode is what keeps the anchor a plan is stamped with
    /// and the anchor its SQL is compiled from the same value.
    /// </remarks>
    public static PageOrderingMode ResolveOrderingMode(PageCandidateMode mode) =>
        mode switch
        {
            PageCandidateMode.Traditional traditional => traditional.OrderingMode,
            PageCandidateMode.Cursor cursor => cursor.OrderingMode,
            PageCandidateMode.UnpagedCandidates unpaged => unpaged.OrderingMode,
            _ => throw new ArgumentOutOfRangeException(
                nameof(mode),
                mode.GetType().Name,
                "Unsupported page candidate mode."
            ),
        };

    /// <summary>
    /// Emits canonical SQL for total-row count selection.
    /// </summary>
    private string BuildTotalCountSql(
        DbTableName rootTable,
        IReadOnlyList<RewrittenPredicate> predicates,
        IReadOnlyList<QueryCollectionExistsPredicate> collectionExistsPredicates,
        PageDocumentIdAuthorizationSpec? authorization,
        AuthorizationClaimEducationOrganizationIdParameterization? authorizationClaimParameterization,
        bool requiresDocumentJoin
    )
    {
        var writer = new SqlWriter(_sqlDialect);

        writer
            .AppendLine("SELECT COUNT(1)")
            .Append("FROM ")
            .AppendRelation(new SqlRelationRef.PhysicalTable(rootTable))
            .AppendLine($" {_rootAlias}");

        AppendDocumentJoin(writer, requiresDocumentJoin);
        AppendWhereClause(
            writer,
            rootTable,
            predicates,
            collectionExistsPredicates,
            authorization,
            authorizationClaimParameterization,
            cursor: null,
            readsAllCandidates: true
        );
        writer.AppendLine(";");

        return writer.ToString();
    }

    /// <summary>
    /// Emits the optional <c>dms.Document</c> join required for <c>?id=</c> filtering and for the
    /// <c>OwnershipBased</c> page filter. Both read the joined row under the same alias, so a query that needs
    /// both still joins once, on the primary key.
    /// </summary>
    private static void AppendDocumentJoin(SqlWriter writer, bool requiresDocumentJoin)
    {
        if (!requiresDocumentJoin)
        {
            return;
        }

        writer
            .Append("INNER JOIN ")
            .AppendRelation(new SqlRelationRef.PhysicalTable(_documentTable))
            .Append($" {_documentAlias} ON {_documentAlias}.")
            .AppendQuoted(DocumentIdColumnName)
            .Append($" = {_rootAlias}.")
            .AppendQuoted(DocumentIdColumnName)
            .AppendLine();
    }

    /// <summary>
    /// Emits a deterministic multi-line <c>WHERE</c> clause.
    /// </summary>
    private void AppendWhereClause(
        SqlWriter writer,
        DbTableName rootTable,
        IReadOnlyList<RewrittenPredicate> predicates,
        IReadOnlyList<QueryCollectionExistsPredicate> collectionExistsPredicates,
        PageDocumentIdAuthorizationSpec? authorization,
        AuthorizationClaimEducationOrganizationIdParameterization? authorizationClaimParameterization,
        PageCandidateMode.Cursor? cursor,
        bool readsAllCandidates
    )
    {
        var orderedAndFilters = BuildOrderedAuthorizationAndFilters(authorization);
        var ownershipTokenParameterization = authorization?.OwnershipTokenParameterization;
        var ownershipFilterCount = ownershipTokenParameterization is null ? 0 : 1;
        var hasRelationshipGroup = (authorization?.Strategies.Count ?? 0) > 0;
        var relationshipGroupCount = hasRelationshipGroup ? 1 : 0;

        // Emission order is the AND-strategy execution order from auth.md: value predicates, then the
        // namespace and custom-view filters in CMS-configured order, then the ownership filter, which
        // executes last among the AND strategies whatever position CMS gave it, then the relationship OR
        // group. Collection filters are value filters, so they follow the value predicates directly.
        //
        // Cursor bounds are emitted last, alongside rather than instead of every authorization
        // predicate. Appending them keeps the filter and authorization fragments byte-identical to the
        // other candidate modes, which is what makes the shared-candidate guarantee checkable. The one
        // deliberate exception is a person subject anchored on the ordering column, whose auth-view
        // subquery repeats the bounds so the auth-view scan is range-bounded as well (see
        // AppendPersonAuthViewMembershipSubquerySql); the candidate set is unchanged.
        var cursorBoundCount = cursor is null ? 0 : CursorBoundCount;
        var valueFilterCount = predicates.Count + collectionExistsPredicates.Count;
        var predicateCount =
            valueFilterCount
            + orderedAndFilters.Count
            + ownershipFilterCount
            + relationshipGroupCount
            + cursorBoundCount;

        writer.AppendWhereClause(predicateCount, (predicateWriter, index) =>
        {
            if (index < predicates.Count)
            {
                AppendPredicateSql(predicateWriter, predicates[index]);
                return;
            }

            if (index < valueFilterCount)
            {
                AppendCollectionExistsSql(
                    predicateWriter,
                    collectionExistsPredicates[index - predicates.Count]
                );
                return;
            }

            var authorizationFilterIndex = index - valueFilterCount;

            if (authorizationFilterIndex < orderedAndFilters.Count)
            {
                AppendOrderedAuthorizationAndFilterSql(
                    predicateWriter,
                    rootTable,
                    authorization!,
                    orderedAndFilters[authorizationFilterIndex]
                );
                return;
            }

            var afterAuthorizationFilterIndex = authorizationFilterIndex - orderedAndFilters.Count;

            if (ownershipTokenParameterization is not null && afterAuthorizationFilterIndex == 0)
            {
                AppendOwnershipFilterSql(predicateWriter, ownershipTokenParameterization);
                return;
            }

            var afterOwnershipFilterIndex = afterAuthorizationFilterIndex - ownershipFilterCount;

            if (hasRelationshipGroup && afterOwnershipFilterIndex == 0)
            {
                AppendAuthorizationSql(
                    predicateWriter,
                    rootTable,
                    authorization!,
                    authorizationClaimParameterization
                        ?? throw new InvalidOperationException(
                            "Authorization SQL emission requires a claim EdOrg parameterization when authorization strategies are present."
                        ),
                    cursor,
                    readsAllCandidates
                );
                return;
            }

            AppendCursorBoundSql(
                predicateWriter,
                cursor
                    ?? throw new InvalidOperationException(
                        "Cursor bound SQL emission requires a cursor candidate mode."
                    ),
                afterOwnershipFilterIndex - relationshipGroupCount
            );
        });
    }

    /// <summary>
    /// Emits the <c>OwnershipBased</c> page filter against the joined <c>dms.Document</c> row: a null guard,
    /// then the dialect-specific membership predicate over the caller's ownership tokens. A stored null and a
    /// non-matching stored token are both excluded from the page rather than denied. The null guard is
    /// redundant with the membership test, which a null can never satisfy, and is kept so the predicate reads
    /// like the namespace filter and states the exclusion explicitly.
    /// </summary>
    /// <remarks>
    /// No outer parentheses are added here; <c>AppendWhereClause</c> brackets every predicate it emits.
    /// The shared helper renders an empty token list as a constant false with no parameter, so a spec that
    /// reaches this emitter with no tokens still fails closed.
    /// </remarks>
    private static void AppendOwnershipFilterSql(
        SqlWriter writer,
        OwnershipTokenParameterization ownershipTokenParameterization
    )
    {
        OwnershipTokenSqlHelper.AppendIsNotNull(writer, _documentAlias, _ownershipTokenColumn);
        writer.Append(" AND ");
        OwnershipTokenSqlHelper.AppendMembershipPredicate(
            writer,
            _documentAlias,
            _ownershipTokenColumn,
            ownershipTokenParameterization
        );
    }

    /// <summary>
    /// Emits one inclusive cursor bound predicate against the mode's anchor column.
    /// </summary>
    /// <remarks>
    /// The operators stay inclusive under either anchor. <c>ContentVersion &gt; @anchor</c> and
    /// <c>ContentVersion &gt;= @anchor + 1</c> are the same predicate over an integer sequence, so
    /// reusing the inclusive form keeps one bound shape, one token shape, and one partition-range
    /// assembler rather than a second set that would have to be kept in step with the first.
    /// </remarks>
    private void AppendCursorBoundSql(SqlWriter writer, PageCandidateMode.Cursor cursor, int boundIndex)
    {
        var (operatorToken, parameterName) = boundIndex switch
        {
            0 => (">=", cursor.InclusiveMinimumParameterName),
            1 => ("<=", cursor.InclusiveMaximumParameterName),
            _ => throw new ArgumentOutOfRangeException(
                nameof(boundIndex),
                boundIndex,
                "Unsupported cursor bound index."
            ),
        };

        _planSqlDialect.AppendComparisonSql(
            writer,
            _rootAlias,
            new DbColumnName(ResolveOrderingColumnName(cursor)),
            operatorToken,
            parameterName
        );
    }

    private static IReadOnlyList<OrderedPageAuthorizationAndFilter> BuildOrderedAuthorizationAndFilters(
        PageDocumentIdAuthorizationSpec? authorization
    )
    {
        if (authorization is null)
        {
            return [];
        }

        var filters = new List<OrderedPageAuthorizationAndFilter>();
        var stableTieBreaker = 0;

        foreach (var namespaceCheck in authorization.NamespaceChecks ?? [])
        {
            filters.Add(new OrderedPageAuthorizationAndFilter.Namespace(namespaceCheck, stableTieBreaker++));
        }

        foreach (var customViewCheck in authorization.CustomViewChecks ?? [])
        {
            filters.Add(
                new OrderedPageAuthorizationAndFilter.CustomView(customViewCheck, stableTieBreaker++)
            );
        }

        return filters
            .OrderBy(static filter => filter.RawConfiguredIndex)
            .ThenBy(static filter => filter.StableTieBreaker)
            .ToArray();
    }

    private static void AppendOrderedAuthorizationAndFilterSql(
        SqlWriter writer,
        DbTableName rootTable,
        PageDocumentIdAuthorizationSpec authorization,
        OrderedPageAuthorizationAndFilter filter
    )
    {
        switch (filter)
        {
            case OrderedPageAuthorizationAndFilter.Namespace namespaceFilter:
                AppendNamespaceCheckSql(
                    writer,
                    rootTable,
                    namespaceFilter.Check,
                    authorization.NamespacePrefixParameterization
                        ?? throw new InvalidOperationException(
                            "Namespace authorization SQL emission requires a namespace prefix parameterization when namespace checks are present."
                        )
                );
                return;
            case OrderedPageAuthorizationAndFilter.CustomView customViewFilter:
                AppendCustomViewCheckSql(writer, rootTable, customViewFilter.Check);
                return;
            default:
                throw new ArgumentOutOfRangeException(
                    nameof(filter),
                    filter.GetType().Name,
                    "Unsupported page authorization AND filter."
                );
        }
    }

    private static void AppendNamespaceCheckSql(
        SqlWriter writer,
        DbTableName rootTable,
        NamespaceAuthorizationCheckSpec check,
        NamespacePrefixParameterization namespacePrefixParameterization
    )
    {
        var tableAlias = ResolveNamespaceCheckAlias(check.RootTable, rootTable);

        NamespacePrefixSqlHelper.AppendRootTableNamespacePredicate(
            writer,
            tableAlias,
            check.NamespaceColumn,
            namespacePrefixParameterization
        );
    }

    private static void AppendCustomViewCheckSql(
        SqlWriter writer,
        DbTableName rootTable,
        PageDocumentIdAuthorizationCustomViewCheck check
    )
    {
        if (!check.RootTable.Equals(rootTable))
        {
            throw new InvalidOperationException(
                $"Custom view authorization check root table '{check.RootTable}' does not match query root table '{rootTable}'."
            );
        }

        if (check.PathToBasisResource.Count == 0)
        {
            throw new InvalidOperationException(
                "Custom view authorization check must include a path to the basis resource."
            );
        }

        var pathSteps = check.PathToBasisResource;
        var terminalStep = pathSteps[^1];

        // A one-step path always sources from the root table: SecurableElementColumnPathResolver only emits a
        // single step when the basis is the subject itself or is referenced by a root-owned FK, and a
        // child-table edge is prefixed with a root-to-child step (making the path two steps). The FK already
        // holds the basis resource's DocumentId, so the column can be filtered against the auth view
        // directly. Descriptor bases use a separate hop through DescriptorId to the owning DocumentId.
        if (pathSteps.Count == 1)
        {
            if (!terminalStep.SourceTable.Equals(rootTable))
            {
                throw new InvalidOperationException(
                    $"Custom view authorization direct path table '{terminalStep.SourceTable}' does not match query root table '{rootTable}'."
                );
            }

            AppendColumnInCustomViewSql(writer, _rootAlias, terminalStep.SourceColumnName, check);
            return;
        }

        // Multi-step paths emit an uncorrelated subquery that re-scans the root table
        // (r.DocumentId IN (SELECT t0.DocumentId FROM <root> t0 JOIN ...)) rather than correlating the
        // joins to the outer row. Deferred, not overlooked: a correlated EXISTS rewrite would change the
        // hot-path page SQL for every transitive custom view, so it needs a realistic-row-count
        // measurement first — at small row counts the planner often flattens this to the same plan.
        var aliasAllocator = PlanNamingConventions.CreateTableAliasAllocator();
        var rootSubqueryAlias = aliasAllocator.AllocateNext();
        var pathJoinAliases = Enumerable
            .Range(0, pathSteps.Count - 1)
            .Select(_ => aliasAllocator.AllocateNext())
            .ToArray();

        writer.Append($"{_rootAlias}.");
        writer.AppendQuoted(check.RootDocumentIdColumn.Value);
        writer.Append(" IN (SELECT ");
        writer.Append($"{rootSubqueryAlias}.");
        writer.AppendQuoted(check.RootDocumentIdColumn.Value);
        writer.Append(" FROM ");
        writer.AppendRelation(new SqlRelationRef.PhysicalTable(rootTable));
        writer.Append($" {rootSubqueryAlias}");

        var currentSourceAlias = rootSubqueryAlias;

        for (var stepIndex = 0; stepIndex < pathSteps.Count - 1; stepIndex++)
        {
            var step = pathSteps[stepIndex];
            var targetTable = step.TargetTable
                ?? throw new InvalidOperationException(
                    "Custom view authorization transitive path steps must include a target table for intermediate joins."
                );
            var targetColumn = step.TargetColumnName
                ?? throw new InvalidOperationException(
                    "Custom view authorization transitive path steps must include a target column for intermediate joins."
                );
            var joinAlias = pathJoinAliases[stepIndex];

            writer.Append(" JOIN ");
            writer.AppendRelation(new SqlRelationRef.PhysicalTable(targetTable));
            writer.Append($" {joinAlias} ON {joinAlias}.");
            writer.AppendQuoted(targetColumn.Value);
            writer.Append($" = {currentSourceAlias}.");
            writer.AppendQuoted(step.SourceColumnName.Value);

            currentSourceAlias = joinAlias;
        }

        writer.Append($" WHERE {currentSourceAlias}.");
        writer.AppendQuoted(terminalStep.SourceColumnName.Value);
        AppendCustomViewMembershipSubquerySql(writer, check, aliasAllocator.AllocateNext());
        writer.Append(")");
    }

    private static void AppendColumnInCustomViewSql(
        SqlWriter writer,
        string tableAlias,
        DbColumnName sourceColumn,
        PageDocumentIdAuthorizationCustomViewCheck check
    )
    {
        writer.Append($"{tableAlias}.");
        writer.AppendQuoted(sourceColumn.Value);
        AppendCustomViewMembershipSubquerySql(
            writer,
            check,
            PlanNamingConventions.CreateTableAliasAllocator().AllocateNext()
        );
    }

    private static void AppendCustomViewMembershipSubquerySql(
        SqlWriter writer,
        PageDocumentIdAuthorizationCustomViewCheck check,
        string authAlias
    )
    {
        writer.Append(" IN (SELECT ");
        writer.Append($"{authAlias}.");
        writer.AppendQuoted(check.AuthViewDocumentIdColumn.Value);
        writer.Append(" FROM ");
        writer.AppendRelation(new SqlRelationRef.PhysicalTable(check.AuthView));
        writer.Append($" {authAlias})");
    }

    /// <summary>
    /// Resolves the SQL alias qualifying a namespace check column. Every supported query — resource and
    /// descriptor alike — roots its namespace check on the query root table: descriptor page subqueries
    /// root on <c>dms.Descriptor</c>, which is where <c>Namespace</c> lives, so no second alias applies.
    /// A mismatch therefore means the planner emitted a check against a table this query does not root on,
    /// which is a planning defect. Throwing keeps that loud instead of silently qualifying the column with
    /// the root alias and emitting a filter against the wrong table.
    /// </summary>
    private static string ResolveNamespaceCheckAlias(DbTableName checkRootTable, DbTableName queryRootTable)
    {
        if (checkRootTable.Equals(queryRootTable))
        {
            return _rootAlias;
        }

        throw new InvalidOperationException(
            $"Namespace authorization check spec table '{checkRootTable}' does not match query root table '{queryRootTable}'. "
                + "Namespace authorization SQL emission supports only concrete root-table columns."
        );
    }

    private static void AppendAuthorizationSql(
        SqlWriter writer,
        DbTableName rootTable,
        PageDocumentIdAuthorizationSpec authorization,
        AuthorizationClaimEducationOrganizationIdParameterization authorizationClaimParameterization,
        PageCandidateMode.Cursor? cursor,
        bool readsAllCandidates
    )
    {
        var aliasAllocator = PlanNamingConventions.CreateTableAliasAllocator();

        for (var strategyIndex = 0; strategyIndex < authorization.Strategies.Count; strategyIndex++)
        {
            if (strategyIndex > 0)
            {
                writer.Append(" OR ");
            }

            writer.Append("(");
            AppendAuthorizationStrategySql(
                writer,
                rootTable,
                authorization.Strategies[strategyIndex],
                authorizationClaimParameterization,
                aliasAllocator,
                cursor,
                readsAllCandidates
            );
            writer.Append(")");
        }
    }

    private static void AppendAuthorizationStrategySql(
        SqlWriter writer,
        DbTableName rootTable,
        PageDocumentIdAuthorizationStrategy strategy,
        AuthorizationClaimEducationOrganizationIdParameterization authorizationClaimParameterization,
        PlanSqlTableAliasAllocator aliasAllocator,
        PageCandidateMode.Cursor? cursor,
        bool readsAllCandidates
    )
    {
        for (var subjectIndex = 0; subjectIndex < strategy.Subjects.Count; subjectIndex++)
        {
            if (subjectIndex > 0)
            {
                writer.Append(" AND ");
            }

            AppendAuthorizationSubjectSql(
                writer,
                rootTable,
                strategy.Subjects[subjectIndex],
                authorizationClaimParameterization,
                aliasAllocator,
                cursor,
                readsAllCandidates
            );
        }
    }

    private static void AppendAuthorizationSubjectSql(
        SqlWriter writer,
        DbTableName rootTable,
        PageDocumentIdAuthorizationSubject subject,
        AuthorizationClaimEducationOrganizationIdParameterization authorizationClaimParameterization,
        PlanSqlTableAliasAllocator aliasAllocator,
        PageCandidateMode.Cursor? cursor,
        bool readsAllCandidates
    )
    {
        switch (subject)
        {
            case PageDocumentIdAuthorizationEdOrgSubject edOrgSubject:
                AppendAuthorizationEdOrgSubjectSql(
                    writer,
                    rootTable,
                    edOrgSubject,
                    authorizationClaimParameterization,
                    aliasAllocator.AllocateNext(),
                    readsAllCandidates
                );
                return;
            case PageDocumentIdAuthorizationPersonSubject personSubject:
                AppendAuthorizationPersonSubjectSql(
                    writer,
                    rootTable,
                    personSubject,
                    authorizationClaimParameterization,
                    aliasAllocator,
                    cursor
                );
                return;
            default:
                throw new ArgumentOutOfRangeException(
                    nameof(subject),
                    subject.GetType().Name,
                    "Unsupported page document-id authorization subject."
                );
        }
    }

    private static void AppendAuthorizationPersonSubjectSql(
        SqlWriter writer,
        DbTableName rootTable,
        PageDocumentIdAuthorizationPersonSubject subject,
        AuthorizationClaimEducationOrganizationIdParameterization authorizationClaimParameterization,
        PlanSqlTableAliasAllocator aliasAllocator,
        PageCandidateMode.Cursor? cursor
    )
    {
        var personMetadata = subject.PersonMetadata;

        // Load-bearing for anchor correctness, not merely a diagnostic: the emitters below qualify the
        // anchor column with the root alias, so a stored anchor describing a different table would emit a
        // predicate against a column that does not exist on the root row.
        RelationshipAuthorizationPeoplePathValidation.ValidateStoredAnchorRootTable(
            rootTable,
            personMetadata,
            "query root table"
        );

        switch (personMetadata.Path.Kind)
        {
            case RelationshipAuthorizationPersonSubjectPathKind.SelfRootDocumentId:
                // Load-bearing for the same reason as the Direct and Transitive checks below: the Self arm
                // anchors on the stored anchor's column, so a subject bound to any other column would emit a
                // predicate that authorizes on something other than the person the planner selected.
                RelationshipAuthorizationPeoplePathValidation.ValidateSelfRootDocumentIdPath(
                    subject.Table,
                    subject.Column,
                    personMetadata
                );
                AppendRootDocumentIdInPersonAuthViewSql(
                    writer,
                    personMetadata.StoredAnchor.RootDocumentIdColumn,
                    subject.AuthObject,
                    authorizationClaimParameterization,
                    aliasAllocator.AllocateNext(),
                    cursor
                );
                return;
            case RelationshipAuthorizationPersonSubjectPathKind.DirectRootColumn:
                AppendRootDocumentIdInPersonAuthViewSql(
                    writer,
                    // Its step.SourceTable check is likewise load-bearing here: it is what guarantees the
                    // returned column lives on the root row and can be anchored on the root alias.
                    RelationshipAuthorizationPeoplePathValidation.GetDirectRootPersonDocumentIdColumn(
                        rootTable,
                        subject.Table,
                        subject.Column,
                        personMetadata,
                        "query root table"
                    ),
                    subject.AuthObject,
                    authorizationClaimParameterization,
                    aliasAllocator.AllocateNext(),
                    cursor
                );
                return;
            case RelationshipAuthorizationPersonSubjectPathKind.TransitiveJoinPath:
                AppendRootDocumentIdInTransitivePersonAuthViewSql(
                    writer,
                    rootTable,
                    subject,
                    authorizationClaimParameterization,
                    aliasAllocator
                );
                return;
            default:
                throw new ArgumentOutOfRangeException(
                    nameof(subject),
                    personMetadata.Path.Kind,
                    "Unsupported People relationship authorization subject path kind."
                );
        }
    }

    private static void AppendRootDocumentIdInTransitivePersonAuthViewSql(
        SqlWriter writer,
        DbTableName rootTable,
        PageDocumentIdAuthorizationPersonSubject subject,
        AuthorizationClaimEducationOrganizationIdParameterization authorizationClaimParameterization,
        PlanSqlTableAliasAllocator aliasAllocator
    )
    {
        var personMetadata = subject.PersonMetadata;
        var pathSteps = personMetadata.Path.Steps;

        // Load-bearing for anchor correctness, not merely a diagnostic: this is what guarantees
        // pathSteps[0].SourceTable is the query root, so the first step's source column is a column the root
        // row itself carries and can be qualified with the root alias.
        RelationshipAuthorizationPeoplePathValidation.ValidateTransitivePersonPath(
            rootTable,
            subject.Table,
            subject.Column,
            pathSteps
        );

        // The anchored shape needs a first hop to open the subquery on plus a separate terminal step carrying
        // the person column. RelationshipAuthorizationPersonSubjectPath enforces that at construction, so a
        // one-step transitive path cannot reach here.
        var firstStep = pathSteps[0];
        var firstHopTable = firstStep.TargetTable
            ?? throw new InvalidOperationException(
                "Transitive People authorization path steps must include a target table for first-hop joins."
            );
        var firstHopColumn = firstStep.TargetColumnName
            ?? throw new InvalidOperationException(
                "Transitive People authorization path steps must include a target column for first-hop joins."
            );

        var firstHopAlias = aliasAllocator.AllocateNext();
        var pathJoinAliases = Enumerable
            .Range(0, pathSteps.Count - 2)
            .Select(_ => aliasAllocator.AllocateNext())
            .ToArray();
        var authAlias = aliasAllocator.AllocateNext();

        // Anchor on the root row's own reference FK and open the subquery at the first hop's target table.
        // Anchoring on a primary-key self-join of the root table would be semantically identical but makes
        // PostgreSQL scan the root table twice and hash every authorized DocumentId on every page.
        writer.Append($"{_rootAlias}.");
        writer.AppendQuoted(firstStep.SourceColumnName.Value);
        writer.Append(" IN (SELECT ");
        writer.Append($"{firstHopAlias}.");
        writer.AppendQuoted(firstHopColumn.Value);
        writer.Append(" FROM ");
        writer.AppendRelation(new SqlRelationRef.PhysicalTable(firstHopTable));
        writer.Append($" {firstHopAlias}");

        var currentSourceAlias = firstHopAlias;

        for (var stepIndex = 1; stepIndex < pathSteps.Count - 1; stepIndex++)
        {
            var step = pathSteps[stepIndex];
            var targetTable = step.TargetTable
                ?? throw new InvalidOperationException(
                    "Transitive People authorization path steps must include a target table for intermediate joins."
                );
            var targetColumn = step.TargetColumnName
                ?? throw new InvalidOperationException(
                    "Transitive People authorization path steps must include a target column for intermediate joins."
                );
            var joinAlias = pathJoinAliases[stepIndex - 1];

            writer.Append(" JOIN ");
            writer.AppendRelation(new SqlRelationRef.PhysicalTable(targetTable));
            writer.Append($" {joinAlias} ON {joinAlias}.");
            writer.AppendQuoted(targetColumn.Value);
            writer.Append($" = {currentSourceAlias}.");
            writer.AppendQuoted(step.SourceColumnName.Value);

            currentSourceAlias = joinAlias;
        }

        var terminalStep = pathSteps[^1];

        writer.Append($" WHERE {currentSourceAlias}.");
        writer.AppendQuoted(terminalStep.SourceColumnName.Value);
        AppendPersonAuthViewMembershipSubquerySql(
            writer,
            subject.AuthObject,
            authorizationClaimParameterization,
            authAlias
        );
        writer.Append(")");
    }

    /// <summary>
    /// Emits the Self and Direct person predicates anchored on the root row's own column — the person twin
    /// of <see cref="AppendRootSubjectHierarchyMatchSql"/>. Anchoring on a primary-key self-join of the root
    /// table instead would be semantically identical but makes PostgreSQL scan the root table twice and hash
    /// every authorized DocumentId on every page, so the anchor column is always one the root row carries.
    /// </summary>
    private static void AppendRootDocumentIdInPersonAuthViewSql(
        SqlWriter writer,
        DbColumnName anchorColumn,
        RelationshipAuthorizationAuthObject authObject,
        AuthorizationClaimEducationOrganizationIdParameterization authorizationClaimParameterization,
        string authAlias,
        PageCandidateMode.Cursor? cursor
    )
    {
        // The auth view's subject column holds the same key as the anchor column, so the cursor bounds
        // transfer to it only when the anchor is the column the cursor ranges over. A reference anchor
        // (a *_DocumentId foreign key) or a ContentVersion cursor ranges over a different key space and
        // keeps the unbounded subquery.
        var anchorBound =
            cursor is not null
            && string.Equals(anchorColumn.Value, ResolveOrderingColumnName(cursor), StringComparison.Ordinal)
                ? cursor
                : null;

        writer.Append($"{_rootAlias}.");
        writer.AppendQuoted(anchorColumn.Value);
        AppendPersonAuthViewMembershipSubquerySql(
            writer,
            authObject,
            authorizationClaimParameterization,
            authAlias,
            anchorBound
        );
    }

    /// <summary>
    /// Emits <c> IN (SELECT subject FROM auth.View alias WHERE claim filter [AND subject range])</c>.
    /// </summary>
    /// <remarks>
    /// When <paramref name="anchorBound" /> is supplied the subquery repeats the cursor's inclusive bounds
    /// on the subject column. The root row is already bounded, so the candidate set does not change; the
    /// inner bounds exist so the auth-view scan can be range-bounded too. Without them PostgreSQL
    /// merge-joins an unbounded auth-view scan and reads every authorized row below the anchor before
    /// producing its first match, making page cost proportional to cursor depth.
    /// </remarks>
    private static void AppendPersonAuthViewMembershipSubquerySql(
        SqlWriter writer,
        RelationshipAuthorizationAuthObject authObject,
        AuthorizationClaimEducationOrganizationIdParameterization authorizationClaimParameterization,
        string authAlias,
        PageCandidateMode.Cursor? anchorBound = null
    )
    {
        writer.Append(" IN (SELECT ");
        writer.Append($"{authAlias}.");
        writer.AppendQuoted(authObject.SubjectValueColumn.Value);
        writer.Append(" FROM ");
        writer.AppendRelation(new SqlRelationRef.PhysicalTable(authObject.Name));
        writer.Append($" {authAlias} WHERE {authAlias}.");
        writer.AppendQuoted(authObject.ClaimEducationOrganizationIdColumn.Value);
        AuthorizationClaimEducationOrganizationIdSqlHelper.AppendClaimFilterSql(
            writer,
            authorizationClaimParameterization
        );

        if (anchorBound is not null)
        {
            writer.Append($" AND {authAlias}.");
            writer.AppendQuoted(authObject.SubjectValueColumn.Value);
            writer.Append(" >= ");
            writer.AppendParameter(anchorBound.InclusiveMinimumParameterName);
            writer.Append($" AND {authAlias}.");
            writer.AppendQuoted(authObject.SubjectValueColumn.Value);
            writer.Append(" <= ");
            writer.AppendParameter(anchorBound.InclusiveMaximumParameterName);
        }

        writer.Append(")");
    }

    private static void AppendAuthorizationEdOrgSubjectSql(
        SqlWriter writer,
        DbTableName rootTable,
        PageDocumentIdAuthorizationEdOrgSubject subject,
        AuthorizationClaimEducationOrganizationIdParameterization authorizationClaimParameterization,
        string authAlias,
        bool readsAllCandidates
    )
    {
        if (!subject.Table.Equals(rootTable))
        {
            throw new InvalidOperationException(
                $"Authorization subject table '{subject.Table}' does not match query root table '{rootTable}'. "
                    + "DMS-1055 query authorization currently supports only concrete root-table subjects in the page query compiler."
            );
        }

        if (subject.AuthObject.AllowsDirectClaimMatch && readsAllCandidates)
        {
            // One set instead of two predicates joined by OR, which SQL Server can only test row by row.
            AppendRootSubjectHierarchyMatchSql(
                writer,
                subject,
                subject.AuthObject,
                authorizationClaimParameterization,
                authAlias,
                includeClaims: true
            );
            return;
        }

        if (subject.AuthObject.AllowsDirectClaimMatch)
        {
            writer.Append("(");
            AppendRootSubjectDirectClaimMatchSql(writer, subject, authorizationClaimParameterization);
            writer.Append(" OR ");
            AppendRootSubjectHierarchyMatchSql(
                writer,
                subject,
                subject.AuthObject,
                authorizationClaimParameterization,
                authAlias
            );
            writer.Append(")");
            return;
        }

        AppendRootSubjectHierarchyMatchSql(
            writer,
            subject,
            subject.AuthObject,
            authorizationClaimParameterization,
            authAlias
        );
    }

    private static void AppendRootSubjectDirectClaimMatchSql(
        SqlWriter writer,
        PageDocumentIdAuthorizationEdOrgSubject subject,
        AuthorizationClaimEducationOrganizationIdParameterization authorizationClaimParameterization
    )
    {
        writer.Append($"{_rootAlias}.");
        writer.AppendQuoted(subject.Column.Value);
        AuthorizationClaimEducationOrganizationIdSqlHelper.AppendClaimFilterSql(
            writer,
            authorizationClaimParameterization
        );
    }

    private static void AppendRootSubjectHierarchyMatchSql(
        SqlWriter writer,
        PageDocumentIdAuthorizationEdOrgSubject subject,
        RelationshipAuthorizationAuthObject authObject,
        AuthorizationClaimEducationOrganizationIdParameterization authorizationClaimParameterization,
        string authAlias,
        bool includeClaims = false
    )
    {
        writer.Append($"{_rootAlias}.");
        writer.AppendQuoted(subject.Column.Value);
        writer.Append(" IN (");

        if (includeClaims)
        {
            AuthorizationClaimEducationOrganizationIdSqlHelper.AppendClaimRowsSql(
                writer,
                authorizationClaimParameterization
            );
            writer.Append(" UNION ALL ");
        }

        writer.Append("SELECT ");
        writer.Append($"{authAlias}.");
        writer.AppendQuoted(authObject.SubjectValueColumn.Value);
        writer.Append(" FROM ");
        writer.AppendRelation(new SqlRelationRef.PhysicalTable(authObject.Name));
        writer.Append($" {authAlias} WHERE {authAlias}.");
        writer.AppendQuoted(authObject.ClaimEducationOrganizationIdColumn.Value);
        AuthorizationClaimEducationOrganizationIdSqlHelper.AppendClaimFilterSql(
            writer,
            authorizationClaimParameterization
        );
        writer.Append(")");
    }

    /// <summary>
    /// Emits SQL for a single rewritten predicate.
    /// </summary>
    private void AppendPredicateSql(SqlWriter writer, RewrittenPredicate predicate)
    {
        if (predicate.IndexedReference is { } reference)
        {
            AppendIndexedReferencePredicateSql(writer, reference, predicate);
            return;
        }

        if (predicate.PresenceColumn is not null)
        {
            AppendIsNotNullSql(writer, _rootAlias, predicate.PresenceColumn.Value);
            writer.Append(" AND ");
        }

        AppendComparisonSql(
            writer,
            GetTargetAlias(predicate.Target),
            predicate.CanonicalColumn,
            predicate.Operator,
            predicate.ParameterName
        );
    }

    /// <summary>
    /// Emits a predicate on part of a referenced resource's identity as a lookup in that resource, joined
    /// back through the reference. The root row repeats the referenced identity, so it selects the same rows
    /// as comparing the root row's own copy, which here would mean scanning the root table.
    /// </summary>
    private void AppendIndexedReferencePredicateSql(
        SqlWriter writer,
        IndexedReferenceColumn reference,
        RewrittenPredicate predicate
    )
    {
        writer
            .Append($"{_rootAlias}.")
            .AppendQuoted(reference.ReferenceColumn.Value)
            .Append($" IN (SELECT {_referencedFilterAlias}.")
            .AppendQuoted(DocumentIdColumnName)
            .Append(" FROM ")
            .AppendRelation(new SqlRelationRef.PhysicalTable(reference.Table))
            .Append($" {_referencedFilterAlias} WHERE ");
        AppendComparisonSql(
            writer,
            _referencedFilterAlias,
            reference.Column,
            predicate.Operator,
            predicate.ParameterName
        );
        writer.Append(")");
    }

    /// <summary>
    /// Emits one collection filter as a correlated semi-join: the root row qualifies when one row of the
    /// collection table, owned by it, satisfies every value predicate. The subquery's own alias scopes its
    /// columns, so they cannot be confused with root or authorization columns of the same name.
    /// </summary>
    private void AppendCollectionExistsSql(SqlWriter writer, QueryCollectionExistsPredicate collectionFilter)
    {
        writer
            .Append("EXISTS (SELECT 1 FROM ")
            .AppendRelation(new SqlRelationRef.PhysicalTable(collectionFilter.CollectionTable))
            .Append($" {_collectionFilterAlias} WHERE {_collectionFilterAlias}.")
            .AppendQuoted(collectionFilter.RootLocatorColumn.Value)
            .Append($" = {_rootAlias}.")
            .AppendQuoted(DocumentIdColumnName);

        foreach (var predicate in collectionFilter.Predicates)
        {
            writer.Append(" AND ");
            AppendComparisonSql(
                writer,
                _collectionFilterAlias,
                predicate.Column,
                predicate.Operator,
                predicate.ParameterName
            );
        }

        writer.Append(")");
    }

    /// <summary>
    /// Emits a simple binary comparison predicate against a table column.
    /// </summary>
    private void AppendComparisonSql(
        SqlWriter writer,
        string tableAlias,
        DbColumnName column,
        QueryComparisonOperator @operator,
        string parameterName
    )
    {
        _planSqlDialect.AppendComparisonSql(
            writer,
            tableAlias,
            column,
            ToSqlOperator(@operator),
            parameterName
        );
    }

    /// <summary>
    /// Emits an <c>IS NOT NULL</c> predicate against a table column.
    /// </summary>
    private static void AppendIsNotNullSql(SqlWriter writer, string tableAlias, DbColumnName column)
    {
        writer.Append($"{tableAlias}.").AppendQuoted(column.Value).Append(" IS NOT NULL");
    }

    /// <summary>
    /// Converts a query comparison operator to its SQL token.
    /// </summary>
    private static string ToSqlOperator(QueryComparisonOperator @operator)
    {
        // Compiler-level support only. DMS-993 runtime query planning routes equality
        // predicates only; non-equality operators are retained here for future query
        // syntax stories and must not be treated as currently supported API behavior.
        return @operator switch
        {
            QueryComparisonOperator.Equal => "=",
            QueryComparisonOperator.NotEqual => "<>",
            QueryComparisonOperator.LessThan => "<",
            QueryComparisonOperator.LessThanOrEqual => "<=",
            QueryComparisonOperator.GreaterThan => ">",
            QueryComparisonOperator.GreaterThanOrEqual => ">=",
            QueryComparisonOperator.Like => "LIKE",

            // Defer implementation until the real compilation stories
            QueryComparisonOperator.In => throw new NotSupportedException(
                $"Operator '{nameof(QueryComparisonOperator.In)}' is not yet supported by {nameof(ToSqlOperator)}."
            ),
            _ => throw new ArgumentOutOfRangeException(
                nameof(@operator),
                @operator,
                "Unsupported query operator for now."
            ),
        };
    }

    /// <summary>
    /// Returns a deterministic textual sort key for query operators without relying on <c>Enum.ToString()</c>.
    /// </summary>
    private static string GetOperatorSortKey(QueryComparisonOperator @operator)
    {
        return @operator switch
        {
            QueryComparisonOperator.Equal => nameof(QueryComparisonOperator.Equal),
            QueryComparisonOperator.NotEqual => nameof(QueryComparisonOperator.NotEqual),
            QueryComparisonOperator.LessThan => nameof(QueryComparisonOperator.LessThan),
            QueryComparisonOperator.LessThanOrEqual => nameof(QueryComparisonOperator.LessThanOrEqual),
            QueryComparisonOperator.GreaterThan => nameof(QueryComparisonOperator.GreaterThan),
            QueryComparisonOperator.GreaterThanOrEqual => nameof(QueryComparisonOperator.GreaterThanOrEqual),
            QueryComparisonOperator.Like => nameof(QueryComparisonOperator.Like),
            QueryComparisonOperator.In => nameof(QueryComparisonOperator.In),
            _ => throw new ArgumentOutOfRangeException(
                nameof(@operator),
                @operator,
                "Unsupported query operator sort key."
            ),
        };
    }

    /// <summary>
    /// Formats the duplicate-detection semantic key.
    /// </summary>
    private static string FormatSemanticKey(RewrittenPredicate predicate)
    {
        var presenceColumn = predicate.PresenceColumn?.Value ?? "<none>";
        var operatorToken = GetOperatorSortKey(predicate.Operator);

        return string.Join(
            ", ",
            $"presenceColumn='{presenceColumn}'",
            $"canonicalColumn='{predicate.CanonicalColumn.Value}'",
            $"operator='{operatorToken}'"
        );
    }

    /// <summary>
    /// Returns <see langword="true"/> when both rewritten predicates share the same semantic key after unified-alias
    /// rewrite, ignoring parameter-name differences.
    /// </summary>
    /// <param name="left">The first rewritten predicate.</param>
    /// <param name="right">The second rewritten predicate.</param>
    /// <returns><see langword="true"/> when the semantic key collides; otherwise <see langword="false"/>.</returns>
    private static bool HasDuplicateSemanticKey(RewrittenPredicate left, RewrittenPredicate right)
    {
        return string.Equals(
                GetTargetSortKey(left.Target),
                GetTargetSortKey(right.Target),
                StringComparison.Ordinal
            )
            && string.Equals(
                left.PresenceColumn?.Value ?? MissingPresenceColumnSortValue,
                right.PresenceColumn?.Value ?? MissingPresenceColumnSortValue,
                StringComparison.Ordinal
            )
            && string.Equals(
                left.CanonicalColumn.Value,
                right.CanonicalColumn.Value,
                StringComparison.Ordinal
            )
            && left.Operator == right.Operator;
    }

    /// <summary>
    /// Creates a deterministic exception for a duplicate semantic predicate set, listing all colliding original
    /// columns and parameter names in stable ordinal order.
    /// </summary>
    /// <param name="rewrittenPredicates">The full rewritten and sorted predicate list.</param>
    /// <param name="startIndex">Start index of the collision group.</param>
    /// <param name="endExclusiveIndex">End (exclusive) index of the collision group.</param>
    /// <returns>An exception describing the duplicate semantic predicate collision.</returns>
    private static InvalidOperationException CreateDuplicateSemanticPredicateException(
        IReadOnlyList<RewrittenPredicate> rewrittenPredicates,
        int startIndex,
        int endExclusiveIndex
    )
    {
        var collidingOriginalColumns = new List<string>(endExclusiveIndex - startIndex);
        var collidingParameterNames = new List<string>(endExclusiveIndex - startIndex);

        for (var index = startIndex; index < endExclusiveIndex; index++)
        {
            collidingOriginalColumns.Add(rewrittenPredicates[index].OriginalColumn.Value);
            collidingParameterNames.Add(rewrittenPredicates[index].ParameterName);
        }

        collidingOriginalColumns.Sort(StringComparer.Ordinal);
        collidingParameterNames.Sort(StringComparer.Ordinal);

        return new InvalidOperationException(
            $"Duplicate predicate after unified alias rewrite for semantic key ({FormatSemanticKey(rewrittenPredicates[startIndex])}). "
                + $"Colliding original columns: [{FormatCollisionValues(collidingOriginalColumns)}]. "
                + $"Colliding parameter names: [{FormatCollisionValues(collidingParameterNames)}]."
        );
    }

    /// <summary>
    /// Formats values as a deterministic, comma-delimited list of single-quoted tokens.
    /// </summary>
    /// <param name="values">Values to format.</param>
    /// <returns>A comma-delimited list of quoted values.</returns>
    private static string FormatCollisionValues(IReadOnlyList<string> values)
    {
        return string.Join(", ", values.Select(static value => $"'{value}'"));
    }

    /// <summary>
    /// Creates a deterministic exception describing a null entry in the predicates list.
    /// </summary>
    private static ArgumentException CreateNullPredicateEntryException()
    {
        var predicatesName = nameof(PageDocumentIdQuerySpec.Predicates);
        return BuildArgumentException($"{predicatesName} must not contain null entries.", predicatesName);
    }

    /// <summary>
    /// Helper that constructs an <see cref="ArgumentException"/> from a runtime-supplied parameter name.
    /// Routing through a parameter prevents the analyzer from statically tying the literal property
    /// name to the enclosing method's argument list (which it never matches for these record-spec helpers).
    /// </summary>
    private static ArgumentException BuildArgumentException(string message, string paramName)
    {
        return new ArgumentException(message, paramName);
    }

    /// <summary>
    /// Creates a deterministic exception describing a filter/mode parameter-name collision.
    /// </summary>
    private static ArgumentException CreateFilterModeParameterCollisionException(
        string filterParameterName,
        PageCandidateModeParameter modeParameter,
        string paramName
    )
    {
        return new ArgumentException(
            $"Filter parameter name '{filterParameterName}' collides with candidate mode parameter name "
                + $"'{modeParameter.Name}' (case-insensitive). "
                + $"Rename the filter parameter or change {modeParameter.PropertyName}.",
            paramName
        );
    }

    /// <summary>
    /// Creates a deterministic exception describing a collision between two mode-owned parameter names.
    /// </summary>
    private static ArgumentException CreateModeParameterCollisionException(
        PageCandidateModeParameter first,
        PageCandidateModeParameter second
    )
    {
        return BuildArgumentException(
            "Candidate mode parameter names must be distinct (case-insensitive). "
                + $"{first.PropertyName}='{first.Name}', {second.PropertyName}='{second.Name}'. "
                + $"Rename either {first.PropertyName} or {second.PropertyName}.",
            nameof(PageDocumentIdQuerySpec.Mode)
        );
    }

    /// <summary>
    /// Creates a deterministic exception describing duplicate filter parameter names.
    /// </summary>
    private static ArgumentException CreateDuplicateFilterParameterNamesException(
        IReadOnlyList<string[]> duplicateGroups,
        string paramName
    )
    {
        var formattedGroups = duplicateGroups
            .Select(static group => $"[{FormatCollisionValues(group)}]")
            .ToArray();

        return new ArgumentException(
            "Duplicate filter parameter names are not allowed (case-insensitive). "
                + $"Colliding names: [{string.Join(", ", formattedGroups)}]. "
                + "Rename filter parameters so each name is unique.",
            paramName
        );
    }

    /// <summary>
    /// Returns a stable sort key for the SQL-side predicate target.
    /// </summary>
    private static string GetTargetSortKey(QueryPredicateTarget target)
    {
        return target switch
        {
            QueryPredicateTarget.RootColumn => nameof(QueryPredicateTarget.RootColumn),
            QueryPredicateTarget.DocumentUuid => nameof(QueryPredicateTarget.DocumentUuid),
            _ => throw new ArgumentOutOfRangeException(
                nameof(target),
                target,
                "Unsupported query predicate target sort key."
            ),
        };
    }

    /// <summary>
    /// Returns the fixed SQL alias for a predicate target.
    /// </summary>
    private static string GetTargetAlias(QueryPredicateTarget target)
    {
        return target switch
        {
            QueryPredicateTarget.RootColumn => _rootAlias,
            QueryPredicateTarget.DocumentUuid => _documentAlias,
            _ => throw new ArgumentOutOfRangeException(
                nameof(target),
                target,
                "Unsupported query predicate target alias."
            ),
        };
    }

    /// <summary>
    /// Represents a predicate rewritten into canonical storage-column form, with an optional presence gate
    /// for unified-alias mappings.
    /// </summary>
    /// <param name="Target">The SQL-side predicate target.</param>
    /// <param name="OriginalColumn">The original API-bound predicate column.</param>
    /// <param name="CanonicalColumn">The canonical storage column used for SQL emission.</param>
    /// <param name="PresenceColumn">An optional presence gate column that must be <c>IS NOT NULL</c>.</param>
    /// <param name="Operator">The comparison operator.</param>
    /// <param name="ParameterName">The bare SQL parameter name that supplies the value.</param>
    /// <param name="StringContract">The declared string contract carried from the predicate.</param>
    /// <param name="IndexedReference">Where to look the value up instead, carried from the predicate.</param>
    private readonly record struct RewrittenPredicate(
        QueryPredicateTarget Target,
        DbColumnName OriginalColumn,
        DbColumnName CanonicalColumn,
        DbColumnName? PresenceColumn,
        QueryComparisonOperator Operator,
        string ParameterName,
        QuerySqlStringContract? StringContract,
        IndexedReferenceColumn? IndexedReference = null
    );
}
