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
        IOperation use,
        CancellationToken cancellationToken,
        bool forClockAvailability = false
    )
    {
        if (parameter.RefKind != RefKind.None || use.SemanticModel is not { } model)
        {
            return false;
        }

        for (var arm = use; arm.Parent is { } parent; arm = parent)
        {
            // A callback may execute outside the guarded block.
            if (parent is IAnonymousFunctionOperation or ILocalFunctionOperation)
            {
                return false;
            }
            if (
                parent
                    is not IConditionalOperation
                    {
                        Condition: IIsPatternOperation { Value: IParameterReferenceOperation tested } test
                    } guard
                || !SymbolEqualityComparer.Default.Equals(tested.Parameter, parameter)
            )
            {
                continue;
            }

            var pattern = test.Pattern is INegatedPatternOperation negated ? negated.Pattern : test.Pattern;
            var nullArm = test.Pattern is INegatedPatternOperation ? guard.WhenFalse : guard.WhenTrue;
            if (
                arm != nullArm
                || pattern
                    is not IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } }
            )
            {
                continue;
            }

            // Reject writes anywhere in the body, including through aliases and callbacks.
            var function = parameter
                .ContainingSymbol.DeclaringSyntaxReferences.FirstOrDefault()
                ?.GetSyntax(cancellationToken);
            SyntaxNode? body = function?.ChildNodes().OfType<BlockSyntax>().FirstOrDefault();
            // Only clock availability uses expression bodies. Keep explicit provider resolution block-only.
            if (body is null && forClockAvailability)
            {
                body = function switch
                {
                    MethodDeclarationSyntax method => method.ExpressionBody?.Expression,
                    LocalFunctionStatementSyntax local => local.ExpressionBody?.Expression,
                    LambdaExpressionSyntax lambda => lambda.ExpressionBody,
                    _ => null,
                };
            }

            if (body is null || body.SyntaxTree != model.SyntaxTree || !NoWritesInside(body))
            {
                return false;
            }

            // An initializer callback can change the parameter before the fallback is evaluated.
            // Check this only for explicit providers to avoid introducing EDFI1002 at implicit timers.
            return forClockAvailability
                || function is not ConstructorDeclarationSyntax { Initializer: { } initializer }
                || NoWritesInside(initializer);
        }
        return false;

        bool NoWritesInside(SyntaxNode region) =>
            model.AnalyzeDataFlow(region) is { Succeeded: true } flow
            && !flow.WrittenInside.Contains(parameter, SymbolEqualityComparer.Default);
    }
}
