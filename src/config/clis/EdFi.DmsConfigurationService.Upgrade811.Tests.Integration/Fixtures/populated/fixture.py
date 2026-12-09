# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.

"""Seed, compare and rehearse one disposable Upgrade811 fixture."""

import argparse
import base64
import json
import os
import subprocess
import sys
import time
from pathlib import Path
from urllib.error import HTTPError
from urllib.parse import quote_plus, urlencode
from urllib.request import Request, urlopen
from uuid import UUID, uuid4

from observations import (
    FixtureMismatch,
    cache,
    check_source,
    compare_cache,
    json_value,
    relational,
    require,
    rows,
)

DATA = "/data/ed-fi/"
VERSIONS = "/changeQueries/v1/availableChangeVersions"
SCHOOL = 8118603
YEARS = [(2022, "Foundation year", False), (2041, "Local qualification year", True)]


def serial(value):
    if isinstance(value, (bytes, memoryview)):
        return value.hex()
    if isinstance(value, UUID):
        return str(value)
    raise TypeError(type(value).__name__)


def save(path, value):
    with path.open("x", encoding="utf-8") as out:
        json.dump(value, out, default=serial, indent=2)


def load(path):
    return json.loads(path.read_text(encoding="utf-8"))


class Api:
    def __init__(self, config):
        self.base = config["api"].rstrip("/")
        # The DMS token endpoint uses OAuth's form-encoded Basic credentials.
        encoded = ":".join(quote_plus(config[k]) for k in ("key", "secret")).encode()
        auth = "Basic " + base64.b64encode(encoded).decode()
        request = Request(
            self.base + "/oauth/token",
            data=b"grant_type=client_credentials",
            headers={"Authorization": auth, "Content-Type": "application/x-www-form-urlencoded"},
        )
        with urlopen(request, timeout=60) as response:
            self.token = json.load(response)["access_token"]

    def call(self, path, method="GET", body=None, status=200):
        request = Request(
            self.base + path,
            method=method,
            data=json.dumps(body).encode() if body is not None else None,
            headers={"Authorization": "Bearer " + self.token, "Content-Type": "application/json"},
        )
        try:
            with urlopen(request, timeout=120) as response:
                require(response.status == status, f"{method} {path} returned {response.status}")
                raw = response.read()
                return json.loads(raw) if raw else None, response.headers
        except HTTPError as error:
            raise FixtureMismatch(f"{method} {path} returned {error.code}") from None

    def create(self, collection, body):
        _, headers = self.call(DATA + collection, "POST", body, 201)
        return str(UUID(headers["Location"].rstrip("/").split("/")[-1]))


def target(report, config):
    key = {"tenantKey": "", "dataStoreId": config["storeId"]}
    matches = [t for t in report["targets"] if t["targetKey"] == key]
    require(len(matches) == 1, "configured target missing from cache status")
    return matches[0]


def activate(config, api, evidence):
    args = ["dotnet", config["cacheAdmin"]]
    common = [
        "--settings",
        config["settings"],
        "--data-store-id",
        str(config["storeId"]),
        "--datastore",
        "postgresql" if config["provider"] == "postgresql" else "sqlserver",
        "--json",
    ]

    def admin(verb, *extra):
        run = subprocess.run(args + [verb, *extra, *common], capture_output=True, timeout=180, check=False)
        require(run.returncode == 0, f"cache admin {verb} exited {run.returncode}")
        return json.loads(run.stdout)

    observed = target(admin("status"), config)
    hosted = target(api.call("/health/document-cache")[0], config)
    fingerprint = observed["physicalSourceFingerprint"]
    require(
        fingerprint and hosted["physicalSourceFingerprint"] == fingerprint,
        "API and cache admin resolved different physical sources",
    )
    require(observed["lifecycle"]["state"] == "disabled", "use a fresh disabled fixture")
    require(rows(config, "primary", 'SELECT COUNT(*) FROM dms."Document"') == [[0]], "primary is populated")
    result = admin(
        "activate-new-empty",
        "--confirm",
        "newEmptyActivation",
        "--expected-physical-source-fingerprint",
        fingerprint,
    )
    require(result["status"] == "completed", "empty-cache activation did not complete")
    save(evidence / "activation.json", result)


