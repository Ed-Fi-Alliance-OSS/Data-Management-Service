# DMS-1727: Run the PostgreSQL reference lookup on a cached index-probe plan

## Summary

Every write that carries references resolves them in one prepared statement that reads typed arrays through
`unnest(...)`. PostgreSQL costs an array of unknown length at 10 elements, so its cached plan looks dearer
than a plan for the one to five keys a request really carries, and it plans the statement again on every
execution. Make the statement run on a cached plan, and pin that plan to an index probe per key, so that it
does not depend on how large the referenced tables were when it was built.

- **Engine:** PostgreSQL only. SQL Server must not change.
- **Kind of change:** runtime SQL around the reference-lookup statement. No DDL, no reprovisioning, no
  `RelationalMappingVersion` bump.
- **Evidence:** [DMS-1575 findings, defect E](stamp-trigger-findings.md#defect-e-reference-lookup-planned-on-every-request-on-postgresql).
  Planning costs 0.2-0.3 ms per request against 0.05 ms of execution. With a prototype, loading a million
  rows of each of five root-only resources ran 11-24% faster. Two of them, repeated on PostgreSQL for Linux,
  ran 13% and 21% faster.

## Scope

**In scope**

- `PostgresqlNaturalKeyLookupCommandBuilder`, both forms: the standalone command, and the statement embedded
  in the composite write command.
- PostgreSQL runs the lookup on a cached plan and does not plan it again per execution.
- The cached plan reads every target through an index probe per key, whatever the size of the target table
  when the plan was built.
- The planner settings that achieve this are in force for the lookup only.
- The lookup a GET query sends to resolve a descriptor filter (`RelationalQueryRequestPreprocessor`). It is
  the same statement.
- Unit tests that pin the PostgreSQL lookup text.
- The design-document edits below.

**Out of scope**

- SQL Server, where `OPTION (FORCE ORDER)` already pins the plan.
- Any other PostgreSQL statement, and `plan_cache_mode` for the whole connection.
- The lookup's own SQL: groups, ordinals and result columns stay as they are.

## Design documents to update

| Document | Section | Edit |
| --- | --- | --- |
| `natural-key-resolution.md` | The natural-key reference resolver | Add how PostgreSQL runs the statement (cached plan, pinned to index probes, settings scoped to the statement) and the two reasons: an array is costed at 10 elements, and a plan cached while a target table is small scans it |
| `natural-key-resolution.md` | Performance validation | Add that the matrix of 64 to 4,096 references did not cover one to five references per target, where PostgreSQL planned on every execution |

## Acceptance criteria

1. Repeated executions of the lookup on one connection reuse one cached plan. PostgreSQL builds no custom
   plan for it (`pg_prepared_statements.custom_plans` stays 0), with one key per group and with several
   hundred.
2. The cached plan reads each target table through an index probe per key, with no sequential scan, hash
   join or merge join. This holds for a plan built while the target table held a few rows and used after the
   table has grown.
3. The lookup returns the same rows as before for every group shape: concrete target, abstract target,
   descriptor target, descriptor inside a target's identity, and key-unified columns.
4. A statement that follows the lookup in the same command or transaction runs with the planner settings
   that were in force before the lookup, and so does the next transaction on the same pooled connection.
   That includes values the session set with `SET` and values the enclosing transaction set with
   `SET LOCAL`.
5. No path raises a PostgreSQL warning, including a lookup sent outside a transaction.
6. Every command returns the same result sets as before, and a POST create stays at two commands.
7. SQL Server command text is byte-identical to before.

## Test requirements

- **Unit** (`Backend.Tests.Unit`): the text of both forms, including where the settings are set and
  restored, and the same text for one and for five hundred entries. Twelve tests pin today's text and fail
  under the prototype: ten in `Given_Postgresql_Natural_Key_Lookup_Command_Builder` and two in
  `Given_A_Natural_Key_Lookup_Embedded_In_A_Composite_Command` (`It_embeds_a_single_unterminated_statement`
  and `It_places_the_lookup_statement_in_the_sealed_command_exactly_once`).
- **Integration** (`Backend.Postgresql.Tests.Integration`): one test each for criteria 1, 2, 4 and 5, read
  from `pg_prepared_statements`, `EXPLAIN`, `SHOW` and the notices the connection receives.
  - **Criteria 1 and 2** (plan reuse, index probes). For criterion 2, prepare and run the lookup against a
    target table of a few analyzed rows, load rows, and explain the prepared statement again. Both tests
    fail when the change is reverted.
  - **Criteria 4 and 5** (settings, warnings) guard the wrapper. Today's lookup changes no setting and
    raises no warning, so these two pass when the change is reverted; they must fail for a wrapper that
    leaves a setting changed or raises a warning. For criterion 4, run the lookup with non-default values
    of the four settings in force, set once with `SET` in the session and once with `SET LOCAL` in the
    transaction, and read them back after the lookup in the same transaction and after it ends. That test
    fails against the prototype. For criterion 5, send both forms, the standalone one outside a
    transaction as well, and assert that no notice arrived.
- **API integration** (`Tests.Integration`, both engines): full suites pass.

## Implementation guidance (non-binding)

The spike's prototype is attached to this ticket (one file, about 50 lines). It wraps both forms in
`SET LOCAL plan_cache_mode = force_generic_plan` and `SET LOCAL enable_seqscan`, `enable_hashjoin` and
`enable_mergejoin = off`, and sets all four back with `TO DEFAULT` after the statement. `SET LOCAL` returns
no result set. The prototype carries an environment switch that the product does not need.

- **The prototype's reset is a defect.** `SET LOCAL ... TO DEFAULT` gives a setting its session default, not
  the value it had before the lookup. When the session has changed one of the four settings with `SET`, or
  the transaction with `SET LOCAL`, every statement after the lookup runs with the default until the
  transaction ends. Checked in psql on PostgreSQL 18: with `plan_cache_mode = force_custom_plan` set by the
  session or by the transaction, it read `auto` after the lookup for the rest of the transaction. A value
  given as a connection option is kept. Criterion 4 requires the earlier values. Two ways restored them in
  psql;
  neither was tried through the API or timed: a savepoint before the settings and `ROLLBACK TO SAVEPOINT`
  after the lookup, or saving the four values in transaction-local custom settings and writing them back
  with `set_config`.
- All three `enable_` settings are needed. Forcing the cached plan alone leaves a plan built on a small table
  as a hash join over a sequential scan, which then cost 27 ms per lookup at 500,000 rows until the next
  `ANALYZE`. `enable_seqscan = off` alone gives a full index scan.
- The embedded form is one unterminated statement by contract, and the prototype breaks that by emitting
  the settings inside it. Let the composite command emit the settings around the statement instead.
- Outside a transaction block `SET LOCAL` still applies to the rest of a multi-statement command, but
  PostgreSQL raises a warning (checked in psql, not through the API). The spike did not check whether the
  lookup of a GET query runs inside a transaction.
- The prototype passed the PostgreSQL API integration suite in two of three full runs. One run had one
  failure, a paged descriptor read that answered 500. It did not recur and is not explained.
- Not measured: one document with several hundred references to one small table, where a hash join could
  beat the pinned plan, and requests with relationship-based authorization.

## Release and deployment

- No schema change and no reprovisioning. The change takes effect when the service is deployed.
- The four settings can be set by any role, so no server configuration is needed.
- Add an entry to the changelog of the release this ships in.
