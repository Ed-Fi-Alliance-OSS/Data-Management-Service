#!/usr/bin/env bash
# Runs the catalog checks from docs/UPGRADE-8.1.1.md on disposable databases.
#
# For each engine it provisions six databases, one at a time, from the given SchemaTools build: a
# reference, a matching database, and four databases that each receive one change. It extracts both
# queries and the comparison script from the runbook text, collects each catalog with the runbook's
# psql or sqlcmd options inside the database container, and checks the comparison script's exit
# status and output for each case. Negative cases check that a failed collection, an unreadable
# trigger definition, or a missing, invalid or mismatched inventory stops the comparison instead of
# passing as an empty difference.
#
# Safety:
# - Each container must carry the label dms.catalog-checks=disposable and publish the given port.
# - The script creates each database itself with CREATE DATABASE, which fails if the name exists.
#   It records ownership only after that statement succeeds, then provisions that database through
#   the host port without --create-database and confirms the result through the container.
# - It drops only databases, and removes only logins, that it created.
# - Each invocation uses its own directory in each container and under the work directory, and
#   publishes results only after the whole run, so overlapping runs cannot use each other's files.
#
# Usage: run-catalog-checks.sh <work-dir>
# Environment:
#   SCHEMA_TOOLS_DLL   api-schema-tools.dll built from the commit under test
#   APISCHEMA_ROOT     NuGet package root holding the ApiSchema packages at APISCHEMA_VERSION
#   APISCHEMA_VERSION  for example 1.0.335
#   PG_CONTAINER, PG_PORT, PG_PASSWORD               disposable PostgreSQL container
#   MSSQL_CONTAINER, MSSQL_PORT, MSSQL_SA_PASSWORD   disposable SQL Server container
#   CATALOG_RUN_ID     optional; replaces the generated run ID in database names
#                      (lowercase letters, digits, _)
#   CATALOG_DIALECTS   optional; default "pgsql mssql"
#   CATALOG_RESULTS    optional; where to publish results (default: results/ next to this script)
set -euo pipefail

: "${SCHEMA_TOOLS_DLL:?}" "${APISCHEMA_ROOT:?}" "${APISCHEMA_VERSION:?}"
: "${PG_CONTAINER:?}" "${PG_PORT:?}" "${PG_PASSWORD:?}"
: "${MSSQL_CONTAINER:?}" "${MSSQL_PORT:?}" "${MSSQL_SA_PASSWORD:?}"

# Container paths must reach docker unchanged under Git Bash, so path conversion is off and host
# paths are passed in C:/ form instead. Elsewhere hostpath changes nothing.
export MSYS_NO_PATHCONV=1
hostpath() { if command -v cygpath > /dev/null; then cygpath -m "$1"; else printf '%s\n' "$1"; fi; }
SCHEMA_TOOLS_DLL=$(hostpath "$SCHEMA_TOOLS_DLL")
APISCHEMA_ROOT=$(hostpath "$APISCHEMA_ROOT")
here=$(hostpath "$(cd "$(dirname "$0")" && pwd)")
repo=$(git -C "$here" rev-parse --show-toplevel)
runbook="$repo/docs/UPGRADE-8.1.1.md"
indexes="$repo/src/config/clis/EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Dms/Indexes"
results="${CATALOG_RESULTS:-$here/results}"
schema_set=ds-5.2-tpdm-sample-homograph
payload=contentFiles/any/any/ApiSchema/ApiSchema.json
schemas=(
  "$APISCHEMA_ROOT/edfi.datastandard52.apischema/$APISCHEMA_VERSION/$payload"
  "$APISCHEMA_ROOT/edfi.datastandard52.tpdm.apischema/$APISCHEMA_VERSION/$payload"
  "$APISCHEMA_ROOT/edfi.datastandard52.sample.apischema/$APISCHEMA_VERSION/$payload"
  "$APISCHEMA_ROOT/edfi.datastandard52.homograph.apischema/$APISCHEMA_VERSION/$payload"
)
cases=(match stale disabled old-index operator-index)
read -r -a dialects <<< "${CATALOG_DIALECTS:-pgsql mssql}"
run_id="${CATALOG_RUN_ID:-$(date -u +%Y%m%d%H%M%S)_$(od -An -N3 -tx1 /dev/urandom | tr -d ' \n')}"
[[ "$run_id" =~ ^[0-9a-z_]+$ ]] || { echo "ABORT: invalid run ID $run_id" >&2; exit 1; }
# The invocation token is never taken from the environment: it keeps this run's files apart.
token="$(od -An -N6 -tx1 /dev/urandom | tr -d ' \n')"
failures=0
created=()          # dialect:database pairs this invocation created
logins=()           # SQL Server logins this invocation created
container_dirs=()   # container:directory pairs this invocation created

