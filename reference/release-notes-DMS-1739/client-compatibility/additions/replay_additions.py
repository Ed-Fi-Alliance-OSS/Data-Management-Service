# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

"""Replay the DMS-1739 additions: request cases the DMS-1732 kit's replay.py cannot express.

Each exchange sends its body or query string exactly as written, so a transcript can carry
duplicate JSON names and repeated query parameters. It can check named response headers and
call the education-organization projection at the URL Discovery advertises.
"""

import argparse
import hashlib
import http.client
import json
import os
import re
import sys
from pathlib import Path
from urllib.parse import urlsplit
from uuid import UUID

# The service generates these values separately for each request or write.
VOLATILE = ("_etag", "_lastModifiedDate", "correlationId")
UNKNOWN_TOKEN = "dms-1739-unknown-token"
SUBSTITUTIONS = ("DMS_PROJECTION_DATA_STORE_ID",)
PLACEHOLDER = re.compile(r"\$\{([A-Z_]+)\}")
CREDENTIAL_VARIABLES = {"resource": "DMS_TOKEN", "projection": "DMS_PROJECTION_TOKEN"}
TARGET_VARIABLES = {"data": "DMS_DATA_URL", "discovery": "DMS_DISCOVERY_URL"}
DEFAULT_PORTS = {"http": 80, "https": 443}


class CaseFailure(Exception):
    def __init__(self, case, message):
        super().__init__(f"{case}: {message}")


def canonical(value):
    # JSON booleans and numbers are distinct even though Python's True equals 1.
    return json.dumps(value, sort_keys=True, ensure_ascii=False)


def origin(url):
    """Scheme, host and effective port of an absolute HTTP(S) URL, or None when it has none."""
    parts = urlsplit(url)
    if parts.scheme not in DEFAULT_PORTS or not parts.hostname:
        return None
    try:
        port = parts.port
    except ValueError:
        return None
    return parts.scheme, parts.hostname, port if port is not None else DEFAULT_PORTS[parts.scheme]


def required_variables(exchange):
    names = set()
    if exchange["target"] in TARGET_VARIABLES:
        names.add(TARGET_VARIABLES[exchange["target"]])
    if exchange["credential"] in CREDENTIAL_VARIABLES:
        names.add(CREDENTIAL_VARIABLES[exchange["credential"]])
    names.update(PLACEHOLDER.findall(exchange.get("query", "")))
    return names


def substitute(case, text):
    def replace(match):
        name = match.group(1)
        if name not in SUBSTITUTIONS:
            raise CaseFailure(case, f"placeholder ${{{name}}} is not supported")
        return os.environ[name]

    return PLACEHOLDER.sub(replace, text)


def load(transcript):
    lines = transcript.read_text(encoding="utf-8").splitlines()
    if not lines:
        raise CaseFailure("transcript", f"empty transcript: {transcript}")
    exchanges = []
    for number, line in enumerate(lines, start=1):
        try:
            exchanges.append(json.loads(line))
        except json.JSONDecodeError as error:
            raise CaseFailure(f"line {number}", f"not valid JSON: {error}") from error
    for exchange in exchanges:
        for name in sorted(required_variables(exchange)):
            if not os.environ.get(name):
                raise CaseFailure(exchange["case"], f"environment variable {name} is not set")
            if name in TARGET_VARIABLES.values() and origin(os.environ[name]) is None:
                raise CaseFailure(exchange["case"], f"environment variable {name} is not an absolute HTTP(S) URL")
    return exchanges


def send(method, url, token, payload):
    parts = urlsplit(url)
    connection_type = {"https": http.client.HTTPSConnection, "http": http.client.HTTPConnection}[parts.scheme]
    connection = connection_type(parts.hostname, parts.port, timeout=60)
    headers = {}
    if token is not None:
        headers["Authorization"] = "Bearer " + token
    if payload is not None:
        headers["Content-Type"] = "application/json"
    target = (parts.path or "/") + ("?" + parts.query if parts.query else "")
    try:
        connection.request(method, target, body=payload, headers=headers)
        response = connection.getresponse()
        return response.status, response.msg, response.read()
    finally:
        connection.close()


