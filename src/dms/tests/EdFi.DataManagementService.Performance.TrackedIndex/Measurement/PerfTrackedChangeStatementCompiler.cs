// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using EdFi.DataManagementService.Backend;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

/// <summary>
/// One executable statement of the tracked-change index matrix. The command keeps production's
/// parameters, so binding it the way the command executors do reproduces production's types.
/// <paramref name="ReturnsPage"/> tells a page of rows from a single number.
/// </summary>
public sealed record PerfTrackedChangeStatementInput(
    string ShapeId,
    string AuthorizationStrategyName,
    bool ReturnsPage,
    RelationalCommand Command
);

/// <summary>
/// Compiles every shape of <see cref="PerfTrackedChangeIndexScenarios"/> by sending each cell through
/// the production <see cref="RelationalChangeQueryRepository"/> and capturing the command it would have
/// executed. No SQL is restated here, so the measured statements follow the shipped query shapes.
/// </summary>
public sealed class PerfTrackedChangeStatementCompiler(
    MappingSet mappingSet,
    PerfTrackedChangeIndexSeedContract contract
)
{
    public const int PageSize = 500;

    private readonly SqlDialect _dialect = mappingSet.Key.Dialect;

    /// <summary>
    /// What a cell asks production for, whichever part of the matrix it belongs to.
    /// </summary>
    private sealed record Query(
        string Id,
        ChangeQueryEndpointOperation Operation,
        PerfTrackedChangeResource Resource,
        PerfChangeVersionWindow Window,
        RelationalAuthorizationContext Authorization
    )
    {
        public static Query For(PerfTrackedChangeEndpointCell cell) =>
            new(
                cell.Id,
                cell.Endpoint switch
                {
                    PerfTrackedChangeEndpoint.Deletes => ChangeQueryEndpointOperation.Deletes,
                    PerfTrackedChangeEndpoint.KeyChanges => ChangeQueryEndpointOperation.KeyChanges,
                    _ => throw new ArgumentOutOfRangeException(nameof(cell), cell.Endpoint, null),
                },
                cell.Resource,
                cell.Window,
                new RelationalAuthorizationContext([
                    PerfTrackedChangeIndexSeedContract.ClaimEducationOrganizationId(cell.Cardinality),
                ])
            );

        public static Query For(PerfDescriptorControlCell cell) =>
            new(
                cell.Id,
                ChangeQueryEndpointOperation.Deletes,
                new PerfTrackedChangeResource(
                    PerfTrackedChangeIndexScenarios.DescriptorControlResourceName,
                    cell.AuthorizationStrategyName
                ),
                cell.Window,
                new RelationalAuthorizationContext(
                    [],
                    [PerfTrackedChangeIndexSeedContract.ClaimNamespacePrefix]
                )
            );
    }

    /// <summary>
    /// The statements of <see cref="PerfTrackedChangeIndexScenarios.ShapeIds"/>, in that order.
    /// </summary>
    public async Task<IReadOnlyList<PerfTrackedChangeStatementInput>> CompileAsync()
    {
        List<PerfTrackedChangeStatementInput> endpointInputs = [];
        foreach (PerfTrackedChangeEndpointCell cell in PerfTrackedChangeIndexScenarios.EndpointCells)
        {
            endpointInputs.AddRange(await CompileCellAsync(Query.For(cell)));
        }

        List<PerfTrackedChangeStatementInput> controlInputs = [];
        foreach (PerfDescriptorControlCell cell in PerfTrackedChangeIndexScenarios.DescriptorControlCells)
        {
            controlInputs.AddRange(await CompileCellAsync(Query.For(cell)));
        }

        return
        [
            .. PerfTrackedChangeIndexScenarios.ViewCells.Select(cell =>
                CompileViewProbe(cell, endpointInputs)
            ),
            .. endpointInputs,
            .. controlInputs,
        ];
    }

    /// <summary>
    /// Asks production for a control's <c>/keyChanges</c> with its total count. Descriptor identities never
    /// change, so production must answer without a statement, and there is nothing to measure.
    /// </summary>
    public async Task<TrackedChangeQueryResult> QueryDescriptorKeyChangesAsync(PerfDescriptorControlCell cell)
    {
        (TrackedChangeQueryResult result, RelationalCommand? command) = await SendAsync(
            Query.For(cell) with
            {
                Operation = ChangeQueryEndpointOperation.KeyChanges,
            },
            PageSize,
            totalCount: true
        );
        return command is null
            ? result
            : throw new InvalidOperationException(
                $"Production executes a statement for descriptor key changes: {command.CommandText}"
            );
    }

    /// <summary>
    /// Production sends count and page in one batch. Each is compiled alone by asking for only that
    /// result, held to being the exact text of its half of the batch, and given the batch's parameters.
    /// </summary>
    private async Task<IEnumerable<PerfTrackedChangeStatementInput>> CompileCellAsync(Query query)
    {
        RelationalCommand batch = await CaptureAsync(query, PageSize, totalCount: true);
        string page = (await CaptureAsync(query, PageSize, totalCount: false)).CommandText;
        string count = (await CaptureAsync(query, limit: 0, totalCount: true)).CommandText;

        if (batch.CommandText != $"{count};\n{page}")
        {
            throw new InvalidOperationException(
                $"The separate statements of '{query.Id}' are not the ones production sends together."
            );
        }

        return Enum.GetValues<PerfTrackedChangeStatement>()
            .Select(statement => new PerfTrackedChangeStatementInput(
                $"{query.Id}-{statement}",
                query.Resource.AuthorizationStrategyName,
                statement is PerfTrackedChangeStatement.Page,
                new RelationalCommand(
                    statement is PerfTrackedChangeStatement.Page ? page : count,
                    batch.Parameters
                )
            ));
    }

    /// <summary>
    /// Counts the distinct people the claim reaches through one view. The inner query is the membership
    /// subquery an endpoint statement authorizes with, lifted from the first one that uses the view.
    /// </summary>
    private PerfTrackedChangeStatementInput CompileViewProbe(
        PerfReadChangesViewCell cell,
        IReadOnlyList<PerfTrackedChangeStatementInput> endpointInputs
    )
    {
        ReadChangesAuthorizationViewInfo view =
            AuthObjectDefinitions.ReadChangesAuthorizationViewDefinitions.Single(definition =>
                definition.Kind == cell.View
            );
        string fromView = $"FROM {SqlIdentifierQuoter.QuoteTableName(_dialect, view.View)} ";
        PerfTrackedChangeStatementInput source = PerfTrackedChangeIndexScenarios
            .EndpointShapes.Zip(endpointInputs)
            .First(pair =>
                pair.First.Cell.Cardinality == cell.Cardinality
                && pair.Second.Command.CommandText.Contains(fromView, StringComparison.Ordinal)
            )
            .Second;

        string membership = EnclosingParentheses(source.Command.CommandText, fromView);
        string person = SqlIdentifierQuoter.QuoteIdentifier(_dialect, view.PersonDocumentIdOutputColumn);
        string subjectCount = SqlIdentifierQuoter.QuoteIdentifier(
            _dialect,
            new DbColumnName("__SubjectCount")
        );

        return new PerfTrackedChangeStatementInput(
            cell.Id,
            source.AuthorizationStrategyName,
            ReturnsPage: false,
            new RelationalCommand(
                $"SELECT COUNT(DISTINCT subjects.{person}) AS {subjectCount} FROM {membership} subjects",
                [
                    .. source.Command.Parameters.Where(parameter =>
                        membership.Contains(parameter.Name, StringComparison.Ordinal)
                    ),
                ]
            )
        );
    }

    private static string EnclosingParentheses(string sql, string fragment)
    {
        int start = sql.LastIndexOf('(', sql.IndexOf(fragment, StringComparison.Ordinal));
        int depth = 0;
        for (int index = start; index < sql.Length; index++)
        {
            depth += sql[index] switch
            {
                '(' => 1,
                ')' => -1,
                _ => 0,
            };
            if (depth == 0)
            {
                return sql[start..(index + 1)];
            }
        }

        throw new InvalidOperationException($"Unbalanced parentheses around '{fragment}'.");
    }

    private async Task<RelationalCommand> CaptureAsync(Query query, int limit, bool totalCount) =>
        (await SendAsync(query, limit, totalCount)).Command
        ?? throw new InvalidOperationException($"Production executes no statement for '{query.Id}'.");

    /// <summary>
    /// Runs one query through production up to the database. When production would execute a statement,
    /// that is returned and the result means nothing.
    /// </summary>
    private async Task<(TrackedChangeQueryResult Result, RelationalCommand? Command)> SendAsync(
        Query query,
        int limit,
        bool totalCount
    )
    {
        QualifiedResourceName resource = new("Ed-Fi", query.Resource.ResourceName);
        ConcreteResourceModel resourceModel = mappingSet.Model.ConcreteResourcesInNameOrder.Single(model =>
            model.ResourceKey.Resource == resource
        );
        // The request handler finds a descriptor's tracked table the same way.
        bool isDescriptor = resourceModel.StorageKind is ResourceStorageKind.SharedDescriptorTable;
        CapturingExecutor executor = new(_dialect);

        TrackedChangeQueryResult result = await new RelationalChangeQueryRepository(
            executor,
            executor
        ).QueryTrackedChanges(
            new Request(
                new ResourceInfo(
                    new ProjectName(resource.ProjectName),
                    new ResourceName(resource.ResourceName),
                    isDescriptor,
                    new SemVer(resourceModel.ResourceKey.ResourceVersion),
                    AllowIdentityUpdates: false
                ),
                query.Operation,
                new PaginationParameters(limit, Offset: 0, totalCount, MaximumPageSize: PageSize),
                contract.ChangeVersionRange(query.Window),
                new TraceId(query.Id),
                query.Authorization,
                [
                    new AuthorizationStrategyEvaluator(
                        query.Resource.AuthorizationStrategyName,
                        [],
                        FilterOperator.Or
                    ),
                ],
                mappingSet,
                resourceModel,
                mappingSet.Model.TrackedChangeTablesInNameOrder.Single(table =>
                    isDescriptor
                        ? table.Kind is TrackedChangeTableKind.SharedDescriptor
                        : table.SourceTable == resourceModel.RelationalModel.Root.Table
                )
            )
        );

        return (result, executor.Command);
    }

    private sealed record Request(
        ResourceInfo ResourceInfo,
        ChangeQueryEndpointOperation Operation,
        PaginationParameters PaginationParameters,
        ChangeVersionRange ChangeVersionRange,
        TraceId TraceId,
        RelationalAuthorizationContext AuthorizationContext,
        IReadOnlyList<AuthorizationStrategyEvaluator> AuthorizationStrategyEvaluators,
        MappingSet MappingSet,
        ConcreteResourceModel ResourceModel,
        TrackedChangeTableInfo TrackedChangeTable
    ) : IRelationalTrackedChangeQueryRequest;

    private sealed class CapturingExecutor(SqlDialect dialect)
        : IRelationalCommandExecutor,
            IRelationalParameterConfigurator
    {
        public SqlDialect Dialect => dialect;

        public RelationalCommand? Command { get; private set; }

        public Task<TResult> ExecuteReaderAsync<TResult>(
            RelationalCommand command,
            Func<IRelationalCommandReader, CancellationToken, Task<TResult>> readAsync,
            CancellationToken cancellationToken = default
        )
        {
            Command = command;
            return Task.FromResult<TResult>(default!);
        }

        // Only a claim list long enough for a SQL Server table-valued parameter is configured this way,
        // and every cell claims one education organization.
        public void ConfigureParameter(DbParameter dbParameter, QuerySqlParameter querySqlParameter) =>
            throw new NotSupportedException("The matrix binds no structured parameter.");
    }
}
