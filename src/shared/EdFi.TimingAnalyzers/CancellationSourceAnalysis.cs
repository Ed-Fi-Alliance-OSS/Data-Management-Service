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

        // C# enforces definite assignment for uninitialized locals. An assignment used as
        // the receiver produces its value at the end of the expression.
        if (initializer is null || value is null || value.Syntax.Span.End <= receiver.Syntax.Span.End)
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

    private static bool ReachesNextIteration(
        VariableDeclaratorSyntax declaration,
        IOperation receiver,
        IOperation value
    )
    {
        if (
            value.Parent?.Parent is not IExpressionStatementOperation assignment
            || receiver.SemanticModel is not { } model
        )
        {
            return false;
        }

        var statement = EnclosingStatement(assignment);
        if (
            statement.Parent is IBlockOperation
            {
                Parent: IConditionalOperation,
                Syntax: BlockSyntax arm
            } block
        )
        {
            // The other arm can fall through even when the assignment always exits the loop.
            // A reset inside the null guard cannot see a source retained from the previous pass.
            if (
                arm.Span.Contains(receiver.Syntax.Span)
                || statement.Syntax is not StatementSyntax write
                || !CanReachEndOrContinue(write, arm)
            )
            {
                return false;
            }
            statement = block;
        }

        // The null arm can initialize the source for the next pass, even when the reset
        // appears first in "if (source is not null) ... else ...".
        if (
            statement.Parent is IConditionalOperation { Condition: IIsPatternOperation test } guard
            && test.Value is ILocalReferenceOperation tested
            && receiver is ILocalReferenceOperation source
            && SymbolEqualityComparer.Default.Equals(tested.Local, source.Local)
            && (
                (guard.WhenFalse is null && IsNull(test.Pattern))
                || (
                    guard.WhenFalse == statement
                    && test.Pattern is INegatedPatternOperation negated
                    && IsNull(negated.Pattern)
                    && guard.WhenTrue.Syntax.Span.Contains(receiver.Syntax.Span)
                )
            )
        )
        {
            statement = EnclosingStatement(guard);
        }

        // Analyze a range of sibling statements in the loop body only when the local survives the pass.
        if (
            statement.Syntax is not StatementSyntax start
            || statement.Parent
                is not IBlockOperation { Syntax: BlockSyntax body, Parent: ILoopOperation loop }
            || receiver.Syntax.FirstAncestorOrSelf<StatementSyntax>() is not { } reset
            || !body.Span.Contains(reset.Span)
            || body.Span.Contains(declaration.Span)
            || loop is IWhileLoopOperation { Condition.ConstantValue: { HasValue: true, Value: false } }
        )
        {
            return false;
        }

        return IsReachable(reset) && CanReachEndOrContinue(start, body);

        bool CanReachEndOrContinue(StatementSyntax first, BlockSyntax scope)
        {
            var flow = model.AnalyzeControlFlow(first, scope.Statements.Last());
            // The outer range includes the entire guard, including any continue before the write.
            return flow is { Succeeded: true, StartPointIsReachable: true }
                && (
                    flow.EndPointIsReachable
                    || flow.ExitPoints.OfType<ContinueStatementSyntax>()
                        .Any(exit => exit.SpanStart >= value.Syntax.Span.End && IsReachable(exit))
                );
        }

        bool IsReachable(StatementSyntax statement) =>
            model.AnalyzeControlFlow(statement) is { Succeeded: true, StartPointIsReachable: true };

        static bool IsNull(IPatternOperation pattern) =>
            pattern is IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } };

        static IOperation EnclosingStatement(IOperation statement)
        {
            while (
                statement.Parent is IBlockOperation { Operations.Length: 1, Parent: not ILoopOperation } block
            )
            {
                statement = block;
            }
            return statement;
        }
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
