// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System;
using System.Collections.Immutable;
using System.Linq;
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

    private sealed class CompilationAnalysis
    {
        private const string Sleep = "Thread.Sleep";
        private readonly bool _isUnitProject;
        private readonly INamedTypeSymbol? _timeProvider;
        private readonly INamedTypeSymbol? _timeSpan;
        private readonly IFieldSymbol? _infiniteTimeSpan;
        private readonly ImmutableDictionary<IMethodSymbol, string> _operations;

        public CompilationAnalysis(Compilation compilation, bool isUnitProject)
        {
            _isUnitProject = isUnitProject;
            _timeProvider = compilation.GetTypeByMetadataName("System.TimeProvider");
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

            AddOverloads("System.Threading.Tasks.Task", "Delay", "Task.Delay");
            AddOverloads(
                "System.Threading.CancellationTokenSource",
                WellKnownMemberNames.InstanceConstructorName,
                "CancellationTokenSource"
            );
            AddOverloads("System.Threading.Thread", "Sleep", Sleep);
            _operations = operations.ToImmutable();

            void AddOverloads(string metadataName, string memberName, string operation)
            {
                var type = compilation.GetTypeByMetadataName(metadataName);
                if (type is null)
                {
                    return;
                }

                foreach (var method in type.GetMembers(memberName).OfType<IMethodSymbol>())
                {
                    // Implicit timers take a duration, optionally followed by a cancellation token.
                    var parameters = method.Parameters;
                    bool withToken =
                        parameters.Length == 2
                        && SymbolEqualityComparer.Default.Equals(parameters[1].Type, token);
                    if (parameters.Length != 1 && !withToken)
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
            if (duration is null || IsInfinite(duration))
            {
                return;
            }

            var rule =
                operation != Sleep && HasClockParameter(context) ? _bypassedClock
                : _isUnitProject ? _realTime
                : null;
            if (rule is not null)
            {
                context.ReportDiagnostic(
                    Diagnostic.Create(rule, context.Operation.Syntax.GetLocation(), operation)
                );
            }
        }

        private bool HasClockParameter(OperationAnalysisContext context)
        {
            var operation = context.Operation;
            var enclosing = operation.SemanticModel?.GetEnclosingSymbol(
                operation.Syntax.SpanStart,
                context.CancellationToken
            );
            return enclosing is IMethodSymbol method
                && method.Parameters.Any(p => SymbolEqualityComparer.Default.Equals(p.Type, _timeProvider));
        }

        private bool IsInfinite(IOperation duration)
        {
            if (duration.ConstantValue is { HasValue: true, Value: -1 })
            {
                return true;
            }

            if (duration is IFieldReferenceOperation field)
            {
                return SymbolEqualityComparer.Default.Equals(field.Field, _infiniteTimeSpan);
            }

            // TimeSpan.FromMilliseconds can also accept a microsecond component.
            return duration is IInvocationOperation { TargetMethod.Name: "FromMilliseconds" } factory
                && SymbolEqualityComparer.Default.Equals(factory.TargetMethod.ContainingType, _timeSpan)
                && factory.Arguments.All(a =>
                    a.Parameter?.Ordinal switch
                    {
                        0 => a.Value.ConstantValue is { HasValue: true, Value: -1L or -1d },
                        1 => a.Value.ConstantValue is { HasValue: true, Value: 0L },
                        _ => false,
                    }
                );
        }
    }
}
