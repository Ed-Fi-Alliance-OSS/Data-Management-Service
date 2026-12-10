// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections;
using System.Data;
using System.Data.Common;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Core.External.Model;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Npgsql;
using NpgsqlTypes;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Plans.Tests.Unit;

/// <summary>
/// Keyset parameters bound on a direct provider command and on a command that wraps one. The wrapper is
/// a FakeItEasy wrapping fake, the same kind the API timestamp-consistency scenario hands the hydration
/// executor. A wrapped command must bind exactly what the command it wraps binds.
/// </summary>
/// <remarks>
/// The wrapped SQL Server query-keyset case is the DMS-1694 regression: the binder chose the PostgreSQL
/// keyset binding for any command that was not a <see cref="SqlCommand"/>, so a wrapped SQL Server command
/// threw. The selected-page cases are compatibility hardening: selected-page binding already chose its
/// provider by command type before DMS-1694, so a wrapped command was not bound like its provider then
/// either. The single-document cases pin the provider-independent scalar binding, which is unchanged.
/// </remarks>
[TestFixture(SqlDialect.Mssql, false)]
[TestFixture(SqlDialect.Mssql, true)]
[TestFixture(SqlDialect.Pgsql, false)]
[TestFixture(SqlDialect.Pgsql, true)]
public class Given_HydrationBatchBuilder_Keyset_Binding_On_A_Provider_Command(
    SqlDialect dialect,
    bool wrapped
)
{
    private const string BigintArray = "Bigint[]";

    // An untyped scalar: SqlParameter infers Int64 from a long value; NpgsqlParameter leaves Object.
    private DbType UntypedInt64 => dialect is SqlDialect.Mssql ? DbType.Int64 : DbType.Object;

    [Test]
    public void It_binds_a_query_keyset_like_its_provider()
    {
        var bound = Bind(CreateQueryKeyset());

        List<BoundParameter> expected =
        [
            new("@schoolYear", "Int64:2024", UntypedInt64, null),
            new("@offset", "Int64:0", UntypedInt64, null),
            new("@limit", "Int64:25", UntypedInt64, null),
        ];

        if (dialect is SqlDialect.Pgsql)
        {
            // The keyset readers read the carrier through a typed NULL array.
            expected.Add(new("@page_document_ids", "DBNull", DbType.Object, BigintArray));
        }

        bound.Should().Equal(expected);
        bound.Should().Equal(BindDirect(CreateQueryKeyset()));
    }

    [Test]
    public void It_binds_a_single_document_as_one_untyped_scalar()
    {
        var keyset = new PageKeysetSpec.Single(42L);

        var bound = Bind(keyset);

        bound.Should().Equal(new BoundParameter("@DocumentId", "Int64:42", UntypedInt64, null));
        bound.Should().Equal(BindDirect(keyset));
    }

    [Test]
    public void It_binds_a_non_empty_selected_page_in_caller_order()
    {
        var keyset = new PageKeysetSpec.SelectedPage([30L, 10L, 20L]);

        var bound = Bind(keyset);

        BoundParameter expected =
            dialect is SqlDialect.Mssql
                ? new(
                    "@selectedDocumentIdsJson",
                    """String:[{"DocumentId":30,"Ordinal":0},{"DocumentId":10,"Ordinal":1},{"DocumentId":20,"Ordinal":2}]""",
                    DbType.String,
                    "NVarChar/-1"
                )
                : new("@page_document_ids", "Int64[]:30,10,20", DbType.Object, BigintArray);
        bound.Should().Equal(expected);
        bound.Should().Equal(BindDirect(keyset));
    }

    [Test]
    public void It_binds_an_empty_selected_page_like_its_provider()
    {
        var keyset = new PageKeysetSpec.SelectedPage([]);

        var bound = Bind(keyset);

        // SQL Server binds no JSON for an empty page; PostgreSQL binds an empty array, never NULL.
        BoundParameter[] expected =
            dialect is SqlDialect.Mssql
                ? []
                : [new("@page_document_ids", "Int64[]:", DbType.Object, BigintArray)];
        bound.Should().Equal(expected);
        bound.Should().Equal(BindDirect(keyset));
    }

    private IReadOnlyList<BoundParameter> Bind(PageKeysetSpec keyset)
    {
        using DbCommand provider = CreateProviderCommand();
        DbCommand command = wrapped ? A.Fake<DbCommand>(options => options.Wrapping(provider)) : provider;
        HydrationBatchBuilder.AddParameters(command, keyset);
        return Snapshot(provider);
    }

    private IReadOnlyList<BoundParameter> BindDirect(PageKeysetSpec keyset)
    {
        using DbCommand provider = CreateProviderCommand();
        HydrationBatchBuilder.AddParameters(provider, keyset);
        return Snapshot(provider);
    }

    private DbCommand CreateProviderCommand() =>
        dialect is SqlDialect.Mssql ? new SqlCommand() : new NpgsqlCommand();

    private static IReadOnlyList<BoundParameter> Snapshot(DbCommand provider) =>
        [.. provider.Parameters.Cast<DbParameter>().Select(BoundParameter.From)];

    internal static PageKeysetSpec.Query CreateQueryKeyset() =>
        new(
            new PageDocumentIdSqlPlan(
                PageDocumentIdSql: "SELECT r.\"DocumentId\" FROM \"edfi\".\"School\" r WHERE r.\"SchoolYear\" = @schoolYear ORDER BY r.\"DocumentId\" LIMIT @limit OFFSET @offset",
                TotalCountSql: null,
                PageParametersInOrder:
                [
                    new QuerySqlParameter(QuerySqlParameterRole.Filter, "schoolYear"),
                    new QuerySqlParameter(QuerySqlParameterRole.Offset, "offset"),
                    new QuerySqlParameter(QuerySqlParameterRole.Limit, "limit"),
                ],
                TotalCountParametersInOrder: null
            ),
            new Dictionary<string, object?>
            {
                ["schoolYear"] = 2024L,
                ["offset"] = 0L,
                ["limit"] = 25L,
            },
            PageOrderingMode.DocumentId
        );

    /// <summary>
    /// A bound parameter's name, value, <see cref="DbType"/>, and the provider type the binder set
    /// explicitly (<c>null</c> when it set none).
    /// </summary>
    internal sealed record BoundParameter(
        string Name,
        string Value,
        DbType DbType,
        string? ExplicitProviderType
    )
    {
        public static BoundParameter From(DbParameter parameter) =>
            new(
                parameter.ParameterName,
                Describe(parameter.Value),
                parameter.DbType,
                ExplicitType(parameter)
            );

        private static string Describe(object? value) =>
            value switch
            {
                null => "null",
                DBNull => "DBNull",
                long[] ids => $"Int64[]:{string.Join(',', ids)}",
                _ => $"{value.GetType().Name}:{value}",
            };

        private static string? ExplicitType(DbParameter parameter) =>
            parameter switch
            {
                SqlParameter { Size: not 0 } sql => $"{sql.SqlDbType}/{sql.Size}",
                NpgsqlParameter npgsql
                    when npgsql.NpgsqlDbType is not NpgsqlDbType.Unknown && npgsql.Value is DBNull or Array =>
                    DescribeNpgsqlType(npgsql.NpgsqlDbType),
                _ => null,
            };

        // NpgsqlDbType carries no [Flags] attribute, so an array type does not format by name.
        private static string DescribeNpgsqlType(NpgsqlDbType type) =>
            ((int)type & (int)NpgsqlDbType.Array) != 0
                ? $"{(NpgsqlDbType)((int)type & ~(int)NpgsqlDbType.Array)}[]"
                : type.ToString();
    }
}

