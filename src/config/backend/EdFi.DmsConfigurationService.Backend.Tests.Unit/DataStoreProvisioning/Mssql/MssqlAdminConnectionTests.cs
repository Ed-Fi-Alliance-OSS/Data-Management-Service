// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DmsConfigurationService.Backend.Mssql.DataStoreProvisioning;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Time.Testing;
using StalledLoginServer = EdFi.DmsConfigurationService.Backend.Tests.Unit.DataStoreProvisioning.DmsReadinessConnectionTests.StalledLoginServer;

namespace EdFi.DmsConfigurationService.Backend.Tests.Unit.DataStoreProvisioning.Mssql;

/// <summary>
/// The SQL Server admin connection (D-12, 6.1 step 3): every connection is dedicated (no pooling, no
/// transparent reconnect, no MARS), opened on the database and with the application name the caller names
/// rather than the configured ones, with the command timeout applied; a rotated source value reaches the next
/// connection; a value the driver cannot read is refused at construction.
/// </summary>
public class MssqlAdminConnectionTests
{
    [TestFixture]
    public class Given_holder_connection_capture
    {
        [Test]
        public void It_derives_the_descriptor_from_the_exact_connection_settings_with_one_source_read()
        {
            int reads = 0;
            MssqlAdminConnection admin = new(
                () =>
                    ++reads == 1
                        ? "Server=tcp:a,1433;User ID=admin;Password=secret;Encrypt=false"
                        : "Server=tcp:b,1433;User ID=admin;Password=other;Encrypt=false",
                TimeSpan.FromSeconds(30)
            );
            var captured = admin.CaptureHolderConnection("dmsprov-test");
            using var connection = captured.Connection;
            reads.Should().Be(1);
            captured.Endpoint.Should().NotBeNull();
            captured.Endpoint!.Host.Should().Be("a");
            new SqlConnectionStringBuilder(connection.ConnectionString).DataSource.Should().Be("tcp:a,1433");
            connection.State.Should().Be(System.Data.ConnectionState.Closed);
        }
    }

    [TestFixture]
    public class Given_a_configured_value_with_its_own_choices
    {
        private SqlConnectionStringBuilder _built = null!;

        [SetUp]
        public void Setup()
        {
            MssqlAdminConnection connection = new(
                "Server=db.example,1433;User Id=dms_admin;Password=secret;Database=edfi_configurationservice;Application Name=configured;Pooling=true;ConnectRetryCount=3;MultipleActiveResultSets=true;Command Timeout=5;TrustServerCertificate=true",
                TimeSpan.FromSeconds(30)
            );
            _built = new(connection.ConnectionStringFor("edfi_target", "dmsprov-session"));
        }

        [Test]
        public void It_turns_pooling_reconnects_and_mars_off() =>
            (_built.Pooling, _built.ConnectRetryCount, _built.MultipleActiveResultSets)
                .Should()
                .Be((false, 0, false));

        [Test]
        public void It_opens_the_named_database_with_the_named_application() =>
            (_built.InitialCatalog, _built.ApplicationName).Should().Be(("edfi_target", "dmsprov-session"));

        [Test]
        public void It_applies_the_command_timeout() => _built.CommandTimeout.Should().Be(30);

        [Test]
        public void It_keeps_the_server_and_credentials() =>
            (_built.DataSource, _built.UserID, _built.Password, _built.TrustServerCertificate)
                .Should()
                .Be(("db.example,1433", "dms_admin", "secret", true));
    }

    [TestFixture]
    public class Given_a_source_whose_value_rotates
    {
        private SqlConnectionStringBuilder _before = null!;
        private SqlConnectionStringBuilder _after = null!;

        [SetUp]
        public void Setup()
        {
            string current = "Server=db.example;User Id=dms_admin;Password=before;Pooling=true";
            MssqlAdminConnection connection = new(() => current, TimeSpan.FromMilliseconds(1500));
            _before = new(connection.ConnectionStringFor("master", "dmsprov-session"));
            current = "Server=db.example;User Id=dms_admin;Password=after;Pooling=true";
            _after = new(connection.ConnectionStringFor("master", "dmsprov-session"));
        }

        [Test]
        public void It_connects_with_the_value_current_at_each_use() =>
            (_before.Password, _after.Password).Should().Be(("before", "after"));

