#!/usr/bin/env bash
# Runs the catalog checks from docs/UPGRADE-8.1.1.md on disposable databases.
#
# For each engine it provisions six databases, one at a time, from the given SchemaTools build: a
# reference, a matching database, and four databases that each receive one change. Each database
# is dropped once its query output is saved. It extracts both queries from
# the runbook text, runs them with the runbook's psql or sqlcmd options inside the database
# containers, runs the runbook's comparison commands, and checks the expected result per case.
# The script writes only to the disposable databases it creates.
#
# Usage: run-catalog-checks.sh <work-dir>
# Environment:
#   SCHEMA_TOOLS_DLL   api-schema-tools.dll built from the commit under test
#   APISCHEMA_ROOT     NuGet package root holding the ApiSchema packages at APISCHEMA_VERSION
#   APISCHEMA_VERSION  for example 1.0.335
#   PG_CONTAINER, PG_PORT, PG_PASSWORD               disposable PostgreSQL container
#   MSSQL_CONTAINER, MSSQL_PORT, MSSQL_SA_PASSWORD   disposable SQL Server container
set -euo pipefail

: "${SCHEMA_TOOLS_DLL:?}" "${APISCHEMA_ROOT:?}" "${APISCHEMA_VERSION:?}"
: "${PG_CONTAINER:?}" "${PG_PORT:?}" "${PG_PASSWORD:?}"
: "${MSSQL_CONTAINER:?}" "${MSSQL_PORT:?}" "${MSSQL_SA_PASSWORD:?}"

# Container paths such as /tmp must reach docker unchanged under Git Bash, so path conversion is
# off and host paths are passed in C:/ form instead. Elsewhere hostpath changes nothing.
export MSYS_NO_PATHCONV=1
hostpath() { if command -v cygpath > /dev/null; then cygpath -m "$1"; else printf '%s\n' "$1"; fi; }
SCHEMA_TOOLS_DLL=$(hostpath "$SCHEMA_TOOLS_DLL")
APISCHEMA_ROOT=$(hostpath "$APISCHEMA_ROOT")
here=$(hostpath "$(cd "$(dirname "$0")" && pwd)")
repo=$(git -C "$here" rev-parse --show-toplevel)
runbook="$repo/docs/UPGRADE-8.1.1.md"
indexes="$repo/src/config/clis/EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Dms/Indexes"
work=$(hostpath "$(mkdir -p "${1:?work dir}" && cd "$1" && pwd)")
results="$here/results"
schema_set=ds-5.2-tpdm-sample-homograph
payload=contentFiles/any/any/ApiSchema/ApiSchema.json
schemas=(
  "$APISCHEMA_ROOT/edfi.datastandard52.apischema/$APISCHEMA_VERSION/$payload"
  "$APISCHEMA_ROOT/edfi.datastandard52.tpdm.apischema/$APISCHEMA_VERSION/$payload"
  "$APISCHEMA_ROOT/edfi.datastandard52.sample.apischema/$APISCHEMA_VERSION/$payload"
  "$APISCHEMA_ROOT/edfi.datastandard52.homograph.apischema/$APISCHEMA_VERSION/$payload"
)
cases=(match stale disabled old-index operator-index)
failures=0

# The fenced sql block after "Save this query as `<name>`" in the runbook.
extract_query() {
  awk -v marker="Save this query as \`$1\`" '
    index($0, marker) { found = 1; next }
    found && /^```sql$/ { inside = 1; next }
    inside && /^```$/ { exit }
    inside { print }' "$runbook"
}

provision() { # dialect database
  local connection inputs=()
  for schema in "${schemas[@]}"; do inputs+=(-s "$schema"); done
  if [ "$1" = pgsql ]; then
    connection="Host=127.0.0.1;Port=$PG_PORT;Username=postgres;Password=$PG_PASSWORD;Database=$2"
  else
    connection="Server=127.0.0.1,$MSSQL_PORT;User Id=sa;Password=$MSSQL_SA_PASSWORD;TrustServerCertificate=true;Database=$2"
  fi
  if ! dotnet "$SCHEMA_TOOLS_DLL" ddl provision "${inputs[@]}" -d "$1" -c "$connection" --create-database \
    > "$work/provision-$2.log" 2>&1; then
    tail -20 "$work/provision-$2.log"
    return 1
  fi
  echo "  provisioned $2: $(grep -h '^Effective schema hash' "$work/provision-$2.log")"
}

psql_c() { docker exec "$PG_CONTAINER" psql -U postgres -d "$1" -X -q -v ON_ERROR_STOP=1 -c "$2" > /dev/null; }
sqlcmd_q() {
  docker exec "$MSSQL_CONTAINER" /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" \
    -C -b -d "$1" -Q "$2" > /dev/null
}

