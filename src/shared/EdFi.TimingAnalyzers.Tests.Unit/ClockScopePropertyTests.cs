// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using CsCheck;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace EdFi.TimingAnalyzers.Tests.Unit;

[TestFixture]
[Category("TimingAnalyzerProperty")]
public class Given_ClockScope_properties
{
    private sealed record Scenario(string Type, string Name, string Delay);

    private static readonly Gen<Scenario> _scenarios =
        from subtype in Gen.Bool
        from suffix in Gen.Int[0, 100]
        from milliseconds in Gen.Int[0, 1000]
        from asTimeSpan in Gen.Bool
        let duration = asTimeSpan ? $"TimeSpan.FromMilliseconds({milliseconds})" : milliseconds.ToString()
        select new Scenario(
            subtype ? "FakeTimeProvider" : "TimeProvider",
            $"clock{suffix}",
            $"Task.Delay({duration})"
        );

    [Test]
    public Task It_requires_a_clock_or_a_readable_property_on_a_parameter([Values] bool primary)
    {
        var scenarios =
            from clock in _scenarios
            from privateGetter in Gen.Bool
            from inherited in Gen.Bool
            select new
            {
                Clock = clock,
                Restricted = privateGetter ? "private" : "protected",
                Inherited = inherited,
            };

        return TimingAnalyzerTest.CheckPropertyAsync(scenarios, scenario =>
        {
            var (type, name, delay) = scenario.Clock;
            var snippet = new Snippet(delay);
            snippet.Append(
                $$"""
                class Options { public {{type}} Timer { get; set; } }
                class Restricted { public {{type}} Timer { {{scenario.Restricted}} get; set; } }
                class Derived : Options { }
                class Indirect { public Options Settings { get; } }
                """
            );

            Check("Direct", type, readable: true);
            Check("Readable", scenario.Inherited ? "Derived" : "Options", readable: true);
            Check("Hidden", "Restricted", readable: false);
            Check("TooDeep", "Indirect", readable: false);
            return snippet.VerifyAsync();

            void Check(string worker, string parameterType, bool readable)
            {
                string parameter = $"{parameterType} {name}";
                if (primary)
                {
                    snippet.Append($"class {worker}({parameter}) {{");
                    snippet.Delay("    Task Run() => ", readable);
                    snippet.Delay($"    Task Shadow(int {name}) => ", false);
                    snippet.CheckDetachedScopes();
                }
                else
                {
                    snippet.Append($"class {worker} {{");
                    snippet.Delay($"    static Task Run({parameter}) => ", readable);
                    snippet.Delay("    static Task Detached() => ", false);
                }
                snippet.Append("}");
            }
        });
    }

    [Test]
    public Task It_requires_a_usable_clock_in_each_arm_of_a_null_guard() =>
        TimingAnalyzerTest.CheckPropertyAsync(_scenarios, scenario =>
        {
            var (type, name, delay) = scenario;
            var snippet = new Snippet(delay);
            snippet.Append($"record Scope({type} Clock);");
            snippet.Append($"class Hidden {{ public {type} Clock {{ private get; set; }} }}");
            snippet.Append("class Worker {");
            Check("Direct", type, readable: true);
            Check("Wrapped", "Scope", readable: true);
            Check("Hidden", "Hidden", readable: false);
            Check("WithSpare", "Scope", readable: true, spare: true);
            snippet.Append("}");
            return snippet.VerifyAsync();

            void Check(string method, string parameterType, bool readable, bool spare = false)
            {
                string other = spare ? ", TimeProvider spare" : "";
                snippet.Append($"    static Task {method}({parameterType}? {name}{other}) {{");
                snippet.Delay($"        if ({name} is null) return ", hasClock: spare);
                snippet.Delay("        else return ", hasClock: readable || spare);
                snippet.Append("    }");
            }
        });

