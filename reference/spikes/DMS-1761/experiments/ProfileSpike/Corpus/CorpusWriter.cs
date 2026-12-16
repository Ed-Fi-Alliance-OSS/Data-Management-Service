// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ProfileSpike.Corpus;

/// <summary>
/// Writes a self-contained corpus directory that the runner consumes without the generator:
/// <list type="bullet">
/// <item><c>inputs/*.ApiSchema.json</c>, <c>fixture.json</c> and <c>bootstrap-api-schema-manifest.json</c>,
/// so the DDL pipeline and the DMS host read the same schema;</item>
/// <item><c>profiles/*.xml</c>;</item>
/// <item><c>seed.json</c>, the descriptors and target documents every case relies on;</item>
/// <item><c>cases.jsonl</c>, one case per line with its documents and expectations;</item>
/// <item><c>corpus.json</c>, counts and the SHA-256 of every file and of the corpus as a whole.</item>
/// </list>
/// </summary>
public static class CorpusWriter
{
    public const string GeneratorVersion = "dms-1761-profile-spike/1";

    private static readonly JsonSerializerOptions _indented = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions _compact = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Write(string directory, int? caseLimit = null)
    {
        if (Directory.Exists(directory))
        {
            throw new IOException($"Corpus directory already exists: {directory}");
        }
        Directory.CreateDirectory(Path.Combine(directory, "inputs"));
        Directory.CreateDirectory(Path.Combine(directory, "profiles"));

        IReadOnlyList<ResourceShape> shapes = ShapeCatalog.Shapes();
        (JsonObject core, JsonObject extension) = SchemaEmitter.Emit(shapes);

        WriteJson(directory, "inputs/core.ApiSchema.json", core);
        WriteJson(directory, "inputs/spike.ApiSchema.json", extension);
        WriteJson(
            directory,
            "fixture.json",
            new JsonObject
            {
                ["apiSchemaFiles"] = new JsonArray("core.ApiSchema.json", "spike.ApiSchema.json"),
                ["dialects"] = new JsonArray("pgsql", "mssql"),
            }
        );
        WriteJson(
            directory,
            "bootstrap-api-schema-manifest.json",
            new JsonObject
            {
                ["version"] = 1,
                ["projects"] = new JsonArray(
                    BootstrapProject(
                        SchemaEmitter.CoreProjectName,
                        SchemaEmitter.CoreProjectEndpoint,
                        false,
                        "inputs/core.ApiSchema.json"
                    ),
                    BootstrapProject(
                        SchemaEmitter.ExtensionProjectName,
                        SchemaEmitter.ExtensionProjectEndpoint,
                        true,
                        "inputs/spike.ApiSchema.json"
                    )
                ),
            }
        );
        WriteJson(directory, "seed.json", Seed());

        var caseLines = new StringBuilder();
        int profileCount = 0;
        int caseCount = 0;
        foreach (ResourceShape shape in shapes)
        {
            foreach (ProfileShape profile in ShapeCatalog.Profiles(shape))
            {
                profileCount++;
                WriteText(
                    directory,
                    $"profiles/{profile.Name.ToLowerInvariant()}.xml",
                    ProfileEmitter.Emit(shape, profile)
                );
                foreach (GeneratedCase generated in CaseGenerator.Cases(shape, profile))
                {
                    if (caseLimit is { } limit && caseCount >= limit)
                    {
                        break;
                    }
                    caseLines.Append(CaseJson(generated).ToJsonString(_compact)).Append('\n');
                    caseCount++;
                }
            }
        }
        WriteText(directory, "cases.jsonl", caseLines.ToString());

        var files = new JsonObject();
        var combined = new StringBuilder();
        foreach (
            string path in Directory
                .GetFiles(directory, "*", SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal)
        )
        {
            string relative = Path.GetRelativePath(directory, path).Replace('\\', '/');
            string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
            files[relative] = hash;
            combined.Append(relative).Append(' ').Append(hash).Append('\n');
        }
        string corpusHash = CaseGenerator.Sha256Hex(combined.ToString());

        WriteJson(
            directory,
            "corpus.json",
            new JsonObject
            {
                ["generator"] = GeneratorVersion,
                ["sha256"] = corpusHash,
                ["resources"] = shapes.Count,
                ["profiles"] = profileCount,
                ["cases"] = caseCount,
                ["files"] = files,
            }
        );
        return corpusHash;
    }