die() { echo "ABORT: $*" >&2; exit 1; }

work_root=$(hostpath "$(mkdir -p "${1:?work dir}" && cd "$1" && pwd)")
work="$work_root/run-$token"
mkdir "$work" || die "work directory $work already exists"
stage="$work/results"
cdir="/tmp/catalog-checks-$token"

# ---- Database access through the containers ----------------------------------------------------

container_of() { if [ "$1" = pgsql ]; then echo "$PG_CONTAINER"; else echo "$MSSQL_CONTAINER"; fi; }
psql_c() { docker exec "$PG_CONTAINER" psql -U postgres -d "$1" -X -q -v ON_ERROR_STOP=1 -c "$2" > /dev/null; }
sqlcmd_q() {
  docker exec "$MSSQL_CONTAINER" /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" \
    -C -b -d "$1" -Q "$2" > /dev/null
}
scalar() { # dialect database sql: prints a single value, or nothing if the query fails
  if [ "$1" = pgsql ]; then
    docker exec "$PG_CONTAINER" psql -U postgres -d "$2" -X -A -t -v ON_ERROR_STOP=1 -c "$3" 2> /dev/null
  else
    docker exec "$MSSQL_CONTAINER" /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" \
      -C -b -h -1 -W -d "$2" -Q "SET NOCOUNT ON; $3" 2> /dev/null
  fi | tr -d '\r ' || true
}

db_exists() { # dialect database: prints 1 if the container's server has the database, else 0
  if [ "$1" = pgsql ]; then
    scalar pgsql postgres "SELECT COUNT(*) FROM pg_database WHERE datname = '$2'"
  else
    scalar mssql master "SELECT COUNT(*) FROM sys.databases WHERE name = N'$2'"
  fi
}

require_disposable() { # container host-port container-port
  local label
  label=$(docker inspect -f '{{ index .Config.Labels "dms.catalog-checks" }}' "$1")
  [ "$label" = disposable ] || die "container $1 lacks the label dms.catalog-checks=disposable"
  docker port "$1" "$3/tcp" | tr -d '\r' | grep -qx "127.0.0.1:$2" ||
    die "container $1 does not publish port $3 on 127.0.0.1:$2"
}

make_container_dir() { # container: mkdir without -p fails if the directory exists
  docker exec "$1" mkdir "$cdir" || die "directory $cdir already exists in $1"
  container_dirs+=("$1:$cdir")
}

# Creates the database exclusively. Ownership is recorded only after CREATE DATABASE succeeds, with
# the settings SchemaTools applies when it creates a database itself.
create_db() { # dialect database
  local status=0
  if [ "$1" = pgsql ]; then
    psql_c postgres "CREATE DATABASE \"$2\" ENCODING 'UTF8'" || status=$?
  else
    sqlcmd_q master "CREATE DATABASE [$2]" || status=$?
  fi
  [ "$status" = 0 ] || die "CREATE DATABASE $2 failed (the name may exist); this run neither provisions nor drops it"
  created+=("$1:$2")
  echo "  created $2"
  if [ "$1" = mssql ]; then
    sqlcmd_q master "ALTER DATABASE [$2] SET READ_COMMITTED_SNAPSHOT ON; ALTER DATABASE [$2] SET ALLOW_SNAPSHOT_ISOLATION ON"
  fi
}

