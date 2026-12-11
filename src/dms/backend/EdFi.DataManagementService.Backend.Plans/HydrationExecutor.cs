// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;

namespace EdFi.DataManagementService.Backend.Plans;

/// <summary>
/// Executes a compiled <see cref="ResourceReadPlan"/> against a database connection,
/// returning structured hydrated row data for a page of documents.
/// </summary>
/// <remarks>
/// <para>
/// The executor builds a single SQL batch that returns multiple result sets (a query keyset's
/// selected ids, document metadata, root rows, child rows, descriptor URI rows, and optional
/// document-reference lookup rows) consumed sequentially via
/// <see cref="DbDataReader.NextResultAsync"/>. Query and default single-document batches materialize
/// a keyset relation first; the single-document fast path starts directly with document metadata.
/// </para>
/// <para>
/// Takes an already-opened <see cref="DbConnection"/> so callers can manage connection
/// lifecycle, transaction scope, and prepend authorization SQL on the same connection.
/// </para>
/// </remarks>
public static class HydrationExecutor
{
    /// <summary>
    /// Executes the hydration batch and returns the structured page result.
    /// </summary>
    /// <param name="connection">An already-opened database connection.</param>
    /// <param name="plan">The compiled resource read plan.</param>
    /// <param name="keyset">The page keyset specification.</param>
    /// <param name="dialect">The SQL dialect.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The hydrated page containing document metadata and per-table row data.</returns>
    public static Task<HydratedPage> ExecuteAsync(
        DbConnection connection,
        ResourceReadPlan plan,
        PageKeysetSpec keyset,
        SqlDialect dialect,
        CancellationToken ct
    ) =>
        ExecuteAsync(
            connection,
            plan,
            keyset,
            dialect,
            transaction: null,
            new HydrationExecutionOptions(IncludeDescriptorProjection: true),
            ct
        );

    /// <summary>
    /// Executes the hydration batch and returns the structured page result.
    /// </summary>
    /// <param name="connection">An already-opened database connection.</param>
    /// <param name="plan">The compiled resource read plan.</param>
    /// <param name="keyset">The page keyset specification.</param>
    /// <param name="dialect">The SQL dialect.</param>
    /// <param name="executionOptions">Controls optional projection work in the hydration batch.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The hydrated page containing document metadata and per-table row data.</returns>
    public static Task<HydratedPage> ExecuteAsync(
        DbConnection connection,
        ResourceReadPlan plan,
        PageKeysetSpec keyset,
        SqlDialect dialect,
        HydrationExecutionOptions executionOptions,
        CancellationToken ct
    ) => ExecuteAsync(connection, plan, keyset, dialect, transaction: null, executionOptions, ct);

    /// <summary>
    /// Executes the hydration batch and returns the structured page result.
    /// </summary>
    /// <param name="connection">An already-opened database connection.</param>
    /// <param name="plan">The compiled resource read plan.</param>
    /// <param name="keyset">The page keyset specification.</param>
    /// <param name="dialect">The SQL dialect.</param>
    /// <param name="transaction">
    /// Optional transaction bound to the hydration command so write attempts can reuse one session boundary.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The hydrated page containing document metadata and per-table row data.</returns>
    public static async Task<HydratedPage> ExecuteAsync(
        DbConnection connection,
        ResourceReadPlan plan,
        PageKeysetSpec keyset,
        SqlDialect dialect,
        DbTransaction? transaction,
        CancellationToken ct
    ) =>
        await ExecuteAsync(
            connection,
            plan,
            keyset,
            dialect,
            transaction,
            new HydrationExecutionOptions(IncludeDescriptorProjection: true),
            ct
        );

    /// <summary>
    /// Executes the hydration batch and returns the structured page result.
    /// </summary>
    /// <param name="connection">An already-opened database connection.</param>
    /// <param name="plan">The compiled resource read plan.</param>
    /// <param name="keyset">The page keyset specification.</param>
    /// <param name="dialect">The SQL dialect.</param>
    /// <param name="transaction">
    /// Optional transaction bound to the hydration command so write attempts can reuse one session boundary.
    /// </param>
    /// <param name="executionOptions">Controls optional projection work in the hydration batch.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The hydrated page containing document metadata and per-table row data.</returns>
    public static Task<HydratedPage> ExecuteAsync(
        DbConnection connection,
        ResourceReadPlan plan,
        PageKeysetSpec keyset,
        SqlDialect dialect,
        DbTransaction? transaction,
        HydrationExecutionOptions executionOptions,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(connection);

        return ExecuteAsync(
            batchSql =>
            {
                var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = batchSql;
                return command;
            },
            plan,
            keyset,
            dialect,
            executionOptions,
            ct
        );
    }