    private static JsonObject BootstrapProject(
        string projectName,
        string endpointName,
        bool isExtension,
        string schemaPath
    ) =>
        new()
        {
            ["projectName"] = projectName,
            ["projectEndpointName"] = endpointName,
            ["isExtensionProject"] = isExtension,
            ["schemaPath"] = schemaPath,
        };

    private static JsonObject Seed()
    {
        var requests = new JsonArray();
        foreach (string descriptor in SchemaEmitter.DescriptorResources)
        {
            foreach (string code in ShapeCatalog.VisibleCodes.Append(ShapeCatalog.HiddenCode))
            {
                requests.Add(
                    new JsonObject
                    {
                        ["path"] =
                            $"/data/{SchemaEmitter.CoreProjectEndpoint}/{SchemaEmitter.DescriptorEndpoint(descriptor)}",
                        ["body"] = new JsonObject
                        {
                            ["namespace"] = $"{SchemaEmitter.DescriptorNamespacePrefix}{descriptor}",
                            ["codeValue"] = code,
                            ["shortDescription"] = code,
                        },
                    }
                );
            }
        }

        foreach (string target in CaseGenerator.TargetCodes)
        {
            requests.Add(
                new JsonObject
                {
                    ["path"] = $"/data/{SchemaEmitter.CoreProjectEndpoint}/{SchemaEmitter.TargetEndpoint}",
                    ["body"] = new JsonObject
                    {
                        [ReferenceNode.TargetIdentityName] = target,
                        ["targetName"] = $"Target {target}",
                    },
                }
            );
        }

        var resources = new JsonArray([
            .. new[] { SchemaEmitter.TargetResourceName }
                .Concat(SchemaEmitter.DescriptorResources)
                .Concat(ShapeCatalog.Shapes().Select(shape => shape.ResourceName))
                .Select(name => (JsonNode)JsonValue.Create(name)),
        ]);

        return new JsonObject { ["requests"] = requests, ["coreResources"] = resources };
    }

    private static JsonObject CaseJson(GeneratedCase generated)
    {
        var factors = new JsonObject();
        foreach ((string name, string value) in generated.Shape.Factors)
        {
            factors[name] = value;
        }
        factors["profile"] = generated.Profile.Family;
        factors["stored"] = generated.StoredVariant;
        factors["operation"] = generated.Operation;
        factors["method"] = generated.Method;

        return new JsonObject
        {
            ["caseId"] = generated.CaseId,
            ["resource"] = generated.Shape.ResourceName,
            ["path"] = $"/data/{SchemaEmitter.CoreProjectEndpoint}/{generated.Shape.EndpointName}",
            ["profile"] = generated.Profile.Name,
            ["contentType"] = ProfileEmitter.ContentType(generated.Shape, generated.Profile),
            ["method"] = generated.Method,
            ["factors"] = factors,
            ["stored"] = generated.Stored.DeepClone(),
            ["request"] = generated.Request.DeepClone(),
            ["expectations"] = new JsonArray([.. generated.Expectations.Select(ExpectationJson)]),
        };
    }

    private static JsonNode ExpectationJson(Expectation expectation)
    {
        var address = new JsonArray();
        foreach (AddressStep step in expectation.Address)
        {
            var stepJson = new JsonObject { ["name"] = step.Name };
            if (step.Key is not null)
            {
                var key = new JsonObject();
                foreach ((string path, string value) in step.Key)
                {
                    key[path] = value;
                }
                stepJson["key"] = key;
            }
            address.Add(stepJson);
        }

        var json = new JsonObject
        {
            ["kind"] = expectation.Kind,
            ["origin"] = expectation.Origin,
            ["address"] = address,
        };
        if (expectation.Value is not null)
        {
            json["value"] = expectation.Value;
        }
        return json;
    }

    private static void WriteJson(string directory, string relativePath, JsonNode node) =>
        WriteText(directory, relativePath, node.ToJsonString(_indented) + "\n");

    private static void WriteText(string directory, string relativePath, string text) =>
        File.WriteAllText(
            Path.Combine(directory, relativePath),
            text.Replace("\r\n", "\n", StringComparison.Ordinal),
            new UTF8Encoding(false)
        );
}