provision() { # dialect database
  local connection inputs=() status=0
  create_db "$1" "$2"
  for schema in "${schemas[@]}"; do inputs+=(-s "$schema"); done
  if [ "$1" = pgsql ]; then
    connection="Host=127.0.0.1;Port=$PG_PORT;Username=postgres;Password=$PG_PASSWORD;Database=$2"
  else
    connection="Server=127.0.0.1,$MSSQL_PORT;User Id=sa;Password=$MSSQL_SA_PASSWORD;TrustServerCertificate=true;Database=$2"
  fi
  # No --create-database: SchemaTools provisions the database this invocation just created.
  dotnet "$SCHEMA_TOOLS_DLL" ddl provision "${inputs[@]}" -d "$1" -c "$connection" \
    > "$work/provision-$2.log" 2>&1 || status=$?
  if [ "$status" -ne 0 ]; then tail -20 "$work/provision-$2.log"; die "provisioning $2 failed"; fi
  local schema_table='dms."EffectiveSchema"'
  [ "$1" = mssql ] && schema_table='[dms].[EffectiveSchema]'
  [ "$(scalar "$1" "$2" "SELECT COUNT(*) FROM $schema_table")" = 1 ] ||
    die "$2 in $(container_of "$1") has no schema after provisioning; port 127.0.0.1 reaches another server"
  echo "  provisioned $2: $(grep -h '^Effective schema hash' "$work/provision-$2.log")"
}

drop() { # dialect database: drops it only if this invocation created it
  local kept=() entry found=0
  for entry in "${created[@]+"${created[@]}"}"; do
    if [ "$entry" = "$1:$2" ]; then found=1; else kept+=("$entry"); fi
  done
  [ "$found" = 1 ] || die "refusing to drop $2: this run did not create it"
  if [ "$1" = pgsql ]; then psql_c postgres "DROP DATABASE \"$2\""; else sqlcmd_q master "DROP DATABASE [$2]"; fi
  created=("${kept[@]+"${kept[@]}"}")
}

create_login() { # login password: fails if the login exists
  sqlcmd_q master "CREATE LOGIN [$1] WITH PASSWORD = N'$2', CHECK_POLICY = OFF" ||
    die "CREATE LOGIN $1 failed (the login may exist)"
  logins+=("$1")
}

cleanup() {
  local entry
  for entry in "${created[@]+"${created[@]}"}"; do
    echo "cleanup: dropping ${entry#*:}" >&2
    drop "${entry%%:*}" "${entry#*:}" || true
  done
  for entry in "${logins[@]+"${logins[@]}"}"; do
    sqlcmd_q master "DROP LOGIN [$entry]" || true
  done
  for entry in "${container_dirs[@]+"${container_dirs[@]}"}"; do
    docker exec "${entry%%:*}" rm -rf "${entry#*:}" || true
  done
}
trap cleanup EXIT

# Runs a query file with the runbook's client options; prints the client's exit status.
# COLLECT_LOGIN and COLLECT_PASSWORD select another SQL Server login; COLLECT_NO_B drops -b.
collect() { # dialect database container-query-file local-output
  local status=0 container output="$cdir/collect-$RANDOM$RANDOM.raw"
  container=$(container_of "$1")
  if [ "$1" = pgsql ]; then
    docker exec "$PG_CONTAINER" psql -U postgres -d "$2" -X -A -t -q -v ON_ERROR_STOP=1 \
      -f "$3" -o "$output" > /dev/null 2>&1 || status=$?
  else
    local b=-b
    [ -n "${COLLECT_NO_B:-}" ] && b=
    docker exec "$MSSQL_CONTAINER" /opt/mssql-tools18/bin/sqlcmd -S localhost \
      -U "${COLLECT_LOGIN:-sa}" -P "${COLLECT_PASSWORD:-$MSSQL_SA_PASSWORD}" \
      -C $b -d "$2" -y 0 -i "$3" -o "$output" > /dev/null 2>&1 || status=$?
  fi
  docker cp "$container:$output" "$4" > /dev/null 2>&1 || : > "$4"
  echo "$status"
}

# ---- Runbook text ------------------------------------------------------------------------------

