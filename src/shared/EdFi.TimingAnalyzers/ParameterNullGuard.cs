// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace EdFi.TimingAnalyzers;

internal static class ParameterNullGuard
{
    public static bool ProvesNull(
        IParameterSymbol parameter,
        IOperation call,
        CancellationToken cancellationToken
    )
    {
        if (parameter.RefKind != RefKind.None || call.SemanticModel is not { } model)
        {
            return false;
        }

        // Only a direct use in the first guarded statement can use this fact.
        var arm = call.Parent;
        if (arm is IAwaitOperation or ISimpleAssignmentOperation { Target: IDiscardOperation })
        {
            arm = arm.Parent;
        }
        // Roslyn wraps a target-typed new() in an implicit conversion.
        if (
            call is IObjectCreationOperation
            && arm is IConversionOperation { IsImplicit: true, OperatorMethod: null }
        )
        {
            arm = arm.Parent;
        }
        if (
            arm is IVariableInitializerOperation
            && arm.Parent?.Parent?.Parent is IVariableDeclarationGroupOperation group
        )
        {
            arm = group.Parent is IUsingOperation or IUsingDeclarationOperation ? group.Parent : group;
        }
        else if (arm is not (IReturnOperation or IExpressionStatementOperation or IUsingOperation))
        {
            return false;
        }
        if (arm.Parent is IBlockOperation block && block.Operations.FirstOrDefault() == arm)
        {
            arm = block;
        }
        if (
            arm.Parent
                is not IConditionalOperation
                {
                    Condition: IIsPatternOperation { Value: IParameterReferenceOperation tested } test
                } guard
            || !SymbolEqualityComparer.Default.Equals(tested.Parameter, parameter)
        )
        {
            return false;
        }

        var pattern = test.Pattern is INegatedPatternOperation negated ? negated.Pattern : test.Pattern;
        var nullArm = test.Pattern is INegatedPatternOperation ? guard.WhenFalse : guard.WhenTrue;
        if (
            arm != nullArm
            || pattern
                is not IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } }
        )
        {
            return false;
        }

        // A write through an alias or callback could change the parameter during argument evaluation.
        var function = parameter
            .ContainingSymbol.DeclaringSyntaxReferences.FirstOrDefault()
            ?.GetSyntax(cancellationToken);
        return function?.ChildNodes().OfType<BlockSyntax>().FirstOrDefault() is { } body
            && body.SyntaxTree == model.SyntaxTree
            && model.AnalyzeDataFlow(body) is { Succeeded: true } flow
            && !flow.WrittenInside.Contains(parameter, SymbolEqualityComparer.Default);
    }
}
