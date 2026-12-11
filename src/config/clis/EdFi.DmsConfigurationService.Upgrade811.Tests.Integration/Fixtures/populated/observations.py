# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.

"""Read private observations from one disposable CMS and its selected primary."""

import json
from contextlib import closing
from decimal import Decimal
from pathlib import Path


class FixtureMismatch(Exception):
    """A qualification failure safe to report outside the fixture."""


def require(condition, reason):
    if not condition:
        raise FixtureMismatch(reason)


def rows(config, database, statement):
    if config["provider"] == "postgresql":
        import psycopg

        connect = psycopg.connect
    else:
        import pymssql

        connect = pymssql.connect
    with closing(connect(**config[database])) as conn, closing(conn.cursor()) as cursor:
        cursor.execute(statement)
        return [list(row) for row in cursor.fetchall()]


def check_source(config):
    release = Path(__file__).resolve().parents[3] / "EdFi.DmsConfigurationService.Upgrade811" / "ReleaseData"
    approved = json.loads((release / "Dms/inventory.json").read_text())["schemaSets"][config["schemaSet"]]
    identity = rows(config, "primary", 'SELECT "EffectiveSchemaHash" FROM dms."EffectiveSchema"')
    require(
        identity == [[approved["sourceEffectiveSchemaHash"]]],
        "primary differs from selected source schema set",
    )
    provider = "Postgresql" if config["provider"] == "postgresql" else "Mssql"
    reference = json.loads((release / "Cms/inventory.json").read_text())["providers"][provider]
    journal = rows(config, "cms", "SELECT ScriptName FROM " + reference["journalTable"])
    require(
        sorted(row[0] for row in journal) == sorted(reference["baselineScripts"]),
        "CMS is outside the source baseline",
    )


def relational(config):
    # Convert timestamps on the server to preserve SQL Server's seventh fractional digit.
    pg = config["provider"] == "postgresql"

    def timestamp(column):
        return f'CAST("{column}" AS text)' if pg else f'CONVERT(varchar(40), "{column}", 126)'

    stamps = ", ".join(timestamp(c) for c in ("ContentCreatedAt", "ContentLastModifiedAt"))
    return {
        "documents": rows(
            config,
            "primary",
            '''
            SELECT "DocumentId", "DocumentUuid", "ResourceKeyId", "ContentVersion",
                   "CreatedByOwnershipTokenId"
            FROM dms."Document" ORDER BY "DocumentId"''',
        ),
        "projectedTimestamps": rows(
            config,
            "primary",
            f'''SELECT "DocumentId", {timestamp("ContentCreatedAt")}, {timestamp("LastModifiedAt")}
                FROM dms."DocumentCache" ORDER BY "DocumentId"''',
        ),
        "periods": rows(
            config,
            "primary",
            f'''
            SELECT "DocumentId", "ClassPeriodName", "School_DocumentId", "School_SchoolId",
                   "ContentVersion", {stamps} FROM edfi."ClassPeriod" ORDER BY "DocumentId"''',
        ),
        "years": rows(
            config,
            "primary",
            f'''
            SELECT "SchoolYear", "SchoolYearDescription", "CurrentSchoolYear", "DocumentId",
                   "ContentVersion", {stamps} FROM edfi."SchoolYearType" ORDER BY "SchoolYear"''',
        ),
        "projectionWork": rows(
            config,
            "primary",
            f'''
            SELECT "DocumentId", "RequiredContentVersion",
                   {timestamp("FirstEnqueuedAt")}, {timestamp("LastEnqueuedAt")}
            FROM dms."DocumentProjectionWork" ORDER BY "DocumentId"''',
        ),
        "schoolYearResourceKey": rows(
            config,
            "primary",
            '''
            SELECT "ResourceKeyId"
            FROM dms."ResourceKey"
            WHERE "ProjectName" = 'Ed-Fi' AND "ResourceName" = 'SchoolYearType'
            ORDER BY "ResourceKeyId"''',
        ),
        "registrations": rows(
            config,
            "cms",
            '''
            SELECT "Id", "TenantId", "Name", "Provider", "DataStoreType", "ConnectionString"
            FROM dmscs."DataStore" ORDER BY "Id"''',
        ),
        "derivatives": rows(
            config,
            "cms",
            '''
            SELECT "Id", "DataStoreId", "DerivativeType", "ConnectionString"
            FROM dmscs."DataStoreDerivative" ORDER BY "Id"''',
        ),
        "applications": rows(
            config,
            "cms",
            '''
            SELECT "Id", "VendorId", "ApplicationName", "ClaimSetName"
            FROM dmscs."Application" ORDER BY "Id"''',
        ),
        "clients": rows(
            config,
            "cms",
            '''
            SELECT "Id", "ApplicationId", "ClientId", "ClientUuid", "Name", "IsApproved"
            FROM dmscs."ApiClient" ORDER BY "Id"''',
        ),
        "assignments": rows(
            config,
            "cms",
            '''
            SELECT "ApiClientId", "DataStoreId" FROM dmscs."ApiClientDataStore"
            ORDER BY "ApiClientId", "DataStoreId"''',
        ),
    }


def school_years(config):
    return rows(
        config,
        "primary",
        '''
        SELECT "SchoolYear", "SchoolYearDescription", "CurrentSchoolYear"
        FROM edfi."SchoolYearType" ORDER BY "SchoolYear"''',
    )


def cache(config):
    if config["provider"] == "postgresql":
        json_and_etag = """CAST("DocumentJson" AS text), convert_to("StreamEtag", 'UTF8')"""
    else:
        json_and_etag = "CONVERT(nvarchar(max), DocumentJson), CONVERT(varbinary(64), StreamEtag)"
    values = rows(
        config,
        "primary",
        f'''
        SELECT "DocumentId", "DocumentUuid", "ContentVersion", {json_and_etag}
        FROM dms."DocumentCache" ORDER BY "DocumentId"''',
    )
    return {
        str(doc_id): {"uuid": str(uuid).lower(), "version": version, "original": original, "etag": etag.hex()}
        for doc_id, uuid, version, original, etag in values
    }


def json_value(original):
    def unique(pairs):
        obj = dict(pairs)
        require(len(obj) == len(pairs), "duplicate cached property")
        return obj

    # Tag every number to distinguish JSON true/false from numeric 1/0.
    def number(text):
        return ("number", Decimal(text))

    parsed = json.loads(original, parse_int=number, parse_float=number, object_pairs_hook=unique)
    require(isinstance(parsed, dict), "cached value is not an object")
    return parsed


def compare_cache(originals, current, *, exact_text):
    require(originals.keys() == current.keys(), "cache DocumentId set changed")
    for doc_id, old in originals.items():
        new = current[doc_id]
        for key in ("uuid", "version", "etag"):
            require(old[key] == new[key], f"DocumentId {doc_id} changed {key}")
        same = (
            old["original"] == new["original"]
            if exact_text
            else (json_value(old["original"]) == json_value(new["original"]))
        )
        require(same, f"DocumentId {doc_id} changed JSON")