run_query() { # dialect database -> $work/<database>.raw, with the runbook's client options
  if [ "$1" = pgsql ]; then
    docker exec "$PG_CONTAINER" psql -U postgres -d "$2" -X -A -t -q -v ON_ERROR_STOP=1 \
      -f /tmp/catalog-checks.pgsql.sql -o "/tmp/$2.raw"
    docker cp "$PG_CONTAINER:/tmp/$2.raw" "$work/$2.raw" > /dev/null
  else
    docker exec "$MSSQL_CONTAINER" /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" \
      -C -b -d "$2" -y 0 -i /tmp/catalog-checks.mssql.sql -o "/tmp/$2.raw"
    docker cp "$MSSQL_CONTAINER:/tmp/$2.raw" "$work/$2.raw" > /dev/null
  fi
}

# The runbook's "Compare the results" commands, writing each command's output to a file.
compare() { # dialect reference.raw upgraded.raw output-dir
  mkdir -p "$4"
  cp "$2" "$4/reference.raw"
  cp "$3" "$4/upgraded.raw"
  (
    cd "$4"
    export LC_ALL=C DIALECT="$1" SCHEMA_SET="$schema_set"
    tr -d '\r' < reference.raw | sort > reference.txt
    tr -d '\r' < upgraded.raw | sort > upgraded.txt
    jq -r '.sourceOnly[] | "index|\(.schema).\(.table)|\(.name)|"' \
      "$indexes/$SCHEMA_SET.$DIALECT.json" | tr -d '\r' > obsolete.txt
    comm -23 reference.txt upgraded.txt > first.txt
    comm -13 reference.txt upgraded.txt > second.txt
    grep -F -f obsolete.txt upgraded.txt > third.txt || true
    rm reference.raw upgraded.raw
  )
}

check() { # description command...
  if "${@:2}"; then echo "  pass: $1"; else echo "  FAIL: $1"; failures=$((failures + 1)); fi
}
lines() { [ "$(wc -l < "$1" | tr -d ' ')" = "$2" ]; }
only_prefix() { lines "$1" 1 && [ "$(cut -c1-${#2} "$1")" = "$2" ]; }
ends_with() { lines "$1" 1 && grep -q -- "$2\$" "$1"; }

