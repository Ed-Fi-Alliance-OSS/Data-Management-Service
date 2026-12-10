// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using EdFi.DataManagementService.Backend.Composite;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Core.External.Model;

namespace EdFi.DataManagementService.Backend;

public interface IRelationalWriteTargetLookupService
{
    /// <summary>
    /// Resolves a descriptor POST target by descriptor identity through
    /// <see cref="RelationalWriteTargetLookupSupport.ResolveDescriptorForPostAsync"/>.
    /// </summary>
    Task<RelationalWriteTargetLookupResult> ResolveDescriptorForPostAsync(
        MappingSet mappingSet,
        QualifiedResourceName resource,
        string descriptorUri,
        DocumentUuid candidateDocumentUuid,
        CancellationToken cancellationToken = default
    );

    Task<RelationalWriteTargetLookupResult> ResolveForPutAsync(
        MappingSet mappingSet,
        QualifiedResourceName resource,
        DocumentUuid documentUuid,
        CancellationToken cancellationToken = default
    );
}

internal sealed class RelationalWriteTargetLookupService(IRelationalCommandExecutor commandExecutor)
    : IRelationalWriteTargetLookupService
{
    private readonly IRelationalCommandExecutor _commandExecutor = commandExecutor
        ?? throw new ArgumentNullException(nameof(commandExecutor));

    public Task<RelationalWriteTargetLookupResult> ResolveDescriptorForPostAsync(
        MappingSet mappingSet,
        QualifiedResourceName resource,
        string descriptorUri,
        DocumentUuid candidateDocumentUuid,
        CancellationToken cancellationToken = default
    )
    {
        return RelationalWriteTargetLookupSupport.ResolveDescriptorForPostAsync(
            _commandExecutor,
            mappingSet,
            resource,
            descriptorUri,
            candidateDocumentUuid,
            cancellationToken
        );
    }

    public Task<RelationalWriteTargetLookupResult> ResolveForPutAsync(
        MappingSet mappingSet,
        QualifiedResourceName resource,
        DocumentUuid documentUuid,
        CancellationToken cancellationToken = default
    )
    {
        return RelationalWriteTargetLookupSupport.ResolveForPutAsync(
            _commandExecutor,
            mappingSet,
            resource,
            documentUuid,
            cancellationToken
        );
    }
}

internal static class RelationalWriteTargetLookupSupport
{
    private const string ResourceKeyIdParameterName = "@resourceKeyId";
    private const string DocumentUuidParameterName = "@documentUuid";
    private const string DescriptorUriParameterName = "@descriptorUri";
    private const string RootLinkAlias = "nk";

