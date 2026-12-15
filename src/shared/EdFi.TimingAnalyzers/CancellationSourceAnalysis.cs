// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace EdFi.TimingAnalyzers;

internal static class CancellationSourceAnalysis
{
    public static bool TryGetTimer(
        IInvocationOperation reset,
        CancellationToken cancellationToken,
        out ImmutableArray<IArgumentOperation> arguments,
        out SyntaxNode expression
    )
    {
        expression = reset.Syntax;
        var origin = reset.Instance;
        if (
            origin is IConditionalAccessInstanceOperation
            && reset.Parent is IConditionalAccessOperation access
        )
        {
            expression = access.Syntax;
            origin = access.Operation;
        }

        origin = TimingAnalyzer.UnwrapIdentityConversions(origin);
        origin = origin switch
        {
            ILocalReferenceOperation local => SingleDefinition(local.Local, origin, cancellationToken),
            IAssignmentOperation { Target: ILocalReferenceOperation target } => SingleDefinition(
                target.Local,
                origin,
                cancellationToken
            ),
            _ => origin,
        };

        origin = TimingAnalyzer.UnwrapIdentityConversions(origin);
        // Roslyn wraps a target-typed new in an implicit conversion.
        if (origin is IConversionOperation { IsImplicit: true, OperatorMethod: null } conversion)
        {
            origin = conversion.Operand;
        }

        var sourceType = reset.TargetMethod.ContainingType;
        arguments = origin switch
        {
            IObjectCreationOperation creation
                when SymbolEqualityComparer.Default.Equals(creation.Type, sourceType) => creation.Arguments,
            // A linked source schedules its resets independently of the input tokens.
            IInvocationOperation { TargetMethod.Name: "CreateLinkedTokenSource" } linked
                when SymbolEqualityComparer.Default.Equals(linked.TargetMethod.ContainingType, sourceType) =>
            [],
            _ => default,
        };
        return !arguments.IsDefault;
    }

    private static IOperation? SingleDefinition(
        ILocalSymbol local,
        IOperation receiver,
        CancellationToken cancellationToken
    )
    {
        if (
            local.RefKind != RefKind.None
            || local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken)
                is not VariableDeclaratorSyntax syntax
            || receiver.SemanticModel?.GetOperation(syntax, cancellationToken)
                is not IVariableDeclaratorOperation declaration
        )
        {
            return null;
        }

        var initializer = declaration.Initializer?.Value;
        bool initializedToNull = initializer?.ConstantValue is { HasValue: true, Value: null };
        var value = initializedToNull ? null : initializer;

        // Inspect the declaring block, including writes in callbacks and after the capture.
        IOperation scope = declaration;
        while (scope is not IBlockOperation && scope.Parent is { } parent)
        {
            scope = parent;
        }
        foreach (var use in scope.Descendants().OfType<ILocalReferenceOperation>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!SymbolEqualityComparer.Default.Equals(use.Local, local))
            {
                continue;
            }
            if (EscapesByReference(use))
            {
                return null;
            }

            // A local on the left of a deconstruction is nested inside one or more tuples.
            IOperation target = use;
            while (target.Parent is ITupleOperation tuple)
            {
                target = tuple;
            }
            if (target.Parent is not IAssignmentOperation assignment || assignment.Target != target)
            {
                continue;
            }

