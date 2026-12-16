// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ProfileSpike.Runner;

/// <summary>
/// Writes a run's results: <c>results.jsonl</c> with one line per case, <c>summary.json</c> with the
/// counts, and <c>summary.md</c> with the outcome counts by factor and the distinct failure signatures.
/// </summary>
public static class RunReport
{
    private static readonly JsonSerializerOptions _compact = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    private static readonly JsonSerializerOptions _indented = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Write(
        string directory,
        string dialect,
        string revision,
        CorpusFiles corpus,
        IReadOnlyList<CaseResult> results,
        IReadOnlyList<CaseResult> controls,
        TimeSpan seedTime,
        TimeSpan caseTime
    )
    {
        Directory.CreateDirectory(directory);

        var lines = new StringBuilder();
        foreach (CaseResult result in controls.Concat(results))
        {
            lines.Append(ResultJson(result).ToJsonString(_compact)).Append('\n');
        }
        File.WriteAllText(Path.Combine(directory, "results.jsonl"), lines.ToString());

        Dictionary<Outcome, int> counts = Enum.GetValues<Outcome>()
            .ToDictionary(outcome => outcome, outcome => results.Count(result => result.Outcome == outcome));
        double casesPerSecond = results.Count / Math.Max(caseTime.TotalSeconds, 0.001);

        var summary = new JsonObject
        {
            ["dialect"] = dialect,
            ["revision"] = revision,
            ["corpus"] = corpus.Sha256,
            ["corpusCases"] = corpus.Cases.Count,
            ["casesRun"] = results.Count,
            ["seedSeconds"] = Math.Round(seedTime.TotalSeconds, 2),
            ["caseSeconds"] = Math.Round(caseTime.TotalSeconds, 2),
            ["casesPerSecond"] = Math.Round(casesPerSecond, 2),
            ["outcomes"] = new JsonObject([
                .. counts.Select(pair => KeyValuePair.Create(pair.Key.ToString(), (JsonNode?)pair.Value)),
            ]),
            ["controls"] = new JsonObject([
                .. controls.Select(control =>
                    KeyValuePair.Create(control.CaseId, (JsonNode?)control.Outcome.ToString())
                ),
            ]),
        };
        File.WriteAllText(Path.Combine(directory, "summary.json"), summary.ToJsonString(_indented) + "\n");

        string markdown = Markdown(
            dialect,
            revision,
            corpus,
            results,
            controls,
            counts,
            seedTime,
            caseTime,
            casesPerSecond
        );
        File.WriteAllText(Path.Combine(directory, "summary.md"), markdown);
        return markdown;
    }

    private static string Markdown(
        string dialect,
        string revision,
        CorpusFiles corpus,
        IReadOnlyList<CaseResult> results,
        IReadOnlyList<CaseResult> controls,
        IReadOnlyDictionary<Outcome, int> counts,
        TimeSpan seedTime,
        TimeSpan caseTime,
        double casesPerSecond
    )
    {
        var md = new StringBuilder();
        md.AppendLine($"# Generated profile cases: {dialect}");
        md.AppendLine();
        md.AppendLine($"- Revision: `{revision}`");
        md.AppendLine($"- Corpus: `{corpus.Sha256}` ({corpus.Cases.Count} cases, {results.Count} run)");
        md.AppendLine(
            $"- Seed: {seedTime.TotalSeconds:F1} s; cases: {caseTime.TotalSeconds:F1} s ({casesPerSecond:F1} cases/s)"
        );
        md.AppendLine();
        md.AppendLine("## Controls");
        md.AppendLine();
        foreach (CaseResult control in controls)
        {
            md.AppendLine($"- `{control.CaseId}`: {control.Outcome}");
        }
        md.AppendLine();
        md.AppendLine("## Outcomes");
        md.AppendLine();
        md.AppendLine("| Outcome | Cases |");
        md.AppendLine("| --- | ---: |");
        foreach ((Outcome outcome, int count) in counts)
        {
            md.AppendLine($"| {outcome} | {count} |");
        }
        md.AppendLine();

        List<Outcome> present = [.. counts.Where(pair => pair.Value > 0).Select(pair => pair.Key)];
        IEnumerable<string> factorNames = results
            .SelectMany(result => result.Factors.Select(pair => pair.Key))
            .Distinct();
        foreach (string factor in factorNames)
        {
            md.AppendLine($"### By {factor}");
            md.AppendLine();
            md.AppendLine($"| {factor} | " + string.Join(" | ", present) + " |");
            md.AppendLine("| --- |" + string.Concat(present.Select(_ => " ---: |")));
            foreach (
                IGrouping<string, CaseResult> group in results
                    .GroupBy(result => result.Factors[factor]?.GetValue<string>() ?? "")
                    .OrderBy(group => group.Key, StringComparer.Ordinal)
            )
            {
                md.AppendLine(
                    $"| {group.Key} | "
                        + string.Join(
                            " | ",
                            present.Select(outcome => group.Count(result => result.Outcome == outcome))
                        )
                        + " |"
                );
            }
            md.AppendLine();
        }

        AppendCoverage(md, corpus, results);

        md.AppendLine("## Signatures");
        md.AppendLine();
        foreach (
            IGrouping<(Outcome Outcome, string Signature), CaseResult> group in results
                .Where(result => result.Outcome != Outcome.Pass)
                .GroupBy(result => (result.Outcome, result.Signature))
                .OrderBy(group => group.Key.Outcome)
                .ThenByDescending(group => group.Count())
        )
        {
            md.AppendLine($"### {group.Key.Outcome} × {group.Count()}");
            md.AppendLine();
            md.AppendLine("```text");
            md.AppendLine(group.Key.Signature);
            md.AppendLine("```");
            md.AppendLine();
            md.AppendLine(
                "Examples: " + string.Join(", ", group.Take(5).Select(result => $"`{result.CaseId}`"))
            );
            md.AppendLine();
        }
        return md.ToString();
    }