    /// <summary>
    /// Builds the POST captured target from the resource's own natural key: a predicate over the aliased
    /// <c>dms.Document</c> row <c>d</c>, and on SQL Server a lookup source that the capture reads ahead of
    /// <c>dms.Document</c>. One scalar subselect reads the root table's <c>DocumentId</c> through the
    /// <c>UX_&lt;R&gt;_NK</c> columns, filtered to the request's resource key. Descriptor parts compare the
    /// stored <c>int DescriptorId</c> through a lowered-URI descriptor lookup; each identity reference compares
    /// its <c>_DocumentId</c> FK through a lookup of the referenced root or abstract identity table. Every
    /// level is a scalar subselect, so a key that admits more than one row fails the statement instead of
    /// silently picking one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// On PostgreSQL, and for a key of scalars only, the predicate holds the whole lookup inline,
    /// <c>d.DocumentId = (&lt;root subselect&gt;) AND d.ResourceKeyId = @resourceKeyId</c>, carries every
    /// parameter, and there is no lookup source.
    /// </para>
    /// <para>
    /// On SQL Server, when the key holds a reference or a descriptor, the source chains each lookup as a
    /// one-row derived table with <c>CROSS APPLY</c>, in dependency order, and ends with the root subselect as
    /// <c>nk</c>: <c>&lt;lookups&gt; CROSS APPLY (SELECT (&lt;root subselect&gt;) AS [DocumentId]) nk</c>. It
    /// carries every <c>@nkN</c> parameter. The predicate is
    /// <c>d.[DocumentId] = nk.[DocumentId] AND d.[ResourceKeyId] = @resourceKeyId</c>. Read under
    /// <c>OPTION (FORCE ORDER)</c>, every lookup is resolved before the root is read by one seek on every key
    /// column, and the capture stays one statement.
    /// </para>
    /// <para>
    /// A value no stored row can hold binds nothing and yields the no-match predicate with no source. Both
    /// commands carry their own parameters, so the composite rewriter can rename them separately.
    /// </para>
    /// </remarks>
    public static (RelationalCommand Predicate, RelationalCommand? LookupSource) BuildNaturalKeyCaptureTarget(
        MappingSet mappingSet,
        ResourceWritePlan writePlan,
        DocumentIdentity documentIdentity
    )
    {
        ArgumentNullException.ThrowIfNull(mappingSet);
        ArgumentNullException.ThrowIfNull(writePlan);
        ArgumentNullException.ThrowIfNull(documentIdentity);

        var resource = writePlan.Model.Resource;
        var resourceKeyId = RelationalWriteSupport.GetResourceKeyIdOrThrow(mappingSet, resource);
        var builder = new NaturalKeyCapturePredicateBuilder(
            mappingSet,
            writePlan.Model.DocumentReferenceBindings,
            RelationalWriteSupport.GetOwnNaturalKeyProbeOrThrow(mappingSet, resource),
            documentIdentity
        );
        RelationalParameter resourceKeyIdParameter = new(ResourceKeyIdParameterName, resourceKeyId);
        var resourceKeyPredicate =
            $" AND {builder.Column("d", "ResourceKeyId")} = {ResourceKeyIdParameterName}";

        if (!builder.TryBuildRootSubselect(out var rootSubselect))
        {
            return (
                new RelationalCommand(
                    $"{builder.Column("d", "DocumentId")} IS NULL{resourceKeyPredicate}",
                    [resourceKeyIdParameter]
                ),
                null
            );
        }

        if (builder.LookupChainSql is not { } lookupChainSql)
        {
            return (
                new RelationalCommand(
                    $"{builder.Column("d", "DocumentId")} = {rootSubselect}{resourceKeyPredicate}",
                    [.. builder.Parameters, resourceKeyIdParameter]
                ),
                null
            );
        }

        var documentIdColumn = NaturalKeyCapturePredicateBuilder.QuoteIdentifier(
            mappingSet.Key.Dialect,
            "DocumentId"
        );

        return (
            new RelationalCommand(
                $"{builder.Column("d", "DocumentId")} = {builder.Column(RootLinkAlias, "DocumentId")}"
                    + resourceKeyPredicate,
                [resourceKeyIdParameter]
            ),
            new RelationalCommand(
                $"{lookupChainSql}\nCROSS APPLY (SELECT {rootSubselect} AS {documentIdColumn}) {RootLinkAlias}",
                builder.Parameters
            )
        );
    }

    /// <summary>
    /// Appends the POST captured-target statement for <paramref name="documentIdentity"/> to
    /// <paramref name="builder"/>: the natural-key capture target from
    /// <see cref="BuildNaturalKeyCaptureTarget"/>, with the parameters of its lookup source and of its
    /// predicate renamed for the composite command at the builder's next ordinal. Their parameters are
    /// disjoint, so each is rewritten on its own; the source's come first. The composite first phase and the
    /// database tests both capture through this method, so the tests run the statement production runs.
    /// Returns the capture statement's ordinal.
    /// </summary>
    public static int AppendNaturalKeyCaptureTarget(
        RelationalCompositeCommandBuilder builder,
        MappingSet mappingSet,
        ResourceWritePlan writePlan,
        DocumentIdentity documentIdentity
    )
    {
        ArgumentNullException.ThrowIfNull(builder);

        var (predicate, lookupSource) = BuildNaturalKeyCaptureTarget(mappingSet, writePlan, documentIdentity);
        var ordinal = builder.NextOrdinal;
        var rewrittenSource = lookupSource is null
            ? null
            : RelationalCompositeStatementRewriter.Rewrite(lookupSource, builder.Allocator, ordinal);
        var rewrittenPredicate = RelationalCompositeStatementRewriter.Rewrite(
            predicate,
            builder.Allocator,
            ordinal
        );

        return builder.AppendCaptureTarget(
            rewrittenPredicate.Sql,
            [.. rewrittenSource?.Parameters ?? [], .. rewrittenPredicate.Parameters],
            rewrittenSource?.Sql
        );
    }

    /// <summary>
    /// Builds the target predicate over the aliased <c>dms.Document</c> row <c>d</c> for a composite
    /// captured-target statement addressing a document by its external id, matching
    /// <see cref="ResolveForPutAsync"/>'s document-uuid-and-resource lookup semantics. PUT and DELETE both
    /// address their target this way, so they capture through the same predicate.
    /// </summary>
    public static RelationalCommand BuildDocumentUuidCaptureTargetPredicate(
        MappingSet mappingSet,
        QualifiedResourceName resource,
        DocumentUuid documentUuid
    )
    {
        ArgumentNullException.ThrowIfNull(mappingSet);

        var resourceKeyId = RelationalWriteSupport.GetResourceKeyIdOrThrow(mappingSet, resource);
        var predicateSql = mappingSet.Key.Dialect switch
        {
            SqlDialect.Pgsql => """d."DocumentUuid" = @documentUuid AND d."ResourceKeyId" = @resourceKeyId""",
            SqlDialect.Mssql => "d.[DocumentUuid] = @documentUuid AND d.[ResourceKeyId] = @resourceKeyId",
            _ => throw new NotSupportedException(
                $"Relational document-uuid capture predicate does not support SQL dialect '{mappingSet.Key.Dialect}'."
            ),
        };

        return new RelationalCommand(
            predicateSql,
            [
                new RelationalParameter(DocumentUuidParameterName, documentUuid.Value),
                new RelationalParameter(ResourceKeyIdParameterName, resourceKeyId),
            ]
        );
    }