        [Test]
        public void It_applies_the_overrides_to_the_rotated_value_rounding_the_timeout_up() =>
            (_after.Pooling, _after.ConnectRetryCount, _after.CommandTimeout).Should().Be((false, 0, 2));
    }

    [TestFixture]
    public class Given_a_configured_connect_timeout
    {
        [TestCase("Connect Timeout=0", 30, TestName = "It_bounds_a_login_that_would_wait_forever")]
        [TestCase("Connect Timeout=5", 5, TestName = "It_keeps_a_shorter_positive_timeout")]
        [TestCase("Connect Timeout=120", 30, TestName = "It_bounds_a_longer_timeout")]
        public void It_ends_the_physical_login_within_the_command_timeout(
            string connectTimeout,
            int expected
        ) =>
            new SqlConnectionStringBuilder(
                new MssqlAdminConnection(
                    $"Server=db.example;User Id=dms_admin;Password=secret;{connectTimeout}",
                    TimeSpan.FromSeconds(30)
                ).ConnectionStringFor("master", "dmsprov-session")
            )
                .ConnectTimeout.Should()
                .Be(expected);
    }

    /// <summary>
    /// A server that accepts the TCP connection and never answers the login, with <c>Connect Timeout=0</c>. Ending
    /// the caller's wait does not end SqlClient's physical nonpooled login, which keeps a worker thread, the socket
    /// and a process-wide nonpooled-open slot until it ends. The server stays open and never closes a connection
    /// before disposal, so only the driver ending its login can close the socket.
    /// </summary>
    [TestFixture]
    public class Given_cancellation_on_accept_while_the_login_never_answers
    {
        // Guards a hang only: on the fixed code the driver ends the login one second after it starts.
        private static readonly TimeSpan _hangGuard = TimeSpan.FromMinutes(2);
        private Exception? _outcome;
        private readonly CancellationTokenSource _caller = new();
        private StalledLoginServer _server = null!;

        [OneTimeSetUp]
        public async Task Setup()
        {
            // Cancel on accept, without waiting for the test thread to resume during the real login.
            _server = new(_caller.CancelAsync);

            // Freeze the application deadline. SqlClient's physical login still runs on real time and
            // can time out before the cancellation is processed. DmsBoundedConnectionOpenTests exercises
            // caller cancellation with a driver that stays pending.
            MssqlAdminConnection connection = new(
                $"Server=127.0.0.1,{_server.Port};User Id=dms_admin;Password=x;Connect Timeout=0;Encrypt=false;TrustServerCertificate=true",
                TimeSpan.FromSeconds(1),
                new FakeTimeProvider()
            );
            Task<SqlConnection> opening = connection.OpenMaintenanceAsync(_caller.Token);
            _outcome = await Packaging.Record.ExceptionAsync(() => opening).WaitAsync(_hangGuard);
        }

        [OneTimeTearDown]
        public async Task TearDown()
        {
            await _server.DisposeAsync();
            _caller.Dispose();
        }

        [Test]
        public void It_ends_the_wait_with_caller_cancellation_or_a_SqlClient_login_timeout()
        {
            if (_outcome is SqlException loginFailure)
            {
                loginFailure.Number.Should().Be(MssqlErrorClassifier.ClientTimeout);
                return;
            }

            _outcome
                .Should()
                .BeAssignableTo<OperationCanceledException>()
                .Which.CancellationToken.Should()
                .Be(_caller.Token);
        }

        [Test]
        public async Task It_ends_the_physical_login_and_closes_its_socket()
        {
            // Only the driver can close the socket before the server is disposed.
            await _server.ClientClosed.Task.WaitAsync(_hangGuard);
        }
    }

    [TestFixture]
    public class Given_values_it_must_refuse
    {
        [Test]
        public void It_refuses_a_value_the_driver_cannot_read_at_construction() =>
            FluentActions
                .Invoking(() => new MssqlAdminConnection("Connect Timeout=soon", TimeSpan.FromSeconds(30)))
                .Should()
                .Throw<Exception>();

        [Test]
        public void It_refuses_a_command_timeout_that_is_not_positive() =>
            FluentActions
                .Invoking(() => new MssqlAdminConnection("Server=db.example", TimeSpan.Zero))
                .Should()
                .Throw<ArgumentOutOfRangeException>();
    }
}
