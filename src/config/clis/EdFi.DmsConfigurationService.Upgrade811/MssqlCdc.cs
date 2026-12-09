// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using Dapper;

namespace EdFi.DmsConfigurationService.Upgrade811;

internal static class MssqlCdc
{
    private const string Hold =
        "Hold publication until the worker, SQL Server JDBC driver and native JSON converter are qualified. "
        + "Verify retained capture instances and jobs, the retained LSN range against committed offsets, "
        + "schema history, and the expected STRING payload in both snapshot and live events before resuming.";

    internal static string Describe(DbConnection connection, DmsCdcWorker worker)
    {
        var (finding, holdPublication) = InspectCapture(connection);
        var capability = worker.MssqlNativeDocumentCache ? "true" : "false";
        var report = $"{finding} Pinned worker {worker.Image} (mssqlNativeDocumentCache={capability}).";
        return holdPublication ? $"{report} {Hold}" : report;
    }

    // A positive tracking flag is evidence even if the principal cannot read the capture catalogs.
    // A negative flag alone cannot establish absence because sys.tables filters by metadata visibility.
    private static (string Finding, bool HoldPublication) InspectCapture(DbConnection connection)
    {
        var established = "";
        try
        {
            var (enabled, anyTracked, cacheTracked) = connection.QuerySingle<(bool?, bool, bool?)>(
                """
                SELECT (SELECT is_cdc_enabled FROM sys.databases WHERE database_id = DB_ID()),
                       CAST(CASE WHEN EXISTS (SELECT 1 FROM sys.tables WHERE is_tracked_by_cdc = 1)
                            THEN 1 ELSE 0 END AS bit),
                       (SELECT is_tracked_by_cdc FROM sys.tables WHERE object_id = OBJECT_ID(N'dms.DocumentCache', N'U'))
                """
            );
            if (anyTracked)
            {
                established = cacheTracked is true
                    ? "CDC capture is established on dms.DocumentCache."
                    : "CDC capture is established in this database.";
            }
            if (enabled is false && !anyTracked)
            {
                return ("CDC capture is absent. Database CDC is disabled.", false);
            }
            if (enabled is not true)
            {
                return Uncertain(established);
            }

            var (total, cache) = connection.QuerySingle<(long, long)>(
                """
                SELECT COUNT_BIG(*), COUNT_BIG(CASE WHEN source_object_id = OBJECT_ID(N'dms.DocumentCache', N'U') THEN 1 END)
                FROM cdc.change_tables
                """
            );
            if (total == 0)
            {
                return anyTracked
                    ? Uncertain(established)
                    : ("CDC capture is absent. Database CDC is enabled with no capture instances.", false);
            }

            established = "CDC capture is established.";
            if (cacheTracked is null || cacheTracked != (cache > 0))
            {
                return Uncertain(established);
            }
            established += $" dms.DocumentCache is tracked by {cache} of {total} capture instances.";
            if (cache == 0)
            {
                return (established, true);
            }

            var (withColumns, withJson) = connection.QuerySingle<(long, long)>(
                """
                SELECT COUNT_BIG(DISTINCT ct.object_id),
                       COUNT_BIG(DISTINCT CASE WHEN cc.column_name = N'DocumentJson' THEN ct.object_id END)
                FROM cdc.change_tables ct
                JOIN cdc.captured_columns cc ON cc.object_id = ct.object_id
                WHERE ct.source_object_id = OBJECT_ID(N'dms.DocumentCache', N'U')
                """
            );
            return withColumns == cache
                ? ($"{established} DocumentJson is captured by {withJson} of {cache}.", true)
                : Uncertain(established);
        }
        catch (DbException)
        {
            // A CDC read failure holds publication. The independent cache inspection decides DDL safety.
            return Uncertain(established);
        }
    }

    private static (string, bool) Uncertain(string established) =>
        (
            $"{established} CDC status is uncertain because capture metadata is incomplete or unreadable.".TrimStart(),
            true
        );
}
