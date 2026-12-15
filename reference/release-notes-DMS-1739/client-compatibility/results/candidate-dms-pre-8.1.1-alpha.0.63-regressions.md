# Existing regressions at `194ab081c` (provisional)

**Provisional.** Commit `194ab081c907ecc234801f09fe0ac8b4acd9dc60` is the source of the `alpha.0.63`
pre-release images, not the 8.1.1 release candidate. Step 1.7 is final only for the candidate commit. At
that point, CI results that match are reused, and only the required regressions that CI does not cover
well enough are run locally.

This record keeps CI results that would otherwise be lost: the result files it relies on expire on
2027-01-14. It is read-only evidence. Nothing was rerun, and the full logs and TRX files stay outside the
repository.

## Runs and jobs

| Run | Event | Result |
| --- | --- | --- |
| [49423217321](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/actions/runs/49423217321) "On DMS Pull Request" | `merge_group`, head SHA `194ab081c` (PR #1523) | success |
| [49495364274](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/actions/runs/49495364274) "Nightly Keycloak DMS E2E" | `schedule` on `main` at `194ab081c` | success |

"On DMS Merge to Main" ([49439330184](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/actions/runs/49439330184))
ran only "Create Pre-Releases" and no tests.

| Job | Engine | Evidence kept here | Source of that evidence |
| --- | --- | --- | --- |
| [Run Unit Tests](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/actions/runs/49423217321/job/152134514765) | none | fixture counts | test-reporter table in the job log; no TRX uploaded |
| [Run DMS API PostgreSQL Integration Tests](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/actions/runs/49423217321/job/152136160755) | PostgreSQL | named test outcomes | console logger lines in the job log; the TRX was not uploaded |
| [Run DMS API MSSQL Integration Tests](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/actions/runs/49423217321/job/152136160649) | SQL Server `2025-latest`, pulled at `sha256:8b39805405ae65bd6342cc9e848ee8fe33f7af819b85899654610c368ebfb901` | named test outcomes | TRX in artifact `test-timings-mssql-api` |
| [Run PostgreSQL DMS E2E (self-contained, Shard 3)](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/actions/runs/49423217321/job/152134514800) and [Shard 4](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/actions/runs/49423217321/job/152134514785) | PostgreSQL | named scenario outcomes | TRX in artifacts `test-timings-e2e-self-contained-shard-3` and `-4` |
| SQL Server E2E: [self-contained, representative](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/actions/runs/49423217321/job/152134514689), [keycloak, representative](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/actions/runs/49423217321/job/152134514715), [DS 6.1](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/actions/runs/49423217321/job/152134514632) | SQL Server | that the named scenarios were not run | TRX in the `test-timings-e2e-mssql-*` artifacts |
| Nightly [Shard 3](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/actions/runs/49495364274/job/152371906373) and [Shard 4](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/actions/runs/49495364274/job/152371906404) | PostgreSQL, Keycloak | named scenario outcomes | TRX in artifacts `nightly-keycloak-e2e-shard-3-test-results` and `-4` |

## Evidence level

- **Case-level:** a CI result names the individual test or scenario. This applies only to the API
  integration tests and the E2E scenarios below.
- **Inferred from fixture totals:** no CI result names the case, but the fixture's passed count equals the
  number of tests and cases in its source, with none failed or skipped, so each case in it ran and passed.
  The inference supports coverage; it is not a per-case result. It applies to these unit fixtures:
  - `ValidateQueryMiddlewareIgnoredParameterTests+Given_Repeated_Query_Parameters`, 10 of 10. It holds
    `?limit=1&LIMIT=5`, the `Foo, bar` warning, the `beginDATE` message and the `MINCHANGEVERSION` repeat.
  - `ParseEducationOrganizationProjectionRequestMiddlewareTests`: `+Given_A_Repeated_Projection_Parameter`
    (4 of 4, one per parameter), `+Given_All_Four_Parameters_Repeated`, `+Given_A_Repeated_Unknown_Parameter`,
    `+Given_A_Repeat_And_An_Invalid_Value_Together` and `+Given_Every_Parameter_In_Another_Letter_Case`
    (1 of 1 each).
  - `Given_Projection_Requests_That_Fail_Before_Reading_Served_Over_Http` in
    `EducationOrganizationProjectionHttpTests.cs`, 6 of 6: three repeated-parameter cases, a single
    parameter in any letter case, an unknown parameter without a warning, and an unauthenticated request.
- **Fixture-level:** only a fixture's pass, fail and skip counts are known, and they are not compared with
  its source. This applies to every other unit fixture below. In each one, every test that ran passed and
  none was skipped; individual cases are not named. None of these classes carries `[Ignore]` or
  `[Explicit]`, and the job runs whole `*.Tests.Unit` assemblies with no category filter.

Unit assembly totals in that job: `Core.Tests.Unit` 11433 passed, 0 skipped. `Frontend.AspNetCore.Tests.Unit`
1707 passed, 0 skipped.

## Results

### Unit fixtures

| Group | Fixtures | Passed | Failed | Skipped |
| --- | --- | --- | --- | --- |
| Query parameters (DMS-1733) | 3 | 28 | 0 | 0 |
| Partition queries (DMS-1733) | 7 | 53 | 0 | 0 |
| Projection parameter parsing | 17 | 58 | 0 | 0 |
| Projection over HTTP | 1 | 6 | 0 | 0 |
| Projection route (separate route coverage) | 10 | 42 | 0 | 0 |
| Write-body normalizer (DMS-1732) | 1 | 8 | 0 | 0 |
| Duplicate property path scanner (DMS-1732) | 24 | 145 | 0 | 0 |
| Duplicate properties middleware (DMS-1732) | 34 | 72 | 0 | 0 |
| Schema name lookup (DMS-1732) | 1 | 4 | 0 | 0 |
| UTF-8 JSON body reader (DMS-1732) | 1 | 29 | 0 | 0 |
| Resource identifier in the body (DMS-1732) | 2 | 4 | 0 | 0 |

<details>
<summary>Every fixture row</summary>

**Query parameters (DMS-1733)**

| Fixture | Passed | Failed | Skipped |
| --- | --- | --- | --- |
| `Core.Tests.Unit.Middleware.ValidateQueryMiddlewareIgnoredParameterTests+Given_A_Change_Query_With_Resource_Filters` | 6 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ValidateQueryMiddlewareIgnoredParameterTests+Given_Get_Many_With_Unknown_Names` | 12 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ValidateQueryMiddlewareIgnoredParameterTests+Given_Repeated_Query_Parameters` | 10 | 0 | 0 |

**Partition queries (DMS-1733)**

| Fixture | Passed | Failed | Skipped |
| --- | --- | --- | --- |
| `Core.Tests.Unit.Middleware.ValidatePartitionQueryMiddlewareTests+Given_A_Faulty_Change_Version_Window` | 3 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ValidatePartitionQueryMiddlewareTests+Given_A_Filter_Value_Of_The_Wrong_Type` | 1 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ValidatePartitionQueryMiddlewareTests+Given_A_Malformed_Or_Out_Of_Range_Count` | 6 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ValidatePartitionQueryMiddlewareTests+Given_An_Accepted_Request` | 21 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ValidatePartitionQueryMiddlewareTests+Given_An_Unknown_Query_Field` | 6 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ValidatePartitionQueryMiddlewareTests+Given_Collection_Paging_Telemetry_For_A_Rejection` | 8 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ValidatePartitionQueryMiddlewareTests+Given_Reserved_Paging_Parameters` | 8 | 0 | 0 |

**Projection parameter parsing**

| Fixture | Passed | Failed | Skipped |
| --- | --- | --- | --- |
| `Core.Tests.Unit.Middleware.ParseEducationOrganizationProjectionRequestMiddlewareTests+Given_A_Contract_Version` | 5 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ParseEducationOrganizationProjectionRequestMiddlewareTests+Given_A_Cursor_And_The_Clock` | 5 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ParseEducationOrganizationProjectionRequestMiddlewareTests+Given_A_Cursor_Replayed_In_Another_Context` | 7 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ParseEducationOrganizationProjectionRequestMiddlewareTests+Given_A_First_Page_Request_With_Only_A_Data_Store_Id` | 4 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ParseEducationOrganizationProjectionRequestMiddlewareTests+Given_A_Limit` | 8 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ParseEducationOrganizationProjectionRequestMiddlewareTests+Given_A_Repeat_And_An_Invalid_Value_Together` | 1 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ParseEducationOrganizationProjectionRequestMiddlewareTests+Given_A_Repeated_Projection_Parameter` | 4 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ParseEducationOrganizationProjectionRequestMiddlewareTests+Given_A_Repeated_Unknown_Parameter` | 1 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ParseEducationOrganizationProjectionRequestMiddlewareTests+Given_A_Valid_Continuation_Cursor_Later_In_The_Walk` | 3 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ParseEducationOrganizationProjectionRequestMiddlewareTests+Given_All_Four_Parameters_Repeated` | 1 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ParseEducationOrganizationProjectionRequestMiddlewareTests+Given_An_Empty_Cursor` | 1 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ParseEducationOrganizationProjectionRequestMiddlewareTests+Given_An_Invalid_Data_Store_Id` | 10 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ParseEducationOrganizationProjectionRequestMiddlewareTests+Given_An_Invalid_Data_Store_Id_And_Limit_Together` | 1 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ParseEducationOrganizationProjectionRequestMiddlewareTests+Given_An_Undecodable_Cursor` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ParseEducationOrganizationProjectionRequestMiddlewareTests+Given_Every_Parameter_In_Another_Letter_Case` | 1 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ParseEducationOrganizationProjectionRequestMiddlewareTests+Given_Faults_In_More_Than_One_Group` | 3 | 0 | 0 |
| `Core.Tests.Unit.Middleware.ParseEducationOrganizationProjectionRequestMiddlewareTests+Given_Unknown_Parameters` | 1 | 0 | 0 |

**Projection over HTTP**

| Fixture | Passed | Failed | Skipped |
| --- | --- | --- | --- |
| `Frontend.AspNetCore.Tests.Unit.Given_Projection_Requests_That_Fail_Before_Reading_Served_Over_Http` | 6 | 0 | 0 |

**Projection route (separate route coverage)**

| Fixture | Passed | Failed | Skipped |
| --- | --- | --- | --- |
| `Frontend.AspNetCore.Tests.Unit.Modules.Given_A_Projection_Request_Through_The_Frontend` | 3 | 0 | 0 |
| `Frontend.AspNetCore.Tests.Unit.Modules.Given_A_Single_Tenant_Route_Qualifier_Named_Tenant` | 1 | 0 | 0 |
| `Frontend.AspNetCore.Tests.Unit.Modules.Given_Paths_Outside_The_Projection_Route_Forms` | 3 | 0 | 0 |
| `Frontend.AspNetCore.Tests.Unit.Modules.Given_The_Client_Aborts_A_Projection_Request` | 3 | 0 | 0 |
| `Frontend.AspNetCore.Tests.Unit.Modules.Given_The_Projection_Route_In_A_Route_Mode(multi-tenant with route qualifiers)` | 6 | 0 | 0 |
| `Frontend.AspNetCore.Tests.Unit.Modules.Given_The_Projection_Route_In_A_Route_Mode(multi-tenant)` | 6 | 0 | 0 |
| `Frontend.AspNetCore.Tests.Unit.Modules.Given_The_Projection_Route_In_A_Route_Mode(single-tenant with a route qualifier named tenant)` | 6 | 0 | 0 |
| `Frontend.AspNetCore.Tests.Unit.Modules.Given_The_Projection_Route_In_A_Route_Mode(single-tenant with route qualifiers)` | 6 | 0 | 0 |
| `Frontend.AspNetCore.Tests.Unit.Modules.Given_The_Projection_Route_In_A_Route_Mode(single-tenant)` | 6 | 0 | 0 |
| `Frontend.AspNetCore.Tests.Unit.Modules.Given_The_Projection_Route_Under_A_Path_Base` | 2 | 0 | 0 |

**Write-body normalizer (DMS-1732)**

| Fixture | Passed | Failed | Skipped |
| --- | --- | --- | --- |
| `Core.Tests.Unit.Utilities.Given_A_Write_Body_Normalizer` | 8 | 0 | 0 |

**Duplicate property path scanner (DMS-1732)**

| Fixture | Passed | Failed | Skipped |
| --- | --- | --- | --- |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning("[]",False,"")` | 6 | 0 | 0 |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning("[{\"LastSurname\":\"a\"},{\"BirthLoca...",True,"$[1].BirthLocation.City")` | 6 | 0 | 0 |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning("[{\"a\":1,\"b\":2},{\"before\":0,\"x\":1,\"x\":2}]",True,"$[1].x")` | 6 | 0 | 0 |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning("[{\"before\":1,\"x\":1,\"x\":2}]",True,"$[0].x")` | 6 | 0 | 0 |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning("[{\"child\":{},\"list\":[],\"x\":1,\"x\":2}]",True,"$[0].x")` | 6 | 0 | 0 |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning("[{\"x\":1,\"x\":2}]",True,"$[0].x")` | 6 | 0 | 0 |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning("[{\"x\":1},{\"x\":2}]",False,"")` | 6 | 0 | 0 |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning("[{},{\"before\":1,\"groups\":[{\"a\":...",True,"$[1].groups[1].x")` | 6 | 0 | 0 |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning("{\"X\":1,\"x\":2}",False,"")` | 6 | 0 | 0 |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning("{\"a.b\":1,\"a.b\":2}",True,"$.a.b")` | 6 | 0 | 0 |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning("{\"a\":[1,\"s\",true,false,null,{},[]...",True,"$.b[0].x")` | 6 | 0 | 0 |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning("{\"a\":{\"x\":1,\"x\":2},\"b\":1,\"b\":2}",True,"$.a.x")` | 6 | 0 | 0 |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning("{\"items\":[{\"a\":1,\"b\":2},{\"befo...",True,"$.items[1].x")` | 6 | 0 | 0 |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning("{\"items\":[{\"before\":1,\"x\":1,\"x\":2}]}",True,"$.items[0].x")` | 6 | 0 | 0 |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning("{\"items\":[{\"x\":1,\"x\":2}]}",True,"$.items[0].x")` | 6 | 0 | 0 |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning("{\"items\":[{},{\"before\":1,\"groups...",True,"$.items[1].groups[1].x")` | 6 | 0 | 0 |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning("{\"matrix\":[[],[{}, {\"x\":1,\"x\":2}]]}",True,"$.matrix[1][1].x")` | 6 | 0 | 0 |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning("{\"mixed\":[1,\"s\",true,false,null,{...",True,"$.mixed[7].x")` | 6 | 0 | 0 |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning("{\"studentUniqueId\":\"1\",\"addresse...",True,"$.addresses[1].city")` | 6 | 0 | 0 |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning("{\"studentUniqueId\":\"1\",\"addresse...",True,"$.electronicMails[0].x")` | 6 | 0 | 0 |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning("{\"x\":1,\"\\u0078\":1}",True,"$.x")` | 6 | 0 | 0 |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning("{\"x\":1,\"x\":1}",True,"$.x")` | 6 | 0 | 0 |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning("{}",False,"")` | 6 | 0 | 0 |
| `Core.Tests.Unit.Utilities.Given_Duplicate_Property_Path_Scanning_With_A_Name_Comparer` | 7 | 0 | 0 |

**Duplicate properties middleware (DMS-1732)**

| Fixture | Passed | Failed | Skipped |
| --- | --- | --- | --- |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_A_Duplicate_Path_Is_Logged("astral-boundary")` | 4 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_A_Duplicate_Path_Is_Logged("control-padded")` | 4 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_A_Duplicate_Path_Is_Logged("short-controls")` | 4 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_A_Duplicate_Property_After_Other_Properties_Inside_An_Array_Element("{\"items\":[{\"id\":1,\"x\":1,\"x\":2}]}","$.items[0].x")` | 1 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_A_Duplicate_Property_After_Other_Properties_Inside_An_Array_Element("{\"items\":[{\"id\":1},{\"id\":2,\"x\"...","$.items[1].x")` | 1 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_A_Duplicate_Property_After_Other_Properties_Inside_An_Array_Element("{\"items\":[{\"ref\":{\"a\":1},\"x\":1,\"x\":2}]}","$.items[0].x")` | 1 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_A_Duplicate_Property_With_And_Without_The_Problem_Json_Option` | 6 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_A_Raw_Body_With_Supplied_Metadata("not JSON","")` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_A_Raw_Body_With_Supplied_Metadata("not JSON","$.supplied")` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_A_Raw_Body_With_Supplied_Metadata("{\"other\":1,\"other\":2}","")` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_A_Raw_Body_With_Supplied_Metadata("{\"other\":1,\"other\":2}","$.supplied")` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_No_Duplicate_Path_Was_Recorded("")` | 1 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_No_Duplicate_Path_Was_Recorded("[{\"x\":1},{\"x\":2}]")` | 1 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_No_Duplicate_Path_Was_Recorded("{\"x\":1,\"x\":2}")` | 1 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_Pipeline_Context_With_A_Collection_As_Duplicated_Property_On_First_Level` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_Pipeline_Context_With_A_Recorded_Duplicate_Property` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_Pipeline_Context_With_Duplicate_Property_And_Same_Value_Inside_An_Array_Of_Properties` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_Pipeline_Context_With_Duplicate_Property_And_Same_Value_Inside_An_Array_Of_Properties_Using_Put` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_Pipeline_Context_With_Duplicate_Property_Inside_Of_A_Collection` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_Pipeline_Context_With_Duplicate_Property_On_First_Level` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_Pipeline_Context_With_Duplicate_Property_On_First_Level_Using_Put` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_Pipeline_Context_With_Same_Value_Inside_An_Array_Of_Properties` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_Raw_Duplicate_Property_Paths("[{\"LastSurname\":\"a\"},{\"BirthLoca...","$[1].BirthLocation.City")` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_Raw_Duplicate_Property_Paths("[{\"a\":1,\"b\":2},{\"before\":0,\"x\":1,\"x\":2}]","$[1].x")` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_Raw_Duplicate_Property_Paths("[{\"before\":1,\"x\":1,\"x\":2}]","$[0].x")` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_Raw_Duplicate_Property_Paths("[{\"x\":1,\"x\":2}]","$[0].x")` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_Raw_Duplicate_Property_Paths("[{},{\"before\":1,\"groups\":[{\"a\":...","$[1].groups[1].x")` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_Raw_Duplicate_Property_Paths("{\"items\":[{\"a\":1,\"b\":2},{\"befo...","$.items[1].x")` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_Raw_Duplicate_Property_Paths("{\"items\":[{\"before\":1,\"x\":1,\"x\":2}]}","$.items[0].x")` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_Raw_Duplicate_Property_Paths("{\"items\":[{\"x\":1,\"x\":2}]}","$.items[0].x")` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_Raw_Duplicate_Property_Paths("{\"items\":[{},{\"before\":1,\"groups...","$.items[1].groups[1].x")` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_Raw_Duplicate_Property_Paths("{\"studentUniqueId\":\"1\",\"addresse...","$.addresses[1].city")` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_Raw_Duplicate_Property_Paths("{\"studentUniqueId\":\"1\",\"addresse...","$.electronicMails[0].x")` | 2 | 0 | 0 |
| `Core.Tests.Unit.Middleware.DuplicatePropertiesMiddlewareTest+Given_The_Problem_Json_Option_And_No_Duplicate_Property` | 2 | 0 | 0 |

**Schema name lookup (DMS-1732)**

| Fixture | Passed | Failed | Skipped |
| --- | --- | --- | --- |
| `Core.Tests.Unit.ApiSchema.Given_A_Schema_Name_Lookup` | 4 | 0 | 0 |

**UTF-8 JSON body reader (DMS-1732)**

| Fixture | Passed | Failed | Skipped |
| --- | --- | --- | --- |
| `Core.Tests.Unit.Utilities.Given_A_Utf8_Json_Body_Reader` | 29 | 0 | 0 |

**Resource identifier in the body (DMS-1732)**

| Fixture | Passed | Failed | Skipped |
| --- | --- | --- | --- |
| `Core.Tests.Unit.Middleware.RejectResourceIdentifierMiddlewareTests+Given_A_Post_Request_Payload_With_ResourceId` | 3 | 0 | 0 |
| `Core.Tests.Unit.Middleware.RejectResourceIdentifierMiddlewareTests+Given_A_Post_Request_Payload_Without_ResourceId` | 1 | 0 | 0 |

</details>

### API integration

| Regression | Test | PostgreSQL | SQL Server |
| --- | --- | --- | --- |
| `PutBodyIdScenario`, resource | `Given_<Engine>_CrudRoundTrip::It_uses_the_url_id_for_student_puts` | Passed (console line) | Passed (TRX) |
| `PutBodyIdScenario`, descriptor | `Given_<Engine>_DescriptorRuntime::It_uses_the_url_id_for_descriptor_puts` | Passed (console line) | Passed (TRX) |
| Projection authorization matrix | `Given_<Engine>_EducationOrganizationProjection::It_answers_the_authorization_matrix` | Passed (console line) | Passed (TRX) |
| Projection parameter refusals | `Given_<Engine>_EducationOrganizationProjection::It_refuses_invalid_parameters_cursors_and_versions` | Passed (console line) | Passed (TRX) |

SQL Server lane TRX counters: 621 total, 620 executed, 620 passed, 0 failed. Not passed: `Given_Mssql_CaseVariantIdentity::It_cascades_only_the_genuinely_changed_column_of_a_mixed_put`.

### E2E

| Scenario | Shard tag | Merge queue, PostgreSQL, self-contained | Nightly, PostgreSQL, Keycloak | SQL Server lanes |
| --- | --- | --- | --- | --- |
| `LiveResourceChangeVersionFilter` 01 | `@e2e-ci-shard-3` | Passed, shard 3 | Passed, shard 3 | not run |
| `ResourceQueriesQueryString` 08 | `@e2e-ci-shard-4` | Passed, shard 4 | Passed, shard 4 | not run |
| `ResourceQueriesQueryString` 09 | `@e2e-ci-shard-4` | Passed, shard 4 | Passed, shard 4 | not run |
| `ResourceQueriesQueryString` 10 | `@e2e-ci-shard-4` | Passed, shard 4 | Passed, shard 4 | not run |
| `URLValidation` 13 | `@e2e-ci-shard-4` | Passed, shard 4 | Passed, shard 4 | not run |
| `URLValidation` 15 | `none` | Passed, shard 4 | Passed, shard 4 | not run |
| `URLValidation` 16 | `none` | Passed, shard 4 | Passed, shard 4 | not run |
| `URLValidation` 17 | `none` | Passed, shard 4 | Passed, shard 4 | not run |
| `AvailableChangeVersions` 05 | `@e2e-ci-shard-4` | Passed, shard 4 | Passed, shard 4 | not run |
| `DataStrictnessValidation` 16 | `@e2e-ci-shard-4` | Passed, shard 4 | Passed, shard 4 | not run |
| `DataStrictnessValidation` 17 | `@e2e-ci-shard-4` | Passed, shard 4 | Passed, shard 4 | not run |

| E2E result file | Total | Executed | Passed | Failed | Not executed |
| --- | --- | --- | --- | --- | --- |
| Merge queue `e2e-mssql-keycloak-representative` | 73 | 73 | 73 | 0 | none |
| Merge queue `e2e-mssql-self-contained-ds61` | 12 | 12 | 12 | 0 | none |
| Merge queue `e2e-mssql-self-contained-representative` | 73 | 73 | 73 | 0 | none |
| Merge queue `e2e-self-contained-ds61` | 12 | 12 | 12 | 0 | none |
| Merge queue `e2e-self-contained-partition-sizing` | 1 | 1 | 1 | 0 | none |
| Merge queue `e2e-self-contained-shard-1` | 270 | 268 | 268 | 0 | `ProfileCreatabilityValidationFeature::_04PUTWithProfileExcludingRequiredFieldSucceeds`, `ProfileCreatabilityValidationFeature::_06POSTWithCollectionRuleOnRequiredCollectionRejectsNon_MatchingSubmittedItems` |
| Merge queue `e2e-self-contained-shard-2` | 239 | 238 | 238 | 0 | `ProfileEmbeddedObjectFilteringFeature::_03WriteProfileExcludingNestedMemberDoesNotPersistExcludedNestedUpdate` |
| Merge queue `e2e-self-contained-shard-3` | 252 | 244 | 244 | 0 | `ProfilePUTMergeFunctionalityFeature::_01PUTWithCollectionNon_KeyPropertyExclusionPreservesExcludedPropertyFromExistingDocument`, `ProfileNestedIdentityPreservationFeature::_02PUTCalendarWithIncludeOnlyWriteProfilePreservesNestedIdentityReferencesDuringMerge`, `ProfileNestedIdentityPreservationFeature::_01POSTCalendarWithIncludeOnlyWriteProfilePreservesNestedSchoolYearTypeReferenceIdentity`, `ProfileWriteFilteringFeature::_05POSTWithCollectionItemFilterRejectsSubmittedNon_MatchingItems`, `ProfileWriteFilteringFeature::_01POSTWithIncludeOnlyWriteProfileSilentlyStripsExcludedFields`, `ProfileWriteFilteringFeature::_02POSTWithIncludeOnlyWriteProfilePreservesIdentityAndAllowedFields`, `ProfileWriteFilteringFeature::_06POSTWithCollectionItemFilterRejectsASubmittedNon_MatchingItem`, `ProfileWriteFilteringFeature::_03POSTWithExcludeOnlyWriteProfileSilentlyStripsExcludedFields` |
| Merge queue `e2e-self-contained-shard-4` | 263 | 262 | 262 | 0 | `SuperclassReferenceValidationOfCreationUpdateAndDeletionOfResourcesFeature::_06EnsureClientsCannotDeleteAnExistingEducationOrganizationThatIsReferencedByExistingItems` |
| Nightly `nightly-keycloak-e2e-shard-1` | 270 | 268 | 268 | 0 | `ProfileCreatabilityValidationFeature::_06POSTWithCollectionRuleOnRequiredCollectionRejectsNon_MatchingSubmittedItems`, `ProfileCreatabilityValidationFeature::_04PUTWithProfileExcludingRequiredFieldSucceeds` |
| Nightly `nightly-keycloak-e2e-shard-2` | 239 | 238 | 238 | 0 | `ProfileEmbeddedObjectFilteringFeature::_03WriteProfileExcludingNestedMemberDoesNotPersistExcludedNestedUpdate` |
| Nightly `nightly-keycloak-e2e-shard-3` | 252 | 244 | 244 | 0 | `ProfileWriteFilteringFeature::_03POSTWithExcludeOnlyWriteProfileSilentlyStripsExcludedFields`, `ProfileNestedIdentityPreservationFeature::_01POSTCalendarWithIncludeOnlyWriteProfilePreservesNestedSchoolYearTypeReferenceIdentity`, `ProfileWriteFilteringFeature::_06POSTWithCollectionItemFilterRejectsASubmittedNon_MatchingItem`, `ProfileWriteFilteringFeature::_05POSTWithCollectionItemFilterRejectsSubmittedNon_MatchingItems`, `ProfilePUTMergeFunctionalityFeature::_01PUTWithCollectionNon_KeyPropertyExclusionPreservesExcludedPropertyFromExistingDocument`, `ProfileWriteFilteringFeature::_02POSTWithIncludeOnlyWriteProfilePreservesIdentityAndAllowedFields`, `ProfileNestedIdentityPreservationFeature::_02PUTCalendarWithIncludeOnlyWriteProfilePreservesNestedIdentityReferencesDuringMerge`, `ProfileWriteFilteringFeature::_01POSTWithIncludeOnlyWriteProfileSilentlyStripsExcludedFields` |
| Nightly `nightly-keycloak-e2e-shard-4` | 263 | 262 | 262 | 0 | `SuperclassReferenceValidationOfCreationUpdateAndDeletionOfResourcesFeature::_06EnsureClientsCannotDeleteAnExistingEducationOrganizationThatIsReferencedByExistingItems` |

## Skips

- **SQL Server API integration:** one test was not run,
  `Given_Mssql_CaseVariantIdentity::It_cascades_only_the_genuinely_changed_column_of_a_mixed_put`. It is marked
  `[Ignore("DMS-1624: a Section key-change PUT with a StudentSectionAssociation referrer fails with FK_StudentSectionAssociation_Section_RefKey on SQL Server.")]`.
  It concerns identity values, not the named regressions. The PostgreSQL API lane skipped nothing
  (606 passed).
- **E2E:** the tests not executed in the PostgreSQL shards are the Profile scenarios and
  `SuperclassReferenceValidation…` 06 listed above, the same in both runs. None is a named scenario.

## Findings

1. **SQL Server E2E did not run the named scenarios.** The SQL Server E2E lanes are filtered to
   `@MssqlRepresentative`, `@MssqlOnly` and `@StandardVersion-6_1`, and none of the named scenarios carries
   those tags. For SQL Server, the evidence is the API integration lane above and the
   [provisional SQL Server replay](candidate-dms-pre-8.1.1-alpha.0.63-mssql.md). This ticket does not change
   the E2E filters.
2. **CI ran a different SQL Server image from the replay.** The CI integration lane pulled `2025-latest` at
   `sha256:8b398054…`, and its engine build is not logged. The step 1.6 replay ran
   `sha256:05644dad…`, SQL Server 2025 RTM-CU11 (17.0.5065.9).
3. **No unit result is case-level.** The fixtures listed above are inferred from fixture totals; the rest
   are fixture-level.
4. **Mapping to spec F11:**
   - "Core tests" for mixed-case writes are the six DMS-1732 groups listed under unit fixtures.
   - The F11 projection HTTP tests are the `Given_Projection_Requests_That_Fail_Before_Reading_Served_Over_Http`
     fixture in `EducationOrganizationProjectionHttpTests.cs`.
   - `EducationOrganizationProjectionEndpointModuleTests.cs` is separate route coverage.
