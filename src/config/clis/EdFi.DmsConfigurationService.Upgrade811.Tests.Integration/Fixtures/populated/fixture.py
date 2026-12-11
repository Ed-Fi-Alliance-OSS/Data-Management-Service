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
from decimal import Decimal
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
    school_years,
)

DATA = "/data/ed-fi/"
VERSIONS = "/changeQueries/v1/availableChangeVersions"
SCHOOL = 8118603
TERM_DESCRIPTOR = "uri://ed-fi.org/TermDescriptor#Fall Semester"
YEARS = [(2022, "Foundation year", False), (2041, "Local qualification year", True)]
EXTENSION_YEARS = tuple(range(2038, 2051))
EXPECTED_NEW_YEARS = tuple(year for year in EXTENSION_YEARS if year not in {y[0] for y in YEARS})
POST_UPGRADE_YEAR = 2050
POST_UPGRADE_YEAR_DESCRIPTION = "2049-2050"
UNCHANGED_OFFLINE_KEYS = (
    "projectedTimestamps",
    "periods",
    "schoolYearResourceKey",
    "registrations",
    "derivatives",
    "applications",
    "clients",
    "assignments",
)


def serial(value):
    if isinstance(value, (bytes, memoryview)):
        return value.hex()
    if isinstance(value, UUID):
        return str(value)
    raise TypeError(type(value).__name__)


def normalize(value):
    return json.loads(json.dumps(value, default=serial))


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
        ("TermDescriptor", "Fall Semester"),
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


def wait_for_caught_up(api, config, expected_fingerprint=None):
    deadline = time.monotonic() + 180
    while True:
        state = target(api.call("/health/document-cache")[0], config)
        fingerprint = state.get("physicalSourceFingerprint")
        if expected_fingerprint is not None:
            if fingerprint:
                require(
                    fingerprint == expected_fingerprint,
                    "target API resolved a different physical datastore",
                )
            else:
                require(time.monotonic() < deadline, "target projector did not resolve physical source")
                time.sleep(1)
                continue
        if (
            state["lifecycle"]["state"] == "tracking"
            and state["caughtUp"]["status"] == "caughtUp"
            and state["queueSummary"]["presence"] == "empty"
        ):
            return state
        require(time.monotonic() < deadline, "projector did not catch up")
        time.sleep(1)


def verify_target_school_year_and_session(api, current):
    years_by_num = {row[0]: row for row in current["years"]}
    docs_by_id = {row[0]: row for row in current["documents"]}
    require(POST_UPGRADE_YEAR in years_by_num, f"missing school year {POST_UPGRADE_YEAR}")
    expected_uuid = str(docs_by_id[years_by_num[POST_UPGRADE_YEAR][3]][1]).lower()

    found, _ = api.call(DATA + f"schoolYearTypes?schoolYear={POST_UPGRADE_YEAR}")
    require(len(found) == 1, f"expected one schoolYearType for {POST_UPGRADE_YEAR}")
    year_record = found[0]
    require(
        year_record["id"].lower() == expected_uuid
        and year_record["schoolYear"] == POST_UPGRADE_YEAR
        and year_record["schoolYearDescription"] == POST_UPGRADE_YEAR_DESCRIPTION
        and year_record["currentSchoolYear"] is False,
        f"schoolYearType {POST_UPGRADE_YEAR} read differed",
    )
    by_id, _ = api.call(DATA + "schoolYearTypes/" + year_record["id"])
    require(by_id == year_record, f"schoolYearType {POST_UPGRADE_YEAR} by-id read differed")

    session_name = "Fall 2050 " + uuid4().hex
    session_body = {
        "sessionName": session_name,
        "schoolReference": {"schoolId": SCHOOL},
        "schoolYearTypeReference": {"schoolYear": POST_UPGRADE_YEAR},
        "beginDate": "2049-08-15",
        "endDate": "2049-12-20",
        "termDescriptor": TERM_DESCRIPTOR,
        "totalInstructionalDays": 90,
    }
    session_id = api.create("sessions", session_body)
    session_record = api.call(DATA + "sessions/" + session_id)[0]
    require(
        session_record["id"] == session_id
        and session_record["sessionName"] == session_name
        and session_record["schoolReference"]["schoolId"] == SCHOOL
        and session_record["schoolYearTypeReference"]["schoolYear"] == POST_UPGRADE_YEAR
        and session_record["termDescriptor"] == TERM_DESCRIPTOR
        and session_record["beginDate"] == "2049-08-15"
        and session_record["endDate"] == "2049-12-20"
        and session_record["totalInstructionalDays"] == 90,
        "target Session read-back differed",
    )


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
    for doc_id, uuid, _, version, *_ in documents:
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


