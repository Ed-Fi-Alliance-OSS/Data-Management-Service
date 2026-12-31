// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using ClaimsMergeModel;

int sequences = args.Length > 0 ? int.Parse(args[0]) : 20_000;
int seed = args.Length > 1 ? int.Parse(args[1]) : 1;
bool asExpected = true;

using RealComposer composer = new();

// None = all the rules of the design. For the others, the invariants must find an error.
foreach (Rule without in Enum.GetValues<Rule>())
{
    MergeModel model = new(composer, without);
    List<Violation> violations = [];
    int run = 0;
    int saved = 0;
    int refused = 0;

    Parallel.For(
        0,
        sequences,
        new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) },
        (i, loop) =>
        {
            Scenario scenario = new(unchecked(seed * 1_000_003 + i), composer, model);
            IReadOnlyList<Violation> found = scenario.Run();
            Interlocked.Increment(ref run);
            Interlocked.Add(ref saved, scenario.Saved);
            Interlocked.Add(ref refused, scenario.Refused);
            if (found.Count == 0)
            {
                return;
            }
            lock (violations)
            {
                violations.AddRange(found);
            }
            if (without != Rule.None)
            {
                loop.Stop();
            }
        }
    );

    bool ok = without == Rule.None ? violations.Count == 0 : violations.Count > 0;
    asExpected &= ok;
    Console.WriteLine(
        $"{(ok ? "OK  " : "FAIL")} {(without == Rule.None ? "all rules" : "without " + without)}: "
            + $"{run} sequences, {saved} saved starts, {refused} refused starts, {violations.Count} violations"
    );
    if (violations.MinBy(v => v.Steps.Count) is { } shortest)
    {
        Console.WriteLine($"     {shortest.Invariant} ({shortest.Detail})");
        if (without == Rule.None)
        {
            Console.WriteLine("       " + string.Join("\n       ", shortest.Steps));
        }
    }
}
return asExpected ? 0 : 1;