    /// <summary>
    /// Executes the hydration batch through a caller-supplied command factory.
    /// </summary>
    /// <remarks>
    /// The factory receives the assembled batch SQL and returns a command already bound to the
    /// caller's connection and transaction. This lets a write session create the hydration command
    /// through its own command-creation seam, so a session decorator observes the hydration batch
    /// alongside every other in-session command. Keyset parameters are added to the returned
    /// command here, so factories must not assume the command they return is already complete.
    /// </remarks>
    /// <param name="createCommand">Builds a command bound to the caller's connection/transaction.</param>
    /// <param name="plan">The compiled resource read plan.</param>
    /// <param name="keyset">The page keyset specification.</param>
    /// <param name="dialect">The SQL dialect.</param>
    /// <param name="executionOptions">Controls optional projection work in the hydration batch.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The hydrated page containing document metadata and per-table row data.</returns>
    public static async Task<HydratedPage> ExecuteAsync(
        Func<string, DbCommand> createCommand,
        ResourceReadPlan plan,
        PageKeysetSpec keyset,
        SqlDialect dialect,
        HydrationExecutionOptions executionOptions,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(createCommand);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(keyset);

        var batchSql = HydrationBatchBuilder.Build(plan, keyset, dialect, executionOptions);

        await using var command = createCommand(batchSql);
        HydrationBatchBuilder.AddParameters(command, keyset, dialect);

        await using var reader = await command.ExecuteReaderAsync(ct);

        // SQL Server keyset batches begin with temp-table reset/creation + INSERT materialization.
        // SqlClient skips statements that produce no result set (DDL, and DML without an OUTPUT
        // clause), so the reader is positioned at the batch's first row-returning statement
        // automatically. An OUTPUT clause still produces a result set when the statement affects zero
        // rows, so a query keyset's materialization insert always holds that first position, returning
        // the ids it selected — an empty result set for a zero-size page. PostgreSQL batches create no
        // table: a query keyset's selecting statement holds that first position instead, returning the
        // ids it stored in the carrier, also as an empty result set for a zero-size page. Without a
        // query keyset the first position is the first SELECT, where the single-document fast path
        // also starts.
        return await ReadPageAsync(reader, plan, keyset, executionOptions, ct);
    }

    /// <summary>
    /// How many result sets the hydration batch for <paramref name="keyset"/> emits, which is also the
    /// number of result-set positions the batch occupies when co-batched into a larger command. A query
    /// keyset's materialization insert (SQL Server) or selecting statement (PostgreSQL) returns its
    /// selected ids and therefore occupies a position; the batch's remaining DDL/DML statements produce
    /// no result set and occupy none.
    /// </summary>
    public static int GetResultSetCount(
        ResourceReadPlan plan,
        PageKeysetSpec keyset,
        HydrationExecutionOptions executionOptions
    )
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(keyset);

        var count = 1 + plan.TablePlansInDependencyOrder.Length;

        if (keyset is PageKeysetSpec.Query)
        {
            count++;
        }

        if (keyset is PageKeysetSpec.Query { Plan.TotalCountSql: not null })
        {
            count++;
        }

        if (executionOptions.IncludeDescriptorProjection)
        {
            count += plan.DescriptorProjectionPlansInOrder.Length;
        }

        if (executionOptions.IncludeDocumentReferenceLookup && plan.DocumentReferenceLookup is not null)
        {
            count++;
        }