/// <summary>
/// A command factory whose commands create wrappers around the provider's parameters, such as a profiling
/// decorator. Both hydration executors already know their dialect, so a query keyset binds its planned
/// scalars, plus on PostgreSQL one typed <c>bigint[]</c> keyset array, whatever parameter type the command
/// creates. The PostgreSQL command's collection forwards to a real <see cref="NpgsqlParameterCollection"/>.
/// </summary>
[TestFixture(SqlDialect.Mssql)]
[TestFixture(SqlDialect.Pgsql)]
public class Given_Query_Keyset_Hydration_Through_A_Factory_Of_Wrapped_Parameters(SqlDialect dialect)
{
    public sealed class ReachedExecutionException : Exception;

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_binds_the_planned_scalars_and_reaches_execution(bool consistent)
    {
        using var provider = new NpgsqlCommand();
        DbParameterCollection parameters =
            dialect is SqlDialect.Mssql
                ? new RecordingDbParameterCollection()
                : new ForwardingNpgsqlParameterCollection(provider.Parameters);
        var command = A.Fake<DbCommand>();
        A.CallTo(command)
            .Where(call => call.Method.Name == "get_DbParameterCollection")
            .WithReturnType<DbParameterCollection>()
            .Returns(parameters);
        A.CallTo(command)
            .Where(call => call.Method.Name == "CreateDbParameter")
            .WithReturnType<DbParameter>()
            .ReturnsLazily(() =>
                dialect is SqlDialect.Mssql
                    ? A.Fake<DbParameter>(options => options.Wrapping(new SqlParameter()))
                    : A.Fake<DbParameter>(options => options.Wrapping(new NpgsqlParameter()))
            );
        A.CallTo(command)
            .Where(call => call.Method.Name == "ExecuteDbDataReaderAsync")
            .WithReturnType<Task<DbDataReader>>()
            .Throws(new ReachedExecutionException());

        var plan = HydrationBatchBuilderTestHelper.BuildTestReadPlan(dialect);
        var keyset = Given_HydrationBatchBuilder_Keyset_Binding_On_A_Provider_Command.CreateQueryKeyset();
        var options = new HydrationExecutionOptions(
            IncludeDescriptorProjection: false,
            IncludeDocumentReferenceLookup: false
        );

        Func<Task<HydratedPage>> act = consistent
            ? () =>
                ConsistentHydrationExecutor.ExecuteAsync(
                    _ => command,
                    plan,
                    keyset,
                    dialect,
                    options,
                    CancellationToken.None
                )
            : () =>
                HydrationExecutor.ExecuteAsync(
                    _ => command,
                    plan,
                    keyset,
                    dialect,
                    options,
                    CancellationToken.None
                );

        await act.Should().ThrowAsync<ReachedExecutionException>();

        // An untyped scalar: SqlParameter infers Int64 from a long value; NpgsqlParameter leaves Object.
        var untypedInt64 = dialect is SqlDialect.Mssql ? DbType.Int64 : DbType.Object;
        List<Given_HydrationBatchBuilder_Keyset_Binding_On_A_Provider_Command.BoundParameter> expected =
        [
            new("@schoolYear", "Int64:2024", untypedInt64, null),
            new("@offset", "Int64:0", untypedInt64, null),
            new("@limit", "Int64:25", untypedInt64, null),
        ];

        if (dialect is SqlDialect.Pgsql)
        {
            // Exactly one keyset array, typed bigint[] and bound NULL so the readers read the carrier.
            expected.Add(new("@page_document_ids", "DBNull", DbType.Object, "Bigint[]"));
        }

        IEnumerable<DbParameter> bound =
            dialect is SqlDialect.Mssql
                ? ((RecordingDbParameterCollection)parameters).Items
                : provider.Parameters;
        bound
            .Select(Given_HydrationBatchBuilder_Keyset_Binding_On_A_Provider_Command.BoundParameter.From)
            .Should()
            .Equal(expected);
    }
}