            bool assignsSource =
                assignment is ISimpleAssignmentOperation { IsRef: false }
                || (initializedToNull && assignment is ICoalesceAssignmentOperation);
            if (value is not null || !assignsSource)
            {
                return null;
            }
            value = assignment.Value;
        }

        // C# enforces definite assignment for uninitialized locals. For a null initializer,
        // an earlier write can only reach the opposite arm on a later pass.
        if (
            !initializedToNull
            || value is null
            || (value.Syntax.Span.End <= receiver.Syntax.Span.End && !InOppositeArms(value, receiver))
        )
        {
            return value;
        }

        // A callback declared before the assignment can run afterward.
        var callback = receiver
            .Syntax.Ancestors()
            .FirstOrDefault(node =>
                node is LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax
            );
        if (callback is not null && !callback.Span.Contains(value.Syntax.Span))
        {
            return value;
        }

        return ReachesNextIteration(syntax, receiver, value) ? value : null;
    }

    private static bool InOppositeArms(IOperation value, IOperation receiver) =>
        value
            .Syntax.Ancestors()
            .OfType<IfStatementSyntax>()
            .Any(guard =>
                guard.Statement.Span.Contains(value.Syntax.Span)
                && guard.Else?.Statement.Span.Contains(receiver.Syntax.Span) == true
            );

    private static bool ReachesNextIteration(
        VariableDeclaratorSyntax declaration,
        IOperation receiver,
        IOperation value
    )
    {
        if (
            value.Parent?.Parent
                is not IExpressionStatementOperation { Syntax: StatementSyntax write } assignment
            || receiver.Syntax.FirstAncestorOrSelf<StatementSyntax>() is not { } reset
            || receiver.SemanticModel is not { } model
        )
        {
            return false;
        }

        IOperation body = assignment;
        while (body.Parent is IBlockOperation or IConditionalOperation)
        {
            if (body.Parent is IConditionalOperation guard && !CanInitialize(guard, body, receiver))
            {
                return false;
            }
            body = body.Parent;
        }

        if (
            body.Parent is not ILoopOperation loop
            || loop.Body != body
            || !body.Syntax.Span.Contains(reset.Span)
            || body.Syntax.Span.Contains(declaration.Span)
            || loop is IWhileLoopOperation { Condition.ConstantValue: { HasValue: true, Value: false } }
            || !IsReachable(write)
            || !IsReachable(reset)
        )
        {
            return false;
        }

        // Follow only the statements after the write in its arm, then the common tail
        // after the guard. A continue in the other arm cannot carry this assignment.
        for (IOperation? step = assignment; step is not null && step != body; step = step.Parent)
        {
            if (step.Syntax is not StatementSyntax { Parent: BlockSyntax block } current)
            {
                continue;
            }
            int next = block.Statements.IndexOf(current) + 1;
            if (next == block.Statements.Count)
            {
                continue;
            }
            var flow = model.AnalyzeControlFlow(block.Statements[next], block.Statements.Last());
            if (flow is not { Succeeded: true, StartPointIsReachable: true })
            {
                return false;
            }
            if (flow.ExitPoints.OfType<ContinueStatementSyntax>().Any(IsReachable))
            {
                return true;
            }
            if (!flow.EndPointIsReachable)
            {
                return false;
            }
        }
        return true;

        bool IsReachable(StatementSyntax statement) =>
            model.AnalyzeControlFlow(statement) is { Succeeded: true, StartPointIsReachable: true };
    }

    private static bool CanInitialize(IConditionalOperation guard, IOperation arm, IOperation receiver)
    {
        if (guard.Condition is IIsPatternOperation test)
        {
            var pattern = test.Pattern is INegatedPatternOperation negated ? negated.Pattern : test.Pattern;
            if (pattern is IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } })
            {
                var nullArm = test.Pattern is INegatedPatternOperation ? guard.WhenFalse : guard.WhenTrue;
                return arm == nullArm
                    && !arm.Syntax.Span.Contains(receiver.Syntax.Span)
                    && test.Value is ILocalReferenceOperation tested
                    && receiver is ILocalReferenceOperation source
                    && SymbolEqualityComparer.Default.Equals(tested.Local, source.Local);
            }
        }

        // An earlier write under a different condition (e.g. i == 0) can still
        // reach a reset in the else arm on a subsequent iteration.
        return guard.WhenTrue == arm && guard.WhenFalse?.Syntax.Span.Contains(receiver.Syntax.Span) == true;
    }

    private static bool EscapesByReference(ILocalReferenceOperation use)
    {
        // Parentheses and a null-forgiving operator can separate the name from ref or out.
        var syntax = use.Syntax;
        while (syntax.Parent is ParenthesizedExpressionSyntax or PostfixUnaryExpressionSyntax)
        {
            syntax = syntax.Parent;
        }
        return syntax.Parent is RefExpressionSyntax
            || (syntax.Parent is ArgumentSyntax argument && argument.RefKindKeyword != default);
    }
}