    /// <summary>
    /// Resolves a descriptor POST target by descriptor identity: the lowered whole URI and the descriptor's
    /// own resource key, folded exactly as <c>UX_Descriptor_UriLowered_ResourceKeyId</c> folds them, so the
    /// engine decides which casings (and, on SQL Server, which collation aliases) name the existing
    /// descriptor. The probe projects both <c>DescriptorId</c> and the owning <c>DocumentId</c>; the result
    /// carries only <c>DocumentId</c>, because every lock, update, cache and restamp is document-keyed. More
    /// than one matching row fails the lookup instead of picking one.
    /// </summary>
    public static async Task<RelationalWriteTargetLookupResult> ResolveDescriptorForPostAsync(
        IRelationalCommandExecutor commandExecutor,
        MappingSet mappingSet,
        QualifiedResourceName resource,
        string descriptorUri,
        DocumentUuid candidateDocumentUuid,
        CancellationToken cancellationToken = default
    )
    {
        var existingDocument = await ProbeDescriptorAsync(
            commandExecutor,
            mappingSet,
            resource,
            descriptorUri,
            cancellationToken
        );

        return existingDocument is null
            ? new RelationalWriteTargetLookupResult.CreateNew(candidateDocumentUuid)
            : new RelationalWriteTargetLookupResult.ExistingDocument(
                existingDocument.DocumentId,
                existingDocument.DocumentUuid,
                existingDocument.ObservedContentVersion
            );
    }

    /// <summary>
    /// Runs the same descriptor identity probe as <see cref="ResolveDescriptorForPostAsync"/> and returns the
    /// owning <c>DocumentId</c> of the descriptor the database identifies with <paramref name="descriptorUri"/>,
    /// or <see langword="null"/> when none does. The descriptor PUT identity guard uses it for its verdict.
    /// </summary>
    public static async Task<long?> TryResolveDescriptorDocumentIdAsync(
        IRelationalCommandExecutor commandExecutor,
        MappingSet mappingSet,
        QualifiedResourceName resource,
        string descriptorUri,
        CancellationToken cancellationToken = default
    )
    {
        var existingDocument = await ProbeDescriptorAsync(
            commandExecutor,
            mappingSet,
            resource,
            descriptorUri,
            cancellationToken
        );

        return existingDocument?.DocumentId;
    }

    private static Task<ResolvedExistingDocument?> ProbeDescriptorAsync(
        IRelationalCommandExecutor commandExecutor,
        MappingSet mappingSet,
        QualifiedResourceName resource,
        string descriptorUri,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(commandExecutor);
        ArgumentNullException.ThrowIfNull(mappingSet);
        ArgumentNullException.ThrowIfNull(descriptorUri);

        return ExecuteLookupAsync(
            commandExecutor,
            BuildDescriptorTargetProbeCommand(mappingSet, resource, descriptorUri),
            $"descriptor resource '{RelationalWriteSupport.FormatResource(resource)}' and the request's descriptor URI",
            cancellationToken
        );
    }

    public static async Task<RelationalWriteTargetLookupResult> ResolveForPutAsync(
        IRelationalCommandExecutor commandExecutor,
        MappingSet mappingSet,
        QualifiedResourceName resource,
        DocumentUuid documentUuid,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(commandExecutor);
        ArgumentNullException.ThrowIfNull(mappingSet);

        var existingDocument = await TryResolveExistingDocumentByDocumentUuidAsync(
            commandExecutor,
            mappingSet,
            resource,
            documentUuid,
            cancellationToken
        );

        return existingDocument is null
            ? new RelationalWriteTargetLookupResult.NotFound()
            : new RelationalWriteTargetLookupResult.ExistingDocument(
                existingDocument.DocumentId,
                existingDocument.DocumentUuid,
                existingDocument.ObservedContentVersion
            );
    }

    private static Task<ResolvedExistingDocument?> TryResolveExistingDocumentByDocumentUuidAsync(
        IRelationalCommandExecutor commandExecutor,
        MappingSet mappingSet,
        QualifiedResourceName resource,
        DocumentUuid documentUuid,
        CancellationToken cancellationToken
    )
    {
        return TryResolveExistingDocumentByDocumentUuidCoreAsync(
            commandExecutor,
            mappingSet,
            resource,
            documentUuid,
            cancellationToken
        );
    }