    [Test]
    public Task It_checks_instance_members_from_the_declaring_and_derived_types(
        [Values] bool property,
        [Values] bool privateAccess
    )
    {
        var scenarios =
            from clock in _scenarios
            from depth in Gen.Int[1, 3]
            from shadow in Gen.Bool
            select new
            {
                Clock = clock,
                Depth = depth,
                Shadow = shadow,
            };

        return TimingAnalyzerTest.CheckPropertyAsync(scenarios, scenario =>
        {
            var (type, name, delay) = scenario.Clock;
            var snippet = new Snippet(delay);
            string access = privateAccess ? "private" : "protected";
            snippet.Append("class Owner {");
            snippet.Append(
                property
                    ? $"    public {type} {name} {{ {access} get; set; }}"
                    : $"    {access} {type} {name};"
            );
            CheckInstance(readable: true);
            snippet.Append("}");

            string parent = "Owner";
            for (int i = 1; i < scenario.Depth; i++)
            {
                snippet.Append($"class Layer{i} : {parent} {{ }}");
                parent = $"Layer{i}";
            }
            snippet.Append($"class Worker : {parent} {{");
            CheckInstance(readable: !privateAccess);
            snippet.Append("}");
            return snippet.VerifyAsync();

            void CheckInstance(bool readable)
            {
                // Even a shadowed member can be read through 'this'.
                string parameter = scenario.Shadow ? $"int {name}" : "";
                snippet.Delay($"    Task Run({parameter}) => ", readable);
                snippet.CheckDetachedScopes();
            }
        });
    }

    public enum Callback
    {
        Lambda,
        LocalFunction,
    }

    [Test]
    public Task It_respects_static_boundaries_and_shadowing_in_callbacks(
        [Values] Callback callback,
        [Values] bool outerLocal
    )
    {
        var scenarios =
            from clock in _scenarios
            from staticInner in Gen.Bool
            from shadowWithClock in Gen.Bool
            select new
            {
                Clock = clock,
                StaticInner = staticInner,
                ShadowWithClock = shadowWithClock,
            };

        return TimingAnalyzerTest.CheckPropertyAsync(scenarios, scenario =>
        {
            var (type, name, delay) = scenario.Clock;
            var snippet = new Snippet(delay);
            string outer = outerLocal ? "" : $"{type} {name}";
            snippet.Append($"class Worker {{ static void Run({outer}) {{");
            if (outerLocal)
            {
                snippet.Append($"    {type} {name} = new FakeTimeProvider();");
            }

            Check("Capture", isStatic: false, "int", "value");
            Check("Shadow", isStatic: false, "int", name);
            Check("Detached", isStatic: true, "int", "value");
            Check("Own", isStatic: true, type, scenario.ShadowWithClock ? name : "own");
            snippet.Append("} }");
            return snippet.VerifyAsync();

            void Check(string method, bool isStatic, string parameterType, string parameterName)
            {
                string modifier = isStatic ? "static " : "";
                bool lambda = callback == Callback.Lambda;
                snippet.Append(
                    lambda
                        ? $"    Func<{parameterType}, Task> {method} = {modifier}{parameterName} => {{"
                        : $"    {modifier}Task {method}({parameterType} {parameterName}) {{"
                );

                bool canCapture = !isStatic && parameterName != name;
                bool hasClock = canCapture || parameterType == type;
                snippet.Delay("        _ = ", hasClock);

                string inner = scenario.StaticInner ? "static " : "";
                snippet.Delay(
                    lambda ? $"        {inner}Task Inner() => " : $"        Func<Task> Inner = {inner}() => ",
                    hasClock && !scenario.StaticInner
                );
                snippet.Append("        return Inner();");
                snippet.Append(lambda ? "    };" : "    }");
            }
        });
    }

    public enum Assignment
    {
        LambdaCapture,
        LocalFunctionCapture,
        OutParameter,
    }

    [Test]
    public Task It_requires_definite_assignment_on_every_path_to_the_delay([Values] Assignment target)
    {
        var scenarios =
            from clock in _scenarios
            from assignElse in Gen.Bool
            select new { Clock = clock, AssignElse = assignElse };

        return TimingAnalyzerTest.CheckPropertyAsync(scenarios, scenario =>
        {
            var (type, name, delay) = scenario.Clock;
            var snippet = new Snippet(delay);
            string assignment = $"{name} = new FakeTimeProvider();";
            snippet.Append("class Worker {");
            if (target == Assignment.OutParameter)
            {
                snippet.Append($"    static void Run(bool choose, out {type} {name}) {{");
            }
            else
            {
                snippet.Append($"    static void Run(bool choose) {{ {type} {name};");
                snippet.Append(
                    target == Assignment.LambdaCapture ? "    Action Invoke = () => {" : "    void Invoke() {"
                );
            }

            snippet.Delay("        _ = ", false);
            snippet.Append($"        if (choose) {{ {assignment}");
            snippet.Delay("            _ = ", true);
            snippet.Append("        }");
            if (scenario.AssignElse)
            {
                snippet.Append($"        else {{ {assignment} }}");
            }
            snippet.Delay("        _ = ", scenario.AssignElse);
            snippet.Append($"        {assignment}");
            snippet.Delay("        _ = ", true);

            if (target != Assignment.OutParameter)
            {
                snippet.Append(target == Assignment.LambdaCapture ? "    };" : "    }");
                snippet.Append("    Invoke();");
            }
            snippet.Append("    }\n}");
            return snippet.VerifyAsync();
        });
    }