extract_block() { # marker-name fence-language noun
  awk -v marker="Save this $3 as \`$1\`" -v fence="\`\`\`$2" '
    index($0, marker) { found = 1; next }
    found && $0 == fence { inside = 1; next }
    inside && /^```$/ { exit }
    inside { print }' "$runbook"
}
compare_script="$work/compare-catalogs.sh"
extract_block compare-catalogs.sh bash script > "$compare_script"
[ -s "$compare_script" ] || die "no comparison script found in the runbook"

compare() { # reference.raw primary.raw inventory output-dir: prints the exit status
  local status=0
  rm -rf "$4"
  bash "$compare_script" "$1" "$2" "$3" "$4" > "$4.stdout" 2> "$4.stderr" || status=$?
  echo "$status"
}

# ---- Checks ------------------------------------------------------------------------------------

check() { # description command...
  if "${@:2}"; then echo "  pass: $1"; else echo "  FAIL: $1"; failures=$((failures + 1)); fi
}
lines() { [ "$(wc -l < "$1" | tr -d ' ')" = "$2" ]; }
only_prefix() { lines "$1" 1 && [ "$(cut -c1-${#2} "$1")" = "$2" ]; }
ends_with() { lines "$1" 1 && grep -q -- "$2\$" "$1"; }
is() { [ "$1" = "$2" ]; }
says() { grep -q -F -- "$2" "$1"; }

for dialect in "${dialects[@]}"; do
  case "$dialect" in
    pgsql) require_disposable "$PG_CONTAINER" "$PG_PORT" 5432 ;;
    mssql) require_disposable "$MSSQL_CONTAINER" "$MSSQL_PORT" 1433 ;;
    *) die "unknown dialect $dialect" ;;
  esac
done
echo "run $run_id, invocation $token"

for dialect in "${dialects[@]}"; do
  echo "== $dialect"
  container=$(container_of "$dialect")
  make_container_dir "$container"
  query="$work/catalog-checks.$dialect.sql"
  extract_block "catalog-checks.$dialect.sql" sql query > "$query"
  [ -s "$query" ] || die "no $dialect query found in the runbook"
  [ "$(tail -n 1 "$query")" = "ORDER BY 1;" ] || die "the $dialect query no longer ends in ORDER BY 1"
  # A copy that fails at run time: the ORDER BY position does not exist.
  sed '$ s/^ORDER BY 1;$/ORDER BY 99;/' "$query" > "$work/catalog-checks.$dialect.failing.sql"
  docker cp "$query" "$container:$cdir/catalog-checks.sql" > /dev/null
  docker cp "$work/catalog-checks.$dialect.failing.sql" "$container:$cdir/catalog-checks.failing.sql" > /dev/null
  docker cp "$here/fixtures/stale-8.1.0.$dialect.sql" "$container:$cdir/stale.sql" > /dev/null
  inventory="$indexes/$schema_set.$dialect.json"
  other_dialect=$([ "$dialect" = pgsql ] && echo mssql || echo pgsql)

  old_name=$(jq -r '.sourceOnly[0].name' "$inventory" | tr -d '\r')
  old_keys=$(jq -r '.sourceOnly[0] | [.firstKey, .secondKey] | join(" ")' "$inventory" | tr -d '\r')
  read -r first_key second_key <<< "$old_keys"
  old_table=CommunityOrganizationAddressPeriod
  [ "$(jq -r '.sourceOnly[0].table' "$inventory" | tr -d '\r')" = "$old_table" ]
  if [ "$dialect" = pgsql ]; then
    stale_prefix='function|edfi|TF_TR_StudentEducationOrganizationAssociationAddress_Stamp_ins()|'
  else
    stale_prefix='trigger|edfi.StudentEducationOrganizationAssociationAddress|TR_StudentEducationOrganizationAssociationAddress_Stamp|'
  fi
  disabled_prefix='trigger|edfi.StudentSchoolAssociation|TR_StudentSchoolAssociation_Stamp|'
  old_prefix="index|edfi.$old_table|$old_name|"
  operator_prefix='index|edfi.Student|IX_Operator_Student_LastSurname|'

  out="$stage/$dialect"
  mkdir -p "$out"
  negative="$out/negative-cases.txt"
  : > "$negative"
  prefix="cat_${run_id}_${dialect}"
  declare -A collected=()

  # One database at a time: create, provision, apply the case's change, collect, drop.
  for name in reference "${cases[@]}"; do
    db="${prefix}_${name//-/_}"
    provision "$dialect" "$db"
    if [ "$dialect" = pgsql ]; then
      case "$name" in
        stale) docker exec "$PG_CONTAINER" psql -U postgres -d "$db" -X -q -v ON_ERROR_STOP=1 -f "$cdir/stale.sql" > /dev/null ;;
        disabled) psql_c "$db" 'ALTER TABLE edfi."StudentSchoolAssociation" DISABLE TRIGGER "TR_StudentSchoolAssociation_Stamp"' ;;
        old-index) psql_c "$db" "CREATE INDEX \"$old_name\" ON edfi.\"$old_table\" (\"$first_key\", \"$second_key\")" ;;
        operator-index) psql_c "$db" 'CREATE INDEX "IX_Operator_Student_LastSurname" ON edfi."Student" ("LastSurname")' ;;
      esac
    else
      case "$name" in
        stale) docker exec "$MSSQL_CONTAINER" /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" \
                 -C -b -d "$db" -i "$cdir/stale.sql" > /dev/null ;;
        disabled) sqlcmd_q "$db" 'DISABLE TRIGGER [edfi].[TR_StudentSchoolAssociation_Stamp] ON [edfi].[StudentSchoolAssociation]' ;;
        old-index) sqlcmd_q "$db" "CREATE INDEX [$old_name] ON [edfi].[$old_table] ([$first_key], [$second_key])" ;;
        operator-index) sqlcmd_q "$db" 'CREATE INDEX [IX_Operator_Student_LastSurname] ON [edfi].[Student] ([LastSurname])' ;;
      esac
    fi
    status=$(collect "$dialect" "$db" "$cdir/catalog-checks.sql" "$work/$db.raw")
    [ "$status" = 0 ] || die "collecting $db exited with status $status"
    collected[$name]="$work/$db.raw"

    if [ "$name" = reference ]; then
      # Failed collections, against the live reference database.
      status=$(collect "$dialect" "$db" "$cdir/catalog-checks.failing.sql" "$work/failing.raw")
      echo "query error: client exit $status" >> "$negative"
      check "a query error makes the client exit nonzero" test "$status" != 0
      result=$(compare "$work/$db.raw" "$work/failing.raw" "$inventory" "$work/neg-query-error")
      echo "query error: comparison exit $result: $(head -n 1 "$work/neg-query-error.stderr")" >> "$negative"
      check "the comparison does not run on its output" is "$result" 2
      if [ "$dialect" = mssql ]; then
        status=$(COLLECT_NO_B=1 collect "$dialect" "$db" "$cdir/catalog-checks.failing.sql" "$work/failing-no-b.raw")
        echo "query error without -b: client exit $status" >> "$negative"
        check "without -b, sqlcmd exits 0 after the query error" is "$status" 0
        result=$(compare "$work/$db.raw" "$work/failing-no-b.raw" "$inventory" "$work/neg-no-b")
        echo "query error without -b: comparison exit $result: $(head -n 1 "$work/neg-no-b.stderr")" >> "$negative"
        check "the comparison still refuses the error message in the file" is "$result" 2

        # A login that can read the catalog but not trigger text: db_datareader without VIEW DEFINITION.
        reader="cat_reader_$token"
        reader_password="Rd1!$token"
        create_login "$reader" "$reader_password"
        sqlcmd_q "$db" "CREATE USER [$reader] FOR LOGIN [$reader]; ALTER ROLE db_datareader ADD MEMBER [$reader]"
        status=$(COLLECT_LOGIN="$reader" COLLECT_PASSWORD="$reader_password" \
          collect "$dialect" "$db" "$cdir/catalog-checks.sql" "$work/unreadable.raw")
        unreadable_rows=$(grep -c -F 'definition unreadable' "$work/unreadable.raw" || true)
        echo "login without VIEW DEFINITION: client exit $status, rows with definition unreadable: $unreadable_rows" >> "$negative"
        check "a login without VIEW DEFINITION collects with exit 0" is "$status" 0
        check "its catalog reports unreadable trigger definitions" test "$unreadable_rows" -gt 0
        result=$(compare "$work/$db.raw" "$work/unreadable.raw" "$inventory" "$work/neg-unreadable")
        echo "login without VIEW DEFINITION: comparison exit $result: $(head -n 1 "$work/neg-unreadable.stderr")" >> "$negative"
        check "the comparison does not run on its output" is "$result" 2
        check "the message names unreadable definitions" says "$work/neg-unreadable.stderr" "could not read"
      fi
      absent="${prefix}_absent"
      [ "$(db_exists "$dialect" "$absent")" = 0 ] || die "$absent unexpectedly exists"
      status=$(collect "$dialect" "$absent" "$cdir/catalog-checks.sql" "$work/absent.raw")
      echo "missing database: client exit $status" >> "$negative"
      check "a connection failure makes the client exit nonzero" test "$status" != 0
      result=$(compare "$work/$db.raw" "$work/absent.raw" "$inventory" "$work/neg-absent")
      echo "missing database: comparison exit $result: $(head -n 1 "$work/neg-absent.stderr")" >> "$negative"
      check "the comparison does not run on its output" is "$result" 2
    fi
    drop "$dialect" "$db"
  done

  echo " comparison results"
  for name in "${cases[@]}"; do
    status=$(compare "${collected[reference]}" "${collected[$name]}" "$inventory" "$out/$name")
    echo "$status" > "$out/$name.exit"
  done
  check "match: exit 0" is "$(cat "$out/match.exit")" 0
  check "match: identical catalogs" cmp -s "$out/match/reference.txt" "$out/match/primary.txt"
  check "match: no operator index" says "$out/match.stdout" 'operator-indexes (left out of the comparison): 0'
  check "stale: exit 1" is "$(cat "$out/stale.exit")" 1
  check "stale: names the stale object" only_prefix "$out/stale/missing-or-different.txt" "$stale_prefix"
  check "stale: primary form of the same object" only_prefix "$out/stale/primary-form.txt" "$stale_prefix"
  check "stale: nothing else" lines "$out/stale/obsolete-present.txt" 0
  check "disabled: exit 1" is "$(cat "$out/disabled.exit")" 1
  check "disabled: names the trigger as enabled" ends_with "$out/disabled/missing-or-different.txt" "^$disabled_prefix.*|enabled"
  check "disabled: names the expected trigger" only_prefix "$out/disabled/missing-or-different.txt" "$disabled_prefix"
  check "disabled: primary form is disabled" ends_with "$out/disabled/primary-form.txt" '|disabled'
  check "old index: exit 1" is "$(cat "$out/old-index.exit")" 1
  check "old index: names the obsolete index" only_prefix "$out/old-index/obsolete-present.txt" "$old_prefix"
  check "old index: no shipped object missing" lines "$out/old-index/missing-or-different.txt" 0
  check "old index: not counted as an operator index" lines "$out/old-index/operator-indexes.txt" 0
  check "operator index: exit 0" is "$(cat "$out/operator-index.exit")" 0
  check "operator index: counted and left out" only_prefix "$out/operator-index/operator-indexes.txt" "$operator_prefix"
  check "operator index: nothing listed" lines "$out/operator-index/missing-or-different.txt" 0

  echo " inventory and catalog file negative cases"
  ref="${collected[reference]}"
  match="${collected[match]}"
  printf '{"sourceOnly": [' > "$work/invalid.json"
  echo '{}' > "$work/no-lists.json"
  jq '.targetOnly[0] |= del(.name)' "$inventory" > "$work/missing-name.json"
  : > "$work/empty.raw"
  negative_case() { # description expected-message reference primary inventory
    local result
    result=$(compare "$3" "$4" "$5" "$work/neg-case")
    echo "$1: comparison exit $result: $(head -n 1 "$work/neg-case.stderr")" >> "$negative"
    check "$1: the comparison does not run" is "$result" 2
    check "$1: the message names the cause" says "$work/neg-case.stderr" "$2"
  }
  negative_case "missing inventory" "not found" "$ref" "$match" "$indexes/$schema_set.missing.json"
  negative_case "inventory that is not JSON" "is not a valid index inventory" "$ref" "$match" "$work/invalid.json"
  negative_case "inventory without index lists" "is not a valid index inventory" "$ref" "$match" "$work/no-lists.json"
  negative_case "inventory entry without a name" "is not a valid index inventory" "$ref" "$match" "$work/missing-name.json"
  negative_case "inventory for the other engine" "are not in the reference" "$ref" "$match" "$indexes/$schema_set.$other_dialect.json"
  negative_case "inventory for another schema set" "are not in the reference" "$ref" "$match" "$indexes/ds-6.1-sample-homograph.$dialect.json"
  negative_case "empty primary catalog" "is missing or empty" "$ref" "$work/empty.raw" "$inventory"
  negative_case "empty reference catalog" "is missing or empty" "$work/empty.raw" "$match" "$inventory"
  negative_case "reference with an obsolete index" "the reference has 1 obsolete indexes" \
    "${collected[old-index]}" "$match" "$inventory"
  negative_case "reference with a disabled trigger" "triggers that are not enabled" \
    "${collected[disabled]}" "$match" "$inventory"
  if [ "$dialect" = mssql ]; then
    # Matching files whose trigger rows cannot be read: on both sides, and on one side only.
    sed -E '/^trigger\|/ s/ sha256=[0-9A-F]{64}\|/ definition unreadable|/' "$ref" > "$work/ref-unreadable.raw"
    sed -E '/^trigger\|/ s/ sha256=[0-9A-F]{64}\|/ definition unreadable|/' "$match" > "$work/match-unreadable.raw"
    sed -E '0,/^trigger\|/ s/ sha256=[0-9A-F]{64}\|/ definition unreadable|/' "$match" > "$work/match-one-unreadable.raw"
    negative_case "matching catalogs with every trigger unreadable" "could not read" \
      "$work/ref-unreadable.raw" "$work/match-unreadable.raw" "$inventory"
    negative_case "one unreadable trigger in the primary catalog" "has 1 trigger definitions the login could not read" \
      "$ref" "$work/match-one-unreadable.raw" "$inventory"
    negative_case "one unreadable trigger in the reference catalog" "has 1 trigger definitions the login could not read" \
      "$work/match-one-unreadable.raw" "$match" "$inventory"
  fi

  # Keep the outputs small: the full catalogs are summarized by line counts and digests.
  {
    echo "dialect $dialect, run $run_id"
    for name in reference "${cases[@]}"; do
      printf '%s catalog lines=%s sha256=%s\n' "$name" \
        "$(tr -d '\r' < "${collected[$name]}" | LC_ALL=C sort | wc -l | tr -d ' ')" \
        "$(tr -d '\r' < "${collected[$name]}" | LC_ALL=C sort | sha256sum | cut -d' ' -f1)"
    done
    for kind in index trigger function; do
      printf 'reference %s lines=%s\n' "$kind" "$(grep -c "^$kind|" "${collected[reference]}" || true)"
    done
  } > "$out/catalogs.txt"
  for name in "${cases[@]}"; do
    mv "$out/$name.stdout" "$out/$name/result.txt"
    mv "$out/$name.exit" "$out/$name/exit-status.txt"
    rm -f "$out/$name.stderr" "$out/$name"/*.keys "$out/$name"/inventory.* \
      "$out/$name/reference.txt" "$out/$name/primary.txt"
  done
  # Record paths relative to the work directory and the repository, not the local machine.
  find "$out" -type f -exec sed -i -e "s|$work|<work>|g" -e "s|$repo|<repo>|g" {} +
  unset collected
done

[ "${#created[@]}" -eq 0 ] || die "databases left behind: ${created[*]}"
echo "failures: $failures"
[ "$failures" -eq 0 ] || exit 1
# Publish only a complete, passing run.
for dialect in "${dialects[@]}"; do
  rm -rf "${results:?}/$dialect"
  mkdir -p "$results"
  cp -r "$stage/$dialect" "$results/$dialect"
done
echo "results published to $results"
