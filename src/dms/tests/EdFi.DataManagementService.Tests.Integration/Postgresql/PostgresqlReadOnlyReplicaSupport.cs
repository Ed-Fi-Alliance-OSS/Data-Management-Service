// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using FluentAssertions;
using Npgsql;

namespace EdFi.DataManagementService.Tests.Integration.Postgresql;

/// <summary>
/// Turns a leased PostgreSQL read replica read-only at the database level, as a hot standby or a
/// read-only deployment is, and turns it back.
/// </summary>
/// <remarks>
/// <c>ALTER DATABASE ... SET default_transaction_read_only = on</c> applies only to sessions that start
/// afterwards, so every session that predates it, including one opened here for the purpose, is
/// terminated and its termination is verified. No request can then reach the replica through a writable
/// session, and every new session refuses temporary-table DDL with SQLSTATE <c>25006</c>.
/// </remarks>
internal static class PostgresqlReadOnlyReplicaSupport
{
    private const string ReadOnlySettingName = "default_transaction_read_only";

    /// <summary>How long one terminated session may take to exit before the setup fails.</summary>
    private const int TerminationTimeoutMilliseconds = 10_000;

    /// <summary>
    /// Makes the replica read-only for every session that starts afterwards and ends every session that
    /// started before. Call it once the host is already using the replica, so the termination is proven
    /// on a session known to exist rather than on whatever the host happens to keep idle.
    /// </summary>
    public static async Task MakeReadOnlyAsync(string replicaConnectionString)
    {
        NpgsqlConnectionStringBuilder unpooled = new(replicaConnectionString) { Pooling = false };
        await using NpgsqlConnection earlierSession = new(unpooled.ConnectionString);
        await earlierSession.OpenAsync();
        int earlierSessionPid = earlierSession.ProcessID;

        (await ShowTransactionReadOnlyAsync(earlierSession))
            .Should()
            .Be("off", "the replica is still writable before the switch");

        IReadOnlyList<int> terminatedPids = await SetReadOnlyAndEndEarlierSessionsAsync(
            replicaConnectionString
        );

        terminatedPids
            .Should()
            .Contain(earlierSessionPid, "a session opened before the switch is ended, not left writable");

        await AssertNewSessionsAreReadOnlyAsync(replicaConnectionString);
    }

    /// <summary>
    /// Removes the database-level setting, so the leased replica never keeps it past the test. Safe to
    /// call whether or not <see cref="MakeReadOnlyAsync"/> ran or finished.
    /// </summary>
    public static async Task RestoreWritableAsync(string replicaConnectionString)
    {
        await using NpgsqlConnection admin = await OpenAdminConnectionAsync(replicaConnectionString);
        string databaseName = DatabaseName(replicaConnectionString);

        await using (NpgsqlCommand reset = admin.CreateCommand())
        {
            reset.CommandText =
                $"ALTER DATABASE {QuoteIdentifier(databaseName)} RESET {ReadOnlySettingName};";
            await reset.ExecuteNonQueryAsync();
        }

        (await ReadDatabaseLevelSettingsAsync(admin, databaseName))
            .Should()
            .NotContain(
                setting => setting.StartsWith($"{ReadOnlySettingName}=", StringComparison.Ordinal),
                "teardown must leave no database-level read-only setting behind"
            );
    }

    /// <summary>
    /// Sets the database-level default, then terminates every session that started before it. Returns
    /// the process ids it terminated.
    /// </summary>
    private static async Task<IReadOnlyList<int>> SetReadOnlyAndEndEarlierSessionsAsync(
        string replicaConnectionString
    )
    {
        string databaseName = DatabaseName(replicaConnectionString);
        await using NpgsqlConnection admin = await OpenAdminConnectionAsync(replicaConnectionString);

        await using (NpgsqlCommand alter = admin.CreateCommand())
        {
            alter.CommandText =
                $"ALTER DATABASE {QuoteIdentifier(databaseName)} SET {ReadOnlySettingName} = on;";
            await alter.ExecuteNonQueryAsync();
        }

        (await ReadDatabaseLevelSettingsAsync(admin, databaseName))
            .Should()
            .Contain($"{ReadOnlySettingName}=on", "the replica is read-only at the database level");

        // Taken after the setting committed: a session that started later inherits it.
        DateTime readOnlySince;
        await using (NpgsqlCommand now = admin.CreateCommand())
        {
            now.CommandText = "SELECT clock_timestamp();";
            readOnlySince = (DateTime)(await now.ExecuteScalarAsync())!;
        }

        // The admin connection is on another database, so it never matches. The timeout overload waits
        // for each backend to exit and returns false if it did not, which is the signal asserted on.
        List<(int Pid, bool Terminated)> terminations = [];
        await using (NpgsqlCommand terminate = admin.CreateCommand())
        {
            terminate.CommandText =
                "SELECT pid, pg_terminate_backend(pid, @timeout) FROM pg_stat_activity "
                + "WHERE datname = @databaseName AND backend_start < @readOnlySince;";
            terminate.Parameters.AddWithValue("timeout", (long)TerminationTimeoutMilliseconds);
            terminate.Parameters.AddWithValue("databaseName", databaseName);
            terminate.Parameters.AddWithValue("readOnlySince", readOnlySince);

            await using NpgsqlDataReader reader = await terminate.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                terminations.Add((reader.GetInt32(0), reader.GetBoolean(1)));
            }
        }

