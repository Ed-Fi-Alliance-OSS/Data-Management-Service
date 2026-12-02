// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

internal static class RelationalWriteRowStatementsDeclarationTestData
{
    public const long RootDocumentId = 6000000001L;
    public const int CollectionItemIdIndex = 0;
    public const int StartedAtIndex = 4;

    private static readonly DbTableModel _tableModel = new DbTableModel(
        new DbTableName(new DbSchemaName("edfi"), "Session"),
        new JsonPathExpression("$", []),
        new TableKey(
            "PK_Session",
            [new DbKeyColumn(new DbColumnName("DocumentId"), ColumnKind.ParentKeyPart)]
        ),
        [
            Column("CollectionItemId", ColumnKind.CollectionKey, new RelationalScalarType(ScalarKind.Int64)),
            Column("DocumentId", ColumnKind.ParentKeyPart, new RelationalScalarType(ScalarKind.Int64)),
            Column("Name", ColumnKind.Scalar, new RelationalScalarType(ScalarKind.String, MaxLength: 30)),
            Column(
                "Amount",
                ColumnKind.Scalar,
                new RelationalScalarType(ScalarKind.Decimal, Decimal: (9, 2)),
                isNullable: true
            ),
            Column(
                "StartedAt",
                ColumnKind.Scalar,
                new RelationalScalarType(ScalarKind.DateTime),
                isNullable: true
            ),
            Column("Untyped", ColumnKind.Scalar, null, isNullable: true),
        ],
        []
    )
    {
        IdentityMetadata = new DbTableIdentityMetadata(
            DbTableKind.Root,
            [new DbColumnName("DocumentId")],
            [new DbColumnName("DocumentId")],
            [],
            []
        ),
    };

    public static readonly TableWritePlan Plan = new(
        _tableModel,
        InsertSql: "INSERT INTO edfi.Session VALUES (@CollectionItemId, @DocumentId, @Name, @Amount, @StartedAt, @Untyped)",
        UpdateSql: null,
        DeleteByParentSql: null,
        BulkInsertBatching: new BulkInsertBatchingInfo(100, 6, 2100),
        ColumnBindings:
        [
            new WriteColumnBinding(
                _tableModel.Columns[0],
                new WriteValueSource.Precomputed(),
                "CollectionItemId"
            ),
            new WriteColumnBinding(_tableModel.Columns[1], new WriteValueSource.DocumentId(), "DocumentId"),
            ScalarBinding(_tableModel.Columns[2], "$.name", "Name"),
            ScalarBinding(_tableModel.Columns[3], "$.amount", "Amount"),
            ScalarBinding(_tableModel.Columns[4], "$.startedAt", "StartedAt"),
            new WriteColumnBinding(
                _tableModel.Columns[5],
                new WriteValueSource.Scalar(
                    new JsonPathExpression("$.untyped", []),
                    new RelationalScalarType(ScalarKind.String)
                ),
                "Untyped"
            ),
        ],
        KeyUnificationPlans: [],
        CollectionKeyPreallocationPlan: new CollectionKeyPreallocationPlan(
            new DbColumnName("CollectionItemId"),
            CollectionItemIdIndex
        )
    );

    public const string BatchInsertSql =
        "INSERT INTO edfi.Session VALUES "
        + "(@CollectionItemId_0, @DocumentId_0, @Name_0, @Amount_0, @StartedAt_0, @Untyped_0), "
        + "(@CollectionItemId_1, @DocumentId_1, @Name_1, @Amount_1, @StartedAt_1, @Untyped_1)";

    /// <summary>A row with a fresh collection key, which the inserting statement takes from the sequence.</summary>
    public static RelationalWriteMergedTableRow Row(string? name, decimal? amount, DateTime? startedAt) =>
        Row(FlattenedWriteValue.UnresolvedCollectionItemId.Create(), name, amount, startedAt);

