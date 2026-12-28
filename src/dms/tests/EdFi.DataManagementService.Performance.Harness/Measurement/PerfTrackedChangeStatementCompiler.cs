// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using EdFi.DataManagementService.Backend;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Performance.Harness.Configuration;

namespace EdFi.DataManagementService.Performance.Harness.Measurement;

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
    /// The view probes, then the endpoint shapes, each in matrix order.
    /// </summary>
    public async Task<IReadOnlyList<PerfTrackedChangeStatementInput>> CompileAsync()
    {
        List<PerfTrackedChangeStatementInput> endpointInputs = [];
        foreach (PerfTrackedChangeEndpointShape[] shapes in CellShapes())
        {
            endpointInputs.AddRange(await CompileCellAsync(shapes));
        }

        return
        [
            .. PerfTrackedChangeIndexScenarios.ViewCells.Select(cell =>
                CompileViewProbe(cell, endpointInputs)
            ),
            .. endpointInputs,
        ];
    }

    private static IEnumerable<PerfTrackedChangeEndpointShape[]> CellShapes() =>
        PerfTrackedChangeIndexScenarios
            .EndpointShapes.GroupBy(shape => shape.Cell)
            .Select(shapes => shapes.ToArray());

    /// <summary>
    /// Production sends count and page in one batch. Each is compiled alone by asking for only that
    /// result, held to being the exact text of its half of the batch, and given the batch's parameters.
    /// </summary>
    private async Task<IEnumerable<PerfTrackedChangeStatementInput>> CompileCellAsync(
        PerfTrackedChangeEndpointShape[] shapes
    )
    {
        PerfTrackedChangeEndpointCell cell = shapes[0].Cell;
        RelationalCommand batch = await CaptureAsync(cell, PageSize, totalCount: true);
        string page = (await CaptureAsync(cell, PageSize, totalCount: false)).CommandText;
        string count = (await CaptureAsync(cell, limit: 0, totalCount: true)).CommandText;

        if (batch.CommandText != $"{count};\n{page}")
        {
            throw new InvalidOperationException(
                $"The separate statements of '{cell.Id}' are not the ones production sends together."
            );
        }

        return shapes.Select(shape => new PerfTrackedChangeStatementInput(
            shape.Id,
            cell.Resource.AuthorizationStrategyName,
            shape.Statement is PerfTrackedChangeStatement.Page,
            new RelationalCommand(
                shape.Statement is PerfTrackedChangeStatement.Page ? page : count,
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

    private async Task<RelationalCommand> CaptureAsync(
        PerfTrackedChangeEndpointCell cell,
        int limit,
        bool totalCount
    )
    {
        QualifiedResourceName resource = new("Ed-Fi", cell.Resource.ResourceName);
        ConcreteResourceModel resourceModel = mappingSet.Model.ConcreteResourcesInNameOrder.Single(model =>
            model.ResourceKey.Resource == resource
        );
        CapturingExecutor executor = new(_dialect);

        await new RelationalChangeQueryRepository(executor, executor).QueryTrackedChanges(
            new Request(
                new ResourceInfo(
                    new ProjectName(resource.ProjectName),
                    new ResourceName(resource.ResourceName),
                    IsDescriptor: false,
                    new SemVer(resourceModel.ResourceKey.ResourceVersion),
                    AllowIdentityUpdates: false
                ),
                cell.Endpoint switch
                {
                    PerfTrackedChangeEndpoint.Deletes => ChangeQueryEndpointOperation.Deletes,
                    PerfTrackedChangeEndpoint.KeyChanges => ChangeQueryEndpointOperation.KeyChanges,
                    _ => throw new ArgumentOutOfRangeException(nameof(cell), cell.Endpoint, null),
                },
                new PaginationParameters(limit, Offset: 0, totalCount, MaximumPageSize: PageSize),
                contract.ChangeVersionRange(cell.Window),
                new TraceId(cell.Id),
                new RelationalAuthorizationContext([
                    PerfTrackedChangeIndexSeedContract.ClaimEducationOrganizationId(cell.Cardinality),
                ]),
                [
                    new AuthorizationStrategyEvaluator(
                        cell.Resource.AuthorizationStrategyName,
                        [],
                        FilterOperator.Or
                    ),
                ],
                mappingSet,
                resourceModel,
                mappingSet.Model.TrackedChangeTablesInNameOrder.Single(table =>
                    table.SourceTable == resourceModel.RelationalModel.Root.Table
                )
            )
        );

        return executor.Command
            ?? throw new InvalidOperationException($"Production executes no statement for '{cell.Id}'.");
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
