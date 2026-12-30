// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Frozen;
using System.Data;
using System.Globalization;
using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Core.External.Model;

namespace EdFi.DataManagementService.Backend;

/// <summary>
/// Builds the statements that open, resume and report the stamp of a create. All of them, and the compiled
/// root INSERT, name the stamp's values as <see cref="WriterStamp"/> does;
/// <see cref="Substitutions"/> turns those names into what the database reads.
/// </summary>
internal abstract class WriterStampSql
{
    protected const string DocumentId = "@" + WriterStamp.DocumentIdName;
    protected const string ContentVersion = "@" + WriterStamp.ContentVersionName;
    protected const string StampedAt = "@" + WriterStamp.StampedAtName;

    private static readonly WriterStampSql _pgsql = new PgsqlWriterStampSql();
    private static readonly WriterStampSql _mssql = new MssqlWriterStampSql();

    private readonly ISqlDialect _dialect;

    private WriterStampSql(SqlDialect dialect) => _dialect = SqlDialectFactory.Create(dialect);

    public static WriterStampSql For(SqlDialect dialect) =>
        dialect switch
        {
            SqlDialect.Pgsql => _pgsql,
            SqlDialect.Mssql => _mssql,
            _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, null),
        };

    /// <summary>
    /// The substitutions that keep the names unchanged while a statement's own parameters are renamed.
    /// </summary>
    public static IReadOnlyDictionary<string, string> IdentitySubstitutions { get; } =
        IdentityOf(WriterStamp.Names);

    /// <summary>
    /// What each name stands for in the final command text.
    /// </summary>
    public abstract IReadOnlyDictionary<string, string> Substitutions { get; }

    /// <summary>
    /// Allocates the write's version and timestamp, inserts the document with them, and returns the new
    /// document id.
    /// </summary>
    public RelationalCommand BuildDocumentInsertCommand(
        DocumentUuid documentUuid,
        short resourceKeyId,
        short? createdByOwnershipTokenId
    ) =>
        new(
            DocumentInsertSql,
            [
                new RelationalParameter("@documentUuid", documentUuid.Value),
                new RelationalParameter("@resourceKeyId", resourceKeyId),
                new RelationalParameter(
                    "@createdByOwnershipTokenId",
                    createdByOwnershipTokenId,
                    static parameter => parameter.DbType = DbType.Int16
                ),
            ]
        );

    /// <summary>
    /// Makes the stamp available to a later command of the same create, or returns null when it already is.
    /// </summary>
    public abstract RelationalCommand? BuildResumeCommand(DocumentUuid documentUuid);

    /// <summary>
    /// Reports the version and projection outcome of a created document. Nothing else can stamp a document
    /// that no committed row references, so the allocated version is the stored one.
    /// </summary>
    public RelationalCommand BuildCreatedDocumentObservationCommand()
    {
        var work = _dialect.QualifyTable(new DbTableName(new DbSchemaName("dms"), "DocumentProjectionWork"));

        return new(
            string.Create(
                CultureInfo.InvariantCulture,
                $"""
                SELECT
                    {ContentVersion} AS {Quote("ContentVersion")},
                    CASE
                        WHEN EXISTS (
                            SELECT 1
                            FROM {work} work
                            WHERE work.{Quote("DocumentId")} = {DocumentId}
                              AND work.{Quote("RequiredContentVersion")} >= {ContentVersion}
                        )
                        THEN {(int)DocumentCacheEnqueueOutcome.AlreadySatisfied}
                        ELSE {(int)DocumentCacheEnqueueOutcome.NoWorkQueued}
                    END AS {Quote("DocumentCacheEnqueueOutcome")};
                """
            ),
            []
        );
    }

    protected abstract string DocumentInsertSql { get; }

    protected string Quote(string identifier) => _dialect.QuoteIdentifier(identifier);

    protected static FrozenDictionary<string, string> IdentityOf(IEnumerable<string> names) =>
        names.ToFrozenDictionary(
            static name => name,
            static name => "@" + name,
            StringComparer.OrdinalIgnoreCase
        );

    /// <summary>
    /// The values live in the transaction-local settings that also are the marker for the triggers.
    /// </summary>
    private sealed class PgsqlWriterStampSql() : WriterStampSql(SqlDialect.Pgsql)
    {
        private const string NextVersion = """nextval('"dms"."ChangeVersionSequence"')""";

        public override IReadOnlyDictionary<string, string> Substitutions { get; } =
            new Dictionary<string, string>
            {
                [WriterStamp.DocumentIdName] = PgsqlWriterStampMarker.DocumentIdSql,
                [WriterStamp.ContentVersionName] = PgsqlWriterStampMarker.ContentVersionSql,
                [WriterStamp.StampedAtName] = "now()",
            }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

        protected override string DocumentInsertSql { get; } = $"""
            INSERT INTO "dms"."Document" ("DocumentUuid", "ResourceKeyId", "CreatedByOwnershipTokenId", "ContentVersion")
            VALUES (@documentUuid, @resourceKeyId, @createdByOwnershipTokenId, {NextVersion})
            RETURNING "DocumentId",
                {PgsqlWriterStampMarker.BuildSet("\"DocumentId\"", "\"ContentVersion\"")};
            """;

        public override RelationalCommand? BuildResumeCommand(DocumentUuid documentUuid) => null;
    }

    /// <summary>
    /// The values live in batch variables. The marker for the triggers is separate, in the session context.
    /// </summary>
    private sealed class MssqlWriterStampSql() : WriterStampSql(SqlDialect.Mssql)
    {
        private const string NextVersion = "NEXT VALUE FOR [dms].[ChangeVersionSequence]";

        public override IReadOnlyDictionary<string, string> Substitutions { get; } =
            IdentityOf([.. WriterStamp.Names, .. MssqlWriterStampMarker.WriterVariableNames]);

        protected override string DocumentInsertSql { get; } = $"""
            DECLARE {DocumentId} bigint,
                {ContentVersion} bigint = {NextVersion},
                {StampedAt} datetime2(7) = sysutcdatetime();
            INSERT INTO [dms].[Document] ([DocumentUuid], [ResourceKeyId], [CreatedByOwnershipTokenId], [ContentVersion])
            VALUES (@documentUuid, @resourceKeyId, @createdByOwnershipTokenId, {ContentVersion});
            SET {DocumentId} = SCOPE_IDENTITY();
            {MssqlWriterStampMarker.BuildSet(DocumentId)}
            SELECT {DocumentId};
            """;

        public override RelationalCommand BuildResumeCommand(DocumentUuid documentUuid) =>
            new(
                $"""
                DECLARE {DocumentId} bigint, {ContentVersion} bigint, {StampedAt} datetime2(7) = sysutcdatetime();
                SELECT {DocumentId} = [DocumentId], {ContentVersion} = [ContentVersion]
                FROM [dms].[Document]
                WHERE [DocumentUuid] = @documentUuid;
                """,
                [new RelationalParameter("@documentUuid", documentUuid.Value)]
            );
    }
}