    public static RelationalWriteMergedTableRow Row(
        FlattenedWriteValue collectionItemId,
        string? name,
        decimal? amount,
        DateTime? startedAt
    )
    {
        FlattenedWriteValue[] values =
        [
            collectionItemId,
            FlattenedWriteValue.UnresolvedRootDocumentId.Instance,
            new FlattenedWriteValue.Literal(name),
            new FlattenedWriteValue.Literal(amount),
            new FlattenedWriteValue.Literal(startedAt),
            new FlattenedWriteValue.Literal(name),
        ];

        return new RelationalWriteMergedTableRow(values, values);
    }

    public static RelationalWriteCollectionItemIdBindings ItemIds(
        params RelationalWriteMergedTableRow[] rows
    ) =>
        RelationalWriteCollectionItemIdBindings.Create(
            SqlDialect.Mssql,
            new RelationalWriteMergeResult(
                [new RelationalWriteMergedTableState(Plan, [], rows)],
                supportsGuardedNoOp: true
            )
        );

    public static RelationalCommand BuildRowCommand(
        RelationalWriteMergedTableRow row,
        ImmutableArray<int> omittedBindingIndexes = default,
        string? sql = null
    ) =>
        RelationalWriteRowStatements.BuildRowCommand(
            Plan,
            sql ?? Plan.InsertSql,
            row,
            new RelationalWriteRootDocumentIdSource.Bound(RootDocumentId),
            ItemIds(row),
            omittedBindingIndexes
        );

    public static RelationalCommand BuildBatchCommand(params RelationalWriteMergedTableRow[] rows) =>
        RelationalWriteRowStatements.BuildBatchCommand(
            BatchInsertSql,
            Plan,
            rows,
            0,
            rows.Length,
            new RelationalWriteRootDocumentIdSource.Bound(RootDocumentId),
            ItemIds(rows)
        );

    /// <summary>
    /// Binds a command's parameters to real <see cref="SqlParameter"/> instances, the way the write session
    /// does: name, value, then the configurator.
    /// </summary>
    public static Dictionary<string, (SqlDbType, int, byte, byte)> Declarations(RelationalCommand command)
    {
        using var sqlCommand = new SqlCommand();
        Dictionary<string, (SqlDbType, int, byte, byte)> declarations = new(StringComparer.Ordinal);

        foreach (var parameter in command.Parameters)
        {
            var sqlParameter = sqlCommand.CreateParameter();
            sqlParameter.ParameterName = parameter.Name;
            sqlParameter.Value = parameter.Value ?? DBNull.Value;
            parameter.ConfigureParameter?.Invoke(sqlParameter);
            declarations[parameter.Name] = (
                sqlParameter.SqlDbType,
                sqlParameter.Size,
                sqlParameter.Precision,
                sqlParameter.Scale
            );
        }

        return declarations;
    }

    private static DbColumnModel Column(
        string name,
        ColumnKind kind,
        RelationalScalarType? scalarType,
        bool isNullable = false
    ) => new(new DbColumnName(name), kind, scalarType, isNullable, null, null, new ColumnStorage.Stored());

    private static WriteColumnBinding ScalarBinding(
        DbColumnModel column,
        string path,
        string parameterName
    ) =>
        new(
            column,
            new WriteValueSource.Scalar(new JsonPathExpression(path, []), column.ScalarType!),
            parameterName
        );
}

/// <summary>
/// SQL Server declares every bound row parameter from its column, so a short value, a long value and a null
/// declare the same type and the write batch reuses one cached plan.
/// </summary>
[TestFixture]
[Parallelizable]
public class Given_Relational_Write_Row_Statement_Parameter_Declarations
{
    private static readonly DateTime _startedAt = new(2026, 12, 2, 8, 30, 0, DateTimeKind.Utc);

    private static readonly (SqlDbType, int, byte, byte) _name = (SqlDbType.NVarChar, 30, 0, 0);
    private static readonly (SqlDbType, int, byte, byte) _amount = (SqlDbType.Decimal, 0, 9, 2);
    private static readonly (SqlDbType, int, byte, byte) _startedAtDeclaration = (
        SqlDbType.DateTime2,
        0,
        0,
        7
    );
    private static readonly (SqlDbType, int, byte, byte) _documentId = (SqlDbType.BigInt, 0, 0, 0);

