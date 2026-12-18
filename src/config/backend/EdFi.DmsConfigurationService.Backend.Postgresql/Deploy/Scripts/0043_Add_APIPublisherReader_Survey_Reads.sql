-- SPDX-License-Identifier: Apache-2.0
-- Licensed to the Ed-Fi Alliance under one or more agreements.
-- The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
-- See the LICENSE and NOTICES files in the project root for more information.

-- DMS-1677: grants the shipped EdFiAPIPublisherReader claim set Read and ReadChanges on the survey
-- domain of a catalog that was loaded before the DS 6.1 embedded claims carried that assignment.
--
-- A catalog loads the embedded claims only while its claims tables are empty, so an existing
-- catalog keeps its stored hierarchy; this script patches that one stored hierarchy in place.
--
--   * Both claims tables empty: nothing to do. The first load uses the configured source.
--   * A populated catalog without a stored hierarchy, with an empty hierarchy, without the survey
--     domain or without the Reader catalog identity is not applicable and is left unchanged with a
--     diagnostic. A DS 6.1-identified catalog must hold exactly one survey domain, at the root or at a custom
--     placement (a domain directly under relationshipBasedData counts as custom there).
--     Only root-domain catalogs require exactly one catalog claim set equivalent to the Reader,
--     and that identity must be system-reserved; a non-reserved identity is left unchanged.
--     Claim sets defined by Hybrid fragments are registered as system-reserved.
--   * Root domain: only the missing Read / ReadChanges action objects are appended, in that order,
--     to the Reader assignment, which is created only when absent. A compatible assignment keeps its
--     spelling, action objects and order.
--   * Only a catalog that holds a DS 6.1-only survey claim is edited or validated. Otherwise a
--     tpdm survey association identifies the DS 5.2 no-op, and a catalog with neither
--     discriminator is left unchanged with a diagnostic, at any domain placement.
--   * Skips are reported as a result set ("Migration0043Skipped") so the DbUp log shows the reason.
--   * DS 6.1 custom placement: nothing is patched; the existing policy must already pass the check below.
--   * In a DS 6.1-identified catalog with a root or custom domain, the resulting effective Reader policy of every shipped survey
--     resource that exists (including custom placements; an omitted resource is not an error) must
--     be exactly Read and ReadChanges, each NamespaceBased, using the resolver's leaf-to-root union
--     and nearest-default rules. Any other state is a conflict: the script raises an exception
--     naming a stable reason and the JSON location, writes nothing and is not journaled.
--   * Any other leaf under a root domain is not a survey resource and is not validated, but its
--     effective Reader policy must not change. When the domain grant would change it, the missing
--     actions are added to each shipped survey leaf under the domain instead, except an action the
--     leaf already receives from a Reader grant below the domain. If the runtime resolver cannot
--     classify the policy, a leaf that would gain Read or ReadChanges through inheritance is a
--     conflict (reader-nonsurvey-leaf-gains-access).
--
-- Claim-set names match as CMS matches them: exact, then OrdinalIgnoreCase. For all-ASCII names
-- that is "equal after ASCII upper-casing"; the "C" collation keeps upper() ASCII-only and
-- independent of the database collation, and a name with any non-ASCII character never matches.
-- Catalog ambiguity also uses DMS's InvariantCultureIgnoreCase comparison, prepared under the
-- same locks. Action matching uses the prepared DMS classifications; default lookup and strategy
-- names remain exact. Existing action objects and spelling are never normalized.
--
-- The catalog is locked SHARE and then the hierarchy EXCLUSIVE before anything is read, so a
-- concurrent writer is serialized and its committed change is what this script classifies. The
-- order matches CMS claims writes, which change ClaimSet before ClaimsHierarchy, so the script
-- cannot deadlock with them. A changed hierarchy
-- advances LastModifiedDate (the optimistic concurrency token) strictly above its previous value,
-- so a writer holding the pre-upgrade hierarchy fails with a conflict instead of removing the grant.
-- A no-op touches no row.
-- The DbUp code script begins the transaction and prepares runtime resource classifications.
LOCK TABLE "dmscs"."ClaimSet" IN SHARE MODE;
LOCK TABLE "dmscs"."ClaimsHierarchy" IN EXCLUSIVE MODE;
-- Diagnostic locations use JSON Pointers, not PostgreSQL array text: DbUp's console logger
-- treats braces in a provider error as composite-format placeholders and can mask the error.
-- A skip reason is returned as a result set after the block: DbUp logs result sets, not notices.
DROP TABLE IF EXISTS pg_temp."dms1677_outcome";
CREATE TEMP TABLE "dms1677_outcome" (reason text NOT NULL) ON COMMIT DROP;
DO $migration$
DECLARE
    c_script constant text := '0043_Add_APIPublisherReader_Survey_Reads';
    c_domain constant text := 'http://ed-fi.org/identity/claims/domains/surveyDomain';
    c_parent constant text := 'http://ed-fi.org/identity/claims/domains/relationshipBasedData';
    c_reader constant text := 'EdFiAPIPublisherReader';
    c_resources constant text[] := ARRAY[
        'http://ed-fi.org/identity/claims/ed-fi/survey',
        'http://ed-fi.org/identity/claims/ed-fi/surveyQuestion',
        'http://ed-fi.org/identity/claims/ed-fi/surveyQuestionResponse',
        'http://ed-fi.org/identity/claims/ed-fi/surveyResponse',
        'http://ed-fi.org/identity/claims/ed-fi/surveySection',
        'http://ed-fi.org/identity/claims/ed-fi/surveySectionResponse',
        'http://ed-fi.org/identity/claims/ed-fi/surveyResponsePersonTargetAssociation',
        'http://ed-fi.org/identity/claims/ed-fi/surveySectionResponsePersonTargetAssociation',
        'http://ed-fi.org/identity/claims/ed-fi/surveySectionAggregateResponse'
    ];
    -- Resources that only the DS 6.1 standard ships under ed-fi. DS 5.2 ships the two
    -- person-target associations under tpdm; surveySectionAggregateResponse is new in DS 6.1.
    c_ds61_only constant text[] := ARRAY[
        'http://ed-fi.org/identity/claims/ed-fi/surveyResponsePersonTargetAssociation',
        'http://ed-fi.org/identity/claims/ed-fi/surveySectionResponsePersonTargetAssociation',
        'http://ed-fi.org/identity/claims/ed-fi/surveySectionAggregateResponse'
    ];
    load_sql constant text := $load$
        INSERT INTO pg_temp."dms1677_nodes" (path, parent_path, depth, node, child_count)
        WITH RECURSIVE n AS (
            SELECT ARRAY[(e.o - 1)::text] AS path, NULL::text[] AS parent_path, 0 AS depth, e.value AS node
            FROM jsonb_array_elements($1) WITH ORDINALITY e(value, o)
            UNION ALL
            SELECT n.path || 'claims'::text || (e.o - 1)::text, n.path, n.depth + 1, e.value
            FROM n
            CROSS JOIN LATERAL jsonb_array_elements(n.node -> 'claims') WITH ORDINALITY e(value, o)
            WHERE jsonb_typeof(n.node -> 'claims') = 'array'
        )
        SELECT path, parent_path, depth, node,
               CASE WHEN jsonb_typeof(node -> 'claims') = 'array' THEN jsonb_array_length(node -> 'claims') ELSE 0 END
        FROM n
    $load$;

    claim_set_rows bigint;
    hierarchy_rows bigint;
    hierarchy_id bigint;
    old_token timestamp;
    doc jsonb;
    patched jsonb;
    reader_name text;
    reader_rows bigint;
    domain_rows bigint;
    domain_path text[];
    domain_node jsonb;
    placement text;
    reader_index int;
    reader_actions jsonb;
    missing jsonb;
    rec record;
    leaf record;
    cur record;
    cs record;
    act record;
    strat record;
    granted jsonb;
    defaults jsonb;
    included boolean;
    cur_path text[];
    loc text;
    names text[];
    canonical_names text[];
    expected_name text;
    added_actions text[] := ARRAY[]::text[];
    gained text;
    root_override text;