for dialect in pgsql mssql; do
  echo "== $dialect"
  query="$work/catalog-checks.$dialect.sql"
  extract_query "catalog-checks.$dialect.sql" > "$query"
  [ -s "$query" ] || { echo "No $dialect query found in the runbook"; exit 1; }
  container=$([ "$dialect" = pgsql ] && echo "$PG_CONTAINER" || echo "$MSSQL_CONTAINER")
  docker cp "$query" "$container:/tmp/catalog-checks.$dialect.sql" > /dev/null

  # The obsolete index and the trigger names each case uses.
  old_name=$(jq -r '.sourceOnly[0].name' "$indexes/$schema_set.$dialect.json" | tr -d '\r')
  old_keys=$(jq -r '.sourceOnly[0] | [.firstKey, .secondKey] | join(" ")' "$indexes/$schema_set.$dialect.json" | tr -d '\r')
  read -r first_key second_key <<< "$old_keys"
  old_table=CommunityOrganizationAddressPeriod
  [ "$(jq -r '.sourceOnly[0].table' "$indexes/$schema_set.$dialect.json" | tr -d '\r')" = "$old_table" ]
  docker cp "$here/fixtures/stale-8.1.0.$dialect.sql" "$container:/tmp/stale.sql" > /dev/null
  if [ "$dialect" = pgsql ]; then
    stale_prefix='function|edfi|TF_TR_StudentEducationOrganizationAssociationAddress_Stamp_ins()|'
  else
    stale_prefix='trigger|edfi.StudentEducationOrganizationAssociationAddress|TR_StudentEducationOrganizationAssociationAddress_Stamp|'
  fi
  disabled_prefix='trigger|edfi.StudentSchoolAssociation|TR_StudentSchoolAssociation_Stamp|'
  old_prefix="index|edfi.$old_table|$old_name|"
  operator_prefix='index|edfi.Student|IX_Operator_Student_LastSurname|'

  # One database at a time: provision, apply the case's change, run the query, drop it.
  prefix="cat_$(date +%H%M%S)"
  for name in reference "${cases[@]}"; do
    db="${prefix}_${name//-/_}"
    provision "$dialect" "$db"
    if [ "$dialect" = pgsql ]; then
      case "$name" in
        stale) docker exec "$PG_CONTAINER" psql -U postgres -d "$db" -X -q -v ON_ERROR_STOP=1 -f /tmp/stale.sql > /dev/null ;;
        disabled) psql_c "$db" 'ALTER TABLE edfi."StudentSchoolAssociation" DISABLE TRIGGER "TR_StudentSchoolAssociation_Stamp"' ;;
        old-index) psql_c "$db" "CREATE INDEX \"$old_name\" ON edfi.\"$old_table\" (\"$first_key\", \"$second_key\")" ;;
        operator-index) psql_c "$db" 'CREATE INDEX "IX_Operator_Student_LastSurname" ON edfi."Student" ("LastSurname")' ;;
      esac
      run_query "$dialect" "$db"
      psql_c postgres "DROP DATABASE \"$db\""
    else
      case "$name" in
        stale) docker exec "$MSSQL_CONTAINER" /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" \
                 -C -b -d "$db" -i /tmp/stale.sql > /dev/null ;;
        disabled) sqlcmd_q "$db" 'DISABLE TRIGGER [edfi].[TR_StudentSchoolAssociation_Stamp] ON [edfi].[StudentSchoolAssociation]' ;;
        old-index) sqlcmd_q "$db" "CREATE INDEX [$old_name] ON [edfi].[$old_table] ([$first_key], [$second_key])" ;;
        operator-index) sqlcmd_q "$db" 'CREATE INDEX [IX_Operator_Student_LastSurname] ON [edfi].[Student] ([LastSurname])' ;;
      esac
      run_query "$dialect" "$db"
      sqlcmd_q master "DROP DATABASE [$db]"
    fi
  done

  out="$results/$dialect"
  rm -rf "$out"
  for name in reference "${cases[@]}"; do
    compare "$dialect" "$work/${prefix}_reference.raw" "$work/${prefix}_${name//-/_}.raw" "$out/$name"
  done

  echo " reference baseline"
  r="$out/reference"
  check "index lines all end in usable" \
    test "$(grep -c '^index|' "$r/reference.txt")" = "$(grep -c '^index|.*|usable$' "$r/reference.txt")"
  check "trigger lines all end in enabled" \
    test "$(grep -c '^trigger|' "$r/reference.txt")" = "$(grep -c '^trigger|.*|enabled$' "$r/reference.txt")"
  check "no obsolete index" lines "$r/third.txt" 0
  check "the reference contains the disabled-case trigger" grep -q -F "$disabled_prefix" "$r/reference.txt"
  check "the reference contains the stale-case object" grep -q -F "$stale_prefix" "$r/reference.txt"

  echo " match"
  check "identical catalog output" cmp -s "$out/match/reference.txt" "$out/match/upgraded.txt"
  check "first, second and third print nothing" \
    test ! -s "$out/match/first.txt" -a ! -s "$out/match/second.txt" -a ! -s "$out/match/third.txt"

  echo " stale (8.1.0 stamp body)"
  check "first names the stale object" only_prefix "$out/stale/first.txt" "$stale_prefix"
  check "second names the same object" only_prefix "$out/stale/second.txt" "$stale_prefix"
  check "third prints nothing" lines "$out/stale/third.txt" 0

  echo " disabled trigger"
  check "first names the trigger as enabled" ends_with "$out/disabled/first.txt" "^$disabled_prefix.*|enabled"
  check "first names the expected trigger" only_prefix "$out/disabled/first.txt" "$disabled_prefix"
  check "second names it as disabled" ends_with "$out/disabled/second.txt" '|disabled'
  check "third prints nothing" lines "$out/disabled/third.txt" 0

  echo " old parent-first index left in place"
  check "first prints nothing" lines "$out/old-index/first.txt" 0
  check "third names the obsolete index" only_prefix "$out/old-index/third.txt" "$old_prefix"
  check "second shows the same extra index" only_prefix "$out/old-index/second.txt" "$old_prefix"

  echo " unrelated operator index"
  check "first prints nothing" lines "$out/operator-index/first.txt" 0
  check "third prints nothing" lines "$out/operator-index/third.txt" 0
  check "second shows only the operator index" only_prefix "$out/operator-index/second.txt" "$operator_prefix"

  # Keep the outputs small: the full catalogs are summarized by line counts and digests.
  {
    echo "dialect $dialect, databases ${prefix}_*"
    for name in reference "${cases[@]}"; do
      printf '%s upgraded.txt lines=%s sha256=%s\n' "$name" "$(wc -l < "$out/$name/upgraded.txt" | tr -d ' ')" \
        "$(sha256sum "$out/$name/upgraded.txt" | cut -d' ' -f1)"
    done
    for kind in index trigger function; do
      printf 'reference %s lines=%s\n' "$kind" "$(grep -c "^$kind|" "$out/reference/reference.txt" || true)"
    done
  } > "$out/catalogs.txt"
  for name in reference "${cases[@]}"; do rm "$out/$name/reference.txt" "$out/$name/upgraded.txt" "$out/$name/obsolete.txt"; done
done

echo "failures: $failures"
[ "$failures" -eq 0 ]
