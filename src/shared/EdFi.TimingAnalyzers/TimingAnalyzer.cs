// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace EdFi.TimingAnalyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TimingAnalyzer : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor _realTime = new(
        "EDFI1001",
        "Avoid real-time waits and deadlines in unit tests",
        "{0} uses real time and makes the test depend on scheduling. Await an explicit signal or advance controlled time.",
        "Reliability",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true
    );

    private static readonly DiagnosticDescriptor _bypassedClock = new(
        "EDFI1002",
        "Use the injected clock for timers",
        "{0} uses a system timer that can expire independently of the injected clock. Use the injected clock for this delay or deadline.",
        "Reliability",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true
    );

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [_realTime, _bypassedClock];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var options = start.Options.AnalyzerConfigOptionsProvider.GlobalOptions;
            bool isUnitProject =
                options.TryGetValue("build_property.MSBuildProjectName", out var name)
                && (
                    name.EndsWith(".Tests.Unit", StringComparison.Ordinal)
                    || name == "EdFi.DataManagementService.Backend.Tests.Common"
                );
            var analysis = new CompilationAnalysis(start.Compilation, isUnitProject);
            start.RegisterOperationAction(
                analysis.Analyze,
                OperationKind.Invocation,
                OperationKind.ObjectCreation
            );
        });
    }

    internal static IOperation? UnwrapIdentityConversions(IOperation? value)
    {
        while (value is IConversionOperation { Conversion.IsIdentity: true } conversion)
        {
            value = conversion.Operand;
        }
        return value;
    }

    private sealed class CompilationAnalysis
    {
        private const string Sleep = "Thread.Sleep";
        private const string CancelAfter = "CancellationTokenSource.CancelAfter";
        private readonly bool _isUnitProject;
        private readonly INamedTypeSymbol? _timeProvider;
        private readonly TimerProviderAnalysis _providers;
        private readonly INamedTypeSymbol? _timeSpan;
        private readonly IFieldSymbol? _infiniteTimeSpan;
        private readonly ImmutableDictionary<IMethodSymbol, string> _operations;

        public CompilationAnalysis(Compilation compilation, bool isUnitProject)
        {
            _isUnitProject = isUnitProject;
            _timeProvider = compilation.GetTypeByMetadataName("System.TimeProvider");
            _providers = new TimerProviderAnalysis(_timeProvider);
            _timeSpan = compilation.GetTypeByMetadataName("System.TimeSpan");
            _infiniteTimeSpan = compilation
                .GetTypeByMetadataName("System.Threading.Timeout")
                ?.GetMembers("InfiniteTimeSpan")
                .OfType<IFieldSymbol>()
                .FirstOrDefault();
            var token = compilation.GetTypeByMetadataName("System.Threading.CancellationToken");
            var operations = ImmutableDictionary.CreateBuilder<IMethodSymbol, string>(
                SymbolEqualityComparer.Default
            );

            var source = compilation.GetTypeByMetadataName("System.Threading.CancellationTokenSource");
            AddOverloads(
                compilation.GetTypeByMetadataName("System.Threading.Tasks.Task"),
                "Delay",
                "Task.Delay"
            );
            AddOverloads(source, WellKnownMemberNames.InstanceConstructorName, "CancellationTokenSource");
            AddOverloads(source, "CancelAfter", CancelAfter);
            AddOverloads(compilation.GetTypeByMetadataName("System.Threading.Thread"), "Sleep", Sleep);
            _operations = operations.ToImmutable();

            void AddOverloads(INamedTypeSymbol? type, string memberName, string operation)
            {
                if (type is null)
                {
                    return;
                }

                foreach (var method in type.GetMembers(memberName).OfType<IMethodSymbol>())
                {
                    // A duration can be followed by a provider, a cancellation token or both.
                    var parameters = method.Parameters;
                    int count = parameters.Length;
                    if (count > 1 && SymbolEqualityComparer.Default.Equals(parameters[count - 1].Type, token))
                    {
                        count--;
                    }

                    bool withProvider =
                        count == 2
                        && SymbolEqualityComparer.Default.Equals(parameters[1].Type, _timeProvider);
                    if (count != 1 && !withProvider)
                    {
                        continue;
                    }

                    var duration = parameters[0].Type;
                    if (
                        duration.SpecialType == SpecialType.System_Int32
                        || SymbolEqualityComparer.Default.Equals(duration, _timeSpan)
                    )
                    {
                        operations.Add(method, operation);
                    }
                }
            }
        }

        public void Analyze(OperationAnalysisContext context)
        {
            var (method, arguments) = context.Operation switch
            {
                IInvocationOperation call => (call.TargetMethod, call.Arguments),
                IObjectCreationOperation creation => (creation.Constructor, creation.Arguments),
                _ => default,
            };
            if (method is null || !_operations.TryGetValue(method, out var operation))
            {
                return;
            }

            var duration = arguments.FirstOrDefault(a => a.Parameter?.Ordinal == 0)?.Value;
            if (duration is null || IsInfinite(duration, context.CancellationToken))
            {
                return;
            }

            // CancelAfter supplies a new duration but keeps the timer provider chosen at construction.
            var expression = context.Operation.Syntax;
            if (
                operation == CancelAfter
                && context.Operation is IInvocationOperation reset
                && !CancellationSourceAnalysis.TryGetTimer(
                    reset,
                    context.CancellationToken,
                    out arguments,
                    out expression
                )
            )
            {
                return;
            }

            var provider = arguments
                .FirstOrDefault(a => SymbolEqualityComparer.Default.Equals(a.Parameter?.Type, _timeProvider))
                ?.Value;
            var rule = GetRule(context, operation, provider);
            if (rule is not null)
            {
                context.ReportDiagnostic(Diagnostic.Create(rule, expression.GetLocation(), operation));
            }
        }

        private DiagnosticDescriptor? GetRule(
            OperationAnalysisContext context,
            string operation,
            IOperation? provider
        )
        {
            if (provider is not null)
            {
                return _isUnitProject && _providers.UsesSystemTimer(provider, context.CancellationToken)
                    ? _realTime
                    : null;
            }

            if (operation != Sleep && ClockScope.HasClock(context, _timeProvider))
            {
                return _bypassedClock;
            }

            return _isUnitProject ? _realTime : null;
        }

        private bool IsInfinite(IOperation duration, CancellationToken cancellationToken)
        {
            var value = UnwrapIdentityConversions(duration);
            if (
                value is IConversionOperation
                {
                    IsImplicit: true,
                    Conversion.IsNumeric: true,
                    Type.SpecialType: SpecialType.System_Int32,
                    Operand.Type.SpecialType: SpecialType.System_SByte or SpecialType.System_Int16
                } toInt
            )
            {
                value = UnwrapIdentityConversions(toInt.Operand);
            }

            bool canFollowMilliseconds = value is not ILocalReferenceOperation;
            if (value is ILocalReferenceOperation { Local.IsConst: false } local)
            {
                value = UnwrapIdentityConversions(
                    TimerProviderAnalysis.UnchangedValue(local, cancellationToken)
                );
            }

            if (IsConstantMinusOne(value))
            {
                return true;
            }

            if (value is IFieldReferenceOperation field)
            {
                return SymbolEqualityComparer.Default.Equals(field.Field, _infiniteTimeSpan);
            }

            if (
                value is not IInvocationOperation { TargetMethod.Name: "FromMilliseconds" } factory
                || !SymbolEqualityComparer.Default.Equals(factory.TargetMethod.ContainingType, _timeSpan)
            )
            {
                return false;
            }

            // TimeSpan.FromMilliseconds can also accept a microsecond component.
            IOperation? milliseconds = null;
            foreach (var argument in factory.Arguments)
            {
                if (argument.Parameter?.Ordinal == 0)
                {
                    milliseconds = argument.Value;
                }
                else if (
                    argument.Parameter?.Ordinal != 1
                    || argument.Value.ConstantValue is not { HasValue: true, Value: 0L }
                )
                {
                    return false;
                }
            }

            if (milliseconds?.ConstantValue is { HasValue: true } constant)
            {
                return constant.Value is -1L or -1d;
            }

            // A local initialized with Timeout.Infinite widens to the factory parameter type.
            if (
                milliseconds is IConversionOperation { IsImplicit: true, Conversion.IsNumeric: true } widening
            )
            {
                milliseconds = widening.Operand;
            }

            // Follow at most one local, either the TimeSpan or its millisecond argument.
            return canFollowMilliseconds
                && UnwrapIdentityConversions(milliseconds) is ILocalReferenceOperation reference
                && IsConstantMinusOne(TimerProviderAnalysis.UnchangedValue(reference, cancellationToken));
        }

        private static bool IsConstantMinusOne(IOperation? value) =>
            value?.ConstantValue
                is { HasValue: true, Value: -1 or -1L or -1d or -1f or (short)-1 or (sbyte)-1 };
    }
}