def check(case, expect, url, status, headers, content, state):
    if status != expect["status"]:
        raise CaseFailure(case, f"expected HTTP {expect['status']}, got {status}: {content[:2000]!r}")

    body = None
    if content:
        try:
            body = json.loads(content)
        except json.JSONDecodeError as error:
            raise CaseFailure(case, f"response body is not JSON: {content[:2000]!r}") from error

    if "body" in expect:
        actual = {k: v for k, v in body.items() if k not in VOLATILE} if isinstance(body, dict) else body
        if canonical(actual) != canonical(expect["body"]):
            raise CaseFailure(case, f"body mismatch\nExpected: {canonical(expect['body'])}\nReceived: {canonical(actual)}")

    for name, value in expect.get("bodyIncludes", {}).items():
        if not isinstance(body, dict) or name not in body or canonical(body[name]) != canonical(value):
            received = canonical(body.get(name)) if isinstance(body, dict) else canonical(body)
            raise CaseFailure(case, f"body member {name!r}: expected {canonical(value)}, received {received}")

    if "itemCount" in expect:
        if not isinstance(body, list) or len(body) != expect["itemCount"]:
            count = len(body) if isinstance(body, list) else "not an array"
            raise CaseFailure(case, f"expected {expect['itemCount']} items, received {count}")

    for name, value in expect.get("headers", {}).items():
        values = headers.get_all(name) or []
        if values != [value]:
            raise CaseFailure(case, f"header {name}: expected exactly [{value!r}], received {values!r}")

    for name in expect.get("headersAbsent", []):
        values = headers.get_all(name)
        if values:
            raise CaseFailure(case, f"header {name} must be absent, received {values!r}")

    if expect.get("created"):
        location = urlsplit(headers.get("Location", "")).path
        collection, _, new_id = location.rpartition("/")
        try:
            UUID(new_id)
        except ValueError as error:
            raise CaseFailure(case, f"unexpected Location on create: {location!r}") from error
        if collection != urlsplit(url).path or new_id in state["created"]:
            raise CaseFailure(case, f"unexpected Location on create: {location!r}")
        state["created"].add(new_id)

    if expect.get("captureProjectionUrl"):
        projection = (body or {}).get("urls", {}).get("educationOrganizationProjection") if isinstance(body, dict) else None
        if not isinstance(projection, str) or origin(projection) is None:
            raise CaseFailure(case, f"Discovery has no absolute urls.educationOrganizationProjection: {projection!r}")
        if "{" in projection or "?" in projection:
            raise CaseFailure(case, f"Discovery projection URL is not usable as advertised: {projection!r}")
        # The projection credential goes only to the configured test origin; Discovery supplies the path.
        if origin(projection) != origin(url):
            expected = "{}://{}:{}".format(*origin(url))
            raise CaseFailure(case, f"Discovery projection URL {projection!r} is not on the DMS_DISCOVERY_URL origin {expected}")
        state["projection"] = projection


def replay(transcript):
    exchanges = load(transcript)
    state = {"created": set(), "projection": None}
    for exchange in exchanges:
        case = exchange["case"]
        target = exchange["target"]
        if target == "data":
            url = os.environ["DMS_DATA_URL"].rstrip("/") + "/" + exchange["path"]
        elif target == "discovery":
            url = os.environ["DMS_DISCOVERY_URL"]
        elif target == "projection":
            if state["projection"] is None:
                raise CaseFailure(case, "no projection URL has been read from Discovery")
            url = state["projection"]
        else:
            raise CaseFailure(case, f"unknown target {target!r}")
        if exchange.get("query"):
            url += "?" + substitute(case, exchange["query"])

        credential = exchange["credential"]
        token = {"none": None, "unknown": UNKNOWN_TOKEN}.get(credential)
        if credential in CREDENTIAL_VARIABLES:
            token = os.environ[CREDENTIAL_VARIABLES[credential]]
        elif credential not in ("none", "unknown"):
            raise CaseFailure(case, f"unknown credential {credential!r}")

        if "rawBody" in exchange:
            payload = exchange["rawBody"].encode("utf-8")
        elif "body" in exchange:
            payload = json.dumps(exchange["body"], ensure_ascii=False).encode("utf-8")
        else:
            payload = None

        try:
            status, headers, content = send(exchange["method"], url, token, payload)
        except (OSError, http.client.HTTPException) as error:
            raise CaseFailure(case, f"request to {url} failed: {error!r}") from error
        print(f"{case} | {exchange['method']} {url} | {credential} | {status}", flush=True)
        check(case, exchange["expect"], url, status, headers, content, state)
    print(f"Verified {len(exchanges)} HTTP exchanges.")


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("transcript", type=Path, help="Path to rc-additions.jsonl or another additions transcript")
    args = parser.parse_args()
    print(f"replay_additions.py sha256 {sha256(Path(__file__))}")
    print(f"{args.transcript.name} sha256 {sha256(args.transcript)}")
    try:
        replay(args.transcript)
    except CaseFailure as failure:
        print(f"FAILED {failure}", file=sys.stderr)
        sys.exit(1)
