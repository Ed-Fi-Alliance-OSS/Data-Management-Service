-- SPDX-License-Identifier: Apache-2.0
-- Licensed to the Ed-Fi Alliance under one or more agreements.
-- The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
-- See the LICENSE and NOTICES files in the project root for more information.

-- DMS-1677: grants the shipped EdFiAPIPublisherReader claim set Read and ReadChanges on the survey
-- domain of a catalog that was loaded before the DS 6.1 embedded claims carried that assignment.
-- This is the SQL Server counterpart of the PostgreSQL script of the same name and has the same
-- observable behavior; see that script for the classification table.
--
--   * Both claims tables empty: nothing to do. The first load uses the configured source.
--   * A populated catalog without a stored hierarchy, with an empty hierarchy, without the survey
--     domain or without the Reader catalog identity is not applicable and is left unchanged with a
--     diagnostic. A DS 6.1-identified catalog must hold exactly one survey domain, at the root or at a custom
--     placement (a domain directly under relationshipBasedData counts as custom there).
--     Only root-domain catalogs require exactly one catalog claim set equivalent to the Reader,
--     and that identity must be system-reserved; a non-reserved identity is left unchanged.
--     Claim sets defined by Hybrid fragments are registered as system-reserved.
--   * Root domain: only the missing Read / ReadChanges action objects are appended, in that order;
--     the assignment is created only when absent.
--   * Only a catalog that holds a DS 6.1-only survey claim is edited or validated. Otherwise a
--     tpdm survey association identifies the DS 5.2 no-op, and a catalog with neither
--     discriminator is left unchanged with a diagnostic, at any domain placement.
--   * DS 6.1 custom placement: nothing is patched; the existing policy must already pass the check below.
--   * In a DS 6.1-identified catalog with a root or custom domain, every shipped survey resource that exists (including custom
--     placements; an omitted resource is not an error) must have exactly Read and ReadChanges, each
--     NamespaceBased, by the resolver's leaf-to-root union and nearest-default rules. Anything
--     else raises an error naming a stable reason and JSON location, writes nothing and is not
--     journaled.
--   * Any other leaf under a root domain is not validated, but its effective Reader policy must
--     not change. When the domain grant would change it, the missing actions are added to each
--     shipped survey leaf under the domain instead, except an action the leaf already receives
--     from a Reader grant below the domain. If the runtime resolver cannot classify the policy, a
--     leaf that would gain Read or ReadChanges through inheritance is a conflict
--     (reader-nonsurvey-leaf-gains-access).
--
-- Claim-set and domain names match as CMS matches them: exact, then OrdinalIgnoreCase. For all-ASCII names that is an
-- ASCII-only name of the same length that is equal after ASCII upper-casing. Comparisons use a
-- binary collation so they do not depend on the database collation; the ASCII check keeps UPPER()
-- from folding a non-ASCII letter onto an ASCII one, and the DATALENGTH check stops = from
-- ignoring trailing spaces. JSON keys, action names and strategy names use binary comparisons
-- plus DATALENGTH equality, including action grouping, so trailing spaces remain significant.
-- Already-correct effective policies use DMS's case-insensitive action matching and remain unchanged.
-- Catalog ambiguity and action matching also use DMS comparisons prepared under the same locks.
-- Default lookup remains exact; existing action objects and spelling are never normalized.
--
-- The catalog is locked shared and then the hierarchy exclusively before anything is read, inside
-- one script-owned transaction, so a concurrent writer is serialized and its committed change is
-- what is classified. The order matches CMS claims writes, which change ClaimSet before
-- ClaimsHierarchy, so the script cannot deadlock with them. A changed hierarchy advances LastModifiedDate (the optimistic concurrency token)
-- strictly above its previous value. A no-op updates no row.
SET NOCOUNT ON;
SET XACT_ABORT ON;