BEGIN
    SELECT count(*) INTO claim_set_rows FROM "dmscs"."ClaimSet";
    SELECT count(*) INTO hierarchy_rows FROM "dmscs"."ClaimsHierarchy";

    IF claim_set_rows = 0 AND hierarchy_rows = 0 THEN
        INSERT INTO pg_temp."dms1677_outcome" (reason) VALUES (format('%s: claims tables are empty; the first claims load supplies the Reader policy.', c_script));
        RETURN;
    END IF;

    -- CMS starts without a stored hierarchy (authorization metadata answers 404 until one is
    -- loaded), so a populated catalog without one has no survey policy to migrate.
    IF hierarchy_rows = 0 THEN
        INSERT INTO pg_temp."dms1677_outcome" (reason) VALUES (format('%s: hierarchy-missing; no stored claims hierarchy to migrate, catalog unchanged.', c_script));
        RETURN;
    END IF;
    IF hierarchy_rows > 1 THEN
        RAISE EXCEPTION '%: multiple-hierarchies (% stored claims hierarchies)', c_script, hierarchy_rows;
    END IF;

    SELECT "Id", "Hierarchy", "LastModifiedDate" INTO hierarchy_id, doc, old_token
    FROM "dmscs"."ClaimsHierarchy";

    IF jsonb_typeof(doc) IS DISTINCT FROM 'array' THEN
        RAISE EXCEPTION '%: hierarchy-not-array (hierarchy %, location root)', c_script, hierarchy_id;
    END IF;
    IF jsonb_array_length(doc) = 0 THEN
        INSERT INTO pg_temp."dms1677_outcome" (reason) VALUES (format('%s: hierarchy-empty; no claims to migrate, catalog unchanged.', c_script));
        RETURN;
    END IF;

    DROP TABLE IF EXISTS pg_temp."dms1677_nodes";
    CREATE TEMP TABLE "dms1677_nodes" (
        path text[] PRIMARY KEY,
        parent_path text[],
        depth int NOT NULL,
        node jsonb NOT NULL,
        child_count int NOT NULL
    ) ON COMMIT DROP;
    EXECUTE load_sql USING doc;

    -- Structure that every classification relies on, wherever the node is.
    SELECT '/' || array_to_string(n.path, '/') INTO loc FROM pg_temp."dms1677_nodes" n
    WHERE jsonb_typeof(n.node) IS DISTINCT FROM 'object' ORDER BY n.path::text LIMIT 1;
    IF loc IS NOT NULL THEN
        RAISE EXCEPTION '%: claim-not-object (hierarchy %, location %)', c_script, hierarchy_id, loc;
    END IF;

    SELECT '/' || array_to_string(n.path, '/') INTO loc FROM pg_temp."dms1677_nodes" n
    WHERE n.node -> 'claims' IS NOT NULL AND jsonb_typeof(n.node -> 'claims') <> 'array'
    ORDER BY n.path::text LIMIT 1;
    IF loc IS NOT NULL THEN
        RAISE EXCEPTION '%: claims-not-array (hierarchy %, location %)', c_script, hierarchy_id, loc;
    END IF;

    SELECT '/' || array_to_string(n.path, '/') INTO loc FROM pg_temp."dms1677_nodes" n
    WHERE n.node -> 'name' IS NOT NULL AND jsonb_typeof(n.node -> 'name') <> 'string'
    ORDER BY n.path::text LIMIT 1;
    IF loc IS NOT NULL THEN
        RAISE EXCEPTION '%: malformed-policy (hierarchy %, location %, claim name is not a string)',
            c_script, hierarchy_id, loc;
    END IF;

    -- Survey domains. A DS 6.1 catalog must hold exactly one; that is checked after identification.
    SELECT count(*) INTO domain_rows
    FROM pg_temp."dms1677_nodes" n
    WHERE ((n.node ->> 'name') COLLATE "C") ~ '^[ -~]*$'
      AND upper((n.node ->> 'name') COLLATE "C") = upper(c_domain COLLATE "C");
    IF domain_rows = 0 THEN
        INSERT INTO pg_temp."dms1677_outcome" (reason) VALUES (format('%s: survey-domain-missing; not applicable, catalog unchanged.', c_script));
        RETURN;
    END IF;

    -- Catalogs without the Reader are not applicable. Defer ambiguity checks until after the DS 5.2 no-op.
    SELECT count(*), min("ClaimSetName") INTO reader_rows, reader_name
    FROM "dmscs"."ClaimSet"
    WHERE ("ClaimSetName" COLLATE "C") ~ '^[ -~]*$'
      AND upper("ClaimSetName" COLLATE "C") = upper(c_reader COLLATE "C");
    IF reader_rows = 0 THEN
        INSERT INTO pg_temp."dms1677_outcome" (reason) VALUES (format('%s: reader-catalog-missing; not applicable, catalog unchanged.', c_script));
        RETURN;
    END IF;

    -- Several domains can reach this point; they are rejected only after identification. Take one
    -- deterministically, so plpgsql.extra_errors = 'too_many_rows' cannot fail a catalog here.
    SELECT n.path, n.node INTO domain_path, domain_node
    FROM pg_temp."dms1677_nodes" n
    WHERE ((n.node ->> 'name') COLLATE "C") ~ '^[ -~]*$'
      AND upper((n.node ->> 'name') COLLATE "C") = upper(c_domain COLLATE "C")
    ORDER BY n.path::text LIMIT 1;

    -- Placement: the root, directly beneath a root relationshipBasedData, or custom. Only a DS 6.1
    -- catalog reaches the checks below, and there a nested domain is treated as custom: its
    -- existing policy is validated but never changed.
    IF cardinality(domain_path) = 1 THEN
        placement := 'root';
    ELSIF cardinality(domain_path) = 3 AND EXISTS (
        SELECT 1 FROM pg_temp."dms1677_nodes" p
        WHERE p.path = domain_path[1:1]
          AND ((p.node ->> 'name') COLLATE "C") ~ '^[ -~]*$'
          AND upper((p.node ->> 'name') COLLATE "C") = upper(c_parent COLLATE "C")
    ) THEN
        placement := 'nested';
    ELSE
        placement := 'custom';
    END IF;

    -- Resource identity is prepared with DMS's InvariantCultureIgnoreCase comparison while
    -- holding these same table locks. SQL performs only exact lookup of the stored spelling.
    DROP TABLE IF EXISTS pg_temp."dms1677_names";
    CREATE TEMP TABLE "dms1677_names" ON COMMIT DROP AS
    SELECT n.path, r.canonical
    FROM pg_temp."dms1677_nodes" n
    JOIN pg_temp."dms1677_resource_names" r
      ON (n.node ->> 'name') COLLATE "C" = r.name COLLATE "C";

    -- Only a catalog positively identified as DS 6.1 is edited or validated. DS 6.1-only
    -- resources take precedence in mixed catalogs. Otherwise, TPDM survey claims identify DS 5.2
    -- independently of placement. A catalog with neither discriminator, at any placement, could be
    -- DS 5.2 and is left as configured: its existing policy may legitimately be read-only.
    IF EXISTS (
        SELECT 1 FROM pg_temp."dms1677_names" s
        WHERE s.canonical = ANY (c_ds61_only)
    ) THEN
        IF placement = 'nested' THEN
            placement := 'custom';
        END IF;
    ELSIF EXISTS (
        SELECT 1 FROM pg_temp."dms1677_nodes" n
        WHERE ((n.node ->> 'name') COLLATE "C") ~ '^[ -~]*$'
          AND upper((n.node ->> 'name') COLLATE "C") IN (
              upper('http://ed-fi.org/identity/claims/tpdm/surveyResponsePersonTargetAssociation' COLLATE "C"),
              upper('http://ed-fi.org/identity/claims/tpdm/surveySectionResponsePersonTargetAssociation' COLLATE "C")
          )
    ) THEN
        INSERT INTO pg_temp."dms1677_outcome" (reason)
        VALUES (format('%s: DS 5.2 survey claims; catalog unchanged.', c_script));
        RETURN;
    ELSE
        INSERT INTO pg_temp."dms1677_outcome" (reason)
        VALUES (format('%s: survey-standard-unidentified; no Data Standard-specific survey claims, Reader policy left as configured, catalog unchanged.', c_script));
        RETURN;
    END IF;

    -- A DS 6.1 catalog must hold exactly one survey domain. Checked only after identification,
    -- so a DS 5.2 or unidentified catalog is never rejected for its layout.
    IF domain_rows > 1 THEN
        RAISE EXCEPTION '%: survey-domain-duplicate (hierarchy %, % matches)', c_script, hierarchy_id, domain_rows;
    END IF;

    -- A root-domain upgrade needs an unambiguous catalog identity for its new grant.
    IF placement = 'root' AND (reader_rows > 1 OR
        (SELECT reader_identity_count > 1 FROM pg_temp."dms1677_policy")) THEN
        RAISE EXCEPTION '%: reader-catalog-duplicate (% equivalent claim sets)', c_script,
            greatest(reader_rows, (SELECT reader_identity_count FROM pg_temp."dms1677_policy"));
    END IF;
    IF placement = 'root' AND NOT EXISTS (
        SELECT 1 FROM "dmscs"."ClaimSet"
        WHERE "ClaimSetName" COLLATE "C" = reader_name COLLATE "C" AND "IsSystemReserved"
    ) THEN
        INSERT INTO pg_temp."dms1677_outcome" (reason)
        VALUES (format('%s: reader-catalog-not-system-reserved; custom Reader identity, catalog unchanged.', c_script));
        RETURN;
    END IF;

    -- Survey targets are validated: every shipped survey resource that exists, even when a custom
    -- hierarchy places it elsewhere; an intentionally omitted resource is left alone. Ancestors
    -- supply grants and defaults to the resolver. Under a root domain, every other leaf of the
    -- domain is a non-survey leaf: it is not validated, but the grant this script adds to the
    -- domain must not newly reach it.
    DROP TABLE IF EXISTS pg_temp."dms1677_targets";
    CREATE TEMP TABLE "dms1677_targets" (path text[] PRIMARY KEY, survey boolean NOT NULL) ON COMMIT DROP;
    INSERT INTO pg_temp."dms1677_targets" (path, survey)
    SELECT s.path, true FROM pg_temp."dms1677_names" s
    WHERE s.canonical = ANY (c_resources);
    IF placement = 'root' THEN
        INSERT INTO pg_temp."dms1677_targets" (path, survey)
        SELECT n.path, false FROM pg_temp."dms1677_nodes" n
        WHERE n.path[1:cardinality(domain_path)] = domain_path AND n.child_count = 0
          AND NOT EXISTS (SELECT 1 FROM pg_temp."dms1677_targets" t WHERE t.path = n.path);
    END IF;

    SELECT '/' || array_to_string(t.path, '/') INTO loc FROM pg_temp."dms1677_targets" t
    JOIN pg_temp."dms1677_nodes" n ON n.path = t.path
    WHERE n.child_count > 0 ORDER BY t.path::text LIMIT 1;
    IF loc IS NOT NULL THEN
        RAISE EXCEPTION '%: survey-resource-not-leaf (hierarchy %, location %)', c_script, hierarchy_id, loc;
    END IF;

    -- Shape and ambiguity of the root domain, its descendants, and every target's lineage.
    FOR rec IN
        SELECT n.path, n.node FROM pg_temp."dms1677_nodes" n
        WHERE n.path[1:cardinality(domain_path)] = domain_path
           OR EXISTS (
               SELECT 1 FROM pg_temp."dms1677_targets" t
               WHERE t.path[1:cardinality(n.path)] = n.path
           )
        ORDER BY n.path::text
    LOOP
        IF rec.node -> 'defaultAuthorization' IS NOT NULL THEN
            -- The model's defaultAuthorization is nullable and stored as JSON null when absent.
            IF jsonb_typeof(rec.node -> 'defaultAuthorization') NOT IN ('object', 'null') THEN
                RAISE EXCEPTION '%: malformed-policy (hierarchy %, location %, defaultAuthorization)',
                    c_script, hierarchy_id, '/' || array_to_string(rec.path, '/');
            END IF;
            IF rec.node -> 'defaultAuthorization' -> 'actions' IS NOT NULL THEN
                IF jsonb_typeof(rec.node -> 'defaultAuthorization' -> 'actions') <> 'array' THEN
                    RAISE EXCEPTION '%: malformed-policy (hierarchy %, location %, default actions)',
                        c_script, hierarchy_id, '/' || array_to_string(rec.path, '/');
                END IF;
                FOR act IN SELECT value FROM jsonb_array_elements(rec.node -> 'defaultAuthorization' -> 'actions') LOOP
                    IF jsonb_typeof(act.value) <> 'object' OR jsonb_typeof(act.value -> 'name') IS DISTINCT FROM 'string' THEN
                        RAISE EXCEPTION '%: malformed-policy (hierarchy %, location %, default action)',
                            c_script, hierarchy_id, '/' || array_to_string(rec.path, '/');
                    END IF;
                    IF act.value -> 'authorizationStrategies' IS NOT NULL THEN
                        IF jsonb_typeof(act.value -> 'authorizationStrategies') <> 'array' THEN
                            RAISE EXCEPTION '%: malformed-policy (hierarchy %, location %, default strategies)',
                                c_script, hierarchy_id, '/' || array_to_string(rec.path, '/');
                        END IF;
                        FOR strat IN SELECT value FROM jsonb_array_elements(act.value -> 'authorizationStrategies') LOOP
                            IF jsonb_typeof(strat.value) <> 'object' OR jsonb_typeof(strat.value -> 'name') IS DISTINCT FROM 'string' THEN
                                RAISE EXCEPTION '%: malformed-policy (hierarchy %, location %, default strategy)',
                                    c_script, hierarchy_id, '/' || array_to_string(rec.path, '/');
                            END IF;
                        END LOOP;
                    END IF;
                END LOOP;
            END IF;
        END IF;

        IF rec.node -> 'claimSets' IS NOT NULL THEN
            IF jsonb_typeof(rec.node -> 'claimSets') <> 'array' THEN
                RAISE EXCEPTION '%: malformed-policy (hierarchy %, location %, claimSets)',
                    c_script, hierarchy_id, '/' || array_to_string(rec.path, '/');
            END IF;
            FOR cs IN SELECT value FROM jsonb_array_elements(rec.node -> 'claimSets') LOOP
                IF jsonb_typeof(cs.value) <> 'object' OR jsonb_typeof(cs.value -> 'name') IS DISTINCT FROM 'string' THEN
                    RAISE EXCEPTION '%: malformed-policy (hierarchy %, location %, claim set grant)',
                        c_script, hierarchy_id, '/' || array_to_string(rec.path, '/');
                END IF;
                IF cs.value -> 'actions' IS NOT NULL THEN
                    IF jsonb_typeof(cs.value -> 'actions') <> 'array' THEN
                        RAISE EXCEPTION '%: malformed-policy (hierarchy %, location %, actions)',
                            c_script, hierarchy_id, '/' || array_to_string(rec.path, '/');
                    END IF;
                    FOR act IN SELECT value FROM jsonb_array_elements(cs.value -> 'actions') LOOP
                        IF jsonb_typeof(act.value) <> 'object' OR jsonb_typeof(act.value -> 'name') IS DISTINCT FROM 'string' THEN
                            RAISE EXCEPTION '%: malformed-policy (hierarchy %, location %, action)',
                                c_script, hierarchy_id, '/' || array_to_string(rec.path, '/');
                        END IF;
                        IF act.value -> 'authorizationStrategyOverrides' IS NOT NULL THEN
                            IF jsonb_typeof(act.value -> 'authorizationStrategyOverrides') <> 'array' THEN
                                RAISE EXCEPTION '%: malformed-policy (hierarchy %, location %, overrides)',
                                    c_script, hierarchy_id, '/' || array_to_string(rec.path, '/');
                            END IF;
                            FOR strat IN SELECT value FROM jsonb_array_elements(act.value -> 'authorizationStrategyOverrides') LOOP
                                IF jsonb_typeof(strat.value) <> 'object' OR jsonb_typeof(strat.value -> 'name') IS DISTINCT FROM 'string' THEN
                                    RAISE EXCEPTION '%: malformed-policy (hierarchy %, location %, override)',
                                        c_script, hierarchy_id, '/' || array_to_string(rec.path, '/');
                                END IF;
                            END LOOP;
                        END IF;
                    END LOOP;
                END IF;
            END LOOP;

            -- More than one equivalent Reader assignment on a claim is ambiguous.
            IF (
                SELECT count(*) FROM jsonb_array_elements(rec.node -> 'claimSets') g(value)
                WHERE ((g.value ->> 'name') COLLATE "C") ~ '^[ -~]*$'
                  AND upper((g.value ->> 'name') COLLATE "C") = upper(c_reader COLLATE "C")
            ) > 1 THEN
                RAISE EXCEPTION '%: reader-assignment-duplicate (hierarchy %, location %)',
                    c_script, hierarchy_id, '/' || array_to_string(rec.path, '/');
            END IF;

            -- So is a repeated action name inside one Reader assignment.
            FOR cs IN
                SELECT g.value FROM jsonb_array_elements(rec.node -> 'claimSets') g(value)
                WHERE ((g.value ->> 'name') COLLATE "C") ~ '^[ -~]*$'
                  AND upper((g.value ->> 'name') COLLATE "C") = upper(c_reader COLLATE "C")
            LOOP
                IF cs.value -> 'actions' IS NOT NULL AND EXISTS (
                    SELECT 1 FROM jsonb_array_elements(cs.value -> 'actions') a(value)
                    GROUP BY a.value ->> 'name' HAVING count(*) > 1
                ) THEN
                    RAISE EXCEPTION '%: reader-action-duplicate (hierarchy %, location %)',
                        c_script, hierarchy_id, '/' || array_to_string(rec.path, '/');
                END IF;
            END LOOP;
        END IF;
    END LOOP;

    -- The runtime resolver and DMS action matching already establish the required access.
    -- Keep structural/ambiguity checks above, but do not reclassify action casing in SQL.
    IF (SELECT already_correct FROM pg_temp."dms1677_policy") THEN
        RETURN;
    END IF;

    patched := doc;

    -- Only a root domain is patched; a custom placement is validated as it stands.
    IF placement = 'root' THEN
        -- The existing Reader assignment, if any.
        SELECT (g.o - 1)::int, g.value -> 'actions' INTO reader_index, reader_actions
        FROM jsonb_array_elements(
            CASE WHEN jsonb_typeof(domain_node -> 'claimSets') = 'array' THEN domain_node -> 'claimSets' ELSE '[]'::jsonb END
        ) WITH ORDINALITY g(value, o)
        WHERE ((g.value ->> 'name') COLLATE "C") ~ '^[ -~]*$'
          AND upper((g.value ->> 'name') COLLATE "C") = upper(c_reader COLLATE "C");

        IF FOUND THEN
            IF reader_actions IS NULL THEN
                reader_actions := '[]'::jsonb;
            END IF;

            FOR act IN SELECT a.value FROM jsonb_array_elements(reader_actions) a(value) LOOP
                IF NOT EXISTS (
                    SELECT 1 FROM pg_temp."dms1677_action_names" a
                    WHERE a.name COLLATE "C" = (act.value ->> 'name') COLLATE "C"
                ) THEN
                    RAISE EXCEPTION '%: reader-action-unsupported (hierarchy %, location %)',
                        c_script, hierarchy_id, '/' || array_to_string(domain_path, '/');
                END IF;
                -- A Reader override on the domain is rejected only if the domain itself is edited.
                IF root_override IS NULL
                   AND jsonb_typeof(act.value -> 'authorizationStrategyOverrides') = 'array'
                   AND jsonb_array_length(act.value -> 'authorizationStrategyOverrides') > 0 THEN
                    root_override := (SELECT canonical FROM pg_temp."dms1677_action_names"
                                      WHERE name COLLATE "C" = (act.value ->> 'name') COLLATE "C");
                END IF;
            END LOOP;

            SELECT COALESCE(jsonb_agg(jsonb_build_object('name', r.name) ORDER BY r.ord), '[]'::jsonb)
            INTO missing
            FROM (VALUES (1, 'Read'), (2, 'ReadChanges')) r(ord, name)
            WHERE NOT EXISTS (
                SELECT 1 FROM jsonb_array_elements(reader_actions) a(value)
                JOIN pg_temp."dms1677_action_names" m ON m.name COLLATE "C" = (a.value ->> 'name') COLLATE "C"
                WHERE m.canonical = r.name
            );

            SELECT COALESCE(array_agg(m.value ->> 'name'), ARRAY[]::text[]) INTO added_actions
            FROM jsonb_array_elements(missing) m;

            IF jsonb_array_length(missing) > 0 THEN
                patched := jsonb_set(
                    doc,
                    domain_path || 'claimSets'::text || reader_index::text || 'actions'::text,
                    reader_actions || missing
                );
            END IF;
        ELSE
            added_actions := ARRAY['Read', 'ReadChanges'];
            patched := jsonb_set(
                doc,
                domain_path || 'claimSets'::text,
                (CASE WHEN jsonb_typeof(domain_node -> 'claimSets') = 'array' THEN domain_node -> 'claimSets' ELSE '[]'::jsonb END)
                || jsonb_build_array(jsonb_build_object(
                    'name', reader_name,
                    'actions', '[{"name":"Read"},{"name":"ReadChanges"}]'::jsonb
                ))
            );
        END IF;

        -- When the domain grant would change an extension leaf's effective policy, grant the
        -- shipped survey leaves under the domain instead, so every other leaf keeps its policy.
        -- A survey leaf resolves defaults from its own lineage and takes the nearest grant of each
        -- exact action name, so it gets the policy the domain grant would give it. An action name
        -- the leaf already receives from a Reader grant below the domain is not added again.
        IF cardinality(added_actions) > 0
           AND (SELECT extension_policy_checked FROM pg_temp."dms1677_policy")
           AND EXISTS (SELECT 1 FROM pg_temp."dms1677_extension_changes") THEN
            patched := doc;
            FOR leaf IN
                SELECT t.path FROM pg_temp."dms1677_targets" t
                WHERE t.survey
                  AND cardinality(t.path) > cardinality(domain_path)
                  AND t.path[1:cardinality(domain_path)] = domain_path
                ORDER BY t.path::text
            LOOP
                SELECT coalesce(array_agg(r.name ORDER BY r.ord), ARRAY[]::text[]) INTO names
                FROM unnest(added_actions) WITH ORDINALITY r(name, ord)
                WHERE NOT EXISTS (
                    SELECT 1
                    FROM pg_temp."dms1677_nodes" n
                    CROSS JOIN LATERAL jsonb_array_elements(
                        CASE WHEN jsonb_typeof(n.node -> 'claimSets') = 'array' THEN n.node -> 'claimSets' ELSE '[]'::jsonb END
                    ) g(value)
                    CROSS JOIN LATERAL jsonb_array_elements(
                        CASE WHEN jsonb_typeof(g.value -> 'actions') = 'array' THEN g.value -> 'actions' ELSE '[]'::jsonb END
                    ) a(value)
                    WHERE cardinality(n.path) > cardinality(domain_path)
                      AND leaf.path[1:cardinality(n.path)] = n.path
                      AND ((g.value ->> 'name') COLLATE "C") ~ '^[ -~]*$'
                      AND upper((g.value ->> 'name') COLLATE "C") = upper(c_reader COLLATE "C")
                      AND (a.value ->> 'name') COLLATE "C" = r.name COLLATE "C"
                );
                CONTINUE WHEN cardinality(names) = 0;

                SELECT (g.o - 1)::int, g.value -> 'actions' INTO reader_index, reader_actions
                FROM pg_temp."dms1677_nodes" n
                CROSS JOIN LATERAL jsonb_array_elements(
                    CASE WHEN jsonb_typeof(n.node -> 'claimSets') = 'array' THEN n.node -> 'claimSets' ELSE '[]'::jsonb END
                ) WITH ORDINALITY g(value, o)
                WHERE n.path = leaf.path
                  AND ((g.value ->> 'name') COLLATE "C") ~ '^[ -~]*$'
                  AND upper((g.value ->> 'name') COLLATE "C") = upper(c_reader COLLATE "C");

                IF FOUND THEN
                    patched := jsonb_set(
                        patched,
                        leaf.path || 'claimSets'::text || reader_index::text || 'actions'::text,
                        coalesce(reader_actions, '[]'::jsonb)
                        || (SELECT jsonb_agg(jsonb_build_object('name', u.x) ORDER BY u.o)
                            FROM unnest(names) WITH ORDINALITY u(x, o))
                    );
                ELSE
                    patched := jsonb_set(
                        patched,
                        leaf.path || 'claimSets'::text,
                        coalesce(patched #> (leaf.path || 'claimSets'::text), '[]'::jsonb)
                        || jsonb_build_array(jsonb_build_object(
                            'name', reader_name,
                            'actions', (SELECT jsonb_agg(jsonb_build_object('name', u.x) ORDER BY u.o)
                                        FROM unnest(names) WITH ORDINALITY u(x, o))
                        ))
                    );
                END IF;
            END LOOP;
            -- The domain itself is unchanged, so no other leaf gains access from it.
            added_actions := ARRAY[]::text[];
        ELSIF root_override IS NOT NULL THEN
            RAISE EXCEPTION '%: reader-override (hierarchy %, location %, action %)',
                c_script, hierarchy_id, '/' || array_to_string(domain_path, '/'), root_override;
        END IF;

        -- Only when the domain itself is edited: each action added to it needs a domain default
        -- whose first exact entry, the one the resolver uses, is nonempty and contains only
        -- NamespaceBased. Survey-leaf grants take defaults from each leaf's lineage instead, and
        -- the effective-policy check below validates them.
        FOREACH expected_name IN ARRAY added_actions LOOP
            IF NOT EXISTS (
                SELECT 1 FROM (
                    SELECT a.value FROM jsonb_array_elements(
                        CASE WHEN jsonb_typeof(domain_node -> 'defaultAuthorization' -> 'actions') = 'array'
                             THEN domain_node -> 'defaultAuthorization' -> 'actions' ELSE '[]'::jsonb END
                    ) WITH ORDINALITY a(value, o)
                    WHERE a.value ->> 'name' = expected_name
                    ORDER BY a.o LIMIT 1
                ) d
                WHERE jsonb_typeof(d.value -> 'authorizationStrategies') = 'array'
                  AND jsonb_array_length(d.value -> 'authorizationStrategies') > 0
                  AND NOT EXISTS (
                      SELECT 1 FROM jsonb_array_elements(d.value -> 'authorizationStrategies') s(value)
                      WHERE s.value ->> 'name' IS DISTINCT FROM 'NamespaceBased'
                  )
            ) THEN
                RAISE EXCEPTION '%: domain-default-incompatible (hierarchy %, location %, action %)',
                    c_script, hierarchy_id, '/' || array_to_string(domain_path, '/'), expected_name;
            END IF;
        END LOOP;
    END IF;

    TRUNCATE pg_temp."dms1677_nodes";
    EXECUTE load_sql USING patched;

    -- Resolve each occurrence's defaults before combining DMS-equivalent resource URIs.
    DROP TABLE IF EXISTS pg_temp."dms1677_effective";
    CREATE TEMP TABLE "dms1677_effective" (
        path text[] PRIMARY KEY,
        canonical text NOT NULL,
        included boolean NOT NULL,
        granted jsonb NOT NULL
    ) ON COMMIT DROP;
    FOR leaf IN
        SELECT t.path, t.survey FROM pg_temp."dms1677_targets" t ORDER BY t.path::text
    LOOP
        granted := '{}'::jsonb;
        defaults := '{}'::jsonb;
        included := false;
        gained := NULL;
        cur_path := leaf.path;

        LOOP
            SELECT * INTO cur FROM pg_temp."dms1677_nodes" WHERE path = cur_path;

            IF jsonb_typeof(cur.node -> 'defaultAuthorization' -> 'actions') = 'array' THEN
                FOR act IN
                    SELECT a.value FROM jsonb_array_elements(cur.node -> 'defaultAuthorization' -> 'actions')
                        WITH ORDINALITY a(value, o) ORDER BY a.o
                LOOP
                    IF NOT jsonb_exists(defaults, act.value ->> 'name') THEN
                        defaults := defaults || jsonb_build_object(
                            act.value ->> 'name',
                            CASE WHEN jsonb_typeof(act.value -> 'authorizationStrategies') = 'array'
                                 THEN act.value -> 'authorizationStrategies' ELSE '[]'::jsonb END
                        );
                    END IF;
                END LOOP;
            END IF;

            IF jsonb_typeof(cur.node -> 'claimSets') = 'array' THEN
                SELECT g.value INTO cs
                FROM jsonb_array_elements(cur.node -> 'claimSets') WITH ORDINALITY g(value, o)
                WHERE ((g.value ->> 'name') COLLATE "C") ~ '^[ -~]*$'
                  AND upper((g.value ->> 'name') COLLATE "C") = upper(c_reader COLLATE "C")
                ORDER BY g.o LIMIT 1;

                IF FOUND THEN
                    included := true;
                    IF jsonb_typeof(cs.value -> 'actions') = 'array' THEN
                        FOR act IN
                            SELECT a.value FROM jsonb_array_elements(cs.value -> 'actions')
                                WITH ORDINALITY a(value, o) ORDER BY a.o
                        LOOP
                            IF NOT jsonb_exists(granted, act.value ->> 'name') THEN
                                granted := granted || jsonb_build_object(
                                    act.value ->> 'name',
                                    CASE WHEN jsonb_typeof(act.value -> 'authorizationStrategyOverrides') = 'array'
                                         THEN act.value -> 'authorizationStrategyOverrides' ELSE '[]'::jsonb END
                                );
                                -- The nearest grant is the one this script just added to the domain.
                                IF cur_path = domain_path AND act.value ->> 'name' = ANY (added_actions) THEN
                                    gained := act.value ->> 'name';
                                END IF;
                            END IF;
                        END LOOP;
                    END IF;
                END IF;
            END IF;

            EXIT WHEN cur.parent_path IS NULL;
            cur_path := cur.parent_path;
        END LOOP;

        IF NOT leaf.survey THEN
            -- The runtime resolver compares extension policies before and after completion,
            -- including strategies and DMS-equivalent action spellings. If it cannot classify
            -- malformed policy, retain the conservative no-new-grant check.
            IF gained IS NOT NULL AND (
                NOT (SELECT extension_policy_checked FROM pg_temp."dms1677_policy")
                OR EXISTS (SELECT 1 FROM pg_temp."dms1677_extension_changes" e WHERE e.path = leaf.path)
            ) THEN
                RAISE EXCEPTION '%: reader-nonsurvey-leaf-gains-access (hierarchy %, location %, action %)',
                    c_script, hierarchy_id, '/' || array_to_string(leaf.path, '/'), gained;
            END IF;
            CONTINUE;
        END IF;

        SELECT coalesce(array_agg(k ORDER BY k), ARRAY[]::text[]) INTO names FROM jsonb_object_keys(granted) k;
        FOREACH expected_name IN ARRAY names LOOP
            IF jsonb_array_length(granted -> expected_name) = 0
               AND jsonb_exists(defaults, expected_name)
               AND jsonb_array_length(defaults -> expected_name) > 0 THEN
                granted := jsonb_set(granted, ARRAY[expected_name], defaults -> expected_name);
            END IF;
        END LOOP;

        INSERT INTO pg_temp."dms1677_effective" (path, canonical, included, granted)
        SELECT leaf.path, n.canonical, included, granted
        FROM pg_temp."dms1677_names" n WHERE n.path = leaf.path;
    END LOOP;

    FOR leaf IN
        SELECT DISTINCT ON (e.canonical) e.canonical, e.path
        FROM pg_temp."dms1677_effective" e ORDER BY e.canonical, e.path::text
    LOOP
        IF NOT EXISTS (
            SELECT 1 FROM pg_temp."dms1677_effective" e
            WHERE e.canonical = leaf.canonical AND e.included
        ) THEN
            RAISE EXCEPTION '%: reader-leaf-not-granted (hierarchy %, location %)',
                c_script, hierarchy_id, '/' || array_to_string(leaf.path, '/');
        END IF;

        SELECT array_agg(DISTINCT coalesce(m.canonical, g.key) ORDER BY coalesce(m.canonical, g.key))
        INTO canonical_names
        FROM pg_temp."dms1677_effective" e
        CROSS JOIN LATERAL jsonb_each(e.granted) g
        LEFT JOIN pg_temp."dms1677_action_names" m ON m.name COLLATE "C" = g.key COLLATE "C"
        WHERE e.canonical = leaf.canonical;
        IF canonical_names IS DISTINCT FROM ARRAY['Read', 'ReadChanges'] THEN
            RAISE EXCEPTION '%: reader-effective-policy (hierarchy %, location %)',
                c_script, hierarchy_id, '/' || array_to_string(leaf.path, '/');
        END IF;

        -- Empty aliases contribute no strategies. Across all equivalent resources and actions,
        -- each required action must have a nonempty list containing only NamespaceBased.
        FOREACH expected_name IN ARRAY ARRAY['Read', 'ReadChanges'] LOOP
            IF NOT EXISTS (
                SELECT 1 FROM pg_temp."dms1677_effective" e
                CROSS JOIN LATERAL jsonb_each(e.granted) g
                JOIN pg_temp."dms1677_action_names" m ON m.name COLLATE "C" = g.key COLLATE "C"
                CROSS JOIN LATERAL jsonb_array_elements(g.value) s(value)
                WHERE e.canonical = leaf.canonical AND m.canonical = expected_name
                HAVING count(*) > 0 AND bool_and(s.value ->> 'name' = 'NamespaceBased')
            ) THEN
                RAISE EXCEPTION '%: reader-effective-policy (hierarchy %, location %, action %)',
                    c_script, hierarchy_id, '/' || array_to_string(leaf.path, '/'), expected_name;
            END IF;
        END LOOP;
    END LOOP;

    IF patched IS DISTINCT FROM doc THEN
        UPDATE "dmscs"."ClaimsHierarchy"
        SET "Hierarchy" = patched,
            "LastModifiedDate" = greatest(
                clock_timestamp() AT TIME ZONE 'UTC',
                old_token + interval '1 microsecond'
            ),
            "LastModifiedAt" = clock_timestamp() AT TIME ZONE 'UTC',
            "ModifiedBy" = c_script
        WHERE "Id" = hierarchy_id;
    END IF;
END
$migration$;
SELECT reason AS "Migration0043Skipped" FROM pg_temp."dms1677_outcome";
COMMIT;
