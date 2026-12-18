// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using CsCheck;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Time.Testing;

namespace EdFi.TimingAnalyzers.Tests.Unit;

internal static class TimingAnalyzerTest
{
    private static readonly MetadataReference[] _references = (
        (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!
    )
        .Split(Path.PathSeparator)
        .Append(typeof(FakeTimeProvider).Assembly.Location)
        .DistinctBy(Path.GetFileName)
        .Select(path => MetadataReference.CreateFromFile(path))
        .ToArray();

    public static Task CheckPropertyAsync<T>(Gen<T> scenarios, Func<T, Task> verify) =>
        scenarios.SampleAsync(verify, iter: 25, threads: 1, print: scenario =>
            JsonSerializer.Serialize(scenario)
        );

    public static Task VerifyAsync(
        string projectName,
        string source,
        params (string Id, string Operation, string Expression)[] expected
    ) =>
        VerifyAsync(
            projectName,
            source,
            expected.Select(e =>
                (
                    e.Id,
                    e.Operation,
                    new TextSpan(source.IndexOf(e.Expression, StringComparison.Ordinal), e.Expression.Length)
                )
            )
        );

    public static async Task VerifyAsync(
        string projectName,
        string source,
        IEnumerable<(string Id, string Operation, TextSpan Span)> expected
    )
    {
        // Keep the assembly name and linked file path independent of the compiling project.
        var tree = CSharpSyntaxTree.ParseText(source, path: "Shared/Helper.cs");
        var compilation = CSharpCompilation.Create(
            "LinkedSource",
            [tree],
            _references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        compilation.GetDiagnostics().Should().NotContain(d => d.Severity == DiagnosticSeverity.Error);

        var options = new AnalyzerOptions([], new ProjectOptions(projectName));
        var diagnostics = await compilation
            .WithAnalyzers([new TimingAnalyzer()], options)
            .GetAnalyzerDiagnosticsAsync();
        diagnostics.Should().NotContain(d => d.Id == "AD0001" || d.Id == "AD0002");

        // A direct construction and its CancelAfter call can start at the same character.
        var orderedExpected = expected.OrderBy(e => e.Span.Start).ThenBy(e => e.Span.Length).ToArray();
        diagnostics.Should().HaveCount(orderedExpected.Length);
        var orderedActual = diagnostics
            .OrderBy(d => d.Location.SourceSpan.Start)
            .ThenBy(d => d.Location.SourceSpan.Length)
            .ToArray();
        for (int i = 0; i < orderedExpected.Length; i++)
        {
            var (id, operation, span) = orderedExpected[i];
            var diagnostic = orderedActual[i];
            diagnostic.Id.Should().Be(id);
            diagnostic.Descriptor.IsEnabledByDefault.Should().BeTrue();
            diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
            diagnostic.Location.SourceTree.Should().BeSameAs(tree);
            diagnostic.Location.SourceSpan.Should().Be(span);
            var expectedMessage =
                id == "EDFI1001"
                    ? $"{operation} uses real time and makes the test depend on scheduling. Await an explicit signal or advance controlled time."
                    : $"{operation} uses a system timer that can expire independently of the injected clock. Use the injected clock for this delay or deadline.";
            diagnostic.GetMessage().Should().Be(expectedMessage);
        }
    }

    private sealed class ProjectOptions(string projectName) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Options(projectName);

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => Options.Empty;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => Options.Empty;
    }

    private sealed class Options(string? projectName) : AnalyzerConfigOptions
    {
        public static Options Empty { get; } = new(null);

        public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value)
        {
            value = key == "build_property.MSBuildProjectName" ? projectName : null;
            return value is not null;
        }
    }
}