    private static RelationalWriteMergedTableRow ShortRow() =>
        RelationalWriteRowStatementsDeclarationTestData.Row("a", 1m, _startedAt);

    private static RelationalWriteMergedTableRow LongRow() =>
        RelationalWriteRowStatementsDeclarationTestData.Row(new string('n', 30), 1234567.891m, _startedAt);

    private static RelationalWriteMergedTableRow NullRow() =>
        RelationalWriteRowStatementsDeclarationTestData.Row(null, null, null);

    [Test]
    public void It_declares_single_row_parameters_from_their_columns_whatever_the_values()
    {
        foreach (var row in new[] { ShortRow(), LongRow(), NullRow() })
        {
            var declarations = RelationalWriteRowStatementsDeclarationTestData.Declarations(
                RelationalWriteRowStatementsDeclarationTestData.BuildRowCommand(row)
            );

            declarations["@DocumentId"].Should().Be(_documentId);
            declarations["@Name"].Should().Be(_name);
            declarations["@Amount"].Should().Be(_amount);
            declarations["@StartedAt"].Should().Be(_startedAtDeclaration);
        }
    }

    [Test]
    public void It_declares_batch_parameters_from_their_columns_whatever_the_values()
    {
        var shortThenNull = RelationalWriteRowStatementsDeclarationTestData.Declarations(
            RelationalWriteRowStatementsDeclarationTestData.BuildBatchCommand(ShortRow(), NullRow())
        );
        var longThenShort = RelationalWriteRowStatementsDeclarationTestData.Declarations(
            RelationalWriteRowStatementsDeclarationTestData.BuildBatchCommand(LongRow(), ShortRow())
        );

        // The untyped fixture column is still inferred from its value, so it is left out of the comparison.
        Typed(longThenShort).Should().Equal(Typed(shortThenNull));

        foreach (var rowIndex in new[] { 0, 1 })
        {
            shortThenNull[$"@DocumentId_{rowIndex}"].Should().Be(_documentId);
            shortThenNull[$"@Name_{rowIndex}"].Should().Be(_name);
            shortThenNull[$"@Amount_{rowIndex}"].Should().Be(_amount);
            shortThenNull[$"@StartedAt_{rowIndex}"].Should().Be(_startedAtDeclaration);
        }
    }

    private static Dictionary<string, (SqlDbType, int, byte, byte)> Typed(
        Dictionary<string, (SqlDbType, int, byte, byte)> declarations
    ) =>
        declarations
            .Where(declaration => !declaration.Key.StartsWith("@Untyped", StringComparison.Ordinal))
            .ToDictionary(declaration => declaration.Key, declaration => declaration.Value);

    [Test]
    public void It_binds_nothing_for_an_inlined_collection_key()
    {
        var rowCommand = RelationalWriteRowStatementsDeclarationTestData.BuildRowCommand(ShortRow());
        var batchCommand = RelationalWriteRowStatementsDeclarationTestData.BuildBatchCommand(
            ShortRow(),
            NullRow()
        );

        rowCommand
            .Parameters.Should()
            .NotContain(parameter => parameter.Name.StartsWith("@CollectionItemId"));
        batchCommand
            .Parameters.Should()
            .NotContain(parameter => parameter.Name.StartsWith("@CollectionItemId"));
        rowCommand.CommandText.Should().Contain("NEXT VALUE FOR [dms].[CollectionItemIdSequence]");
    }

