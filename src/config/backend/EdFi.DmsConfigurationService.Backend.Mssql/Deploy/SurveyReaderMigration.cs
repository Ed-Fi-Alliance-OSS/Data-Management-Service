// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using DbUp.Engine;
using EdFi.DmsConfigurationService.Backend.Deploy;

namespace EdFi.DmsConfigurationService.Backend.Mssql.Deploy;

internal sealed class SurveyReaderMigration : IScript
{
    public string ProvideScript(Func<IDbCommand> dbCommandFactory)
    {
        SurveyReaderMigrationPreparation.Prepare(
            dbCommandFactory,
            """
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            DECLARE @count BIGINT;
            SELECT @count = COUNT_BIG(*) FROM dmscs.ClaimSet WITH (TABLOCK, HOLDLOCK);
            SELECT @count = COUNT_BIG(*) FROM dmscs.ClaimsHierarchy WITH (TABLOCKX, HOLDLOCK);
            DROP TABLE IF EXISTS #SurveyResourceNames;
            CREATE TABLE #SurveyResourceNames (
                Name NVARCHAR(MAX) COLLATE Latin1_General_100_BIN2,
                Canonical NVARCHAR(200) COLLATE Latin1_General_100_BIN2
            );
            DROP TABLE IF EXISTS #SurveyReaderPolicy;
            CREATE TABLE #SurveyReaderPolicy (AlreadyCorrect BIT);
            SELECT Hierarchy FROM dmscs.ClaimsHierarchy;
            """,
            """
            INSERT INTO #SurveyResourceNames (Name, Canonical)
            SELECT Name, Canonical FROM OPENJSON(@names)
            WITH (Name NVARCHAR(MAX) '$.name', Canonical NVARCHAR(200) '$.canonical');
            INSERT INTO #SurveyReaderPolicy VALUES (@alreadyCorrect);
            """
        );
        using Stream stream = typeof(SurveyReaderMigration).Assembly.GetManifestResourceStream(
            $"{typeof(SurveyReaderMigration).Namespace}.Scripts.{SurveyReaderMigrationPreparation.ScriptFileName}"
        )!;
        using StreamReader reader = new(stream);
        return reader.ReadToEnd();
    }
}
