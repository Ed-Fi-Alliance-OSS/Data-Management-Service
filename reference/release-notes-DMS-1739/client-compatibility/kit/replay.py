# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

"""Replay a recorded DMS-1732 HTTP transcript against a fresh test data store."""

import argparse
import http.client
import json
import os
from pathlib import Path
from urllib.parse import urlsplit
from uuid import UUID


def comparable(body):
    # The service generates these values separately for each request or write.
    if isinstance(body, dict):
        return {k: v for k, v in body.items() if k not in ("_etag", "_lastModifiedDate", "correlationId")}
    return body


def replay(transcript, base, token):
    connection_type = {"https": http.client.HTTPSConnection, "http": http.client.HTTPConnection}[base.scheme]
    connection = connection_type(base.hostname, base.port, timeout=60)
    headers = {"Authorization": "Bearer " + token, "Content-Type": "application/json"}
    ids = {}
    exchanges = transcript.read_text(encoding="utf-8").splitlines()
    if not exchanges:
        raise ValueError(f"Empty transcript: {transcript}")
    try:
        for line in exchanges:
            exchange = json.loads(line)
            method = exchange["method"]
            collection, _, recorded_id = exchange["path"].partition("/")
            path = collection + "/" + ids[recorded_id] if recorded_id else collection
            body = exchange.get("request")
            if body and body.get("Id") in ids:
                body["Id"] = ids[body["Id"]]
            url_path = base.path.rstrip("/") + "/" + path
            payload = json.dumps(body).encode("utf-8") if body is not None else None
            connection.request(method, url_path, body=payload, headers=headers)
            response = connection.getresponse()
            content = response.read()
            label = f"{exchange['case']} | {method} {url_path}"
            print(f"{label} | {response.status}", flush=True)
            if response.status != exchange["status"]:
                raise ValueError(f"Expected HTTP {exchange['status']}, got {response.status}: {content!r}")

            if response.status == 201:
                location = urlsplit(response.getheader("Location", "")).path
                resource, _, new_id = location.rpartition("/")
                if resource != url_path or not new_id or new_id in ids.values():
                    raise ValueError(f"Unexpected Location on create: {location!r}")
                UUID(new_id)
                ids[exchange["location"].rsplit("/", 1)[1]] = new_id

            expected = comparable(exchange.get("response"))
            if method == "GET":
                expected["id"] = ids[expected["id"]]
            actual = comparable(json.loads(content) if content else None)
            # JSON booleans and numbers are distinct even though Python's True equals 1.
            if json.dumps(actual, sort_keys=True) != json.dumps(expected, sort_keys=True):
                raise ValueError(f"{label}\nExpected: {expected!r}\nReceived: {actual!r}")
    finally:
        connection.close()
    print(f"Verified {len(exchanges)} HTTP exchanges.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("transcript", type=Path, help="Path to 8.1.0.jsonl or updated.jsonl")
    args = parser.parse_args()
    replay(args.transcript, urlsplit(os.environ["DMS_DATA_URL"]), os.environ["DMS_TOKEN"])