    /// <summary>
    /// Which scopes the checked cases judged, and in which state: a value the request set, a value
    /// the request omitted, a hidden value, a hidden item kept, a visible item omitted (so deleted
    /// with what is below it) and a visible item kept or added. Counts are cases, and only cases
    /// whose post-update document was checked against the expectations are counted.
    /// </summary>
    private static void AppendCoverage(
        StringBuilder md,
        CorpusFiles corpus,
        IReadOnlyList<CaseResult> results
    )
    {
        string[] states =
        [
            "visible value",
            "visible omitted",
            "hidden value",
            "hidden absent",
            "hidden item count",
            "hidden item kept",
            "visible item omitted",
            "visible item present",
        ];
        Dictionary<string, CorpusCase> byId = corpus.Cases.ToDictionary(
            corpusCase => corpusCase.CaseId,
            StringComparer.Ordinal
        );
        var cases = new Dictionary<(string Scope, string State), HashSet<string>>();

        foreach (CaseResult result in results.Where(result => result.StorageChecked))
        {
            foreach (JsonObject expectation in byId[result.CaseId].Expectations.Cast<JsonObject>())
            {
                string origin = expectation["origin"]!.GetValue<string>();
                if (origin == "marker")
                {
                    continue;
                }
                JsonArray address = expectation["address"]!.AsArray();
                bool item = address[^1]!["key"] is not null;
                string kind = expectation["kind"]!.GetValue<string>();
                string state = (origin, kind, item) switch
                {
                    ("visible", "value", _) => "visible value",
                    ("visible", "absent", false) => "visible omitted",
                    ("hidden", "value", _) => "hidden value",
                    ("hidden", "absent", _) => "hidden absent",
                    ("hidden", "hidden-count", _) => "hidden item count",
                    ("hidden", "present", true) => "hidden item kept",
                    ("visible", "absent", true) => "visible item omitted",
                    ("visible", "present", true) => "visible item present",
                    _ => $"{origin} {kind}",
                };
                string shape = ExpectationChecker.Shape(address);
                string scope =
                    kind == "hidden-count" ? shape + "[]"
                    : item ? shape
                    : (shape.LastIndexOf('.') is var dot and > 0 ? shape[..dot] : "$");
                if (!cases.TryGetValue((scope, state), out HashSet<string>? ids))
                {
                    cases[(scope, state)] = ids = new HashSet<string>(StringComparer.Ordinal);
                }
                ids.Add(result.CaseId);
            }
        }

        md.AppendLine("## Scope coverage");
        md.AppendLine();
        md.AppendLine("Cases that checked each scope in each state after reading back the update.");
        md.AppendLine();
        md.AppendLine("| scope | " + string.Join(" | ", states) + " |");
        md.AppendLine("| --- |" + string.Concat(states.Select(_ => " ---: |")));
        foreach (string scope in cases.Keys.Select(key => key.Scope).Distinct().Order(StringComparer.Ordinal))
        {
            md.AppendLine(
                $"| `{scope}` | "
                    + string.Join(
                        " | ",
                        states.Select(state =>
                            cases.TryGetValue((scope, state), out HashSet<string>? ids) ? ids.Count : 0
                        )
                    )
                    + " |"
            );
        }
        md.AppendLine();
    }

    private static JsonObject ResultJson(CaseResult result)
    {
        var json = new JsonObject
        {
            ["caseId"] = result.CaseId,
            ["outcome"] = result.Outcome.ToString(),
            ["updateStatus"] = result.UpdateStatus,
            ["storageChecked"] = result.StorageChecked,
            ["ms"] = Math.Round(result.ElapsedMilliseconds, 1),
            ["signature"] = result.Signature,
            ["factors"] = result.Factors.DeepClone(),
        };
        if (result.Detail is not null)
        {
            json["detail"] = result.Detail;
        }
        if (result.Failures.Count > 0)
        {
            json["failures"] = new JsonArray([
                .. result
                    .Failures.Take(12)
                    .Select(failure =>
                        (JsonNode)
                            new JsonObject
                            {
                                ["origin"] = failure.Origin,
                                ["kind"] = failure.Kind,
                                ["address"] = failure.Address,
                                ["expected"] = failure.Expected,
                                ["actual"] = failure.Actual,
                            }
                    ),
            ]);
        }
        if (result.Exceptions.Count > 0)
        {
            json["exceptions"] = new JsonArray([
                .. result
                    .Exceptions.Take(3)
                    .Select(exception =>
                        (JsonNode)
                            new JsonObject
                            {
                                ["type"] = exception.Type,
                                ["message"] = exception.Message,
                                ["source"] = exception.Source,
                            }
                    ),
            ]);
        }
        return json;
    }
}
