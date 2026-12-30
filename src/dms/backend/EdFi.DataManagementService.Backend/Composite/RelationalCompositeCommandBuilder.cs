// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Globalization;
using System.Text;

namespace EdFi.DataManagementService.Backend.Composite;

/// <summary>
/// Accumulates ordered logical statements into one composite command.
/// </summary>
/// <remarks>
/// <para>
/// The builder owns three invariants that the composite design depends on and that would otherwise be
/// review-time hopes:
/// </para>
/// <list type="number">
/// <item>
/// Every logical statement emits exactly one result set. Data-modifying statements get a trailing sentinel
/// select, so a provider can never skip past a statement while looking for the next result set.
/// Ordinal-based failure attribution is only sound because of this. The exception is a statement marked
/// <see cref="RelationalCompositeStatement.OnlyWithCapturedTarget"/>, which SQL Server skips together with
/// its result sets when the capture found nothing; the reader knows the capture's result and skips it too.
/// </item>
/// <item>
/// Once the captured-target statement is emitted, no later statement may reference the target through a
/// fresh predicate; it must use the carrier's captured expressions. Attempting otherwise is a build-time
/// error, not a silent same-state defect.
/// </item>
/// <item>
/// Parameters come from one allocator, so names cannot collide across co-batched statements and cannot
/// shadow a provider carrier variable or a caller-reserved write-plan binding.
/// </item>
/// </list>
/// </remarks>
internal sealed class RelationalCompositeCommandBuilder
{
    private readonly IRelationalCompositeCommandDialect _dialect;
    private readonly List<RelationalCompositeStatement> _statements = [];
    private readonly List<RelationalParameter> _parameters = [];
    private readonly RelationalCommandBudget _budget;

    private string? _capturedTargetPredicate;
    private string? _capturedLookupSource;
    private bool _sealed;

    public RelationalCompositeCommandBuilder(
        IRelationalCompositeCommandDialect dialect,
        RelationalCommandBudget? budget = null,
        IEnumerable<string>? reservedParameterNames = null
    )
    {
        _dialect = dialect ?? throw new ArgumentNullException(nameof(dialect));
        _budget = budget ?? RelationalCommandBudget.ForDialect(_dialect.Dialect);

        List<string> reserved = [.. _dialect.ReservedCommandNames, .. _dialect.Carrier.ReservedNames];

        if (reservedParameterNames is not null)
        {
            reserved.AddRange(reservedParameterNames);
        }

        Allocator = new RelationalCompositeParameterAllocator(_dialect.Dialect, reserved);
    }

    /// <summary>The single allocator every statement must use to name its parameters.</summary>
    public RelationalCompositeParameterAllocator Allocator { get; }

    /// <summary>Statements appended so far.</summary>
    public int StatementCount => _statements.Count;

    /// <summary>Parameters bound so far.</summary>
    public int ParameterCount => _parameters.Count;

    /// <summary>Parameter slots still available in this command.</summary>
    public int RemainingParameterBudget => _budget.MaxParametersPerCommand - _parameters.Count;

    /// <summary>The ordinal the next appended statement will receive.</summary>
    public int NextOrdinal => _statements.Count;

    /// <summary>
    /// The carrier's captured-target expressions, valid only after <see cref="AppendCaptureTarget"/>.
    /// </summary>
    public IRelationalCompositeTargetCarrier Carrier => _dialect.Carrier;

    /// <summary>
    /// Whether the statements appended from now on work on an existing document. Where the provider can branch,
    /// a command whose capture observed no target skips them, so a create does not pay for the checks and
    /// reads of an update.
    /// </summary>
    public bool OnlyWithCapturedTarget { get; set; }

    /// <summary>
    /// Appends the locking capture statement. Later statements must reference the target only through
    /// <see cref="Carrier"/>'s captured expressions. Its decoded outcome is a
    /// <see cref="RelationalCompositeCapturedTarget"/>, or <see langword="null"/> when no target row
    /// matched the predicate.
    /// </summary>
    /// <param name="targetPredicateSql">Predicate over the aliased <c>dms.Document</c> row <c>d</c>.</param>
    /// <param name="parameters">Every parameter of the predicate and of the lookup source.</param>
    /// <param name="lookupSourceSql">
    /// A table source the capture reads before <c>dms.Document</c>, or <see langword="null"/> when the
    /// predicate alone addresses the target. Supported by the SQL Server carrier only.
    /// </param>
    public int AppendCaptureTarget(
        string targetPredicateSql,
        IReadOnlyList<RelationalParameter> parameters,
        string? lookupSourceSql = null
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPredicateSql);

