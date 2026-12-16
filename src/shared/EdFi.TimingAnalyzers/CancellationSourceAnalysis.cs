// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Generic;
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

        // C# enforces definite assignment for uninitialized locals.
        if (
            !initializedToNull
            || value is null
            || (value.Syntax.Span.End <= receiver.Syntax.Span.End && CanReachInSamePass(value, receiver))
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

    private static IEnumerable<(IConditionalOperation Guard, IOperation Arm)> EnclosingArms(
        IOperation operation,
        SyntaxNode? scope = null
    )
    {
        for (var arm = operation; arm.Parent is { } parent; arm = parent)
        {
            if (scope is not null && !scope.Span.Contains(parent.Syntax.Span))
            {
                yield break;
            }
            if (
                parent is IConditionalOperation { Syntax: IfStatementSyntax } guard
                && arm.Syntax is StatementSyntax
            )
            {
                yield return (guard, arm);
            }
        }
    }

    private static bool CanReachInSamePass(IOperation value, IOperation receiver)
    {
        foreach (var (guard, arm) in EnclosingArms(value))
        {
            if (arm.Syntax.Span.Contains(receiver.Syntax.Span))
            {
                break;
            }
            if (guard.Syntax.Span.Contains(receiver.Syntax.Span))
            {
                return false;
            }

            // The common tail can be reachable even when the arm containing the allocation exits.
            // Only plain blocks are transparent. A break, for example, can reach a reset after a loop.
            var block = guard.Syntax.Parent as BlockSyntax;
            while (block?.Parent is BlockSyntax outer)
            {
                block = outer;
            }
            if (
                block?.Span.Contains(receiver.Syntax.Span) == true
                && receiver.SemanticModel?.AnalyzeControlFlow(arm.Syntax)
                    is { Succeeded: true, EndPointIsReachable: false } flow
                && !flow.ExitPoints.OfType<GotoStatementSyntax>().Any()
            )
            {
                return false;
            }
        }
        return true;
    }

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
            body = body.Parent;
        }

        if (
            body.Parent is not ILoopOperation loop
            || loop.Body != body
            || !body.Syntax.Span.Contains(reset.Span)
            || body.Syntax.Span.Contains(declaration.Span)
            || IsSinglePass(loop, model)
            || EnclosingArms(receiver, body.Syntax)
                .Any(path => MatchesReceiverNullArm(path.Guard, path.Arm, receiver) == true)
            || EnclosingArms(assignment, body.Syntax).Any(path => !CanInitialize(path.Guard, path.Arm))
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

        bool CanInitialize(IConditionalOperation guard, IOperation arm)
        {
            if (MatchesReceiverNullArm(guard, arm, receiver) is { } matches)
            {
                return matches && !arm.Syntax.Span.Contains(receiver.Syntax.Span);
            }

            // An unguarded reset before the assignment can run again even if the condition is invariant.
            if (receiver.Syntax.Span.End <= guard.Syntax.SpanStart)
            {
                return reset.Parent == guard.Syntax.Parent;
            }

            // An invariant guard can run the same reset and write again on the next pass.
            if (arm.Syntax.Span.Contains(receiver.Syntax.Span))
            {
                return reset.Parent == arm.Syntax
                    && write.Parent == arm.Syntax
                    && reset.Span.End <= write.SpanStart
                    && !CanChangeInLoop(guard.Condition, loop);
            }

            // To reach an opposite arm (or a common tail skipped by continue), the guard must be able to change.
            return CanChangeInLoop(guard.Condition, loop);
        }
    }

    // A null result denotes a different kind of condition. A null check on some other
    // local provides no evidence that this assignment can initialize the receiver.
    private static bool? MatchesReceiverNullArm(
        IConditionalOperation guard,
        IOperation arm,
        IOperation receiver
    )
    {
        if (guard.Condition is not IIsPatternOperation test)
        {
            return null;
        }
        var pattern = test.Pattern is INegatedPatternOperation negated ? negated.Pattern : test.Pattern;
        if (pattern is not IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } })
        {
            return null;
        }
        var nullArm = test.Pattern is INegatedPatternOperation ? guard.WhenFalse : guard.WhenTrue;
        return arm == nullArm
            && test.Value is ILocalReferenceOperation tested
            && receiver is ILocalReferenceOperation source
            && SymbolEqualityComparer.Default.Equals(tested.Local, source.Local);
    }

    private static bool CanChangeInLoop(IOperation condition, ILoopOperation loop)
    {
        // A call or property can supply a new result on every pass. For pure local expressions,
        // look for writes to their inputs in the body or the parts of the header that repeat.
        static bool IsLocalExpression(IOperation op) =>
            op switch
            {
                ILocalReferenceOperation local => local.Local.RefKind == RefKind.None,
                IParameterReferenceOperation parameter => parameter.Parameter.RefKind == RefKind.None,
                IUnaryOperation unary => unary.OperatorMethod is null,
                IBinaryOperation binary => binary.OperatorMethod is null,
                IConversionOperation conversion => conversion.OperatorMethod is null,
                IIsPatternOperation
                or IConstantPatternOperation
                or INegatedPatternOperation
                or IRelationalPatternOperation => true,
                _ => op.ConstantValue.HasValue,
            };
        if (!condition.DescendantsAndSelf().All(IsLocalExpression))
        {
            return true;
        }
        var model = condition.SemanticModel!;
        var read = model.AnalyzeDataFlow(condition.Syntax);
        if (
            read is not { Succeeded: true }
            || read.Captured.Intersect(read.ReadInside, SymbolEqualityComparer.Default).Any()
        )
        {
            return true;
        }
        bool WritesInput(IOperation region) =>
            model.AnalyzeDataFlow(region.Syntax) is not { Succeeded: true } flow
            || read.ReadInside.Intersect(flow.WrittenInside, SymbolEqualityComparer.Default).Any();

        return loop is IForLoopOperation counted
            ? WritesInput(counted.Body)
                || (counted.Condition is not null && WritesInput(counted.Condition))
                || counted.AtLoopBottom.Any(WritesInput)
            : WritesInput(loop);
    }

    private static bool IsSinglePass(ILoopOperation loop, SemanticModel model)
    {
        if (loop is IWhileLoopOperation { Condition.ConstantValue: { Value: false } })
        {
            return true;
        }
        // For an ordinary counting loop only exclude another pass when its upper bound rules it out.
        if (
            loop is not IForLoopOperation { Locals.Length: 1, AtLoopBottom.Length: 1 } counted
            || counted.Condition
                is not IBinaryOperation
                {
                    LeftOperand: ILocalReferenceOperation index,
                    RightOperand.ConstantValue: { Value: int limit }
                } comparison
            || comparison.OperatorKind
                is not (BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual)
            || !SymbolEqualityComparer.Default.Equals(index.Local, counted.Locals[0])
            || index.Local.Type.SpecialType != SpecialType.System_Int32
            || counted.Syntax is not ForStatementSyntax { Declaration: { } declaration }
            || declaration.Variables[0].Initializer?.Value is not { } initializer
            || model.GetConstantValue(initializer) is not { Value: int start and < int.MaxValue }
        )
        {
            return false;
        }
        int next = start + 1;
        bool pastEnd = comparison.OperatorKind == BinaryOperatorKind.LessThan ? next >= limit : next > limit;
        var update = (counted.AtLoopBottom[0] as IExpressionStatementOperation)?.Operation;
        return pastEnd
            && update
                is IIncrementOrDecrementOperation
                {
                    Kind: OperationKind.Increment,
                    Target: ILocalReferenceOperation incremented
                }
            && SymbolEqualityComparer.Default.Equals(incremented.Local, index.Local)
            && model.AnalyzeDataFlow(counted.Body.Syntax) is { Succeeded: true } bodyFlow
            && !bodyFlow.WrittenInside.Contains(index.Local, SymbolEqualityComparer.Default);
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
