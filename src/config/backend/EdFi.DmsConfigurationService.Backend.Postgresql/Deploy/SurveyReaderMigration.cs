// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using DbUp.Engine;
using EdFi.DmsConfigurationService.Backend.Deploy;

namespace EdFi.DmsConfigurationService.Backend.Postgresql.Deploy;

internal sealed class SurveyReaderMigration : IScript
{
    public string ProvideScript(Func<IDbCommand> dbCommandFactory)
    {
        SurveyReaderMigrationPreparation.Prepare(
            dbCommandFactory,
            """
            BEGIN;
            LOCK TABLE "dmscs"."ClaimSet" IN SHARE MODE;
            LOCK TABLE "dmscs"."ClaimsHierarchy" IN EXCLUSIVE MODE;
            SELECT jsonb_build_object(
                'hierarchy', (SELECT "Hierarchy"::text FROM "dmscs"."ClaimsHierarchy" LIMIT 1),
                'claimSets', (SELECT jsonb_agg(jsonb_build_object('name', "ClaimSetName")) FROM "dmscs"."ClaimSet")
            )::text;
            """,
            """
            DROP TABLE IF EXISTS pg_temp."dms1677_resource_names";
            CREATE TEMP TABLE "dms1677_resource_names" ON COMMIT DROP AS
            SELECT name, canonical FROM jsonb_to_recordset(CAST(@names AS jsonb)) AS r(name text, canonical text);
            DROP TABLE IF EXISTS pg_temp."dms1677_action_names";
            CREATE TEMP TABLE "dms1677_action_names" ON COMMIT DROP AS
            SELECT name, canonical FROM jsonb_to_recordset(CAST(@actionNames AS jsonb)) AS r(name text, canonical text);
            DROP TABLE IF EXISTS pg_temp."dms1677_extension_changes";
            CREATE TEMP TABLE "dms1677_extension_changes" ON COMMIT DROP AS
            SELECT path FROM jsonb_to_recordset(CAST(@extensionChanges AS jsonb)) AS r(path text[]);
            DROP TABLE IF EXISTS pg_temp."dms1677_policy";
            CREATE TEMP TABLE "dms1677_policy" (
                already_correct boolean, extension_policy_checked boolean, reader_identity_count int
            ) ON COMMIT DROP;
            INSERT INTO "dms1677_policy" VALUES (@alreadyCorrect, @extensionPolicyChecked, @readerIdentityCount);
            """
        );
        using Stream stream = typeof(SurveyReaderMigration).Assembly.GetManifestResourceStream(
            $"{typeof(SurveyReaderMigration).Namespace}.Scripts.{SurveyReaderMigrationPreparation.ScriptFileName}"
        )!;
        using StreamReader reader = new(stream);
        return reader.ReadToEnd();
    }
}