        await TestContext.Out.WriteLineAsync(
            $"Terminated {terminations.Count} replica session(s) that predate the read-only setting."
        );

        terminations
            .Should()
            .NotContain(
                termination => !termination.Terminated,
                "every session that predates the setting must have exited"
            );

        await using NpgsqlCommand remaining = admin.CreateCommand();
        remaining.CommandText =
            "SELECT count(*) FROM pg_stat_activity "
            + "WHERE datname = @databaseName AND backend_start < @readOnlySince;";
        remaining.Parameters.AddWithValue("databaseName", databaseName);
        remaining.Parameters.AddWithValue("readOnlySince", readOnlySince);

        ((long)(await remaining.ExecuteScalarAsync())!)
            .Should()
            .Be(0, "no writable session may remain for a request to reuse");

        return [.. terminations.Select(termination => termination.Pid)];
    }

    /// <summary>
    /// A new session on the replica starts read-only and refuses the temporary-table DDL that a GET-many
    /// staging its page in a temporary table would issue, with SQLSTATE 25006.
    /// </summary>
    private static async Task AssertNewSessionsAreReadOnlyAsync(string replicaConnectionString)
    {
        NpgsqlConnectionStringBuilder unpooled = new(replicaConnectionString) { Pooling = false };
        await using NpgsqlConnection connection = new(unpooled.ConnectionString);
        await connection.OpenAsync();

        (await ShowTransactionReadOnlyAsync(connection))
            .Should()
            .Be("on", "a session opened after the switch inherits the database-level default");

        await using NpgsqlCommand createTemporaryTable = connection.CreateCommand();
        createTemporaryTable.CommandText = "CREATE TEMPORARY TABLE read_only_probe (id bigint);";

        Func<Task> act = () => createTemporaryTable.ExecuteNonQueryAsync();

        (await act.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should()
            .Be(PostgresErrorCodes.ReadOnlySqlTransaction);
    }

    private static async Task<string> ShowTransactionReadOnlyAsync(NpgsqlConnection connection)
    {
        await using NpgsqlCommand show = connection.CreateCommand();
        show.CommandText = "SHOW transaction_read_only;";
        return (string)(await show.ExecuteScalarAsync())!;
    }

    private static async Task<IReadOnlyList<string>> ReadDatabaseLevelSettingsAsync(
        NpgsqlConnection admin,
        string databaseName
    )
    {
        await using NpgsqlCommand command = admin.CreateCommand();

        // setrole = 0 is the database-wide entry, as opposed to a per-role one.
        command.CommandText =
            "SELECT coalesce(s.setconfig, ARRAY[]::text[]) FROM pg_database d "
            + "LEFT JOIN pg_db_role_setting s ON s.setdatabase = d.oid AND s.setrole = 0 "
            + "WHERE d.datname = @databaseName;";
        command.Parameters.AddWithValue("databaseName", databaseName);

        object? settings = await command.ExecuteScalarAsync();
        settings.Should().NotBeNull($"database {databaseName} must exist");

        return (string[])settings!;
    }

    private static async Task<NpgsqlConnection> OpenAdminConnectionAsync(string leasedConnectionString)
    {
        NpgsqlConnectionStringBuilder admin = new(leasedConnectionString) { Database = "postgres" };
        NpgsqlConnection connection = new(admin.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static string DatabaseName(string leasedConnectionString) =>
        new NpgsqlConnectionStringBuilder(leasedConnectionString).Database!;

    private static string QuoteIdentifier(string identifier) =>
        $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
}
