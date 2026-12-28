// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Security.Cryptography;
using System.Text;
using EdFi.DataManagementService.Backend.External;

namespace EdFi.DataManagementService.Performance.Harness.Configuration;

/// <summary>
/// The pinned inputs of the tracked PrimaryAssociation index comparison (DMS-1357): the generated
/// DDL that is the baseline, and the provider SQL that turns it into the candidate.
/// </summary>
public static class PerfTrackedChangeIndexInputs
{
    /// <summary>
    /// The schema fixture whose strict generated DDL is the baseline.
    /// </summary>
    public const string BaselineFixtureDirectory = "src/dms/backend/Fixtures/authoritative/ds-5.2";

    /// <summary>
    /// SHA-256 of <see cref="SelectBaselineObjects"/> over the baseline DDL. A mismatch means the
    /// objects under measurement changed, so evidence captured before the change no longer applies.
    /// </summary>
    public static string BaselineObjectsSha256(PerfProvider provider) =>
        provider switch
        {
            PerfProvider.Postgresql => "3f540ed003fd0f43d4fb9da8cca1f7b575d51fbbcda63d304173427ca8650d47",
            PerfProvider.Mssql => "333f8cc04c477925cf835d98b6e278ac12608de957d5b7969fe15d24272a425a",
            _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null),
        };

    /// <summary>
    /// The candidate's five covering indexes, exactly as the DDL emitter would render them.
    /// </summary>
    public static IReadOnlyList<string> ReadPrimaryAssociationOverlay(PerfProvider provider) =>
        [
            .. SplitStatements(
                    File.ReadAllText(
                        Path.Combine(
                            AppContext.BaseDirectory,
                            "Configuration",
                            "TrackedChangeIndexes",
                            $"primary-association.{PerfProviders.ArtifactName(provider)}.sql"
                        )
                    )
                )
                .Where(statement => !statement.StartsWith("--", StringComparison.Ordinal)),
        ];

    /// <summary>
    /// The tables and indexes of the five tracked PrimaryAssociations, and the four ReadChanges
    /// authorization views. Limited to these so that unrelated DDL changes do not move the pin.
    /// </summary>
    public static IReadOnlyList<string> SelectBaselineObjects(string generatedDdl)
    {
        string[] objectNames =
        [
            .. AuthObjectDefinitions.RequiredPeopleAuthAssociationResourceNames.SelectMany(name =>
                QuotedNames("tracked_changes_edfi", name)
            ),
            .. AuthObjectDefinitions.ReadChangesAuthViews.SelectMany(view =>
                QuotedNames(view.View.Schema.Value, view.View.Name)
            ),
        ];

        return
        [
            .. SplitStatements(generatedDdl)
                .Where(statement =>
                    (
                        statement.Contains("CREATE TABLE ", StringComparison.Ordinal)
                        || statement.Contains(" INDEX ", StringComparison.Ordinal)
                        || statement.Contains(" VIEW ", StringComparison.Ordinal)
                    ) && Array.Exists(objectNames, name => statement.Contains(name, StringComparison.Ordinal))
                ),
        ];
    }

    public static string ComputeSha256(IReadOnlyList<string> statements) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n\n", statements))));

    /// <summary>
    /// Splits emitted DDL on the blank line the emitter writes between statements.
    /// </summary>
    public static IReadOnlyList<string> SplitStatements(string sql) =>
        sql.ReplaceLineEndings("\n")
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string[] QuotedNames(string schema, string name) =>
        [$"\"{schema}\".\"{name}\"", $"[{schema}].[{name}]"];
}