def seed(api):
    for name, code in [
        ("GradeLevelDescriptor", "Tenth Grade"),
        ("EducationOrganizationCategoryDescriptor", "School"),
    ]:
        api.create(
            name[0].lower() + name[1:] + "s",
            {"namespace": "uri://ed-fi.org/" + name, "codeValue": code, "shortDescription": code},
        )
    for year, description, current in YEARS:
        api.create(
            "schoolYearTypes",
            {"schoolYear": year, "schoolYearDescription": description, "currentSchoolYear": current},
        )
    school_id = api.create(
        "schools",
        {
            "schoolId": SCHOOL,
            "nameOfInstitution": "Upgrade qualification school",
            "gradeLevels": [{"gradeLevelDescriptor": "uri://ed-fi.org/GradeLevelDescriptor#Tenth Grade"}],
            "educationOrganizationCategories": [
                {
                    "educationOrganizationCategoryDescriptor": "uri://ed-fi.org/EducationOrganizationCategoryDescriptor#School"
                }
            ],
        },
    )
    period = {"classPeriodName": "First period", "schoolReference": {"schoolId": SCHOOL}}
    period_id = api.create("classPeriods", period)
    deleted = api.create("classPeriods", {**period, "classPeriodName": "Deleted period"})
    minimum = api.call(VERSIONS)[0]["newestChangeVersion"] + 1
    api.call(
        DATA + "classPeriods/" + period_id,
        "PUT",
        {**period, "id": period_id, "classPeriodName": "Second period"},
        204,
    )
    api.call(DATA + "classPeriods/" + deleted, "DELETE", status=204)
    maximum = api.call(VERSIONS)[0]["newestChangeVersion"]
    require(minimum <= maximum, "empty change window")
    return {
        "school": school_id,
        "period": period_id,
        "deleted": deleted,
        "minimum": minimum,
        "maximum": maximum,
    }


def read_api(api, ids):
    window = urlencode(
        {"minChangeVersion": ids["minimum"], "maxChangeVersion": ids["maximum"], "totalCount": "true"}
    )
    results = {}
    for endpoint in ("deletes", "keyChanges"):
        found, headers = api.call(DATA + "classPeriods/" + endpoint + "?" + window)
        require(headers["total-count"] == "1" and len(found) == 1, "expected one " + endpoint)
        results[endpoint] = found[0]
    delete = results["deletes"]
    require(
        delete["id"] == ids["deleted"]
        and delete["keyValues"] == {"classPeriodName": "Deleted period", "schoolId": SCHOOL},
        "bounded delete did not match the seeded record",
    )
    change = results["keyChanges"]
    require(
        change["id"] == ids["period"]
        and change["oldKeyValues"]["classPeriodName"] == "First period"
        and change["newKeyValues"]["classPeriodName"] == "Second period"
        and all(change[k]["schoolId"] == SCHOOL for k in ("oldKeyValues", "newKeyValues")),
        "bounded key change did not match the seeded record",
    )
    for name, collection in (("school", "schools"), ("period", "classPeriods")):
        results[name] = api.call(DATA + collection + "/" + ids[name])[0]
        require(
            results[name]["id"] == ids[name] and results[name]["_lastModifiedDate"],
            "missing resource identity or timestamp",
        )
    require(results["period"]["schoolReference"]["schoolId"] == SCHOOL, "surviving reference changed")
    return results


def verify_target_write(api, config, evidence):
    hosted = target(api.call("/health/document-cache")[0], config)
    source = load(evidence / "caught-up.json")
    require(
        hosted["physicalSourceFingerprint"] == source["physicalSourceFingerprint"],
        "target API resolved a different physical datastore",
    )
    minimum = api.call(VERSIONS)[0]["newestChangeVersion"] + 1
    name = "Rehearsal " + uuid4().hex
    body = {"classPeriodName": name, "schoolReference": {"schoolId": SCHOOL}}
    created = api.create("classPeriods", body)
    record = api.call(DATA + "classPeriods/" + created)[0]
    require(
        record["id"] == created
        and record["classPeriodName"] == name
        and record["schoolReference"]["schoolId"] == SCHOOL,
        "target write read-back differed",
    )
    maximum = api.call(VERSIONS)[0]["newestChangeVersion"]
    changes = api.call(
        DATA + "classPeriods?" + urlencode({"minChangeVersion": minimum, "maxChangeVersion": maximum})
    )[0]
    require([change["id"] for change in changes] == [created], "target write missing from new change window")