def verify_exact_source(config, ids, evidence, *, exact_text=True):
    current = normalize(relational(config))
    baseline = load(evidence / "relational.json")
    require(set(current) == set(baseline), "relational observation set changed")
    for name, values in current.items():
        require(values == baseline[name], name + " changed")
    require(
        rows(config, "primary", 'SELECT COUNT(*) FROM dms."DocumentProjectionWork"') == [[0]],
        "cache work pending",
    )
    projected = check_cache(config, ids, current["documents"])
    compare_cache(load(evidence / "cache.json"), projected, exact_text=exact_text)


def verify_upgraded_offline(config, evidence, reference_config=None):
    current = normalize(relational(config))
    baseline = load(evidence / "relational.json")
    for name in UNCHANGED_OFFLINE_KEYS:
        require(current[name] == baseline[name], name + " changed")

    require(len(baseline["schoolYearResourceKey"]) == 1, "missing Ed-Fi SchoolYearType resource key")
    year_key_id = baseline["schoolYearResourceKey"][0][0]

    current_cache = cache(config)
    compare_cache(load(evidence / "cache.json"), current_cache, exact_text=False)

    baseline_years = {row[0]: row for row in baseline["years"]}
    current_years = {row[0]: row for row in current["years"]}
    require(len(current["years"]) == len(current_years), "duplicate school year row")
    for year, row in baseline_years.items():
        require(current_years.get(year) == row, f"original school year {year} changed")

    added_years = sorted(set(current_years) - set(baseline_years))
    require(added_years == list(EXPECTED_NEW_YEARS), "unexpected added school years")

    ref_by_year = None
    if reference_config is not None:
        ref_rows = school_years(reference_config)
        ref_by_year = {row[0]: (row[1], row[2]) for row in ref_rows}
        require(len(ref_rows) == len(ref_by_year), "duplicate reference school year row")
        for year in EXTENSION_YEARS:
            require(year in ref_by_year, f"reference target missing school year {year}")

    max_baseline_version = max(row[3] for row in baseline["documents"])
    expected_new_docs = {}
    for year in added_years:
        _, desc, is_current, doc_id, version, created_at, modified_at = current_years[year]
        require(desc == f"{year - 1}-{year}", f"school year {year} description mismatch")
        if ref_by_year is not None:
            require(desc == ref_by_year[year][0], f"school year {year} differs from DMS-1633 reference")
        require(is_current is False, f"school year {year} must not be current")
        require(version > max_baseline_version, f"school year {year} version did not advance")
        require(created_at and created_at == modified_at, f"school year {year} timestamps invalid")
        expected_new_docs[doc_id] = (year, version)

    baseline_docs = {row[0]: row for row in baseline["documents"]}
    current_docs = {row[0]: row for row in current["documents"]}
    require(len(current["documents"]) == len(current_docs), "duplicate document row")
    for doc_id, row in baseline_docs.items():
        require(current_docs.get(doc_id) == row, f"original document {doc_id} changed")

    added_doc_ids = sorted(set(current_docs) - set(baseline_docs))
    require(
        len(expected_new_docs) == len(added_years) and set(added_doc_ids) == set(expected_new_docs),
        "added documents do not match added school years",
    )

    seen_uuids = set()
    for _, doc_uuid, *_ in current["documents"]:
        parsed = UUID(str(doc_uuid))
        require(parsed.int != 0, "zero document UUID")
        normalized_uuid = str(parsed).lower()
        require(normalized_uuid not in seen_uuids, "duplicate document UUID")
        seen_uuids.add(normalized_uuid)

    expected_work = {}
    for doc_id in added_doc_ids:
        _, _, rk_id, doc_version, ownership_token = current_docs[doc_id]
        year, year_version = expected_new_docs[doc_id]
        require(rk_id == year_key_id, f"school year {year} document has wrong ResourceKeyId")
        require(ownership_token is None, f"school year {year} document must have null ownership token")
        require(doc_version == year_version, f"school year {year} document/row version mismatch")
        expected_work[doc_id] = doc_version

    work_rows = current["projectionWork"]
    require(len(work_rows) == len(expected_work), "unexpected projection work count")
    actual_work = {}
    for doc_id, required_version, first_enqueued, last_enqueued in work_rows:
        require(first_enqueued and last_enqueued, f"projection work timestamps missing for {doc_id}")
        actual_work[doc_id] = required_version
    require(actual_work == expected_work, "projection work does not match newly inserted documents")
    return current, current_cache


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "phase",
        choices=(
            "seed",
            "capture",
            "verify-source",
            "verify-rollback",
            "compare-db",
            "capture-upgraded",
            "compare-upgraded",
            "compare-api",
            "verify-target-api",
        ),
    )
    parser.add_argument("config", type=Path)
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--reference-config", type=Path, default=None)
    args = parser.parse_args()
    os.umask(0o077)
    config, evidence = load(args.config), args.evidence
    reference_config = load(args.reference_config) if args.reference_config is not None else None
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
        state = wait_for_caught_up(api, config)
        snapshot = relational(config)
        require([tuple(r[:3]) for r in snapshot["years"]] == YEARS, "school-year edge cases missing")
        require(snapshot["projectionWork"] == [], "cache work pending after catch-up")
        require(len(snapshot["schoolYearResourceKey"]) == 1, "missing Ed-Fi SchoolYearType resource key")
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
            if args.phase == "verify-target-api":
                source_state = load(evidence / "caught-up.json")
                wait_for_caught_up(
                    api, config, expected_fingerprint=source_state["physicalSourceFingerprint"]
                )
                require(
                    rows(config, "primary", 'SELECT COUNT(*) FROM dms."DocumentProjectionWork"') == [[0]],
                    "cache work pending after target catch-up",
                )
                current = normalize(relational(config))
                projected = check_cache(config, ids, current["documents"])
                years_by_num = {row[0]: row for row in current["years"]}
                docs_by_id = {row[0]: row for row in current["documents"]}
                for year in EXPECTED_NEW_YEARS:
                    require(year in years_by_num, f"missing upgraded school year {year}")
                    _, desc, is_current, doc_id, *_ = years_by_num[year]
                    require(is_current is False, f"upgraded school year {year} changed current flag")
                    projected_doc = json_value(projected[str(doc_id)]["original"])
                    require(
                        projected_doc.get("id") == str(docs_by_id[doc_id][1]).lower()
                        and projected_doc.get("schoolYear") == ("number", Decimal(year))
                        and projected_doc.get("schoolYearDescription") == desc
                        and projected_doc.get("currentSchoolYear") is False,
                        f"projected school year {year} document mismatch",
                    )
                require(read_api(api, ids) == load(evidence / "api.json"), "API response changed")
                verify_target_school_year_and_session(api, current)
                verify_target_write(api, config, evidence)
                return
            require(read_api(api, ids) == load(evidence / "api.json"), "API response changed")
            return
        if args.phase == "capture":
            current = normalize(relational(config))
            baseline = load(evidence / "relational.json")
            for name, values in current.items():
                require(values == baseline[name], name + " changed")
            require(
                rows(config, "primary", 'SELECT COUNT(*) FROM dms."DocumentProjectionWork"') == [[0]],
                "cache work pending",
            )
            projected = check_cache(config, ids, current["documents"])
            save(evidence / "cache.json", projected)
        elif args.phase in ("verify-source", "verify-rollback"):
            verify_exact_source(config, ids, evidence, exact_text=True)
        elif args.phase == "compare-db":
            verify_upgraded_offline(config, evidence, reference_config=reference_config)
        elif args.phase == "capture-upgraded":
            current, current_cache = verify_upgraded_offline(
                config, evidence, reference_config=reference_config
            )
            save(evidence / "upgraded.json", {"relational": current, "cache": current_cache})
        elif args.phase == "compare-upgraded":
            current, current_cache = verify_upgraded_offline(
                config, evidence, reference_config=reference_config
            )
            saved = load(evidence / "upgraded.json")
            require(current == saved["relational"], "second apply changed relational or queue state")
            compare_cache(saved["cache"], current_cache, exact_text=True)


if __name__ == "__main__":
    try:
        main()
    except Exception as exc:  # noqa: BLE001 - driver diagnostics can contain private row or connection data.
        print(
            str(exc) if isinstance(exc, FixtureMismatch) else f"Fixture failed ({type(exc).__name__})",
            file=sys.stderr,
        )
        sys.exit(1)
