# DMS-1721: Declare SQL Server write-path parameters from the column, not the value

## Summary

On SQL Server the write path sets only `Value` on each parameter, so `SqlClient` declares a string as
`nvarchar(<length of the value>)`. The parameter list is part of the plan-cache key, so every new combination
of string lengths compiles the whole write batch again, at about 30 ms of CPU. Declare each write-path
parameter from the column or contract it is bound to instead.

- **Engine:** SQL Server only. PostgreSQL must not change.
- **Kind of change:** runtime parameter binding. No DDL, no reprovisioning.
- **Extends** [DMS-1563](https://edfi.atlassian.net/browse/DMS-1563), which fixed the same defect for filtered
  reads.
- **Evidence:** [DMS-1575 findings, defect A](stamp-trigger-findings.md#defect-a-write-parameter-declarations-on-sql-server).
  A write load with varied string lengths ran at 146 requests/s, and at about 1,350 with a prototype fix.
  Test payloads with uniform lengths hide the defect.

## Scope

**In scope**

- Every SQL Server command issued while handling POST, PUT and DELETE: row inserts, updates and deletes, the
  natural-key target lookup, reference and descriptor resolution, and the relationship-authorization check.
- String parameters: `nvarchar(n)` from the column's length when `n` is 4,000 or less, otherwise
  `nvarchar(max)`.
- Nulls: declared with the column's type, exactly as a value would be.
- A value longer than its declared length is refused, never bound. `SqlParameter` truncates silently.

**Out of scope**

- The number of distinct batch texts. A write with a different number of collection rows is a different batch
  and keeps its own plan.
- Read paths (DMS-1563), PostgreSQL, DDL, and the plan choice of the natural-key lookup.

## Acceptance criteria

1. For every write-path command on SQL Server, each parameter's declared type and size depend only on the
   column or contract it is bound to. They are the same for a short value, a long value and a null.
2. String parameters declare the column's length up to 4,000 and `max` above it. This is the rule
   `PlannedQueryParameterBinder` already applies to filters, and it is implemented once.
3. A string longer than its declared length fails before execution with an error naming the parameter. It is
   never truncated.
4. Repeating one write with string values of different lengths, and with optional scalar values present and
   absent, adds no cached plan and no compilation after the first execution of that batch text.
5. PostgreSQL command text, parameter types and binding are unchanged.
6. No command that already has a parameter configurator changes its declaration.

## Test requirements

- **Unit** (`Backend.Tests.Unit`): the declared `SqlDbType` and `Size` for a bounded string, a string column
  above 4,000, a null string, and a null of each non-string type the write plan carries; the refusal of an
  over-long value.
- **Integration** (`Backend.Mssql.Tests.Integration`): run the same create and the same update several times
  with different string lengths and with optional values toggled, then assert from `sys.dm_exec_query_stats`
  and `sys.dm_exec_cached_plans` that each batch text has one plan and that its `plan_generation_num` did not
  move. The test fails when the change is reverted.
- **API integration** (`Tests.Integration`, both engines): full suites pass.

## Implementation guidance (non-binding)

- The two binding sites are `SessionRelationalCommandFactory.AddParameters`
  (`Backend/RelationalCommandAccess.cs`) and `MssqlRelationalCommandExecutor.AddParameters`.
  `RelationalWriteRowStatements` builds row parameters with no configurator.
- Follow DMS-1563: carry each column's type and length from the write plan to the binding, as
  `QuerySqlStringContract` does for filters, and reuse `MaxBoundedMssqlNVarCharLength`.
- The spike's prototype set `Size = 4000`, or `-1` for longer values, on string parameters at both sites. It
  proved the effect but did not type nulls.
- `SqlParameter.Size` reads back the inferred length, not 0, when it was never set.