        return count;
    }

    /// <summary>
    /// Reads the hydration batch's result sets from a reader positioned at the batch's first result
    /// set. Consumes exactly <see cref="GetResultSetCount"/> result sets — the last of them remains
    /// current when this returns — so the batch can be decoded from inside a larger multi-statement
    /// command as well as from its own.
    /// </summary>
    public static async Task<HydratedPage> ReadPageAsync(
        DbDataReader reader,
        ResourceReadPlan plan,
        PageKeysetSpec keyset,
        HydrationExecutionOptions executionOptions,
        CancellationToken ct
    ) => await ReadPageAsync(reader, plan, keyset, executionOptions, static (_, _) => Task.CompletedTask, ct);

    // Standalone reads consume their leading version result after the keyset/count prelude and
    // before metadata. Write hydration retains the public reader's original result-set contract.
    internal static async Task<HydratedPage> ReadPageAsync(
        DbDataReader reader,
        ResourceReadPlan plan,
        PageKeysetSpec keyset,
        HydrationExecutionOptions executionOptions,
        Func<DbDataReader, CancellationToken, Task> readBeforeMetadata,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(keyset);

        // 1. Selected page keyset ids, for a query keyset only. Read before anything else because the
        //    materialization insert that returns them is the batch's first row-returning statement.
        //    The boundary describes the keys selection chose, so it is independent of what the
        //    metadata and table result sets below still find: every selected row may have been deleted
        //    between materialization and hydration, leaving a non-null boundary and an empty page.
        long? highestSelectedAnchor = null;

        if (keyset is PageKeysetSpec.Query)
        {
            // The same predicate the batch builder emitted this result set from, so the ordinal read
            // here cannot disagree with the column list that produced it.
            highestSelectedAnchor = await HydrationReader.ReadSelectedAnchorMaximumAsync(
                reader,
                HydrationBatchBuilder.CarriesSelectedAnchor(keyset),
                ct
            );

            if (!await reader.NextResultAsync(ct))
            {
                throw new InvalidOperationException(
                    "Expected a result set after the selected page keyset ids but no more result sets available."
                );
            }
        }

        // 2. Optional total count
        long? totalCount = null;
        bool hasTotalCount = keyset is PageKeysetSpec.Query { Plan.TotalCountSql: not null };

        if (hasTotalCount)
        {
            totalCount = await HydrationReader.ReadTotalCountAsync(reader, ct);
            if (!await reader.NextResultAsync(ct))
            {
                throw new InvalidOperationException(
                    "Expected document metadata result set after total count but no more result sets available."
                );
            }
        }

        await readBeforeMetadata(reader, ct);

        // 3. Document metadata
        var documentMetadata = await HydrationReader.ReadDocumentMetadataAsync(reader, ct);

        // 4. Table rows in dependency order
        var tableRows = new HydratedTableRows[plan.TablePlansInDependencyOrder.Length];

        for (var i = 0; i < plan.TablePlansInDependencyOrder.Length; i++)
        {
            if (!await reader.NextResultAsync(ct))
            {
                throw new InvalidOperationException(
                    $"Expected result set for table '{plan.TablePlansInDependencyOrder[i].TableModel.Table}' "
                        + $"(index {i}) but no more result sets available."
                );
            }
            tableRows[i] = await HydrationReader.ReadTableRowsAsync(
                reader,
                plan.TablePlansInDependencyOrder[i],
                ct
            );
        }

        var descriptorRows = CreateDescriptorRowsBuffer(plan.DescriptorProjectionPlansInOrder.Length);

        if (executionOptions.IncludeDescriptorProjection)
        {
            // 5. Descriptor URI rows in compiled-plan order
            for (var i = 0; i < plan.DescriptorProjectionPlansInOrder.Length; i++)
            {
                if (!await reader.NextResultAsync(ct))
                {
                    throw new InvalidOperationException(
                        $"Expected descriptor projection result set at index {i} but no more result sets available."
                    );
                }

                descriptorRows[i] = await HydrationReader.ReadDescriptorRowsAsync(
                    reader,
                    plan.DescriptorProjectionPlansInOrder[i],
                    ct
                );
            }
        }

        // 6. Document-reference auxiliary lookup (gated by plan property AND the caller-supplied
        //    execution option — write-path callers opt out because they discard the result).
        HydratedDocumentReferenceLookup? documentReferenceLookup = null;

        if (
            executionOptions.IncludeDocumentReferenceLookup
            && plan.DocumentReferenceLookup is { } documentReferenceLookupPlan
        )
        {
            if (!await reader.NextResultAsync(ct))
            {
                throw new InvalidOperationException(
                    "Expected document-reference lookup result set but no more result sets available."
                );
            }

            documentReferenceLookup = await HydrationReader.ReadDocumentReferenceLookupRowsAsync(
                reader,
                documentReferenceLookupPlan,
                ct
            );
        }

        return new HydratedPage(totalCount, documentMetadata, tableRows, descriptorRows)
        {
            DocumentReferenceLookup = documentReferenceLookup,
            HighestSelectedAnchor = highestSelectedAnchor,
        };
    }

    private static HydratedDescriptorRows[] CreateDescriptorRowsBuffer(int count)
    {
        var descriptorRows = new HydratedDescriptorRows[count];

        for (var i = 0; i < count; i++)
        {
            descriptorRows[i] = new HydratedDescriptorRows([]);
        }

        return descriptorRows;
    }
}