    private static async Task<ResolvedExistingDocument?> TryResolveExistingDocumentByDocumentUuidCoreAsync(
        IRelationalCommandExecutor commandExecutor,
        MappingSet mappingSet,
        QualifiedResourceName resource,
        DocumentUuid documentUuid,
        CancellationToken cancellationToken
    )
    {
        var resolvedDocument = await RelationalDocumentUuidLookupSupport
            .TryResolveByDocumentUuidAndResourceAsync(
                commandExecutor,
                mappingSet,
                resource,
                documentUuid,
                cancellationToken
            )
            .ConfigureAwait(false);

        return resolvedDocument is null
            ? null
            : new ResolvedExistingDocument(
                resolvedDocument.DocumentId,
                resolvedDocument.DocumentUuid,
                resolvedDocument.ContentVersion
                    ?? throw new InvalidOperationException(
                        $"Relational PUT target lookup for document uuid '{documentUuid.Value}' returned a row without ContentVersion."
                    )
            );
    }

    private static Task<ResolvedExistingDocument?> ExecuteLookupAsync(
        IRelationalCommandExecutor commandExecutor,
        RelationalCommand command,
        string lookupDescription,
        CancellationToken cancellationToken
    )
    {
        return commandExecutor.ExecuteReaderAsync(
            command,
            async (reader, ct) =>
            {
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    return null;
                }

                var resolvedDocument = new ResolvedExistingDocument(
                    reader.GetRequiredFieldValue<long>("DocumentId"),
                    new DocumentUuid(reader.GetRequiredFieldValue<Guid>("DocumentUuid")),
                    reader.GetRequiredFieldValue<long>("ContentVersion")
                );

                if (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    throw new InvalidOperationException(
                        $"Relational write target lookup returned multiple rows for {lookupDescription}."
                    );
                }

                return resolvedDocument;
            },
            cancellationToken
        );
    }

    /// <summary>
    /// Builds the descriptor identity probe over <c>dms.Descriptor</c> joined to its owning
    /// <c>dms.Document</c>, with the capture predicate's URI fold
    /// (<see cref="NaturalKeyCapturePredicateBuilder.BuildDescriptorUriFoldPredicate"/>). The resource key is a
    /// compile-time literal, as in the capture predicate.
    /// </summary>
    private static RelationalCommand BuildDescriptorTargetProbeCommand(
        MappingSet mappingSet,
        QualifiedResourceName resource,
        string descriptorUri
    )
    {
        var dialect = mappingSet.Key.Dialect;
        var probe = mappingSet.DescriptorProbeTarget;
        var resourceKeyId = RelationalWriteSupport
            .GetResourceKeyIdOrThrow(mappingSet, resource)
            .ToString(CultureInfo.InvariantCulture);

        string Quote(string identifier) =>
            NaturalKeyCapturePredicateBuilder.QuoteIdentifier(dialect, identifier);
        string Column(string alias, DbColumnName column) => $"{alias}.{Quote(column.Value)}";

        var uriPredicate = NaturalKeyCapturePredicateBuilder.BuildDescriptorUriFoldPredicate(
            dialect,
            probe,
            "descriptor",
            DescriptorUriParameterName
        );

        return new RelationalCommand(
            $"""
            SELECT
                {Column("descriptor", probe.DescriptorIdColumn)} AS {Quote("DescriptorId")},
                {Column("descriptor", probe.DocumentIdColumn)} AS {Quote("DocumentId")},
                document.{Quote("DocumentUuid")} AS {Quote("DocumentUuid")},
                document.{Quote("ContentVersion")} AS {Quote("ContentVersion")}
            FROM {Quote(probe.DescriptorTable.Schema.Value)}.{Quote(probe.DescriptorTable.Name)} descriptor
            INNER JOIN {Quote("dms")}.{Quote("Document")} document
                ON document.{Quote("DocumentId")} = {Column("descriptor", probe.DocumentIdColumn)}
            WHERE {uriPredicate}
                AND {Column("descriptor", probe.ResourceKeyIdColumn)} = CAST({resourceKeyId} AS smallint)
            """,
            [
                new RelationalParameter(
                    DescriptorUriParameterName,
                    descriptorUri,
                    // Unbounded: the database decides every descriptor identity, including a SQL Server collation
                    // alias longer than any column, so no URI is refused. One declaration keeps one plan.
                    MssqlParameterDeclarations.ForString(null)
                ),
            ]
        );
    }

    private sealed record ResolvedExistingDocument(
        long DocumentId,
        DocumentUuid DocumentUuid,
        long ObservedContentVersion
    );
}
