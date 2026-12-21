// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Security.Cryptography;
using EdFi.DmsConfigurationService.Backend.DataStoreProvisioning;
using EdFi.DmsConfigurationService.Backend.Postgresql.DataStoreProvisioning;
using FluentAssertions;
using Npgsql;
using static EdFi.DmsConfigurationService.Backend.Postgresql.Tests.Integration.DataStoreProvisioning.DmsProvisioningTestServer;

namespace EdFi.DmsConfigurationService.Backend.Postgresql.Tests.Integration.DataStoreProvisioning;

/// <summary>
/// A non-superuser PostgreSQL administrator (<c>CREATEDB</c>, <c>CREATEROLE</c>, <c>pg_signal_backend</c>,
/// <c>pg_read_all_stats</c>), which readiness accepts, creating a database through the service from an artifact
/// finalized as the template build now finalizes it (<see cref="Lane.FinalizedShapedSql"/>). The artifact's
/// ownership transfer to <c>edfi_dms_enqueue_owner</c> needs the login to be able to <c>SET ROLE</c> to that
/// role and the role to hold
/// <c>CREATE</c> on <c>dms</c>: the D-16 block grants the login <c>SET</c>-only membership when it may, and the
/// artifact grants the role <c>CREATE</c> only around the transfer. A login that already holds the membership,
/// one that creates the role on first use, and one with neither the membership nor the authority to grant it
/// are each covered; readiness reports the last <c>NotReady</c>, and a create that runs anyway is refused at the
/// role block before any replay. Against an existing owner, a login holding only its <c>ADMIN OPTION</c> is ready
/// and creates, and a login that reaches that option only through a membership without inheritance or
/// <c>SET</c> is not ready, nor is a login whose role setting runs its sessions as another role. An artifact
/// that fails while the
/// temporary grant is in effect leaves nothing behind, and a retry with a good artifact creates the target.
/// An artifact finalized without the temporary grant, as the 8.1.0 packages are, fails at the replay itself.
/// </summary>
[Category(Category)]
public class PostgresqlNonSuperuserCreateTests
{
    private static readonly string _ownerRole = PostgresqlIdentifiers.Quote(
        DmsTargetValidator.EnqueueOwnerRoleName
    );

    /// <summary>A login with the privileges the non-superuser path needs and no membership in the enqueue owner.</summary>
    private static async Task<string> CreateAdministratorAsync(string purpose)
    {
        string role = await CreateLoginRoleAsync(purpose, "pg_signal_backend", "pg_read_all_stats");
        await ExecuteOnServerAsync($"ALTER ROLE {PostgresqlIdentifiers.Quote(role)} CREATEDB CREATEROLE;");
        return role;
    }

    /// <summary>Staging databases the lane's operation left, matched by the claim suffix.</summary>
    private static Task<long> StagingLeftAsync(Lane lane) =>
        ScalarOnServerAsync<long>(
            "SELECT count(*) FROM pg_catalog.pg_database d WHERE d.datname LIKE 'edfi_dms_provision_stage_%' AND pg_catalog.shobj_description(d.oid, 'pg_database') LIKE @suffix;",
            ("suffix", "%:" + lane.Request.ExpectedSourceIdentity.ToString("D"))
        );

    /// <summary>The owner of the fixture's enqueue function and whether the enqueue owner may create in <c>dms</c>, read in the target.</summary>
    private static async Task<(string Owner, bool OwnerCanCreate)> EnqueueOwnerStateAsync(Lane lane)
    {
        await using NpgsqlConnection connection = await AdminConnection()
            .OpenAsync(lane.Target.Value, "dms1438-test", default);
        await using NpgsqlCommand command = new(
            "SELECT pg_catalog.pg_get_userbyid(p.proowner), pg_catalog.has_schema_privilege(@role, 'dms', 'CREATE') FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'dms' AND p.proname = 'TF_Document_EnqueueProjectionInsert';",
            connection
        );
        command.Parameters.AddWithValue("role", DmsTargetValidator.EnqueueOwnerRoleName);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            throw new InvalidOperationException("The target has no enqueue function.");
        }