        if (_capturedTargetPredicate is not null)
        {
            throw new InvalidOperationException(
                "A composite command may capture the target only once; the captured decision is what later "
                    + "statements consume."
            );
        }

        if (_statements.Count > 0)
        {
            throw new InvalidOperationException(
                "The captured-target statement must be the first logical statement, so the row lock is held "
                    + "before any statement observes state or authorizes."
            );
        }

        var ordinal = Append(
            "capture-target",
            lookupSourceSql is null
                ? _dialect.Carrier.EmitCaptureTarget(targetPredicateSql)
                : _dialect.Carrier.EmitCaptureTarget(targetPredicateSql, lookupSourceSql),
            parameters,
            RelationalCompositeResultShape.Rows,
            ReadCapturedTargetAsync
        );

        _capturedTargetPredicate = targetPredicateSql;
        _capturedLookupSource = lookupSourceSql;

        return ordinal;
    }

    /// <summary>Appends a logical statement and returns its ordinal.</summary>
    public int Append(
        string label,
        string sql,
        IReadOnlyList<RelationalParameter> parameters,
        RelationalCompositeResultShape resultShape,
        Func<DbDataReader, CancellationToken, Task<object?>>? read = null,
        int resultSetCount = 1
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentOutOfRangeException.ThrowIfLessThan(resultSetCount, 1);
        ObjectDisposedException.ThrowIf(_sealed, this);

        if (resultShape is not RelationalCompositeResultShape.Rows && read is not null)
        {
            throw new ArgumentException(
                $"Statement '{label}' supplied a reader but declared shape '{resultShape}'. Only "
                    + $"'{nameof(RelationalCompositeResultShape.Rows)}' consumes a reader.",
                nameof(read)
            );
        }

        if (resultSetCount > 1 && (resultShape is not RelationalCompositeResultShape.Rows || read is null))
        {
            // Without a reader nothing would consume the extra result sets, so every later statement's
            // ordinal would silently shift onto the wrong result set.
            throw new ArgumentException(
                $"Statement '{label}' declares {resultSetCount} result sets, which requires shape "
                    + $"'{nameof(RelationalCompositeResultShape.Rows)}' and a reader that consumes the span.",
                nameof(resultSetCount)
            );
        }

        GuardAgainstFreshTargetRecheck(label, sql);
        GuardParameterBudget(label, parameters.Count);
        GuardParametersWereAllocated(label, parameters);

        var ordinal = _statements.Count;

        // A sentinel is selected after its statement and always has to be read, so its statement is not skipped.
        var skippableSql =
            OnlyWithCapturedTarget && resultShape is not RelationalCompositeResultShape.Sentinel
                ? _dialect.Carrier.TryEmitOnlyWithCapturedTarget(sql.TrimEnd())
                : null;

        _statements.Add(
            new RelationalCompositeStatement(
                ordinal,
                label,
                skippableSql ?? sql,
                parameters,
                resultShape,
                read,
                resultSetCount,
                OnlyWithCapturedTarget: skippableSql is not null
            )
        );
        _parameters.AddRange(parameters);

        return ordinal;
    }

    /// <summary>
    /// Decodes the capture statement's single row. Both provider carriers always project exactly one row;
    /// a null document id in it means the predicate matched no target, which is a decision, not an error.
    /// </summary>
    private static async Task<object?> ReadCapturedTargetAsync(
        DbDataReader reader,
        CancellationToken cancellationToken
    )
    {
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                "The captured-target statement returned no row; the carrier must project the capture "
                    + "outcome unconditionally so an absent target is observable."
            );
        }

        RelationalCompositeCapturedTarget? capturedTarget = null;

        var documentIdIsNull = await reader.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false);
        var contentVersionIsNull = await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false);
        var documentUuidIsNull = await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false);

        if (documentIdIsNull != contentVersionIsNull || documentIdIsNull != documentUuidIsNull)
        {
            throw new InvalidOperationException(
                "The captured-target statement returned a partial target tuple; document id, content "
                    + "version, and document uuid must either all be present or all be null."
            );
        }

        if (!documentIdIsNull)
        {
            capturedTarget = new RelationalCompositeCapturedTarget(
                Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
                Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture),
                await reader.GetFieldValueAsync<Guid>(2, cancellationToken).ConfigureAwait(false)
            );
        }

        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                "The captured-target statement returned more than one row; the target predicate must "
                    + "identify at most one document."
            );
        }

        return capturedTarget;
    }

    /// <summary>
    /// True when a statement contributing <paramref name="parameterCount"/> parameters still fits. The
    /// caller seals and opens a new command when this returns false.
    /// </summary>
    public bool Fits(int parameterCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(parameterCount);

        return parameterCount <= RemainingParameterBudget;
    }

    /// <summary>Assembles the command text and freezes the builder.</summary>
    public RelationalCompositeCommand Seal()
    {
        ObjectDisposedException.ThrowIf(_sealed, this);

        if (_statements.Count == 0)
        {
            throw new InvalidOperationException(
                "A composite command must contain at least one logical statement."
            );
        }

        StringBuilder builder = new();

        // The prologue and any carrier declaration precede every statement and are not logical statements:
        // they produce no result set, so they must not consume an ordinal. The prologue is emitted on every
        // command because the logical statement count does not bound the emitted statement count: a
        // data-modifying statement carries an appended sentinel and the captured-target statement emits a
        // declaration plus two selects, so no logical shape makes the emitted batch single-statement.
        if (_dialect.CommandPrologue is { } prologue)
        {
            builder.AppendLine(prologue);
        }

        if (_capturedTargetPredicate is not null && _dialect.Carrier.DeclarationPrologue is { } declaration)
        {
            builder.AppendLine(declaration);
        }

        foreach (var statement in _statements)
        {
            var statementSql = statement.Sql.TrimEnd();

            // Every statement must terminate so the next one starts a fresh statement; SQL Server in
            // particular requires the statement before a WITH clause to be terminated.
            builder.AppendLine(statementSql.EndsWith(';') ? statementSql : statementSql + ";");

            if (statement.ResultShape is RelationalCompositeResultShape.Sentinel)
            {
                builder.AppendLine(_dialect.EmitSentinel(statement.Ordinal));
            }
        }

        // The epilogue restores what the prologue established. Like the prologue it emits no result set, so
        // it consumes no ordinal and the decoder's declared stream is unchanged.
        if (_dialect.CommandEpilogue is { } epilogue)
        {
            builder.AppendLine(epilogue);
        }

        _sealed = true;

        return new RelationalCompositeCommand(
            new RelationalCommand(builder.ToString().TrimEnd(), _parameters),
            _statements
        );
    }

    /// <summary>
    /// Fails the build when a statement after the capture re-observes the target instead of consuming the
    /// captured decision. This is the mechanical guarantee behind same-state correctness: each statement
    /// takes its own snapshot under READ COMMITTED, so a repeated predicate is a new observation that a
    /// concurrent insert can satisfy. A capture with a lookup source keeps the natural-key lookup in the
    /// source, so the guard also rejects a statement that repeats the whole source. Both checks match the
    /// captured text exactly: they catch reuse of the captured SQL, not a statement that rebuilds part of
    /// the lookup or renames its parameters.
    /// </summary>
    private void GuardAgainstFreshTargetRecheck(string label, string sql)
    {
        GuardAgainstRepeated(label, sql, "predicate", _capturedTargetPredicate);
        GuardAgainstRepeated(label, sql, "lookup source", _capturedLookupSource);
    }

    private void GuardAgainstRepeated(string label, string sql, string capturedPart, string? capturedSql)
    {
        if (capturedSql is null || !sql.Contains(capturedSql, StringComparison.Ordinal))
        {
            return;
        }

        throw new InvalidOperationException(
            $"Statement '{label}' repeats the captured target {capturedPart} '{capturedSql}'. "
                + "Statements after the capture must consume the carrier's captured expressions "
                + $"('{_dialect.Carrier.CapturedTargetIdExpression}' / "
                + $"'{_dialect.Carrier.CapturedTargetPresentPredicate}'), because each statement takes a "
                + "fresh snapshot and a repeated predicate can observe a target the lock never covered."
        );
    }

    private void GuardParameterBudget(string label, int parameterCount)
    {
        if (Fits(parameterCount))
        {
            return;
        }

        throw new InvalidOperationException(
            $"Statement '{label}' needs {parameterCount} parameters but only {RemainingParameterBudget} of "
                + $"{_budget.MaxParametersPerCommand} remain in this command. Seal the command and open the "
                + "next one instead of overflowing it."
        );
    }

    private void GuardParametersWereAllocated(string label, IReadOnlyList<RelationalParameter> parameters)
    {
        var unallocated = parameters.FirstOrDefault(parameter =>
            !Allocator.IssuedNames.Contains(parameter.Name.TrimStart('@'))
        );

        if (unallocated is not null)
        {
            throw new InvalidOperationException(
                $"Statement '{label}' binds parameter '{unallocated.Name}', which this command's allocator "
                    + "did not issue. Every parameter must be allocated through the builder's allocator so "
                    + "names cannot collide across co-batched statements or shadow a carrier variable."
            );
        }
    }
}