def check_cache(config, ids, documents):
    projected = cache(config)
    require(set(projected) == {str(r[0]) for r in documents}, "cache IDs differ from canonical IDs")
    for doc_id, uuid, _, version in documents:
        row = projected[str(doc_id)]
        require(
            (row["uuid"], row["version"]) == (str(uuid).lower(), version), "stale cached identity or version"
        )
        require(row["etag"] and json_value(row["original"]), f"missing projection for DocumentId {doc_id}")
    surviving = next((r for r in projected.values() if r["uuid"] == ids["period"]), None)
    require(
        surviving and json_value(surviving["original"]).get("classPeriodName") == "Second period",
        "surviving class period missing from cache",
    )
    return projected


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "phase",
        choices=("seed", "capture", "verify-source", "compare-db", "compare-api", "verify-target-api"),
    )
    parser.add_argument("config", type=Path)
    parser.add_argument("evidence", type=Path)
    args = parser.parse_args()
    os.umask(0o077)
    config, evidence = load(args.config), args.evidence
    require(config["provider"] in ("postgresql", "mssql"), "unsupported provider")
    if args.phase in ("seed", "capture", "verify-source"):
        check_source(config)
    if args.phase == "seed":
        evidence.mkdir(mode=0o700)
        api = Api(config)
        activate(config, api, evidence)
        ids = seed(api)
        ids["clientKey"] = config["key"]
        save(evidence / "window.json", ids)
        save(evidence / "api.json", read_api(api, ids))
        deadline = time.monotonic() + 180
        while True:
            state = target(api.call("/health/document-cache")[0], config)
            if (
                state["lifecycle"]["state"] == "tracking"
                and state["caughtUp"]["status"] == "caughtUp"
                and state["queueSummary"]["presence"] == "empty"
            ):
                break
            require(time.monotonic() < deadline, "projector did not catch up")
            time.sleep(1)
        snapshot = relational(config)
        require([tuple(r[:3]) for r in snapshot["years"]] == YEARS, "school-year edge cases missing")
        require(
            any(r[0] == config["storeId"] and r[5] for r in snapshot["registrations"]),
            "CMS registration missing",
        )
        require(
            any(
                [r[0], config["storeId"]] in snapshot["assignments"]
                for r in snapshot["clients"]
                if r[2] == config["key"]
            ),
            "authorized client assignment missing",
        )
        check_cache(config, ids, snapshot["documents"])
        save(evidence / "relational.json", snapshot)
        save(evidence / "caught-up.json", state)
    else:
        ids = load(evidence / "window.json")
        if args.phase in ("compare-api", "verify-target-api"):
            require(config["key"] == ids["clientKey"], "API replay requires the original authorized client")
            api = Api(config)
            require(read_api(api, ids) == load(evidence / "api.json"), "API response changed")
            if args.phase == "verify-target-api":
                verify_target_write(api, config, evidence)
            return
        current = relational(config)
        baseline = load(evidence / "relational.json")
        for name, values in current.items():
            require(json.loads(json.dumps(values, default=serial)) == baseline[name], name + " changed")
        require(
            rows(config, "primary", 'SELECT COUNT(*) FROM dms."DocumentProjectionWork"') == [[0]],
            "cache work pending",
        )
        projected = check_cache(config, ids, current["documents"])
        original_file = evidence / "cache.json"
        if args.phase == "capture":
            save(original_file, projected)
        else:
            compare_cache(load(original_file), projected, exact_text=args.phase == "verify-source")


if __name__ == "__main__":
    try:
        main()
    except Exception as exc:  # noqa: BLE001 - driver diagnostics can contain private row or connection data.
        print(
            str(exc) if isinstance(exc, FixtureMismatch) else f"Fixture failed ({type(exc).__name__})",
            file=sys.stderr,
        )
        sys.exit(1)