        return (reader.GetString(0), reader.GetBoolean(1));
    }

    /// <summary>
    /// Every membership in the enqueue owner as <c>member:grantor:admin:inherit:set</c>, ordered, or only those
    /// <paramref name="grantor"/> recorded when given.
    /// </summary>
    private static Task<string> OwnerMembershipsAsync(string? grantor = null) =>
        ScalarOnServerAsync<string>(
            "SELECT COALESCE(pg_catalog.string_agg(r.entry, ',' ORDER BY r.entry), '') FROM (SELECT pg_catalog.pg_get_userbyid(m.member) || ':' || pg_catalog.pg_get_userbyid(m.grantor) || ':' || m.admin_option || ':' || m.inherit_option || ':' || m.set_option AS entry FROM pg_catalog.pg_auth_members m WHERE m.roleid = pg_catalog.to_regrole(@owner) AND (@grantor = '' OR pg_catalog.pg_get_userbyid(m.grantor) = @grantor)) r;",
            ("owner", DmsTargetValidator.EnqueueOwnerRoleName),
            ("grantor", grantor ?? string.Empty)
        );

    [TestFixture]
    public class Given_a_non_superuser_administrator_already_granted_SET_on_the_enqueue_owner
    {
        private string? _role;
        private Lane? _lane;
        private DmsEngineEnvironment? _environment;
        private DmsDataStoreCreateResult _result = null!;
        private (bool Exists, uint Oid, bool AllowsConnections) _target;
        private long _stagingLeft;
        private string? _functionOwner;
        private bool? _ownerCanCreate;
        private string _membershipsBefore = string.Empty;
        private string _membershipsAfter = string.Empty;

        [OneTimeSetUp]
        public async Task Setup()
        {
            RequireConfiguredOrSkip();
            RequirePsqlOrSkip();
            await RequireSuperuserOrSkipAsync();
            await EnsureEnqueueOwnerRoleAsync();

            _role = await CreateAdministratorAsync("replayer");
            await ExecuteOnServerAsync(
                $"GRANT {_ownerRole} TO {PostgresqlIdentifiers.Quote(_role)} WITH INHERIT FALSE, SET TRUE;"
            );

            _environment = await EngineAs(_role).ValidateEnvironmentAsync(default);

            _membershipsBefore = await OwnerMembershipsAsync();
            _lane = await Lane.BuildAsync(Lane.FinalizedShapedSql(), new LaneHooks());
            _result = await _lane.WithEngine(EngineAs(_role)).Service.CreateAsync(_lane.Request, default);
            _target = await _lane.TargetCatalogAsync();
            _stagingLeft = await StagingLeftAsync(_lane);
            _membershipsAfter = await OwnerMembershipsAsync();
            if (_target.Exists)
            {
                (_functionOwner, _ownerCanCreate) = await EnqueueOwnerStateAsync(_lane);
            }
        }

        [OneTimeTearDown]
        public async Task TearDown()
        {
            if (_lane is not null)
            {
                await _lane.DisposeAsync();
            }

            if (_role is not null)
            {
                await DropRoleAsync(_role);
            }
        }

        [Test]
        public void It_is_ready_with_a_real_psql() =>
            _environment.Should().BeOfType<DmsEngineEnvironment.Ready>();

        [Test]
        public void It_creates_the_target() =>
            (_result, _target.Exists, _target.AllowsConnections, _stagingLeft)
                .Should()
                .Match<(DmsDataStoreCreateResult, bool, bool, long)>(state =>
                    state.Item1 is DmsDataStoreCreateResult.Created
                    && state.Item2
                    && state.Item3
                    && state.Item4 == 0
                );

        [Test]
        public void It_leaves_the_enqueue_function_owned_by_the_enqueue_owner() =>
            _functionOwner.Should().Be(DmsTargetValidator.EnqueueOwnerRoleName);

        [Test]
        public void It_leaves_the_enqueue_owner_without_CREATE_on_dms() => _ownerCanCreate.Should().BeFalse();

        [Test]
        public void It_grants_nothing_to_a_login_that_can_already_SET_ROLE() =>
            _membershipsAfter.Should().Be(_membershipsBefore);
    }

    /// <summary>
    /// The pre-granted login's create replays an artifact that fails after the ownership transfer and before the
    /// revoke. The replay rolls back as one transaction, so staging holds nothing when the restore returns; the
    /// service then removes staging and creates no target. A retry after the allowlist moved to the good artifact
    /// creates the target with the expected owner and no <c>CREATE</c> left on <c>dms</c>.
    /// </summary>
    [TestFixture]
    public class Given_a_non_superuser_create_whose_artifact_fails_before_the_revoke
    {
        private string? _role;
        private Lane? _lane;
        private DmsDataStoreCreateResult _failed = null!;
        private long? _stagingObjectsAfterFailedRestore;
        private (bool Exists, uint Oid, bool AllowsConnections) _targetAfterFailure;
        private long _stagingLeftAfterFailure;
        private DmsDataStoreCreateResult _retried = null!;
        private (bool Exists, uint Oid, bool AllowsConnections) _targetAfterRetry;
        private long _stagingLeftAfterRetry;
        private string? _functionOwner;
        private bool? _ownerCanCreate;

        [OneTimeSetUp]
        public async Task Setup()
        {
            RequireConfiguredOrSkip();
            RequirePsqlOrSkip();
            await RequireSuperuserOrSkipAsync();
            await EnsureEnqueueOwnerRoleAsync();

            _role = await CreateAdministratorAsync("rollback");
            await ExecuteOnServerAsync(
                $"GRANT {_ownerRole} TO {PostgresqlIdentifiers.Quote(_role)} WITH INHERIT FALSE, SET TRUE;"
            );

            // The orchestrator passes this point once the engine's restore call has returned and before cleanup
            // drops staging. The switched deployment shares these hooks, so only the failed create's read is kept.
            LaneHooks hooks = new()
            {
                Probe = async (point, operation) =>
                {
                    if (
                        point != DmsProvisioningHookPoint.AfterRestoreStarted
                        || _stagingObjectsAfterFailedRestore is not null
                    )
                    {
                        return;
                    }

                    await using NpgsqlConnection staging = await AdminConnection()
                        .OpenAsync(
                            DmsOperationId.StagingDatabaseNamePrefix + operation.Value,
                            "dms1438-test",
                            default
                        );
                    await using NpgsqlCommand command = new(TargetEvidence.ObjectCountQuery, staging);
                    _stagingObjectsAfterFailedRestore = (long)(await command.ExecuteScalarAsync())!;
                },
            };
            _lane = await Lane.BuildAsync(Lane.FinalizedShapedSql(beforeRevoke: "SELECT 1 / 0;\n"), hooks);
            _failed = await _lane.WithEngine(EngineAs(_role)).Service.CreateAsync(_lane.Request, default);
            _targetAfterFailure = await _lane.TargetCatalogAsync();
            _stagingLeftAfterFailure = await StagingLeftAsync(_lane);

            Lane.Deployment switched = await _lane.SwitchAllowlistAsync(
                Lane.FinalizedShapedSql(),
                "1.0.124",
                EngineAs(_role)
            );
            _retried = await switched.Service.CreateAsync(
                _lane.Request with
                {
                    PinnedArtifact = switched.Pin,
                },
                default
            );
            _targetAfterRetry = await _lane.TargetCatalogAsync();
            _stagingLeftAfterRetry = await StagingLeftAsync(_lane);
            if (_targetAfterRetry.Exists)
            {
                (_functionOwner, _ownerCanCreate) = await EnqueueOwnerStateAsync(_lane);
            }
        }

        [OneTimeTearDown]
        public async Task TearDown()
        {
            if (_lane is not null)
            {
                await _lane.DisposeAsync();
            }

            if (_role is not null)
            {
                await DropRoleAsync(_role);
            }
        }

        [Test]
        public void It_reports_the_replay_rejection() =>
            _failed
                .Should()
                .BeOfType<DmsDataStoreCreateResult.Failure>()
                .Which.Detail.Should()
                .Match<DmsProvisioningFailure>(detail =>
                    detail.Code == DmsProvisioningFailureCode.RestoreFailed
                    && detail.Diagnostic.Operation == PsqlRestoreRunner.RestoreStep
                    && detail.Diagnostic.ProviderErrorCode == "22012"
                );

        [Test]
        public void It_rolled_the_replay_back_before_cleanup() =>
            _stagingObjectsAfterFailedRestore.Should().Be(0);

        [Test]
        public void It_leaves_no_target_and_no_staging_database_after_the_failure() =>
            (_targetAfterFailure.Exists, _stagingLeftAfterFailure).Should().Be((false, 0L));

        [Test]
        public void It_creates_the_target_on_retry_with_the_good_artifact() =>
            (_retried, _targetAfterRetry.Exists, _targetAfterRetry.AllowsConnections, _stagingLeftAfterRetry)
                .Should()
                .Match<(DmsDataStoreCreateResult, bool, bool, long)>(state =>
                    state.Item1 is DmsDataStoreCreateResult.Created
                    && state.Item2
                    && state.Item3
                    && state.Item4 == 0
                );

        [Test]
        public void It_leaves_the_enqueue_function_owned_by_the_enqueue_owner_after_the_retry() =>
            _functionOwner.Should().Be(DmsTargetValidator.EnqueueOwnerRoleName);

        [Test]
        public void It_leaves_the_enqueue_owner_without_CREATE_on_dms_after_the_retry() =>
            _ownerCanCreate.Should().BeFalse();
    }

    /// <summary>
    /// First use: no enqueue owner exists, so the login creates it, which gives the login PostgreSQL's admin-only
    /// membership, and the D-16 block uses that authority to grant the login <c>SET</c>-only membership. A second
    /// create finds the membership and changes nothing. The lane's existing role is renamed aside for the fixture
    /// and restored afterwards. Teardown drops a role under the enqueue owner's name only when it carries the
    /// fixture login's creator membership, so a skipped or failed setup, or a role another session created
    /// meanwhile, is left in place; a role it did not create that blocks the rename back is reported.
    /// </summary>
    [TestFixture]
    public class Given_a_non_superuser_administrator_creating_the_enqueue_owner_on_first_use
    {
        /// <summary>The name the pre-existing enqueue owner was renamed to; set only once the rename succeeded.</summary>
        private string? _parked;
        private string? _role;
        private Lane? _first;
        private Lane? _second;
        private DmsDataStoreCreateResult _firstResult = null!;
        private DmsDataStoreCreateResult _secondResult = null!;
        private string _grantByLogin = string.Empty;
        private string? _functionOwner;
        private bool? _ownerCanCreate;
        private string _membershipsBeforeRepeat = string.Empty;
        private string _membershipsAfterRepeat = string.Empty;

        [OneTimeSetUp]
        public async Task Setup()
        {
            RequireConfiguredOrSkip();
            RequirePsqlOrSkip();
            await RequireSuperuserOrSkipAsync();
            if (
                await ScalarOnServerAsync<bool>(
                    "SELECT pg_catalog.to_regrole(@role) IS NOT NULL;",
                    ("role", DmsTargetValidator.EnqueueOwnerRoleName)
                )
            )
            {
                string parked =
                    "dms1438_parked_owner_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
                await ExecuteOnServerAsync(
                    $"ALTER ROLE {_ownerRole} RENAME TO {PostgresqlIdentifiers.Quote(parked)};"
                );
                _parked = parked;
            }

            _role = await CreateAdministratorAsync("firstuse");

            _first = await Lane.BuildAsync(Lane.FinalizedShapedSql(), new LaneHooks());
            _firstResult = await _first
                .WithEngine(EngineAs(_role))
                .Service.CreateAsync(_first.Request, default);
            _grantByLogin = await OwnerMembershipsAsync(grantor: _role);
            if ((await _first.TargetCatalogAsync()).Exists)
            {
                (_functionOwner, _ownerCanCreate) = await EnqueueOwnerStateAsync(_first);
            }

            _membershipsBeforeRepeat = await OwnerMembershipsAsync();
            _second = await Lane.BuildAsync(Lane.FinalizedShapedSql(), new LaneHooks());
            _secondResult = await _second
                .WithEngine(EngineAs(_role))
                .Service.CreateAsync(_second.Request, default);
            _membershipsAfterRepeat = await OwnerMembershipsAsync();
        }

        [OneTimeTearDown]
        public async Task TearDown()
        {
            // The targets hold functions the fixture's role owns, so they go first; dropping that role then
            // removes every membership in it before the original is renamed back and the login is dropped.
            // Each later step runs even when an earlier one throws.
            try
            {
                if (_second is not null)
                {
                    await _second.DisposeAsync();
                }
            }
            finally
            {
                try
                {
                    if (_first is not null)
                    {
                        await _first.DisposeAsync();
                    }
                }
                finally
                {
                    await RestoreEnqueueOwnerAsync();
                }
            }
        }

        private async Task RestoreEnqueueOwnerAsync()
        {
            try
            {
                if (_role is not null)
                {
                    await ExecuteOnServerAsync(DropOwnerCreatedBySql(_role));
                }

                if (_parked is not null)
                {
                    if (
                        await ScalarOnServerAsync<bool>(
                            "SELECT pg_catalog.to_regrole(@role) IS NOT NULL;",
                            ("role", DmsTargetValidator.EnqueueOwnerRoleName)
                        )
                    )
                    {
                        throw new InvalidOperationException(
                            $"A role the fixture did not create holds the name {DmsTargetValidator.EnqueueOwnerRoleName}; the original enqueue owner stays renamed to {_parked}."
                        );
                    }

                    await ExecuteOnServerAsync(
                        $"ALTER ROLE {PostgresqlIdentifiers.Quote(_parked)} RENAME TO {_ownerRole};"
                    );
                }
            }
            finally
            {
                if (_role is not null)
                {
                    await DropRoleAsync(_role);
                }
            }
        }

        /// <summary>
        /// Drops the enqueue owner only when <paramref name="login"/> holds the membership PostgreSQL records for
        /// the creator of a role a non-superuser creates: <c>ADMIN OPTION</c> granted by the bootstrap superuser
        /// (oid 10). Checked and dropped in one statement; any other role under the name is kept.
        /// </summary>
        private static string DropOwnerCreatedBySql(string login)
        {
            string owner = PostgresqlIdentifiers.Literal(DmsTargetValidator.EnqueueOwnerRoleName);
            string member = PostgresqlIdentifiers.Literal(login);
            return $"""
                DO $$
                BEGIN
                    IF EXISTS (
                        SELECT 1 FROM pg_catalog.pg_auth_members m
                        WHERE m.roleid = pg_catalog.to_regrole({owner})
                            AND m.member = pg_catalog.to_regrole({member})
                            AND m.admin_option
                            AND m.grantor = 10
                    ) THEN
                        DROP ROLE {_ownerRole};
                    END IF;
                END $$;
                """;
        }

        [Test]
        public void It_creates_the_target() =>
            _firstResult.Should().BeOfType<DmsDataStoreCreateResult.Created>();

        [Test]
        public void It_records_the_login_as_grantor_of_a_SET_only_membership() =>
            _grantByLogin.Should().Be($"{_role}:{_role}:false:false:true");

        [Test]
        public void It_leaves_the_enqueue_function_owned_by_the_enqueue_owner() =>
            _functionOwner.Should().Be(DmsTargetValidator.EnqueueOwnerRoleName);

        [Test]
        public void It_leaves_the_enqueue_owner_without_CREATE_on_dms() => _ownerCanCreate.Should().BeFalse();

        [Test]
        public void It_creates_again_without_changing_any_membership() =>
            (_secondResult, _membershipsAfterRepeat)
                .Should()
                .Match<(DmsDataStoreCreateResult, string)>(state =>
                    state.Item1 is DmsDataStoreCreateResult.Created && state.Item2 == _membershipsBeforeRepeat
                );
    }

    /// <summary>
    /// A login with neither <c>SET</c> on the existing enqueue owner nor the authority to grant it: readiness is
    /// <c>NotReady</c> under the enqueue owner probe, so the service refuses requests before reserving names. The
    /// create below calls the service directly, as a membership removed after startup would let it run: the D-16
    /// block fails with <c>42501</c> after staging was created, the replay never starts, and cleanup removes staging.
    /// </summary>
    [TestFixture]
    public class Given_a_non_superuser_administrator_without_SET_or_grant_authority_on_the_enqueue_owner
    {
        private string? _role;
        private Lane? _lane;
        private DmsEngineEnvironment? _environment;
        private DmsDataStoreCreateResult _result = null!;
        private (bool Exists, uint Oid, bool AllowsConnections) _target;
        private long _stagingLeft;
        private long? _stagingObjectsAfterRestore;

        [OneTimeSetUp]
        public async Task Setup()
        {
            RequireConfiguredOrSkip();
            RequirePsqlOrSkip();
            await RequireSuperuserOrSkipAsync();
            await EnsureEnqueueOwnerRoleAsync();

            _role = await CreateAdministratorAsync("nogrant");

            _environment = await EngineAs(_role).ValidateEnvironmentAsync(default);

            // The orchestrator passes this point once the engine's restore call has returned, whatever its outcome,
            // and before cleanup drops staging: the staging database is read there for anything a replay created.
            LaneHooks hooks = new()
            {
                Probe = async (point, operation) =>
                {
                    if (point != DmsProvisioningHookPoint.AfterRestoreStarted)
                    {
                        return;
                    }

                    await using NpgsqlConnection staging = await AdminConnection()
                        .OpenAsync(
                            DmsOperationId.StagingDatabaseNamePrefix + operation.Value,
                            "dms1438-test",
                            default
                        );
                    await using NpgsqlCommand command = new(TargetEvidence.ObjectCountQuery, staging);
                    _stagingObjectsAfterRestore = (long)(await command.ExecuteScalarAsync())!;
                },
            };
            _lane = await Lane.BuildAsync(Lane.FinalizedShapedSql(), hooks);
            _result = await _lane.WithEngine(EngineAs(_role)).Service.CreateAsync(_lane.Request, default);
            _target = await _lane.TargetCatalogAsync();
            _stagingLeft = await StagingLeftAsync(_lane);
        }

        [OneTimeTearDown]
        public async Task TearDown()
        {
            if (_lane is not null)
            {
                await _lane.DisposeAsync();
            }

            if (_role is not null)
            {
                await DropRoleAsync(_role);
            }
        }

        [Test]
        public void It_is_not_ready_naming_the_enqueue_owner() =>
            _environment
                .Should()
                .BeOfType<DmsEngineEnvironment.NotReady>()
                .Which.Reasons.Should()
                .Equal(
                    new DmsReadinessReason(
                        DmsProvisioningFailureCode.AdminPrivilegeMissing,
                        PostgresqlEnvironment.EnqueueOwnerProbe,
                        DmsProvisioningDiagnostic.ForOperation(
                            PostgresqlEnvironment.EnqueueOwnerSetRoleOperation
                        )
                    )
                );

        [Test]
        public void It_reports_the_missing_privilege_at_the_role_block() =>
            _result
                .Should()
                .BeOfType<DmsDataStoreCreateResult.Failure>()
                .Which.Detail.Should()
                .Match<DmsProvisioningFailure>(detail =>
                    detail.Code == DmsProvisioningFailureCode.AdminPrivilegeMissing
                    && detail.Diagnostic.Operation == PostgresqlStagingQueries.EnsureEnqueueOwnerStep
                    && detail.Diagnostic.ProviderErrorCode == "42501"
                );

        [Test]
        public void It_replays_nothing_into_staging() => _stagingObjectsAfterRestore.Should().Be(0);

        [Test]
        public void It_leaves_no_target_and_no_staging_database() =>
            (_target.Exists, _stagingLeft).Should().Be((false, 0L));
    }

    /// <summary>
    /// An existing, locked-down enqueue owner and a login whose only membership in it carries <c>ADMIN OPTION</c>,
    /// without <c>SET</c> or inheritance: readiness accepts the authority to grant, and the D-16 block uses it to
    /// grant the login a separate <c>SET</c>-only membership, recorded with the login as grantor, before the
    /// replay creates the target.
    /// </summary>
    [TestFixture]
    public class Given_a_non_superuser_administrator_holding_only_ADMIN_OPTION_on_an_existing_enqueue_owner
    {
        private string? _role;
        private Lane? _lane;
        private DmsEngineEnvironment? _environment;
        private DmsDataStoreCreateResult _result = null!;
        private (bool Exists, uint Oid, bool AllowsConnections) _target;
        private long _stagingLeft;
        private string _grantByLogin = string.Empty;
        private string? _functionOwner;
        private bool? _ownerCanCreate;

        [OneTimeSetUp]
        public async Task Setup()
        {
            RequireConfiguredOrSkip();
            RequirePsqlOrSkip();
            await RequireSuperuserOrSkipAsync();
            await EnsureEnqueueOwnerRoleAsync();

            _role = await CreateAdministratorAsync("adminonly");
            await ExecuteOnServerAsync(
                $"GRANT {_ownerRole} TO {PostgresqlIdentifiers.Quote(_role)} WITH ADMIN TRUE, SET FALSE, INHERIT FALSE;"
            );

            _environment = await EngineAs(_role).ValidateEnvironmentAsync(default);

            _lane = await Lane.BuildAsync(Lane.FinalizedShapedSql(), new LaneHooks());
            _result = await _lane.WithEngine(EngineAs(_role)).Service.CreateAsync(_lane.Request, default);
            _target = await _lane.TargetCatalogAsync();
            _stagingLeft = await StagingLeftAsync(_lane);
            _grantByLogin = await OwnerMembershipsAsync(grantor: _role);
            if (_target.Exists)
            {
                (_functionOwner, _ownerCanCreate) = await EnqueueOwnerStateAsync(_lane);
            }
        }

        [OneTimeTearDown]
        public async Task TearDown()
        {
            if (_lane is not null)
            {
                await _lane.DisposeAsync();
            }

            if (_role is not null)
            {
                await DropRoleAsync(_role);
            }
        }

        [Test]
        public void It_is_ready_with_a_real_psql() =>
            _environment.Should().BeOfType<DmsEngineEnvironment.Ready>();

        [Test]
        public void It_creates_the_target() =>
            (_result, _target.Exists, _target.AllowsConnections, _stagingLeft)
                .Should()
                .Match<(DmsDataStoreCreateResult, bool, bool, long)>(state =>
                    state.Item1 is DmsDataStoreCreateResult.Created
                    && state.Item2
                    && state.Item3
                    && state.Item4 == 0
                );

        [Test]
        public void It_records_the_login_as_grantor_of_a_SET_only_membership() =>
            _grantByLogin.Should().Be($"{_role}:{_role}:false:false:true");

        [Test]
        public void It_leaves_the_enqueue_function_owned_by_the_enqueue_owner() =>
            _functionOwner.Should().Be(DmsTargetValidator.EnqueueOwnerRoleName);

        [Test]
        public void It_leaves_the_enqueue_owner_without_CREATE_on_dms() => _ownerCanCreate.Should().BeFalse();
    }

    /// <summary>
    /// An existing, locked-down enqueue owner whose <c>ADMIN OPTION</c> only an intermediate role holds, and a
    /// login that is a member of that role without inheritance or <c>SET</c>. <c>GRANT</c> finds no authority
    /// through such a membership, so readiness reports the login <c>NotReady</c> under the enqueue owner probe,
    /// although <c>pg_has_role(…, 'MEMBER WITH ADMIN OPTION')</c> follows it.
    /// </summary>
    [TestFixture]
    public class Given_a_non_superuser_administrator_reaching_ADMIN_OPTION_only_through_a_non_inherited_membership
    {
        private string? _intermediate;
        private string? _role;
        private DmsEngineEnvironment? _environment;
        private (bool MemberWithAdmin, bool Usage) _reach;

        [OneTimeSetUp]
        public async Task Setup()
        {
            RequireConfiguredOrSkip();
            RequirePsqlOrSkip();
            await RequireSuperuserOrSkipAsync();
            await EnsureEnqueueOwnerRoleAsync();

            _intermediate = await CreateRoleAsync("grantholder");
            await ExecuteOnServerAsync(
                $"GRANT {_ownerRole} TO {PostgresqlIdentifiers.Quote(_intermediate)} WITH ADMIN TRUE, SET FALSE, INHERIT FALSE;"
            );
            _role = await CreateAdministratorAsync("noinherit");
            await ExecuteOnServerAsync(
                $"GRANT {PostgresqlIdentifiers.Quote(_intermediate)} TO {PostgresqlIdentifiers.Quote(_role)} WITH INHERIT FALSE, SET FALSE;"
            );

            _environment = await EngineAs(_role).ValidateEnvironmentAsync(default);
            _reach = (
                await ScalarOnServerAsync<bool>(
                    "SELECT pg_catalog.pg_has_role(@login::name, @owner::name, 'MEMBER WITH ADMIN OPTION');",
                    ("login", _role),
                    ("owner", DmsTargetValidator.EnqueueOwnerRoleName)
                ),
                await ScalarOnServerAsync<bool>(
                    "SELECT pg_catalog.pg_has_role(@login::name, @holder::name, 'USAGE');",
                    ("login", _role),
                    ("holder", _intermediate)
                )
            );
        }

        [OneTimeTearDown]
        public async Task TearDown()
        {
            try
            {
                if (_role is not null)
                {
                    await DropRoleAsync(_role);
                }
            }
            finally
            {
                if (_intermediate is not null)
                {
                    await DropRoleAsync(_intermediate);
                }
            }
        }

        [Test]
        public void It_reaches_the_ADMIN_OPTION_as_a_member_but_not_through_inheritance() =>
            _reach.Should().Be((true, false));

        [Test]
        public void It_is_not_ready_naming_the_enqueue_owner() =>
            _environment
                .Should()
                .BeOfType<DmsEngineEnvironment.NotReady>()
                .Which.Reasons.Should()
                .Equal(
                    new DmsReadinessReason(
                        DmsProvisioningFailureCode.AdminPrivilegeMissing,
                        PostgresqlEnvironment.EnqueueOwnerProbe,
                        DmsProvisioningDiagnostic.ForOperation(
                            PostgresqlEnvironment.EnqueueOwnerSetRoleOperation
                        )
                    )
                );
    }

    /// <summary>
    /// A login whose role setting (<c>ALTER ROLE … SET role</c>) makes every session run as another role. That
    /// effective role holds every other prerequisite, including <c>ADMIN OPTION</c> without <c>SET</c> on an
    /// existing enqueue owner, so readiness judged on <c>current_user</c> alone would be ready. The D-16 block
    /// grants <c>SET</c> to <c>SESSION_USER</c>, not to the role that runs the ownership transfers, so readiness
    /// reports the session <c>NotReady</c> under the enqueue owner probe.
    /// </summary>
    [TestFixture]
    public class Given_a_login_whose_role_setting_runs_its_sessions_as_another_role
    {
        private string? _effective;
        private string? _role;
        private DmsEngineEnvironment? _environment;
        private (string SessionUser, string CurrentUser) _session;

        [OneTimeSetUp]
        public async Task Setup()
        {
            RequireConfiguredOrSkip();
            RequirePsqlOrSkip();
            await RequireSuperuserOrSkipAsync();
            await EnsureEnqueueOwnerRoleAsync();

            _effective = await CreateAdministratorAsync("effective");
            await ExecuteOnServerAsync(
                $"GRANT {_ownerRole} TO {PostgresqlIdentifiers.Quote(_effective)} WITH ADMIN TRUE, SET FALSE, INHERIT FALSE;"
            );
            _role = await CreateLoginRoleAsync("sessionrole");
            await ExecuteOnServerAsync(
                $"GRANT {PostgresqlIdentifiers.Quote(_effective)} TO {PostgresqlIdentifiers.Quote(_role)} WITH SET TRUE, INHERIT FALSE; ALTER ROLE {PostgresqlIdentifiers.Quote(_role)} SET role = {PostgresqlIdentifiers.Quote(_effective)};"
            );

            await using (
                NpgsqlConnection connection = await AdminConnectionAs(_role).OpenMaintenanceAsync(default)
            )
            await using (NpgsqlCommand command = new("SELECT session_user, current_user;", connection))
            await using (NpgsqlDataReader reader = await command.ExecuteReaderAsync())
            {
                await reader.ReadAsync();
                _session = (reader.GetString(0), reader.GetString(1));
            }

            _environment = await EngineAs(_role).ValidateEnvironmentAsync(default);
        }

        [OneTimeTearDown]
        public async Task TearDown()
        {
            try
            {
                if (_role is not null)
                {
                    await DropRoleAsync(_role);
                }
            }
            finally
            {
                if (_effective is not null)
                {
                    await DropRoleAsync(_effective);
                }
            }
        }

        [Test]
        public void It_runs_the_logins_sessions_as_the_other_role() =>
            _session.Should().Be((_role!, _effective!));

        [Test]
        public void It_is_not_ready_naming_the_session_user() =>
            _environment
                .Should()
                .BeOfType<DmsEngineEnvironment.NotReady>()
                .Which.Reasons.Should()
                .Equal(
                    new DmsReadinessReason(
                        DmsProvisioningFailureCode.StartupValidationFailed,
                        PostgresqlEnvironment.EnqueueOwnerProbe,
                        DmsProvisioningDiagnostic.ForOperation(
                            PostgresqlEnvironment.EnqueueOwnerSessionUserOperation
                        )
                    )
                );
    }

    /// <summary>
    /// A login that already holds <c>SET</c> on the enqueue owner, so the role block passes, replays the committed
    /// fixture unwrapped (<see cref="Lane.ShapedSql"/>): its ownership transfer has no temporary <c>CREATE</c> on
    /// <c>dms</c>, as in a package built before the grant existed. Readiness accepts the login; the replay fails
    /// with <c>42501</c> and cleanup leaves no target and no staging database.
    /// </summary>
    [TestFixture]
    public class Given_a_non_superuser_administrator_replaying_an_artifact_without_the_temporary_CREATE_grant
    {
        private string? _role;
        private Lane? _lane;
        private DmsEngineEnvironment? _environment;
        private DmsDataStoreCreateResult _result = null!;
        private (bool Exists, uint Oid, bool AllowsConnections) _target;
        private long _stagingLeft;

        [OneTimeSetUp]
        public async Task Setup()
        {
            RequireConfiguredOrSkip();
            RequirePsqlOrSkip();
            await RequireSuperuserOrSkipAsync();
            await EnsureEnqueueOwnerRoleAsync();

            _role = await CreateAdministratorAsync("legacy");
            await ExecuteOnServerAsync(
                $"GRANT {_ownerRole} TO {PostgresqlIdentifiers.Quote(_role)} WITH INHERIT FALSE, SET TRUE;"
            );

            _environment = await EngineAs(_role).ValidateEnvironmentAsync(default);

            _lane = await Lane.BuildAsync(Lane.ShapedSql(), new LaneHooks());
            _result = await _lane.WithEngine(EngineAs(_role)).Service.CreateAsync(_lane.Request, default);
            _target = await _lane.TargetCatalogAsync();
            _stagingLeft = await StagingLeftAsync(_lane);
        }

        [OneTimeTearDown]
        public async Task TearDown()
        {
            if (_lane is not null)
            {
                await _lane.DisposeAsync();
            }

            if (_role is not null)
            {
                await DropRoleAsync(_role);
            }
        }

        [Test]
        public void It_is_ready_with_a_real_psql() =>
            _environment.Should().BeOfType<DmsEngineEnvironment.Ready>();

        [Test]
        public void It_reports_the_missing_privilege_at_the_replay() =>
            _result
                .Should()
                .BeOfType<DmsDataStoreCreateResult.Failure>()
                .Which.Detail.Should()
                .Match<DmsProvisioningFailure>(detail =>
                    detail.Code == DmsProvisioningFailureCode.AdminPrivilegeMissing
                    && detail.Diagnostic.Operation == PsqlRestoreRunner.RestoreStep
                    && detail.Diagnostic.ProviderErrorCode == "42501"
                );

        [Test]
        public void It_leaves_no_target_and_no_staging_database() =>
            (_target.Exists, _stagingLeft).Should().Be((false, 0L));
    }
}
