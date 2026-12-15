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
            SELECT "Hierarchy"::text FROM "dmscs"."ClaimsHierarchy";
            """,
            """
            DROP TABLE IF EXISTS pg_temp."dms1677_resource_names";
            CREATE TEMP TABLE "dms1677_resource_names" ON COMMIT DROP AS
            SELECT name, canonical FROM jsonb_to_recordset(CAST(@names AS jsonb)) AS r(name text, canonical text);
            DROP TABLE IF EXISTS pg_temp."dms1677_policy";
            CREATE TEMP TABLE "dms1677_policy" (already_correct boolean) ON COMMIT DROP;
            INSERT INTO "dms1677_policy" VALUES (@alreadyCorrect);
            """
        );
        using Stream stream = typeof(SurveyReaderMigration).Assembly.GetManifestResourceStream(
            $"{typeof(SurveyReaderMigration).Namespace}.Scripts.{SurveyReaderMigrationPreparation.ScriptFileName}"
        )!;
        using StreamReader reader = new(stream);
        return reader.ReadToEnd();
    }
}
