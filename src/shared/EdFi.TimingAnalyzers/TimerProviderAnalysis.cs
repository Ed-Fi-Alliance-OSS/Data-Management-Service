// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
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
            || IsNullConstant(value)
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

    private static bool IsNullConstant(IOperation value) =>
        value.ConstantValue is { HasValue: true, Value: null };

    private static IOperation UnwrapConversions(IOperation value)
    {
        while (
            value is IConversionOperation conversion
            && (
                conversion.Conversion.IsIdentity
                || conversion.Conversion is { IsReference: true, IsImplicit: true }
                // Roslyn wraps target-typed new() in a separate implicit conversion.
                || conversion is { IsImplicit: true, OperatorMethod: null, Operand: IObjectCreationOperation }
            )
        )
        {
            value = conversion.Operand;
        }
        return value;
    }

    private IOperation Resolve(IOperation value, CancellationToken cancellationToken)
    {
        while (true)
        {
            value = UnwrapConversions(value);
            switch (value)
            {
                case ILocalReferenceOperation local
                    when LocalValue.Unchanged(local, cancellationToken) is { } assigned:
                    // A later assignment must resolve directly so alias chains always lead backwards.
                    if (assigned.Syntax.Span.End > local.Syntax.SpanStart)
                    {
                        var direct = UnwrapConversions(assigned);
                        return
                            direct is IObjectCreationOperation || IsSystem(direct) || IsNullConstant(direct)
                            ? direct
                            : local;
                    }
                    value = assigned;
                    break;
                case ICoalesceOperation coalesce:
                    var left = Resolve(coalesce.Value, cancellationToken);
                    if (
                        IsNullConstant(left)
                        || (
                            coalesce.Value is IParameterReferenceOperation parameter
                            && ParameterNullGuard.ProvesNull(parameter.Parameter, coalesce, cancellationToken)
                        )
                    )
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

    internal static bool IsKnownNull(ILocalSymbol local, IOperation use, CancellationToken cancellationToken)
    {
        var value = LocalValue.Unchanged(local, use, cancellationToken, allowNullAssignmentInCallback: true);
        while (value is not null)
        {
            value = UnwrapConversions(value);
            if (IsNullConstant(value))
            {
                return true;
            }

            // A single assignment can follow a local function that reads it. Only follow aliases backwards.
            if (value is not ILocalReferenceOperation alias || alias.Syntax.SpanStart >= use.Syntax.SpanStart)
            {
                return false;
            }

            use = alias;
            value = LocalValue.Unchanged(alias, cancellationToken);
        }

        return false;
    }
}