    [Test]
    public void It_binds_nothing_for_an_omitted_binding()
    {
        // A reduced statement never references the omitted binding.
        var command = RelationalWriteRowStatementsDeclarationTestData.BuildRowCommand(
            RelationalWriteRowStatementsDeclarationTestData.Row(
                new FlattenedWriteValue.Literal(77L),
                "a",
                1m,
                _startedAt
            ),
            [RelationalWriteRowStatementsDeclarationTestData.StartedAtIndex],
            "UPDATE edfi.Session SET Name = @Name, Amount = @Amount, Untyped = @Untyped "
                + "WHERE CollectionItemId = @CollectionItemId AND DocumentId = @DocumentId"
        );

        command.Parameters.Should().NotContain(parameter => parameter.Name == "@StartedAt");
        RelationalWriteRowStatementsDeclarationTestData.Declarations(command)["@Name"].Should().Be(_name);
    }

    [Test]
    public void It_leaves_a_column_without_a_scalar_type_to_provider_inference()
    {
        var command = RelationalWriteRowStatementsDeclarationTestData.BuildRowCommand(ShortRow());

        command
            .Parameters.Single(parameter => parameter.Name == "@Untyped")
            .ConfigureParameter.Should()
            .BeNull();
    }
}

/// <summary>
/// A row value wider than its column is refused while the session binds the command, before anything runs,
/// and the command allocated for it is disposed.
/// </summary>
[TestFixture]
[Parallelizable]
public class Given_Session_Relational_Command_Factory_With_A_Refused_Parameter
{
    private RecordingSqlParameterDbCommand _dbCommand = null!;
    private Action _createCommand = null!;

    [SetUp]
    public void Setup()
    {
        _dbCommand = new RecordingSqlParameterDbCommand();
        var connection = new RecordingDbConnection(_dbCommand);
        var transaction = new StubDbTransaction(connection);
        var command = RelationalWriteRowStatementsDeclarationTestData.BuildRowCommand(
            RelationalWriteRowStatementsDeclarationTestData.Row(new string('n', 31), 1m, null)
        );

        _createCommand = () =>
            SessionRelationalCommandFactory.CreateCommand(connection, transaction, command);
    }

    [Test]
    public void It_refuses_the_value_naming_the_parameter()
    {
        _createCommand
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*'@Name'*31 UTF-16 code units*declared length of 30*");
    }

    [Test]
    public void It_disposes_the_command_and_executes_nothing()
    {
        _createCommand.Should().Throw<InvalidOperationException>();

        _dbCommand.IsDisposed.Should().BeTrue();
        _dbCommand.ExecutionCount.Should().Be(0);
    }

    /// <summary>A command whose parameters are real <see cref="SqlParameter"/> instances.</summary>
    private sealed class RecordingSqlParameterDbCommand : DbCommand
    {
        private readonly SqlCommand _parameterOwner = new();

        public bool IsDisposed { get; private set; }

        public int ExecutionCount { get; private set; }

        protected override DbConnection? DbConnection { get; set; }

        protected override DbParameterCollection DbParameterCollection => _parameterOwner.Parameters;

        protected override DbTransaction? DbTransaction { get; set; }

        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;

        public override int CommandTimeout { get; set; }

        public override CommandType CommandType { get; set; }

        public override bool DesignTimeVisible { get; set; }

        public override UpdateRowSource UpdatedRowSource { get; set; }

        public override void Cancel() { }

        public override int ExecuteNonQuery() => Execute<int>();

        public override object? ExecuteScalar() => Execute<object?>();

        public override void Prepare() { }

        protected override DbParameter CreateDbParameter() => new SqlParameter();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
            Execute<DbDataReader>();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                IsDisposed = true;
                _parameterOwner.Dispose();
            }

            base.Dispose(disposing);
        }

        private T Execute<T>()
        {
            ExecutionCount++;
            throw new NotSupportedException();
        }
    }

    private sealed class RecordingDbConnection(DbCommand command) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;

        public override string Database => "stub";

        public override string DataSource => "stub";

        public override string ServerVersion => "1.0";

        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

        public override void Close() { }

        public override void Open() { }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            throw new NotSupportedException();

        protected override DbCommand CreateDbCommand() => command;
    }

    private sealed class StubDbTransaction(DbConnection connection) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection DbConnection => connection;

        public override void Commit() => throw new NotSupportedException();

        public override void Rollback() => throw new NotSupportedException();
    }
}