BEGIN TRY
    -- The DbUp code script already began the transaction and classified resource names.

    DECLARE @script NVARCHAR(100) = N'0043_Add_APIPublisherReader_Survey_Reads';
    DECLARE @domain NVARCHAR(200) = N'http://ed-fi.org/identity/claims/domains/surveyDomain';
    DECLARE @parent NVARCHAR(200) = N'http://ed-fi.org/identity/claims/domains/relationshipBasedData';
    DECLARE @reader NVARCHAR(100) = N'EdFiAPIPublisherReader';

    DECLARE @hierarchyRows BIGINT;
    DECLARE @claimSetRows BIGINT;
    DECLARE @hierarchyId BIGINT;
    DECLARE @doc NVARCHAR(MAX);
    DECLARE @patched NVARCHAR(MAX);
    DECLARE @oldToken DATETIME2;
    DECLARE @newToken DATETIME2;
    DECLARE @msg NVARCHAR(2047);
    DECLARE @loc NVARCHAR(400);
    DECLARE @detail NVARCHAR(200);
    DECLARE @changed BIT = 0;

    SELECT @claimSetRows = COUNT_BIG(*) FROM dmscs.ClaimSet WITH (TABLOCK, HOLDLOCK);
    SELECT @hierarchyRows = COUNT_BIG(*) FROM dmscs.ClaimsHierarchy WITH (TABLOCKX, HOLDLOCK);

    IF @hierarchyRows = 0 AND @claimSetRows = 0
    BEGIN
        PRINT CONCAT(@script, N': claims tables are empty; the first claims load supplies the Reader policy.');
        COMMIT TRANSACTION;
        RETURN;
    END;

    -- CMS starts without a stored hierarchy (authorization metadata answers 404 until one is
    -- loaded), so a populated catalog without one has no survey policy to migrate.
    IF @hierarchyRows = 0
    BEGIN
        PRINT CONCAT(@script, N': hierarchy-missing; no stored claims hierarchy to migrate, catalog unchanged.');
        COMMIT TRANSACTION;
        RETURN;
    END;

    IF @hierarchyRows > 1
    BEGIN
        SET @msg = CONCAT(@script, N': multiple-hierarchies (', @hierarchyRows, N' stored claims hierarchies)');
        THROW 50000, @msg, 1;
    END;

    SELECT @hierarchyId = Id, @doc = Hierarchy, @oldToken = LastModifiedDate FROM dmscs.ClaimsHierarchy;

    IF ISJSON(@doc) <> 1
    BEGIN
        SET @msg = CONCAT(@script, N': hierarchy-invalid-json (hierarchy ', @hierarchyId, N', location root)');
        THROW 50000, @msg, 1;
    END;

    IF SUBSTRING(@doc, PATINDEX(N'%[^ ' + NCHAR(9) + NCHAR(10) + NCHAR(13) + N']%', @doc), 1) <> N'['
    BEGIN
        SET @msg = CONCAT(@script, N': hierarchy-not-array (hierarchy ', @hierarchyId, N', location root)');
        THROW 50000, @msg, 1;
    END;

    IF NOT EXISTS (SELECT 1 FROM OPENJSON(@doc))
    BEGIN
        PRINT CONCAT(@script, N': hierarchy-empty; no claims to migrate, catalog unchanged.');
        COMMIT TRANSACTION;
        RETURN;
    END;

    DROP TABLE IF EXISTS #Nodes;
    DROP TABLE IF EXISTS #Grants;
    DROP TABLE IF EXISTS #Actions;
    DROP TABLE IF EXISTS #DefActs;
    DROP TABLE IF EXISTS #Lineage;
    DROP TABLE IF EXISTS #Targets;
    DROP TABLE IF EXISTS #LeafGranted;
    DROP TABLE IF EXISTS #LeafDefaults;

    CREATE TABLE #Nodes (
        Path NVARCHAR(400) COLLATE Latin1_General_100_BIN2 NOT NULL PRIMARY KEY,
        ParentPath NVARCHAR(400) COLLATE Latin1_General_100_BIN2 NULL,
        Depth INT NOT NULL,
        Node NVARCHAR(MAX) NULL,
        NodeType INT NOT NULL,
        ClaimsType INT NULL,
        NameType INT NULL,
        NameValue NVARCHAR(MAX) NULL,
        SurveyResourceName NVARCHAR(200) COLLATE Latin1_General_100_BIN2 NULL,
        ClaimSetsType INT NULL,
        DefaultType INT NULL,
        DefaultActionsType INT NULL,
        DefaultActionsJson NVARCHAR(MAX) NULL,
        ChildCount INT NOT NULL DEFAULT 0,
        Rel BIT NOT NULL DEFAULT 0
    );

    -- Every claim of the stored hierarchy, with its JSON path, one tree level at a time.
    INSERT INTO #Nodes (Path, ParentPath, Depth, Node, NodeType)
    SELECT CONCAT(N'$[', e.[key], N']'), NULL, 0, e.[value], e.[type]
    FROM OPENJSON(@doc) e;

    DECLARE @depth INT = 0;
    DECLARE @added INT = 1;

    WHILE @added > 0
    BEGIN
        UPDATE n
        SET ClaimsType = a.ClaimsType,
            NameType = a.NameType,
            NameValue = a.NameValue,
            ClaimSetsType = a.ClaimSetsType,
            DefaultType = a.DefaultType
        FROM #Nodes n
        CROSS APPLY (
            SELECT
                MAX(CASE WHEN o.[key] COLLATE Latin1_General_100_BIN2 = N'claims'
                          AND DATALENGTH(o.[key]) = DATALENGTH(N'claims')
                    THEN o.[type] END) AS ClaimsType,
                MAX(CASE WHEN o.[key] COLLATE Latin1_General_100_BIN2 = N'name'
                          AND DATALENGTH(o.[key]) = DATALENGTH(N'name')
                    THEN o.[type] END) AS NameType,
                MAX(CASE WHEN o.[key] COLLATE Latin1_General_100_BIN2 = N'name'
                          AND DATALENGTH(o.[key]) = DATALENGTH(N'name')
                    THEN o.[value] END) AS NameValue,
                MAX(CASE WHEN o.[key] COLLATE Latin1_General_100_BIN2 = N'claimSets'
                          AND DATALENGTH(o.[key]) = DATALENGTH(N'claimSets')
                    THEN o.[type] END) AS ClaimSetsType,
                MAX(CASE WHEN o.[key] COLLATE Latin1_General_100_BIN2 = N'defaultAuthorization'
                          AND DATALENGTH(o.[key]) = DATALENGTH(N'defaultAuthorization')
                    THEN o.[type] END) AS DefaultType
            FROM OPENJSON(n.Node) o
        ) a
        WHERE n.Depth = @depth AND n.NodeType = 5;

        UPDATE n
        SET ChildCount = (SELECT COUNT(*) FROM OPENJSON(n.Node, N'$.claims'))
        FROM #Nodes n
        WHERE n.Depth = @depth AND n.NodeType = 5 AND n.ClaimsType = 4;

        INSERT INTO #Nodes (Path, ParentPath, Depth, Node, NodeType)
        SELECT CONCAT(n.Path, N'.claims[', c.[key], N']'), n.Path, n.Depth + 1, c.[value], c.[type]
        FROM #Nodes n
        CROSS APPLY OPENJSON(n.Node, N'$.claims') c
        WHERE n.Depth = @depth AND n.NodeType = 5 AND n.ClaimsType = 4;

        SET @added = @@ROWCOUNT;
        SET @depth = @depth + 1;
    END;

    -- Resource identity is prepared with DMS's InvariantCultureIgnoreCase comparison while
    -- holding these same table locks. SQL performs only exact lookup of the stored spelling.
    UPDATE n SET SurveyResourceName = r.Canonical
    FROM #Nodes n
    JOIN #SurveyResourceNames r
      ON n.NameValue COLLATE Latin1_General_100_BIN2 = r.Name
     AND DATALENGTH(n.NameValue) = DATALENGTH(r.Name)
    WHERE n.NameType = 1;

    -- Structure that every classification relies on, wherever the node is.
    SELECT TOP (1) @loc = Path FROM #Nodes WHERE NodeType <> 5 ORDER BY Path;
    IF @loc IS NOT NULL
    BEGIN
        SET @msg = CONCAT(@script, N': claim-not-object (hierarchy ', @hierarchyId, N', location ', @loc, N')');
        THROW 50000, @msg, 1;
    END;

    SELECT TOP (1) @loc = Path FROM #Nodes WHERE ClaimsType IS NOT NULL AND ClaimsType <> 4 ORDER BY Path;
    IF @loc IS NOT NULL
    BEGIN
        SET @msg = CONCAT(@script, N': claims-not-array (hierarchy ', @hierarchyId, N', location ', @loc, N')');
        THROW 50000, @msg, 1;
    END;

    SELECT TOP (1) @loc = Path FROM #Nodes WHERE NameType IS NOT NULL AND NameType <> 1 ORDER BY Path;
    IF @loc IS NOT NULL
    BEGIN
        SET @msg = CONCAT(@script, N': malformed-policy (hierarchy ', @hierarchyId, N', location ', @loc, N', claim name is not a string)');
        THROW 50000, @msg, 1;
    END;

    -- Survey domains. A DS 6.1 catalog must hold exactly one; that is checked after identification.
    DECLARE @domainRows INT;
    DECLARE @dp NVARCHAR(400);
    SELECT @domainRows = COUNT(*), @dp = MIN(Path)
    FROM #Nodes n
    WHERE n.NameValue COLLATE Latin1_General_100_BIN2 NOT LIKE N'%[^ -~]%'
      AND DATALENGTH(n.NameValue) = DATALENGTH(@domain)
      AND UPPER(n.NameValue COLLATE Latin1_General_100_BIN2) = UPPER(@domain COLLATE Latin1_General_100_BIN2);

    IF @domainRows = 0
    BEGIN
        PRINT CONCAT(@script, N': survey-domain-missing; not applicable, catalog unchanged.');
        COMMIT TRANSACTION;
        RETURN;
    END;

    -- Catalogs without the Reader are not applicable. Defer ambiguity checks until after the DS 5.2 no-op.
    DECLARE @readerRows INT;
    DECLARE @readerName NVARCHAR(256);
    SELECT @readerRows = COUNT(*), @readerName = MIN(ClaimSetName COLLATE Latin1_General_100_BIN2)
    FROM dmscs.ClaimSet
    WHERE ClaimSetName COLLATE Latin1_General_100_BIN2 NOT LIKE N'%[^ -~]%'
      AND DATALENGTH(ClaimSetName) = DATALENGTH(@reader)
      AND UPPER(ClaimSetName COLLATE Latin1_General_100_BIN2) = UPPER(@reader COLLATE Latin1_General_100_BIN2);

    IF @readerRows = 0
    BEGIN
        PRINT CONCAT(@script, N': reader-catalog-missing; not applicable, catalog unchanged.');
        COMMIT TRANSACTION;
        RETURN;
    END;

    -- Placement: the root, directly beneath a root relationshipBasedData, or custom. Only a DS 6.1
    -- catalog reaches the checks below, and there a nested domain is treated as custom: its
    -- existing policy is validated but never changed.
    DECLARE @placement NVARCHAR(10);
    DECLARE @domainParent NVARCHAR(400);
    DECLARE @domainDepth INT;
    SELECT @domainParent = ParentPath, @domainDepth = Depth FROM #Nodes WHERE Path = @dp;

    IF @domainDepth = 0
        SET @placement = N'root';
    ELSE IF @domainDepth = 1 AND EXISTS (
        SELECT 1 FROM #Nodes p
        WHERE p.Path = @domainParent AND p.Depth = 0
          AND p.NameValue COLLATE Latin1_General_100_BIN2 NOT LIKE N'%[^ -~]%'
          AND DATALENGTH(p.NameValue) = DATALENGTH(@parent)
          AND UPPER(p.NameValue COLLATE Latin1_General_100_BIN2) = UPPER(@parent COLLATE Latin1_General_100_BIN2)
    )
        SET @placement = N'nested';
    ELSE
        SET @placement = N'custom';

    -- Only a catalog positively identified as DS 6.1 is edited or validated. DS 6.1-only
    -- resources take precedence in mixed catalogs. Otherwise, TPDM survey claims identify DS 5.2
    -- independently of placement. A catalog with neither discriminator, at any placement, could be
    -- DS 5.2 and is left as configured: its existing policy may legitimately be read-only.
    IF EXISTS (
        SELECT 1 FROM #Nodes n
        WHERE n.SurveyResourceName IN (
            N'http://ed-fi.org/identity/claims/ed-fi/surveyResponsePersonTargetAssociation',
            N'http://ed-fi.org/identity/claims/ed-fi/surveySectionResponsePersonTargetAssociation',
            N'http://ed-fi.org/identity/claims/ed-fi/surveySectionAggregateResponse')
    )
    BEGIN
        IF @placement = N'nested'
            SET @placement = N'custom';
    END
    ELSE IF EXISTS (
        SELECT 1 FROM #Nodes n
        CROSS JOIN (VALUES
            (N'http://ed-fi.org/identity/claims/tpdm/surveyResponsePersonTargetAssociation'),
            (N'http://ed-fi.org/identity/claims/tpdm/surveySectionResponsePersonTargetAssociation')
        ) r(Name)
        WHERE n.NameValue COLLATE Latin1_General_100_BIN2 NOT LIKE N'%[^ -~]%'
          AND DATALENGTH(n.NameValue) = DATALENGTH(r.Name)
          AND UPPER(n.NameValue COLLATE Latin1_General_100_BIN2) = UPPER(r.Name COLLATE Latin1_General_100_BIN2)
    )
    BEGIN
        PRINT CONCAT(@script, N': DS 5.2 survey claims; catalog unchanged.');
        COMMIT TRANSACTION;
        RETURN;
    END
    ELSE
    BEGIN
        PRINT CONCAT(@script, N': survey-standard-unidentified; no Data Standard-specific survey claims, Reader policy left as configured, catalog unchanged.');
        COMMIT TRANSACTION;
        RETURN;
    END;

    -- A DS 6.1 catalog must hold exactly one survey domain. Checked only after identification,
    -- so a DS 5.2 or unidentified catalog is never rejected for its layout.
    IF @domainRows > 1
    BEGIN
        SET @msg = CONCAT(@script, N': survey-domain-duplicate (hierarchy ', @hierarchyId, N', ', @domainRows, N' matches)');
        THROW 50000, @msg, 1;
    END;

    -- A root-domain upgrade needs an unambiguous catalog identity for its new grant.
    IF @placement = N'root' AND (@readerRows > 1 OR
        EXISTS (SELECT 1 FROM #SurveyReaderPolicy WHERE ReaderIdentityCount > 1))
    BEGIN
        -- GREATEST() needs SQL Server 2022, so take the larger of the CMS and DMS counts with CASE.
        SET @msg = CONCAT(@script, N': reader-catalog-duplicate (', (
            SELECT CASE WHEN @readerRows > ISNULL(MAX(ReaderIdentityCount), 0)
                        THEN @readerRows ELSE ISNULL(MAX(ReaderIdentityCount), 0) END
            FROM #SurveyReaderPolicy
        ), N' equivalent claim sets)');
        THROW 50000, @msg, 1;
    END;
    IF @placement = N'root' AND NOT EXISTS (
        SELECT 1 FROM dmscs.ClaimSet
        WHERE ClaimSetName COLLATE Latin1_General_100_BIN2 = @readerName COLLATE Latin1_General_100_BIN2
          AND DATALENGTH(ClaimSetName) = DATALENGTH(@readerName) AND IsSystemReserved = 1
    )
    BEGIN
        PRINT CONCAT(@script, N': reader-catalog-not-system-reserved; custom Reader identity, catalog unchanged.');
        COMMIT TRANSACTION;
        RETURN;
    END;

    -- Every shipped survey resource that exists is a survey target, including custom placements; an
    -- intentionally omitted resource is left alone. Under a root domain, every other leaf of the
    -- domain is a non-survey target: it is not validated, but the grant this script adds to the
    -- domain must not newly reach it. Ancestors are included, since their grants and defaults
    -- determine effective policy.
    DECLARE @resources TABLE (Name NVARCHAR(200) COLLATE Latin1_General_100_BIN2 NOT NULL);
    INSERT INTO @resources (Name) VALUES
        (N'http://ed-fi.org/identity/claims/ed-fi/survey'),
        (N'http://ed-fi.org/identity/claims/ed-fi/surveyQuestion'),
        (N'http://ed-fi.org/identity/claims/ed-fi/surveyQuestionResponse'),
        (N'http://ed-fi.org/identity/claims/ed-fi/surveyResponse'),
        (N'http://ed-fi.org/identity/claims/ed-fi/surveySection'),
        (N'http://ed-fi.org/identity/claims/ed-fi/surveySectionResponse'),
        (N'http://ed-fi.org/identity/claims/ed-fi/surveyResponsePersonTargetAssociation'),
        (N'http://ed-fi.org/identity/claims/ed-fi/surveySectionResponsePersonTargetAssociation'),
        (N'http://ed-fi.org/identity/claims/ed-fi/surveySectionAggregateResponse');

    CREATE TABLE #Targets (
        Path NVARCHAR(400) COLLATE Latin1_General_100_BIN2 NOT NULL PRIMARY KEY,
        IsSurvey BIT NOT NULL
    );
    INSERT INTO #Targets (Path, IsSurvey)
    SELECT n.Path, s.IsSurvey
    FROM #Nodes n
    CROSS APPLY (
        SELECT CASE WHEN EXISTS (
            SELECT 1 FROM @resources r
            WHERE n.SurveyResourceName = r.Name
        ) THEN 1 ELSE 0 END AS IsSurvey
    ) s
    WHERE s.IsSurvey = 1
       OR (@placement = N'root' AND n.ChildCount = 0
           AND (n.Path = @dp OR LEFT(n.Path, LEN(@dp) + 1) = @dp + N'.'));

    SELECT TOP (1) @loc = t.Path FROM #Targets t JOIN #Nodes n ON n.Path = t.Path
    WHERE n.ChildCount > 0 ORDER BY t.Path;
    IF @loc IS NOT NULL
    BEGIN
        SET @msg = CONCAT(@script, N': survey-resource-not-leaf (hierarchy ', @hierarchyId, N', location ', @loc, N')');
        THROW 50000, @msg, 1;
    END;

    UPDATE n
    SET Rel = 1
    FROM #Nodes n
    WHERE n.Path = @dp OR LEFT(n.Path, LEN(@dp) + 1) = @dp + N'.'
       OR EXISTS (
           SELECT 1 FROM #Targets t
           WHERE t.Path = n.Path OR LEFT(t.Path, LEN(n.Path) + 1) = n.Path + N'.'
       );

    UPDATE n
    SET DefaultActionsType = a.ActionsType
    FROM #Nodes n
    CROSS APPLY (
        SELECT MAX(CASE WHEN o.[key] COLLATE Latin1_General_100_BIN2 = N'actions'
                          AND DATALENGTH(o.[key]) = DATALENGTH(N'actions')
                        THEN o.[type] END) AS ActionsType
        FROM OPENJSON(n.Node, N'$.defaultAuthorization') o
    ) a
    WHERE n.Rel = 1 AND n.DefaultType = 5;

    UPDATE #Nodes
    SET DefaultActionsJson = JSON_QUERY(Node, N'$.defaultAuthorization.actions')
    WHERE Rel = 1 AND DefaultActionsType = 4;

    SELECT TOP (1) @loc = Path FROM #Nodes
    WHERE Rel = 1 AND DefaultType IS NOT NULL AND DefaultType NOT IN (0, 5)
       OR Rel = 1 AND DefaultType = 5 AND DefaultActionsType IS NOT NULL AND DefaultActionsType <> 4
    ORDER BY Path;
    IF @loc IS NOT NULL
    BEGIN
        SET @msg = CONCAT(@script, N': malformed-policy (hierarchy ', @hierarchyId, N', location ', @loc, N', defaultAuthorization)');
        THROW 50000, @msg, 1;
    END;

    SELECT TOP (1) @loc = Path FROM #Nodes WHERE Rel = 1 AND ClaimSetsType IS NOT NULL AND ClaimSetsType <> 4 ORDER BY Path;
    IF @loc IS NOT NULL
    BEGIN
        SET @msg = CONCAT(@script, N': malformed-policy (hierarchy ', @hierarchyId, N', location ', @loc, N', claimSets)');
        THROW 50000, @msg, 1;
    END;

    CREATE TABLE #DefActs (
        NodePath NVARCHAR(400) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ActIdx INT NOT NULL,
        ActType INT NOT NULL,
        ActValue NVARCHAR(MAX) NULL,
        ActName NVARCHAR(MAX) COLLATE Latin1_General_100_BIN2 NULL,
        StratType INT NULL,
        StratJson NVARCHAR(MAX) NULL,
        StratCount INT NOT NULL DEFAULT 0,
        StratInvalid INT NOT NULL DEFAULT 0,
        NameType INT NULL
    );

    INSERT INTO #DefActs (NodePath, ActIdx, ActType, ActValue)
    SELECT n.Path, CAST(a.[key] AS INT), a.[type], a.[value]
    FROM #Nodes n
    CROSS APPLY OPENJSON(n.DefaultActionsJson) a
    WHERE n.Rel = 1 AND n.DefaultActionsType = 4;

    UPDATE d
    SET ActName = x.ActName,
        NameType = x.NameType,
        StratType = x.StratType,
        StratJson = x.StratJson
    FROM #DefActs d
    CROSS APPLY (
        SELECT
            MAX(CASE WHEN o.[key] COLLATE Latin1_General_100_BIN2 = N'name'
                      AND DATALENGTH(o.[key]) = DATALENGTH(N'name')
                THEN o.[value] END) AS ActName,
            MAX(CASE WHEN o.[key] COLLATE Latin1_General_100_BIN2 = N'name'
                      AND DATALENGTH(o.[key]) = DATALENGTH(N'name')
                THEN o.[type] END) AS NameType,
            MAX(CASE WHEN o.[key] COLLATE Latin1_General_100_BIN2 = N'authorizationStrategies'
                      AND DATALENGTH(o.[key]) = DATALENGTH(N'authorizationStrategies')
                THEN o.[type] END) AS StratType,
            MAX(CASE WHEN o.[key] COLLATE Latin1_General_100_BIN2 = N'authorizationStrategies'
                      AND DATALENGTH(o.[key]) = DATALENGTH(N'authorizationStrategies')
                THEN o.[value] END) AS StratJson
        FROM OPENJSON(d.ActValue) o
    ) x
    WHERE d.ActType = 5;

    SELECT TOP (1) @loc = NodePath FROM #DefActs
    WHERE ActType <> 5 OR ActName IS NULL OR NameType <> 1 OR (StratType IS NOT NULL AND StratType <> 4)
    ORDER BY NodePath;
    IF @loc IS NOT NULL
    BEGIN
        SET @msg = CONCAT(@script, N': malformed-policy (hierarchy ', @hierarchyId, N', location ', @loc, N', default action)');
        THROW 50000, @msg, 1;
    END;

    UPDATE d
    SET StratCount = (SELECT COUNT(*) FROM OPENJSON(d.StratJson)),
        StratInvalid = (
            SELECT COUNT(*) FROM OPENJSON(d.StratJson) s
            WHERE s.[type] <> 5 OR NOT EXISTS (
                SELECT 1 FROM OPENJSON(CASE WHEN s.[type] = 5 THEN s.[value] ELSE N'{}' END) o
                WHERE o.[key] COLLATE Latin1_General_100_BIN2 = N'name'
                  AND DATALENGTH(o.[key]) = DATALENGTH(N'name') AND o.[type] = 1
            )
        )
    FROM #DefActs d
    WHERE d.StratType = 4;

    SELECT TOP (1) @loc = NodePath FROM #DefActs WHERE StratInvalid > 0 ORDER BY NodePath;
    IF @loc IS NOT NULL
    BEGIN
        SET @msg = CONCAT(@script, N': malformed-policy (hierarchy ', @hierarchyId, N', location ', @loc, N', default strategy)');
        THROW 50000, @msg, 1;
    END;

    CREATE TABLE #Grants (
        NodePath NVARCHAR(400) COLLATE Latin1_General_100_BIN2 NOT NULL,
        GrantIdx INT NOT NULL,
        GrantType INT NOT NULL,
        GrantValue NVARCHAR(MAX) NULL,
        GrantName NVARCHAR(MAX) NULL,
        GrantNameType INT NULL,
        ActionsType INT NULL,
        ActionsJson NVARCHAR(MAX) NULL,
        IsReader BIT NOT NULL DEFAULT 0
    );

    INSERT INTO #Grants (NodePath, GrantIdx, GrantType, GrantValue)
    SELECT n.Path, CAST(g.[key] AS INT), g.[type], g.[value]
    FROM #Nodes n
    CROSS APPLY OPENJSON(n.Node, N'$.claimSets') g
    WHERE n.Rel = 1 AND n.ClaimSetsType = 4;

    UPDATE g
    SET GrantName = x.GrantName,
        GrantNameType = x.NameType,
        ActionsType = x.ActionsType,
        ActionsJson = x.ActionsJson
    FROM #Grants g
    CROSS APPLY (
        SELECT
            MAX(CASE WHEN o.[key] COLLATE Latin1_General_100_BIN2 = N'name'
                      AND DATALENGTH(o.[key]) = DATALENGTH(N'name')
                THEN o.[value] END) AS GrantName,
            MAX(CASE WHEN o.[key] COLLATE Latin1_General_100_BIN2 = N'name'
                      AND DATALENGTH(o.[key]) = DATALENGTH(N'name')
                THEN o.[type] END) AS NameType,
            MAX(CASE WHEN o.[key] COLLATE Latin1_General_100_BIN2 = N'actions'
                      AND DATALENGTH(o.[key]) = DATALENGTH(N'actions')
                THEN o.[type] END) AS ActionsType,
            MAX(CASE WHEN o.[key] COLLATE Latin1_General_100_BIN2 = N'actions'
                      AND DATALENGTH(o.[key]) = DATALENGTH(N'actions')
                THEN o.[value] END) AS ActionsJson
        FROM OPENJSON(g.GrantValue) o
    ) x
    WHERE g.GrantType = 5;

    SELECT TOP (1) @loc = NodePath FROM #Grants
    WHERE GrantType <> 5 OR GrantName IS NULL OR GrantNameType <> 1 OR (ActionsType IS NOT NULL AND ActionsType <> 4)
    ORDER BY NodePath;
    IF @loc IS NOT NULL
    BEGIN
        SET @msg = CONCAT(@script, N': malformed-policy (hierarchy ', @hierarchyId, N', location ', @loc, N', claim set grant)');
        THROW 50000, @msg, 1;
    END;

    UPDATE #Grants
    SET IsReader = 1
    WHERE GrantName COLLATE Latin1_General_100_BIN2 NOT LIKE N'%[^ -~]%'
      AND DATALENGTH(GrantName) = DATALENGTH(@reader)
      AND UPPER(GrantName COLLATE Latin1_General_100_BIN2) = UPPER(@reader COLLATE Latin1_General_100_BIN2);

    CREATE TABLE #Actions (
        NodePath NVARCHAR(400) COLLATE Latin1_General_100_BIN2 NOT NULL,
        GrantIdx INT NOT NULL,
        ActIdx INT NOT NULL,
        ActType INT NOT NULL,
        ActValue NVARCHAR(MAX) NULL,
        ActName NVARCHAR(MAX) COLLATE Latin1_General_100_BIN2 NULL,
        NameType INT NULL,
        OverridesType INT NULL,
        OverridesJson NVARCHAR(MAX) NULL,
        OverridesCount INT NOT NULL DEFAULT 0,
        OverridesInvalid INT NOT NULL DEFAULT 0,
        Added BIT NOT NULL DEFAULT 0
    );

    INSERT INTO #Actions (NodePath, GrantIdx, ActIdx, ActType, ActValue)
    SELECT g.NodePath, g.GrantIdx, CAST(a.[key] AS INT), a.[type], a.[value]
    FROM #Grants g
    CROSS APPLY OPENJSON(g.ActionsJson) a
    WHERE g.ActionsType = 4;

    UPDATE a
    SET ActName = x.ActName,
        NameType = x.NameType,
        OverridesType = x.OverridesType,
        OverridesJson = x.OverridesJson
    FROM #Actions a
    CROSS APPLY (
        SELECT
            MAX(CASE WHEN o.[key] COLLATE Latin1_General_100_BIN2 = N'name'
                      AND DATALENGTH(o.[key]) = DATALENGTH(N'name')
                THEN o.[value] END) AS ActName,
            MAX(CASE WHEN o.[key] COLLATE Latin1_General_100_BIN2 = N'name'
                      AND DATALENGTH(o.[key]) = DATALENGTH(N'name')
                THEN o.[type] END) AS NameType,
            MAX(CASE WHEN o.[key] COLLATE Latin1_General_100_BIN2 = N'authorizationStrategyOverrides'
                      AND DATALENGTH(o.[key]) = DATALENGTH(N'authorizationStrategyOverrides')
                THEN o.[type] END) AS OverridesType,
            MAX(CASE WHEN o.[key] COLLATE Latin1_General_100_BIN2 = N'authorizationStrategyOverrides'
                      AND DATALENGTH(o.[key]) = DATALENGTH(N'authorizationStrategyOverrides')
                THEN o.[value] END) AS OverridesJson
        FROM OPENJSON(a.ActValue) o
    ) x
    WHERE a.ActType = 5;

    SELECT TOP (1) @loc = NodePath FROM #Actions
    WHERE ActType <> 5 OR ActName IS NULL OR NameType <> 1 OR (OverridesType IS NOT NULL AND OverridesType <> 4)
    ORDER BY NodePath;
    IF @loc IS NOT NULL
    BEGIN
        SET @msg = CONCAT(@script, N': malformed-policy (hierarchy ', @hierarchyId, N', location ', @loc, N', action)');
        THROW 50000, @msg, 1;
    END;

    UPDATE a
    SET OverridesCount = (SELECT COUNT(*) FROM OPENJSON(a.OverridesJson)),
        OverridesInvalid = (
            SELECT COUNT(*) FROM OPENJSON(a.OverridesJson) s
            WHERE s.[type] <> 5 OR NOT EXISTS (
                SELECT 1 FROM OPENJSON(CASE WHEN s.[type] = 5 THEN s.[value] ELSE N'{}' END) o
                WHERE o.[key] COLLATE Latin1_General_100_BIN2 = N'name'
                  AND DATALENGTH(o.[key]) = DATALENGTH(N'name') AND o.[type] = 1
            )
        )
    FROM #Actions a
    WHERE a.OverridesType = 4;

    SELECT TOP (1) @loc = NodePath FROM #Actions WHERE OverridesInvalid > 0 ORDER BY NodePath;
    IF @loc IS NOT NULL
    BEGIN
        SET @msg = CONCAT(@script, N': malformed-policy (hierarchy ', @hierarchyId, N', location ', @loc, N', override)');
        THROW 50000, @msg, 1;
    END;

    -- More than one equivalent Reader assignment on a claim is ambiguous, and so is a repeated
    -- action name inside one Reader assignment.
    SELECT TOP (1) @loc = NodePath FROM #Grants WHERE IsReader = 1 GROUP BY NodePath HAVING COUNT(*) > 1 ORDER BY NodePath;
    IF @loc IS NOT NULL
    BEGIN
        SET @msg = CONCAT(@script, N': reader-assignment-duplicate (hierarchy ', @hierarchyId, N', location ', @loc, N')');
        THROW 50000, @msg, 1;
    END;

    SELECT TOP (1) @loc = a.NodePath
    FROM #Actions a
    JOIN #Grants g ON g.NodePath = a.NodePath AND g.GrantIdx = a.GrantIdx AND g.IsReader = 1
    GROUP BY a.NodePath, a.GrantIdx, a.ActName, DATALENGTH(a.ActName)
    HAVING COUNT(*) > 1
    ORDER BY a.NodePath;
    IF @loc IS NOT NULL
    BEGIN
        SET @msg = CONCAT(@script, N': reader-action-duplicate (hierarchy ', @hierarchyId, N', location ', @loc, N')');
        THROW 50000, @msg, 1;
    END;

    -- The runtime resolver and DMS action matching already establish the required access.
    -- Keep structural/ambiguity checks above, but do not reclassify action casing in SQL.
    IF EXISTS (SELECT 1 FROM #SurveyReaderPolicy WHERE AlreadyCorrect = 1)
    BEGIN
        COMMIT TRANSACTION;
        RETURN;
    END;

    SET @patched = @doc;

    -- Only a root domain is patched; a custom placement is validated as it stands.
    IF @placement = N'root'
    BEGIN
        DECLARE @readerIndex INT;
        DECLARE @domainClaimSetsType INT;
        DECLARE @readerActionsType INT;
        DECLARE @hasRead BIT = 0;
        DECLARE @hasReadChanges BIT = 0;
        DECLARE @readerPath NVARCHAR(400);
        DECLARE @assignment NVARCHAR(MAX);
        DECLARE @rootOverride NVARCHAR(200);

        SELECT @domainClaimSetsType = ClaimSetsType FROM #Nodes WHERE Path = @dp;
        SELECT @readerIndex = GrantIdx, @readerActionsType = ActionsType FROM #Grants WHERE NodePath = @dp AND IsReader = 1;

        IF @readerIndex IS NOT NULL
        BEGIN
            SELECT TOP (1) @detail = a.ActName
            FROM #Actions a
            WHERE a.NodePath = @dp AND a.GrantIdx = @readerIndex
              AND NOT EXISTS (
                    SELECT 1 FROM #SurveyActionNames m
                    WHERE m.Name = a.ActName AND DATALENGTH(m.Name) = DATALENGTH(a.ActName)
              )
            ORDER BY a.ActIdx;
            IF @detail IS NOT NULL
            BEGIN
                SET @msg = CONCAT(@script, N': reader-action-unsupported (hierarchy ', @hierarchyId, N', location ', @dp, N')');
                THROW 50000, @msg, 1;
            END;

            -- A Reader override on the domain is rejected only if the domain itself is edited.
            SELECT TOP (1) @rootOverride = m.Canonical
            FROM #Actions a
            JOIN #SurveyActionNames m ON m.Name = a.ActName AND DATALENGTH(m.Name) = DATALENGTH(a.ActName)
            WHERE a.NodePath = @dp AND a.GrantIdx = @readerIndex AND a.OverridesCount > 0
            ORDER BY a.ActIdx;

            IF EXISTS (
                SELECT 1 FROM #Actions
                WHERE NodePath = @dp AND GrantIdx = @readerIndex
                  AND EXISTS (SELECT 1 FROM #SurveyActionNames m WHERE m.Name = ActName
                      AND DATALENGTH(m.Name) = DATALENGTH(ActName) AND m.Canonical = N'Read')
            )
                SET @hasRead = 1;
            IF EXISTS (
                SELECT 1 FROM #Actions
                WHERE NodePath = @dp AND GrantIdx = @readerIndex
                  AND EXISTS (SELECT 1 FROM #SurveyActionNames m WHERE m.Name = ActName
                      AND DATALENGTH(m.Name) = DATALENGTH(ActName) AND m.Canonical = N'ReadChanges')
            )
                SET @hasReadChanges = 1;

            SET @readerPath = CONCAT(@dp, N'.claimSets[', @readerIndex, N']');

            IF @hasRead = 0 OR @hasReadChanges = 0
            BEGIN
                SET @changed = 1;
                IF @readerActionsType IS NULL
                    SET @patched = JSON_MODIFY(@patched, CONCAT(@readerPath, N'.actions'),
                        JSON_QUERY(N'[{"name":"Read"},{"name":"ReadChanges"}]'));
                ELSE
                BEGIN
                    IF @hasRead = 0
                        SET @patched = JSON_MODIFY(@patched, CONCAT(N'append ', @readerPath, N'.actions'),
                            JSON_QUERY(N'{"name":"Read"}'));
                    IF @hasReadChanges = 0
                        SET @patched = JSON_MODIFY(@patched, CONCAT(N'append ', @readerPath, N'.actions'),
                            JSON_QUERY(N'{"name":"ReadChanges"}'));
                END;

                -- The same completion, as the effective policy check below will see it.
                IF @hasRead = 0
                    INSERT INTO #Actions (NodePath, GrantIdx, ActIdx, ActType, ActName, Added)
                    VALUES (@dp, @readerIndex, 1000, 5, N'Read', 1);
                IF @hasReadChanges = 0
                    INSERT INTO #Actions (NodePath, GrantIdx, ActIdx, ActType, ActName, Added)
                    VALUES (@dp, @readerIndex, 1001, 5, N'ReadChanges', 1);
            END;
        END;
        ELSE
        BEGIN
            SET @changed = 1;
            SET @assignment = JSON_MODIFY(
                N'{"name":"","actions":[{"name":"Read"},{"name":"ReadChanges"}]}', N'$.name', @readerName);

            IF @domainClaimSetsType IS NULL
                SET @patched = JSON_MODIFY(@patched, CONCAT(@dp, N'.claimSets'),
                    JSON_QUERY(CONCAT(N'[', @assignment, N']')));
            ELSE
                SET @patched = JSON_MODIFY(@patched, CONCAT(N'append ', @dp, N'.claimSets'), JSON_QUERY(@assignment));

            INSERT INTO #Grants (NodePath, GrantIdx, GrantType, GrantName, ActionsType, IsReader)
            VALUES (@dp, -1, 5, @readerName, 4, 1);
            INSERT INTO #Actions (NodePath, GrantIdx, ActIdx, ActType, ActName, Added)
            VALUES (@dp, -1, 0, 5, N'Read', 1), (@dp, -1, 1, 5, N'ReadChanges', 1);
        END;

        -- When the domain grant would change an extension leaf's effective policy, grant the
        -- shipped survey leaves under the domain instead, so every other leaf keeps its policy.
        -- A survey leaf resolves defaults from its own lineage and takes the nearest grant of each
        -- exact action name, so it gets the policy the domain grant would give it. An action name
        -- the leaf already receives from a Reader grant below the domain is not added again.
        IF EXISTS (SELECT 1 FROM #Actions WHERE Added = 1)
           AND EXISTS (SELECT 1 FROM #SurveyReaderPolicy WHERE ExtensionPolicyChecked = 1)
           AND EXISTS (SELECT 1 FROM #SurveyExtensionChanges)
        BEGIN
            SET @patched = @doc;
            SET @changed = 0;
            DELETE FROM #Actions WHERE Added = 1;
            DELETE FROM #Grants WHERE NodePath = @dp AND GrantIdx = -1;

            DECLARE @leafPath NVARCHAR(400);
            DECLARE @leafIndex INT;
            DECLARE @leafActionsType INT;
            DECLARE @leafClaimSetsType INT;
            DECLARE @leafAddRead BIT;
            DECLARE @leafAddReadChanges BIT;
            DECLARE survey_leaves CURSOR LOCAL FAST_FORWARD FOR
                SELECT t.Path FROM #Targets t
                WHERE t.IsSurvey = 1 AND LEFT(t.Path, LEN(@dp) + 1) = @dp + N'.'
                ORDER BY t.Path;
            OPEN survey_leaves;
            FETCH NEXT FROM survey_leaves INTO @leafPath;
            WHILE @@FETCH_STATUS = 0
            BEGIN
                SELECT
                    @leafAddRead = CASE WHEN @hasRead = 0 AND COUNT(CASE WHEN a.ActName = N'Read'
                        AND DATALENGTH(a.ActName) = DATALENGTH(N'Read') THEN 1 END) = 0 THEN 1 ELSE 0 END,
                    @leafAddReadChanges = CASE WHEN @hasReadChanges = 0 AND COUNT(CASE WHEN a.ActName = N'ReadChanges'
                        AND DATALENGTH(a.ActName) = DATALENGTH(N'ReadChanges') THEN 1 END) = 0 THEN 1 ELSE 0 END
                FROM #Actions a
                JOIN #Grants g ON g.NodePath = a.NodePath AND g.GrantIdx = a.GrantIdx AND g.IsReader = 1
                WHERE LEFT(a.NodePath, LEN(@dp) + 1) = @dp + N'.'
                  AND (a.NodePath = @leafPath OR LEFT(@leafPath, LEN(a.NodePath) + 1) = a.NodePath + N'.');

                IF @leafAddRead = 1 OR @leafAddReadChanges = 1
                BEGIN
                    SET @changed = 1;
                    SET @leafIndex = NULL;
                    SET @leafActionsType = NULL;
                    SELECT @leafIndex = GrantIdx, @leafActionsType = ActionsType
                    FROM #Grants WHERE NodePath = @leafPath AND IsReader = 1;

                    IF @leafIndex IS NULL
                    BEGIN
                        SET @assignment = JSON_MODIFY(N'{"name":"","actions":[]}', N'$.name', @readerName);
                        IF @leafAddRead = 1
                            SET @assignment = JSON_MODIFY(@assignment, N'append $.actions', JSON_QUERY(N'{"name":"Read"}'));
                        IF @leafAddReadChanges = 1
                            SET @assignment = JSON_MODIFY(@assignment, N'append $.actions', JSON_QUERY(N'{"name":"ReadChanges"}'));
                        SELECT @leafClaimSetsType = ClaimSetsType FROM #Nodes WHERE Path = @leafPath;
                        IF @leafClaimSetsType IS NULL
                            SET @patched = JSON_MODIFY(@patched, CONCAT(@leafPath, N'.claimSets'),
                                JSON_QUERY(CONCAT(N'[', @assignment, N']')));
                        ELSE
                            SET @patched = JSON_MODIFY(@patched, CONCAT(N'append ', @leafPath, N'.claimSets'), JSON_QUERY(@assignment));
                        SET @leafIndex = -1;
                        INSERT INTO #Grants (NodePath, GrantIdx, GrantType, GrantName, ActionsType, IsReader)
                        VALUES (@leafPath, -1, 5, @readerName, 4, 1);
                    END
                    ELSE
                    BEGIN
                        SET @readerPath = CONCAT(@leafPath, N'.claimSets[', @leafIndex, N']');
                        IF @leafActionsType IS NULL
                            SET @patched = JSON_MODIFY(@patched, CONCAT(@readerPath, N'.actions'), JSON_QUERY(N'[]'));
                        IF @leafAddRead = 1
                            SET @patched = JSON_MODIFY(@patched, CONCAT(N'append ', @readerPath, N'.actions'),
                                JSON_QUERY(N'{"name":"Read"}'));
                        IF @leafAddReadChanges = 1
                            SET @patched = JSON_MODIFY(@patched, CONCAT(N'append ', @readerPath, N'.actions'),
                                JSON_QUERY(N'{"name":"ReadChanges"}'));
                    END;

                    -- The same additions, as the effective policy check below will see them.
                    IF @leafAddRead = 1
                        INSERT INTO #Actions (NodePath, GrantIdx, ActIdx, ActType, ActName, Added)
                        VALUES (@leafPath, @leafIndex, 1000, 5, N'Read', 1);
                    IF @leafAddReadChanges = 1
                        INSERT INTO #Actions (NodePath, GrantIdx, ActIdx, ActType, ActName, Added)
                        VALUES (@leafPath, @leafIndex, 1001, 5, N'ReadChanges', 1);
                END;

                FETCH NEXT FROM survey_leaves INTO @leafPath;
            END;
            CLOSE survey_leaves;
            DEALLOCATE survey_leaves;
        END
        ELSE IF @rootOverride IS NOT NULL
        BEGIN
            SET @msg = CONCAT(@script, N': reader-override (hierarchy ', @hierarchyId, N', location ', @dp, N', action ', @rootOverride, N')');
            THROW 50000, @msg, 1;
        END;

        -- Only when the domain itself is edited: each action added to it needs a domain default
        -- whose first exact entry, the one the resolver uses, is nonempty and contains only
        -- NamespaceBased. Survey-leaf grants take defaults from each leaf's lineage instead, and
        -- the effective-policy check below validates them.
        DECLARE @requiredAction NVARCHAR(20);
        DECLARE required_actions CURSOR LOCAL FAST_FORWARD FOR
            SELECT DISTINCT ActName FROM #Actions WHERE Added = 1 AND NodePath = @dp;
        OPEN required_actions;
        FETCH NEXT FROM required_actions INTO @requiredAction;
        WHILE @@FETCH_STATUS = 0
        BEGIN
            IF NOT EXISTS (
                SELECT 1
                FROM (
                    SELECT TOP (1) d.StratCount, d.StratJson
                    FROM #DefActs d
                    WHERE d.NodePath = @dp AND d.ActName = @requiredAction
                      AND DATALENGTH(d.ActName) = DATALENGTH(@requiredAction)
                    ORDER BY d.ActIdx
                ) d
                WHERE d.StratCount > 0
                  AND d.StratCount = (
                      SELECT COUNT(*) FROM OPENJSON(d.StratJson) s
                      WHERE JSON_VALUE(s.[value], N'$.name') COLLATE Latin1_General_100_BIN2 = N'NamespaceBased'
                        AND DATALENGTH(JSON_VALUE(s.[value], N'$.name')) = DATALENGTH(N'NamespaceBased')
                  )
            )
            BEGIN
                SET @msg = CONCAT(@script, N': domain-default-incompatible (hierarchy ', @hierarchyId, N', location ', @dp, N', action ', @requiredAction, N')');
                THROW 50000, @msg, 1;
            END;

            FETCH NEXT FROM required_actions INTO @requiredAction;
        END;
        CLOSE required_actions;
        DEALLOCATE required_actions;
    END;

    -- The resulting effective Reader policy of every survey leaf, as the resolver computes it:
    -- each leaf's lineage runs from the leaf to the root, the nearest grant of an action and the
    -- nearest default win.
    CREATE TABLE #Lineage (
        LeafPath NVARCHAR(400) COLLATE Latin1_General_100_BIN2 NOT NULL,
        NodePath NVARCHAR(400) COLLATE Latin1_General_100_BIN2 NOT NULL,
        Rnk INT NOT NULL,
        ParentPath NVARCHAR(400) COLLATE Latin1_General_100_BIN2 NULL,
        IsSurvey BIT NOT NULL
    );

    WITH Walk AS (
        SELECT l.Path AS LeafPath, l.Path AS NodePath, 0 AS Rnk, l.ParentPath, t.IsSurvey
        FROM #Targets t
        JOIN #Nodes l ON l.Path = t.Path
        UNION ALL
        SELECT w.LeafPath, p.Path, w.Rnk + 1, p.ParentPath, w.IsSurvey
        FROM Walk w
        JOIN #Nodes p ON p.Path = w.ParentPath
    )
    INSERT INTO #Lineage (LeafPath, NodePath, Rnk, ParentPath, IsSurvey)
    SELECT LeafPath, NodePath, Rnk, ParentPath, IsSurvey FROM Walk;

    SELECT TOP (1) @loc = leaf.LeafPath
    FROM (
        SELECT DISTINCT li.LeafPath, n.SurveyResourceName
        FROM #Lineage li JOIN #Nodes n ON n.Path = li.LeafPath WHERE li.IsSurvey = 1
    ) leaf
    WHERE NOT EXISTS (
        SELECT 1 FROM #Lineage li
        JOIN #Nodes n ON n.Path = li.LeafPath
        JOIN #Grants g ON g.NodePath = li.NodePath AND g.IsReader = 1
        WHERE n.SurveyResourceName = leaf.SurveyResourceName
    )
    ORDER BY leaf.LeafPath;
    IF @loc IS NOT NULL
    BEGIN
        SET @msg = CONCAT(@script, N': reader-leaf-not-granted (hierarchy ', @hierarchyId, N', location ', @loc, N')');
        THROW 50000, @msg, 1;
    END;

    SELECT g.LeafPath, n.SurveyResourceName, g.ActName, g.OverridesCount, g.OverridesJson, g.Added, g.IsSurvey
    INTO #LeafGranted
    FROM (
        SELECT li.LeafPath, li.IsSurvey, a.ActName, a.OverridesCount, a.OverridesJson, a.Added,
               ROW_NUMBER() OVER (PARTITION BY li.LeafPath, a.ActName, DATALENGTH(a.ActName) ORDER BY li.Rnk, a.ActIdx) AS rn
        FROM #Lineage li
        JOIN #Grants g ON g.NodePath = li.NodePath AND g.IsReader = 1
        JOIN #Actions a ON a.NodePath = g.NodePath AND a.GrantIdx = g.GrantIdx
    ) g
    JOIN #Nodes n ON n.Path = g.LeafPath
    WHERE g.rn = 1;

    SELECT d.LeafPath, d.ActName, d.StratJson
    INTO #LeafDefaults
    FROM (
        SELECT li.LeafPath, a.ActName, a.StratJson,
               ROW_NUMBER() OVER (PARTITION BY li.LeafPath, a.ActName, DATALENGTH(a.ActName) ORDER BY li.Rnk, a.ActIdx) AS rn
        FROM #Lineage li
        JOIN #DefActs a ON a.NodePath = li.NodePath
    ) d
    WHERE d.rn = 1;

    -- Exactly Read and ReadChanges are granted across all DMS-equivalent resource URIs.
    SELECT TOP (1) @loc = x.LeafPath, @detail = x.ActName
    FROM (
        SELECT lg.LeafPath, lg.ActName FROM #LeafGranted lg
        WHERE lg.IsSurvey = 1 AND NOT EXISTS (
            SELECT 1 FROM #SurveyActionNames m
            WHERE m.Name = lg.ActName AND DATALENGTH(m.Name) = DATALENGTH(lg.ActName)
        )
        UNION ALL
        SELECT lf.LeafPath, r.ActName
        FROM (
            SELECT DISTINCT li.LeafPath, n.SurveyResourceName
            FROM #Lineage li JOIN #Nodes n ON n.Path = li.LeafPath WHERE li.IsSurvey = 1
        ) lf
        CROSS JOIN (VALUES (N'Read'), (N'ReadChanges')) r(ActName)
        WHERE NOT EXISTS (
            SELECT 1 FROM #LeafGranted lg
            JOIN #SurveyActionNames m ON m.Name = lg.ActName AND DATALENGTH(m.Name) = DATALENGTH(lg.ActName)
            WHERE lg.SurveyResourceName = lf.SurveyResourceName AND m.Canonical = r.ActName
        )
    ) x
    ORDER BY x.LeafPath, x.ActName;
    IF @loc IS NOT NULL
    BEGIN
        SET @msg = CONCAT(@script, N': reader-effective-policy (hierarchy ', @hierarchyId, N', location ', @loc, N')');
        THROW 50000, @msg, 1;
    END;

    -- Resolve defaults per occurrence using the original spelling, then combine equivalent
    -- resource URIs and action names as DMS does.
    -- Empty aliases contribute no strategies; every combined list must contain NamespaceBased
    -- and no other strategy, even when another alias supplies the required strategy.
    SELECT TOP (1) @loc = MIN(lg.LeafPath), @detail = m.Canonical
    FROM #LeafGranted lg
    JOIN #SurveyActionNames m ON m.Name = lg.ActName AND DATALENGTH(m.Name) = DATALENGTH(lg.ActName)
    LEFT JOIN #LeafDefaults ld ON ld.LeafPath = lg.LeafPath AND ld.ActName = lg.ActName
                              AND DATALENGTH(ld.ActName) = DATALENGTH(lg.ActName)
    OUTER APPLY OPENJSON(CASE WHEN lg.OverridesCount > 0 THEN lg.OverridesJson ELSE ld.StratJson END) s
    WHERE lg.IsSurvey = 1
    GROUP BY lg.SurveyResourceName, m.Canonical
    HAVING COUNT(s.[key]) = 0 OR MAX(
        CASE WHEN s.[key] IS NULL THEN 0
             WHEN JSON_VALUE(s.[value], N'$.name') COLLATE Latin1_General_100_BIN2 = N'NamespaceBased'
                  AND DATALENGTH(JSON_VALUE(s.[value], N'$.name')) = DATALENGTH(N'NamespaceBased') THEN 0
             ELSE 1 END
    ) = 1
    ORDER BY MIN(lg.LeafPath), m.Canonical;
    IF @loc IS NOT NULL
    BEGIN
        SET @msg = CONCAT(@script, N': reader-effective-policy (hierarchy ', @hierarchyId, N', location ', @loc, N', action ', @detail, N')');
        THROW 50000, @msg, 1;
    END;

    -- The runtime resolver compares extension policies before and after completion, including
    -- strategies and DMS-equivalent action spellings. If it cannot classify malformed policy,
    -- retain the conservative no-new-grant check.
    SELECT TOP (1) @loc = lg.LeafPath, @detail = lg.ActName
    FROM #LeafGranted lg
    WHERE lg.IsSurvey = 0 AND lg.Added = 1 AND (
        EXISTS (SELECT 1 FROM #SurveyReaderPolicy WHERE ExtensionPolicyChecked = 0)
        OR EXISTS (SELECT 1 FROM #SurveyExtensionChanges e WHERE e.Path = lg.LeafPath)
    )
    ORDER BY lg.LeafPath, lg.ActName;
    IF @loc IS NOT NULL
    BEGIN
        SET @msg = CONCAT(@script, N': reader-nonsurvey-leaf-gains-access (hierarchy ', @hierarchyId, N', location ', @loc, N', action ', @detail, N')');
        THROW 50000, @msg, 1;
    END;

    IF @changed = 1
    BEGIN
        SET @newToken = SYSUTCDATETIME();
        IF @newToken <= @oldToken
            SET @newToken = DATEADD(MICROSECOND, 1, @oldToken);

        UPDATE dmscs.ClaimsHierarchy
        SET Hierarchy = @patched,
            LastModifiedDate = @newToken,
            LastModifiedAt = SYSUTCDATETIME(),
            ModifiedBy = @script
        WHERE Id = @hierarchyId;
    END;

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