    [Test]
    public Task It_matches_the_compiler_when_local_function_uses_and_clock_assignment_are_reordered()
    {
        var scenarios =
            from clock in _scenarios
            from conversion in Gen.OneOf(
                "Action action = Run;",
                "var action = (Action)Run;",
                "var action = new Action(Run);"
            )
            from statements in Gen.Shuffle(
                new[] { "Run();", conversion, $"{clock.Name} = new FakeTimeProvider();" }
            )
            from declaration in Gen.Int[0, statements.Length]
            select new
            {
                Clock = clock,
                Statements = statements,
                Declaration = declaration,
            };

        return TimingAnalyzerTest.CheckPropertyAsync(scenarios, scenario =>
        {
            var (type, name, delay) = scenario.Clock;
            string before =
                $"class Worker {{ static void Start() {{ {type} {name};\n"
                + string.Join("\n", scenario.Statements.Take(scenario.Declaration))
                + "\nvoid Run() => ";
            string after = string.Join("\n", scenario.Statements.Skip(scenario.Declaration)) + "\n} }";
            return VerifyClockReadAsync(before, name, delay, after);
        });
    }

    [Test]
    public Task It_checks_clock_reads_when_a_sibling_uses_the_local_function([Values] bool assignInTick)
    {
        var siblingUses = Gen.OneOf(
            "Tick();",
            "Action action = Tick; action();",
            "new Action(Tick)();",
            "clock = TimeProvider.System; Tick();"
        );
        return TimingAnalyzerTest.CheckPropertyAsync(siblingUses, use =>
            VerifyClockReadAsync(
                $$"""
                class Worker { static void Start() {
                    TimeProvider clock;
                    void Relay() { {{use}} }
                    Relay();
                    clock = TimeProvider.System;
                    void Tick() {
                        {{(assignInTick ? "clock = TimeProvider.System;" : "")}}
                """,
                "clock",
                "Task.Delay(1)",
                "} Tick(); } }"
            )
        );
    }

    private static readonly CSharpCompilation _clockRead = CSharpCompilation.Create(
        "ClockRead",
        references: [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
        options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
    );

    private static Task VerifyClockReadAsync(string before, string name, string delay, string after)
    {
        // Ask C# whether reading the clock in place of the delay would compile.
        var read = CSharpSyntaxTree.ParseText(
            $$"""
            using System;
            class FakeTimeProvider : TimeProvider { }
            {{before}}
            _ = {{name}};
            {{after}}
            """
        );
        var errors = _clockRead
            .AddSyntaxTrees(read)
            .GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToArray();
        errors.Should().NotContain(d => d.Id != "CS0165", "only the clock read can fail in {0}", read);

        var snippet = new Snippet(delay);
        snippet.Append(before);
        snippet.Delay("_ = ", hasClock: errors.Length == 0);
        snippet.Append(after);
        return snippet.VerifyAsync();
    }

    private sealed class Snippet
    {
        private readonly TimingSource _source = new();
        private readonly List<(string? Id, string Operation, TextSpan Span)> _expected = [];
        private readonly string _delay;

        public Snippet(string delay)
        {
            _delay = delay;
            _source.Append(
                """
                using System;
                using System.Threading.Tasks;
                using Microsoft.Extensions.Time.Testing;
                """
            );
        }

        public void Append(string text) => _source.Append($"\n{text}");

        public void CheckDetachedScopes()
        {
            Delay("    static Task Detached() => ", false);
            Delay("    class Nested { Task Run() => ", false);
            Append("    }");
        }

        public void Delay(string prefix, bool hasClock)
        {
            Append(prefix);
            var span = _source.Append(_delay);
            _source.Append(";");
            _expected.Add((hasClock ? "EDFI1002" : "EDFI1001", "Task.Delay", span));
        }

        public async Task VerifyAsync()
        {
            await _source.VerifyAsync("Worker.Tests.Unit", _expected.ToArray());
            await _source.VerifyAsync("Worker", _expected.Where(o => o.Id == "EDFI1002").ToArray());
        }
    }
}