/// <summary>
/// A decorator's parameter collection that forwards to a real <see cref="NpgsqlParameterCollection"/>. The
/// provider collection takes only native parameters, so this adds a native parameter as it is and copies a
/// wrapper's name and value into a new native one; a wrapper cannot carry a provider type.
/// </summary>
internal sealed class ForwardingNpgsqlParameterCollection(NpgsqlParameterCollection inner)
    : DbParameterCollection
{
    private readonly DbParameterCollection _inner = inner;

    public override int Count => _inner.Count;

    public override object SyncRoot => _inner.SyncRoot;

    public override int Add(object value) => _inner.Add(ToNative(value));

    public override void AddRange(Array values)
    {
        foreach (var value in values)
        {
            Add(value);
        }
    }

    public override void Clear() => _inner.Clear();

    public override bool Contains(object value) => _inner.Contains(value);

    public override bool Contains(string value) => _inner.Contains(value);

    public override void CopyTo(Array array, int index) => _inner.CopyTo(array, index);

    public override IEnumerator GetEnumerator() => _inner.GetEnumerator();

    protected override DbParameter GetParameter(int index) => _inner[index];

    protected override DbParameter GetParameter(string parameterName) => _inner[parameterName];

    public override int IndexOf(object value) => _inner.IndexOf(value);

    public override int IndexOf(string parameterName) => _inner.IndexOf(parameterName);

    public override void Insert(int index, object value) => _inner.Insert(index, ToNative(value));

    public override void Remove(object value) => _inner.Remove(value);

    public override void RemoveAt(int index) => _inner.RemoveAt(index);

    public override void RemoveAt(string parameterName) => _inner.RemoveAt(parameterName);

    protected override void SetParameter(int index, DbParameter value) => _inner[index] = ToNative(value);

    protected override void SetParameter(string parameterName, DbParameter value) =>
        _inner[parameterName] = ToNative(value);

    private static NpgsqlParameter ToNative(object? value) =>
        value switch
        {
            NpgsqlParameter native => native,
            DbParameter wrapper => new NpgsqlParameter(wrapper.ParameterName, wrapper.Value ?? DBNull.Value),
            _ => throw new ArgumentException("Expected a DbParameter.", nameof(value)),
        };
}

[TestFixture]
public class Given_HydrationBatchBuilder_Keyset_Binding_On_A_Command_Of_Neither_Provider
{
    private DbCommand _command = null!;

    [SetUp]
    public void Setup()
    {
        _command = A.Fake<DbCommand>();
        A.CallTo(_command)
            .Where(call => call.Method.Name == "CreateDbParameter")
            .WithReturnType<DbParameter>()
            .ReturnsLazily(() => A.Fake<DbParameter>());
    }

    [Test]
    public void It_rejects_a_query_keyset()
    {
        var act = () =>
            HydrationBatchBuilder.AddParameters(
                _command,
                Given_HydrationBatchBuilder_Keyset_Binding_On_A_Provider_Command.CreateQueryKeyset()
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Hydration keyset binding requires a command that creates a SqlParameter or an NpgsqlParameter*"
            );
    }

    [Test]
    public void It_rejects_a_selected_page()
    {
        var act = () => HydrationBatchBuilder.AddParameters(_command, new PageKeysetSpec.SelectedPage([30L]));

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Hydration keyset binding requires a command that creates a SqlParameter or an NpgsqlParameter*"
            );
    }
}
