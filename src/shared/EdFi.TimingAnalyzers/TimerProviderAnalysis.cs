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

internal sealed class TimerProviderAnalysis(INamedTypeSymbol? timeProvider)
{
    private readonly IPropertySymbol? _system = timeProvider
        ?.GetMembers("System")
        .OfType<IPropertySymbol>()
        .FirstOrDefault();
    private readonly IMethodSymbol? _createTimer = timeProvider
        ?.GetMembers("CreateTimer")
        .OfType<IMethodSymbol>()
        .FirstOrDefault(m => m.IsVirtual && m.Parameters.Length == 4);

    public bool UsesSystemTimer(IOperation provider, CancellationToken cancellationToken)
    {
        var value = Resolve(provider, cancellationToken);
        if (IsSystem(value))
        {
            return true;
        }

        // Only a construction or a sealed type rules out a runtime subtype with its own timer.
        if (
            _createTimer is null
            || value.ConstantValue is { HasValue: true, Value: null }
            || (value is not IObjectCreationOperation && value.Type is not { IsSealed: true })
        )
        {
            return false;
        }

        // An override anywhere in the hierarchy can change how timers run. Hiding the method
        // or overriding timestamp reads leaves the framework's virtual timer in use.
        for (var type = value.Type; type is not null; type = type.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(type, timeProvider))
            {
                return true;
            }

            if (
                type.GetMembers(_createTimer.Name)
                    .OfType<IMethodSymbol>()
                    .Any(m => SymbolEqualityComparer.Default.Equals(m.OverriddenMethod, _createTimer))
            )
            {
                return false;
            }
        }

        return false;
    }

    private bool IsSystem(IOperation value) =>
        value is IPropertyReferenceOperation property
        && SymbolEqualityComparer.Default.Equals(property.Property, _system);

    private IOperation Resolve(IOperation value, CancellationToken cancellationToken)
    {
        while (true)
        {
            switch (value)
            {
                case IConversionOperation conversion
                    when conversion.Conversion.IsIdentity
                        || conversion.Conversion is { IsReference: true, IsImplicit: true }:
                    value = conversion.Operand;
                    break;
                case ILocalReferenceOperation local
                    when UnchangedInitializer(local, cancellationToken) is { } initializer:
                    value = initializer;
                    break;
                case ICoalesceOperation coalesce:
                    var left = Resolve(coalesce.Value, cancellationToken);
                    if (left.ConstantValue is { HasValue: true, Value: null })
                    {
                        value = coalesce.WhenNull;
                        break;
                    }
                    // Unless the left operand is definitely present, either clock could run.
                    return left is IObjectCreationOperation || IsSystem(left) ? left : coalesce;
                default:
                    return value;
            }
        }
    }

    internal static IOperation? UnchangedInitializer(
        ILocalReferenceOperation reference,
        CancellationToken cancellationToken
    )
    {
        var local = reference.Local;
        var declaration = local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken);
        // Only follow an earlier declarator so aliases always lead backwards, even within a statement.
        if (
            local.RefKind != RefKind.None
            || reference.SemanticModel is not { } model
            || declaration is not VariableDeclaratorSyntax { Initializer: not null }
            || declaration.Parent?.Parent is not LocalDeclarationStatementSyntax statement
            || declaration.Span.End > reference.Syntax.SpanStart
        )
        {
            return null;
        }

        // Writes outside the declaration include assignments inside callbacks and ref/out arguments.
        var flow = model.AnalyzeDataFlow(statement);
        if (
            flow is not { Succeeded: true }
            || flow.WrittenOutside.Contains(local, SymbolEqualityComparer.Default)
        )
        {
            return null;
        }

        // WrittenOutside excludes the entire statement. A later initializer can still
        // overwrite this local or pass it by reference.
        foreach (var sibling in statement.Declaration.Variables)
        {
            if (sibling.SpanStart < declaration.Span.End || sibling.Initializer is null)
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var siblingFlow = model.AnalyzeDataFlow(sibling.Initializer.Value);
            if (
                siblingFlow is not { Succeeded: true }
                || siblingFlow.WrittenInside.Contains(local, SymbolEqualityComparer.Default)
            )
            {
                return null;
            }
        }

        return (model.GetOperation(declaration, cancellationToken) as IVariableDeclaratorOperation)
            ?.Initializer
            ?.Value;
    }
}
