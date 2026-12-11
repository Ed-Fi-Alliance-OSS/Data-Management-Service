# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

"""Derive the 8.1.1 pilot index inventory from SchemaTools emit and provisioned catalog outputs."""

import argparse
import hashlib
import json
import re
from pathlib import Path


def read_build(folder, dialect, schema_hash):
    emit = folder / "emit"
    manifest = json.loads((emit / "ddl.manifest.json").read_bytes())
    if manifest["effective_schema_hash"] != schema_hash:
        raise ValueError(f"{folder}: unexpected schema set")
    ddl = (emit / f"{dialect}.sql").read_bytes()
    info = next(entry for entry in manifest["ddl"] if entry["dialect"] == dialect)
    if hashlib.sha256(ddl).hexdigest() != info["normalized_sql_sha256"]:
        raise ValueError(f"{folder}: emitted SQL differs from its manifest")
    catalog = json.loads((folder / f"{dialect}.catalog.json").read_bytes())
    indexes = {
        (i["schema_name"], i["table_name"], i["index_name"]): i
        for i in catalog["indexes"]
    }
    creates = set(
        re.findall(
            r"^\s*(CREATE (?:UNIQUE )?(?:(?:NON)?CLUSTERED )?INDEX\b[^;]+;)",
            ddl.decode(),
            re.MULTILINE | re.IGNORECASE,
        )
    )
    return indexes, catalog["columns"], creates


def definition(index, columns, ddl, dialect):
    schema, table, name = (
        index[p] for p in ("schema_name", "table_name", "index_name")
    )
    first, second = index["columns"]
    table_keys = [
        c
        for c in columns
        if (c["schema_name"], c["table_name"]) == (schema, table)
        and c["column_name"] in (first, second)
    ]
    if len(table_keys) != 2 or any(
        c["data_type"] != "bigint" or c["is_nullable"] or c["is_computed"]
        for c in table_keys
    ):
        raise ValueError(f"{schema}.{table}: unexpected index key columns")
    if dialect == "pgsql":
        statement = f'CREATE INDEX IF NOT EXISTS "{name}" ON "{schema}"."{table}" ("{first}", "{second}");'
    else:
        statement = (
            f"CREATE INDEX [{name}] ON [{schema}].[{table}] ([{first}], [{second}]);"
        )
    if index["is_unique"] or statement not in ddl:
        raise ValueError(
            f"Cannot account for the complete emitted definition of {schema}.{table}.{name}"
        )
    return {
        "schema": schema,
        "table": table,
        "name": name,
        "firstKey": first,
        "secondKey": second,
    }


def derive(folder, dialect, expected_source_count, schema_hash):
    builds = [
        read_build(folder / build, dialect, schema_hash)
        for build in ("source", "target")
    ]
    source, target = (build[0] for build in builds)
    if any(source[key] != target[key] for key in source.keys() & target.keys()):
        raise ValueError("A same-name definition changed; review the migration")
    sections = []
    for (indexes, columns, ddl), (other, _, other_ddl), count, label in zip(
        builds,
        reversed(builds),
        (expected_source_count, expected_source_count + 3),
        ("sourceOnly", "targetOnly"),
    ):
        keys = sorted(indexes.keys() - other.keys())
        changed_ddl = ddl - other_ddl
        if len(keys) != count or len(changed_ddl) != count:
            raise ValueError(
                f"{folder}/{dialect}: expected {count} {label}, found {len(keys)} catalog and {len(changed_ddl)} SQL differences"
            )
        rows = [
            json.dumps(definition(indexes[key], columns, changed_ddl, dialect))
            for key in keys
        ]
        sections.append(f'  "{label}": [\n    ' + ",\n    ".join(rows) + "\n  ]")
    return "{\n" + ",\n".join(sections) + "\n}\n"


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "references", type=Path, help="root containing <set>/<source|target>/"
    )
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    release = (
        Path(__file__).resolve().parents[2]
        / "EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Dms"
    )
    sets = json.loads((release / "inventory.json").read_bytes())["schemaSets"]
    for schema_set, count in (
        ("ds-5.2-tpdm-sample-homograph", 44),
        ("ds-6.1-sample-homograph", 63),
    ):
        for provider in ("pgsql", "mssql"):
            result = derive(
                args.references / schema_set,
                provider,
                count,
                sets[schema_set]["targetEffectiveSchemaHash"],
            )
            (args.output / f"{schema_set}.{provider}.json").write_text(
                result, encoding="utf-8"
            )
