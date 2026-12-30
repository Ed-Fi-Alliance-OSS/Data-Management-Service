// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.RegularExpressions;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Tests.Common;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Ddl.Tests.Unit;

// ═══════════════════════════════════════════════════════════════════
// Phase 3: Deterministic ordering verification
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_CoreDdlEmitter_With_PgsqlDialect_Emitting_Twice
{
    private string _first = default!;
    private string _second = default!;

    [SetUp]
    public void Setup()
    {
        var emitter = new CoreDdlEmitter(new PgsqlDialect(new PgsqlDialectRules()));
        _first = emitter.Emit();
        _second = emitter.Emit();
    }

    [Test]
    public void It_should_produce_byte_for_byte_identical_output()
    {
        _first.Should().Be(_second);
    }

    [Test]
    public void It_should_produce_non_empty_output()
    {
        _first.Should().NotBeNullOrWhiteSpace();
    }
}

[TestFixture]
public class Given_CoreDdlEmitter_With_MssqlDialect_Emitting_Twice
{
    private string _first = default!;
    private string _second = default!;

    [SetUp]
    public void Setup()
    {
        var emitter = new CoreDdlEmitter(new MssqlDialect(new MssqlDialectRules()));
        _first = emitter.Emit();
        _second = emitter.Emit();
    }

    [Test]
    public void It_should_produce_byte_for_byte_identical_output()
    {
        _first.Should().Be(_second);
    }

    [Test]
    public void It_should_produce_non_empty_output()
    {
        _first.Should().NotBeNullOrWhiteSpace();
    }
}

[TestFixture(SqlDialect.Pgsql)]
[TestFixture(SqlDialect.Mssql)]
public class Given_CoreDdlEmitter_Ordinary_Tables_And_Cdc_Managed_Core_Table_Inventory(SqlDialect dialect)
{
    private IReadOnlyList<DbTableName> _ordinaryCoreTables = default!;
    private IReadOnlyList<DbTableName> _cdcManagedCoreTables = default!;
    private IReadOnlyList<DbTableName> _cdcSourceTables = default!;

    [SetUp]
    public void Setup()
    {
        var sqlDialect = SqlDialectFactory.Create(dialect);
        var coreEmission = new CoreDdlEmitter(sqlDialect).EmitWithMetadata();

        _ordinaryCoreTables = ExtractOrdinaryCoreTables(coreEmission.Sql, dialect);
        _cdcSourceTables = coreEmission.CdcSourceInventory.Select(table => table.TableName).ToArray();
        _cdcManagedCoreTables = CdcDmsManagedTableInventoryBuilder
            .Build(sqlDialect, BuildEmptyModelSet(dialect), coreEmission.CdcSourceInventory)
            .Select(table => table.TableName)
            .ToArray();
    }

    [Test]
    public void It_should_keep_CdcHeartbeat_out_of_ordinary_core_DDL()
    {
        _ordinaryCoreTables
            .Should()
            .NotContain(
                DmsTableNames.CdcHeartbeat,
                "dms.CdcHeartbeat is created only by opt-in CDC provider setup"
            );
    }

    [Test]
    public void It_should_match_every_ordinary_core_table_plus_the_opt_in_CdcHeartbeat_table()
    {
        // Do not exclude any managed core table. CdcHeartbeat is the sole expected delta because
        // provider setup creates it separately from ordinary CoreDdlEmitter DDL.
        var expectedTables = _ordinaryCoreTables.Append(DmsTableNames.CdcHeartbeat);

        _cdcManagedCoreTables
            .Should()
            .BeEquivalentTo(
                expectedTables,
                "CDC over-grant validation must cover ordinary core DDL plus its heartbeat table"
            );
    }

    [Test]
    public void It_should_manage_the_representation_restamp_operation_table_without_making_it_a_CDC_source()
    {
        _ordinaryCoreTables.Should().Contain(DmsTableNames.RepresentationRestampOperation);
        _cdcManagedCoreTables.Should().Contain(DmsTableNames.RepresentationRestampOperation);
        _cdcSourceTables.Should().NotContain(DmsTableNames.RepresentationRestampOperation);
    }

    [Test]
    public void It_should_include_the_physical_marker_only_in_mssql_owned_inventory()
    {
        DbTableName physicalMarker = new(DmsTableNames.DmsSchema, "MssqlPhysicalSchema");

        if (dialect == SqlDialect.Mssql)
        {
            _ordinaryCoreTables.Should().Contain(physicalMarker);
            _cdcManagedCoreTables.Should().Contain(physicalMarker);
        }
        else
        {
            _ordinaryCoreTables.Should().NotContain(physicalMarker);
            _cdcManagedCoreTables.Should().NotContain(physicalMarker);
        }

        _cdcSourceTables.Should().NotContain(physicalMarker);
    }

    private static IReadOnlyList<DbTableName> ExtractOrdinaryCoreTables(string ddl, SqlDialect dialect)
    {
        var tablePattern = dialect switch
        {
            SqlDialect.Pgsql => @"^CREATE TABLE IF NOT EXISTS ""dms""\.""(?<table>[^""]+)""\r?$",
            SqlDialect.Mssql => @"^[ ]*CREATE TABLE \[dms\]\.\[(?<table>[^\]]+)\]\r?$",
            _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, "Unsupported dialect"),
        };

        return Regex
            .Matches(ddl, tablePattern, RegexOptions.Multiline)
            .Select(match => new DbTableName(DmsTableNames.DmsSchema, match.Groups["table"].Value))
            .ToArray();
    }

    private static DerivedRelationalModelSet BuildEmptyModelSet(SqlDialect dialect) =>
        new(
            new EffectiveSchemaInfo("1.0.0", "1.0.0", new string('0', 64), 0, new byte[32], [], []),
            dialect,
            [],
            [],
            [],
            [],
            [],
            []
        );
}

// ═══════════════════════════════════════════════════════════════════
// Phase 4: Snapshot tests – PostgreSQL dialect
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_CoreDdlEmitter_With_PgsqlDialect
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var emitter = new CoreDdlEmitter(new PgsqlDialect(new PgsqlDialectRules()));
        _ddl = emitter.Emit();
    }

    // ── Phased ordering ─────────────────────────────────────────────

    [Test]
    public void It_should_emit_phases_in_correct_order()
    {
        var phase1 = _ddl.IndexOf("Phase 1: Schemas", StringComparison.Ordinal);
        var phase3 = _ddl.IndexOf("Phase 3: Sequences", StringComparison.Ordinal);
        var phase4 = _ddl.IndexOf("Phase 4: Functions", StringComparison.Ordinal);
        var phase5 = _ddl.IndexOf("Phase 5: Tables", StringComparison.Ordinal);
        var phase6 = _ddl.IndexOf("Phase 6: Foreign Keys", StringComparison.Ordinal);
        var phase7 = _ddl.IndexOf("Phase 7: Indexes", StringComparison.Ordinal);
        var phase8 = _ddl.IndexOf("Phase 8: Triggers", StringComparison.Ordinal);
        var phase9 = _ddl.IndexOf("Phase 9: Security and Grants", StringComparison.Ordinal);

        phase1.Should().BeGreaterOrEqualTo(0);
        _ddl.Should().NotContain("Phase 2: Extensions");
        phase3.Should().BeGreaterThan(phase1);
        phase4.Should().BeGreaterThan(phase3);
        phase5.Should().BeGreaterThan(phase4);
        phase6.Should().BeGreaterThan(phase5);
        phase7.Should().BeGreaterThan(phase6);
        phase8.Should().BeGreaterThan(phase7);
        phase9.Should().BeGreaterThan(phase8);
    }

    // ── Schema and sequence ─────────────────────────────────────────

    [Test]
    public void It_should_create_dms_schema()
    {
        _ddl.Should().Contain("CREATE SCHEMA IF NOT EXISTS \"dms\"");
    }

    [Test]
    public void It_should_create_change_version_sequence()
    {
        _ddl.Should().Contain("CREATE SEQUENCE IF NOT EXISTS \"dms\".\"ChangeVersionSequence\"");
    }

    [Test]
    public void It_should_create_collection_item_id_sequence()
    {
        _ddl.Should().Contain("CREATE SEQUENCE IF NOT EXISTS \"dms\".\"CollectionItemIdSequence\"");
    }

    [Test]
    public void It_should_emit_collection_item_id_sequence_before_tables()
    {
        var sequence = _ddl.IndexOf(
            "CREATE SEQUENCE IF NOT EXISTS \"dms\".\"CollectionItemIdSequence\"",
            StringComparison.Ordinal
        );
        var firstTable = _ddl.IndexOf(
            "CREATE TABLE IF NOT EXISTS \"dms\".\"DataStoreIdentity\"",
            StringComparison.Ordinal
        );

        sequence.Should().BeGreaterThan(0);
        sequence.Should().BeLessThan(firstTable);
    }

    // ── Functions ───────────────────────────────────────────────────

    [Test]
    public void It_should_create_throw_error_function()
    {
        _ddl.Should().Contain("CREATE OR REPLACE FUNCTION \"dms\".\"throw_error\"");
    }

    [Test]
    public void It_should_create_get_max_change_version_function()
    {
        _ddl.Should().Contain("CREATE OR REPLACE FUNCTION \"dms\".\"GetMaxChangeVersion\"() RETURNS bigint");
    }

    [Test]
    public void It_should_emit_get_max_change_version_after_change_version_sequence()
    {
        var sequence = _ddl.IndexOf(
            "CREATE SEQUENCE IF NOT EXISTS \"dms\".\"ChangeVersionSequence\"",
            StringComparison.Ordinal
        );
        var function = _ddl.IndexOf("\"dms\".\"GetMaxChangeVersion\"()", StringComparison.Ordinal);

        sequence.Should().BeGreaterThan(0);
        function.Should().BeGreaterThan(sequence);
    }

    [Test]
    public void It_should_emit_get_max_change_version_before_phase_5_tables()
    {
        var function = _ddl.IndexOf("\"dms\".\"GetMaxChangeVersion\"()", StringComparison.Ordinal);
        var phase5 = _ddl.IndexOf("Phase 5: Tables", StringComparison.Ordinal);

        function.Should().BeGreaterThan(0);
        function.Should().BeLessThan(phase5);
    }

    [Test]
    public void It_should_emit_get_max_change_version_first_among_functions()
    {
        var getMax = _ddl.IndexOf("\"dms\".\"GetMaxChangeVersion\"()", StringComparison.Ordinal);
        var throwError = _ddl.IndexOf("\"dms\".\"throw_error\"", StringComparison.Ordinal);

        getMax.Should().BeGreaterThan(0);
        getMax.Should().BeLessThan(throwError);
    }

    [Test]
    public void It_should_bind_get_max_change_version_to_document_content_version_sequence()
    {
        // Document.ContentVersion defaults to nextval('"dms"."ChangeVersionSequence"').
        // GetMaxChangeVersion must read from the same sequence so change-query
        // semantics stay coherent.
        _ddl.Should().Contain("DEFAULT nextval('\"dms\".\"ChangeVersionSequence\"')");
        _ddl.Should().Contain("SELECT last_value FROM \"dms\".\"ChangeVersionSequence\" INTO result;");
    }

    [Test]
    public void It_should_not_emit_user_defined_table_types()
    {
        _ddl.Should().NotContain("CREATE TYPE");
    }

    // ── Tables ──────────────────────────────────────────────────────

    [Test]
    public void It_should_create_data_store_identity_table()
    {
        _ddl.Should().Contain("CREATE TABLE IF NOT EXISTS \"dms\".\"DataStoreIdentity\"");
        _ddl.Should().Contain("\"DataStoreIdentitySingletonId\" smallint NOT NULL");
        _ddl.Should().Contain("\"SourceIdentity\" uuid NOT NULL");
    }

    [Test]
    public void It_should_create_descriptor_table()
    {
        _ddl.Should().Contain("CREATE TABLE IF NOT EXISTS \"dms\".\"Descriptor\"");
    }

    [Test]
    public void It_should_allocate_an_independent_int_descriptor_identity()
    {
        var start = _ddl.IndexOf(
            "CREATE TABLE IF NOT EXISTS \"dms\".\"Descriptor\"",
            StringComparison.Ordinal
        );
        var end = _ddl.IndexOf(";", start, StringComparison.Ordinal);
        var descriptor = _ddl[start..end];

        descriptor.Should().Contain("\"DescriptorId\" int GENERATED ALWAYS AS IDENTITY NOT NULL");
        descriptor.Should().Contain("\"DocumentId\" bigint NOT NULL");
        descriptor.Should().NotContain("DEFAULT nextval");
        descriptor.Split("GENERATED ALWAYS AS IDENTITY", StringSplitOptions.None).Length.Should().Be(2);
    }

    [Test]
    public void It_should_retain_descriptor_version_and_authoritative_timestamp()
    {
        _ddl.Should().Contain("\"ContentVersion\" bigint NOT NULL DEFAULT 0");
        _ddl.Should().Contain("\"ContentLastModifiedAt\" timestamp with time zone NOT NULL DEFAULT now()");
    }

    [Test]
    public void It_should_emit_the_descriptor_creation_timestamp_after_the_last_modified_timestamp()
    {
        _ddl.Should().Contain("\"ContentCreatedAt\" timestamp with time zone NOT NULL DEFAULT now()");

        var columns = DescriptorTableColumnExtractor.ExtractPgColumns(_ddl).ToList();
        columns.IndexOf("ContentCreatedAt").Should().Be(columns.IndexOf("ContentLastModifiedAt") + 1);
    }

    [Test]
    public void It_should_include_resource_key_id_in_descriptor_table()
    {
        // Denormalized from dms.Document so descriptor paging can root on dms.Descriptor.
        DescriptorTableColumnExtractor.ExtractPgColumns(_ddl).Should().Contain("ResourceKeyId");
    }

    [Test]
    public void It_should_create_document_table()
    {
        _ddl.Should().Contain("CREATE TABLE IF NOT EXISTS \"dms\".\"Document\"");
    }

    [Test]
    public void It_should_create_document_with_version_but_without_timestamp()
    {
        _ddl.Should().NotContain("IdentityVersion");
        _ddl.Should().NotContain("IdentityLastModifiedAt");

        var start = _ddl.IndexOf("CREATE TABLE IF NOT EXISTS \"dms\".\"Document\"", StringComparison.Ordinal);
        var end = _ddl.IndexOf(";", start, StringComparison.Ordinal);
        var document = _ddl[start..end];

        document.Should().Contain("\"ContentVersion\" bigint NOT NULL DEFAULT nextval");
        document.Should().NotContain("ContentLastModifiedAt");
        document.Should().NotContain("ContentCreatedAt");
        document.Split("ChangeVersionSequence", StringSplitOptions.None).Length.Should().Be(2);
    }

    [Test]
    public void It_should_create_document_cache_table()
    {
        _ddl.Should().Contain("CREATE TABLE IF NOT EXISTS \"dms\".\"DocumentCache\"");
    }

    [Test]
    public void It_should_emit_content_version_column_on_document_cache_table()
    {
        // Schema-only column for row-level cache freshness. A row in this table
        // is fresh when its ContentVersion matches dms.Document.ContentVersion.
        // LastModifiedAt remains projected payload metadata.
        // Runtime cache reader/writer lands in a follow-on ticket.
        _ddl.Should().Contain("\"ContentVersion\" bigint NOT NULL");
    }

    [Test]
    public void It_should_emit_stream_etag_column_on_document_cache_table()
    {
        _ddl.Should().Contain("\"StreamEtag\" varchar(64) NOT NULL");
        _ddl.Should().NotContain("\"Etag\" varchar(64) NOT NULL");
    }

    [Test]
    public void It_should_emit_the_document_cache_creation_timestamp_after_last_modified_without_a_default()
    {
        var lines = CoreDdlStatements
            .Extract(_ddl, "CREATE TABLE IF NOT EXISTS \"dms\".\"DocumentCache\"")
            .Split('\n')
            .Select(line => line.Trim())
            .ToList();

        var lastModifiedAt = lines.IndexOf("\"LastModifiedAt\" timestamp with time zone NOT NULL,");
        lastModifiedAt.Should().BeGreaterThan(0);
        lines[lastModifiedAt + 1].Should().Be("\"ContentCreatedAt\" timestamp with time zone NOT NULL,");
        lines.Should().Contain("\"ComputedAt\" timestamp with time zone NOT NULL DEFAULT now(),");
        _ddl.Should().NotContain("DF_DocumentCache_ContentCreatedAt");
    }

    [Test]
    public void It_should_create_document_cache_state_table()
    {
        _ddl.Should().Contain("CREATE TABLE IF NOT EXISTS \"dms\".\"DocumentCacheState\"");
        _ddl.Should().Contain("\"StateId\" smallint NOT NULL");
        _ddl.Should().Contain("\"ProjectionLifecycleState\" varchar(16) NOT NULL");
        _ddl.Should().Contain("\"CacheAheadRecoveryRequired\" boolean NOT NULL");
    }

    [Test]
    public void It_should_create_document_projection_work_table()
    {
        _ddl.Should().Contain("CREATE TABLE IF NOT EXISTS \"dms\".\"DocumentProjectionWork\"");
        _ddl.Should().Contain("\"RequiredContentVersion\" bigint NOT NULL");
        _ddl.Should().Contain("\"FirstEnqueuedAt\" timestamp with time zone NOT NULL");
        _ddl.Should().Contain("\"LastEnqueuedAt\" timestamp with time zone NOT NULL");
    }

    [Test]
    public void It_should_create_the_representation_restamp_operation_manifest_table()
    {
        _ddl.Should().Contain("CREATE TABLE IF NOT EXISTS \"dms\".\"RepresentationRestampOperation\"");
        _ddl.Should().Contain("\"OperationId\" uuid NOT NULL");
        _ddl.Should().Contain("\"DataStoreId\" bigint NOT NULL");
        _ddl.Should().Contain("\"ScopeJson\" jsonb NOT NULL");
        _ddl.Should().Contain("\"Reason\" varchar(1024) NOT NULL");
        _ddl.Should()
            .Contain("CONSTRAINT \"PK_RepresentationRestampOperation\" PRIMARY KEY (\"OperationId\")");
        _ddl.Should().Contain("\"ContractVersion\" = 1");
        _ddl.Should().Contain("\"Mode\" IN ('Tracking', 'Disabled')");
        _ddl.Should().Contain("\"State\" IN ('Draft', 'Incomplete', 'Completed')");
        _ddl.Should().Contain("\"PreRestampBoundary\" >= 0");
        _ddl.Should().Contain("\"CommittedDocumentCount\" <= \"PreviewDocumentCount\"");
    }

    [Test]
    public void It_should_create_effective_schema_table()
    {
        _ddl.Should().Contain("CREATE TABLE IF NOT EXISTS \"dms\".\"EffectiveSchema\"");
    }

    [Test]
    public void It_should_create_resource_key_table()
    {
        _ddl.Should().Contain("CREATE TABLE IF NOT EXISTS \"dms\".\"ResourceKey\"");
    }

    [Test]
    public void It_should_create_schema_component_table()
    {
        _ddl.Should().Contain("CREATE TABLE IF NOT EXISTS \"dms\".\"SchemaComponent\"");
    }

    // ── Tables in alphabetical order ────────────────────────────────

    [Test]
    public void It_should_emit_tables_in_alphabetical_order()
    {
        var descriptor = _ddl.IndexOf("\"dms\".\"Descriptor\"", StringComparison.Ordinal);
        var dataStoreIdentity = _ddl.IndexOf("\"dms\".\"DataStoreIdentity\"", StringComparison.Ordinal);
        var document = _ddl.IndexOf("\"dms\".\"Document\"", StringComparison.Ordinal);
        var documentCache = _ddl.IndexOf("\"dms\".\"DocumentCache\"", StringComparison.Ordinal);
        var documentCacheState = _ddl.IndexOf("\"dms\".\"DocumentCacheState\"", StringComparison.Ordinal);
        var documentProjectionWork = _ddl.IndexOf(
            "\"dms\".\"DocumentProjectionWork\"",
            StringComparison.Ordinal
        );
        var effectiveSchema = _ddl.IndexOf("\"dms\".\"EffectiveSchema\"", StringComparison.Ordinal);
        var resourceKey = _ddl.IndexOf("\"dms\".\"ResourceKey\"", StringComparison.Ordinal);
        var schemaComponent = _ddl.IndexOf("\"dms\".\"SchemaComponent\"", StringComparison.Ordinal);

        dataStoreIdentity.Should().BeLessThan(descriptor);
        descriptor.Should().BeLessThan(document);
        document.Should().BeLessThan(documentCache);
        documentCache.Should().BeLessThan(documentCacheState);
        documentCacheState.Should().BeLessThan(documentProjectionWork);
        documentProjectionWork.Should().BeLessThan(effectiveSchema);
        effectiveSchema.Should().BeLessThan(resourceKey);
        resourceKey.Should().BeLessThan(schemaComponent);
    }

    // ── PG-specific column types ────────────────────────────────────

    [Test]
    public void It_should_use_pg_identity_type_for_document_id()
    {
        _ddl.Should().Contain("bigint GENERATED ALWAYS AS IDENTITY");
    }

    [Test]
    public void It_should_use_uuid_type()
    {
        _ddl.Should().Contain("uuid NOT NULL");
    }

    [Test]
    public void It_should_use_bytea_type_for_resource_key_seed_hash()
    {
        _ddl.Should().Contain("\"ResourceKeySeedHash\" bytea NOT NULL");
    }

    [Test]
    public void It_should_use_jsonb_type_for_document_json()
    {
        _ddl.Should().Contain("\"DocumentJson\" jsonb NOT NULL");
    }

    [Test]
    public void It_should_use_boolean_type_for_is_extension_project()
    {
        _ddl.Should().Contain("\"IsExtensionProject\" boolean NOT NULL");
    }

    [Test]
    public void It_should_use_varchar_type()
    {
        _ddl.Should().Contain("varchar(");
    }

    [Test]
    public void It_should_use_timestamp_with_time_zone_type()
    {
        _ddl.Should().Contain("timestamp with time zone");
    }

    // ── PG-specific defaults ────────────────────────────────────────

    [Test]
    public void It_should_use_nextval_for_sequence_defaults()
    {
        _ddl.Should().Contain("nextval('\"dms\".\"ChangeVersionSequence\"')");
    }

    [Test]
    public void It_should_use_now_for_timestamp_defaults()
    {
        _ddl.Should().Contain("DEFAULT now()");
    }

    // ── Primary keys ────────────────────────────────────────────────

    [Test]
    public void It_should_have_named_pk_for_data_store_identity()
    {
        _ddl.Should()
            .Contain("CONSTRAINT \"PK_DataStoreIdentity\" PRIMARY KEY (\"DataStoreIdentitySingletonId\")");
    }

    [Test]
    public void It_should_have_named_pk_for_descriptor()
    {
        _ddl.Should().Contain("CONSTRAINT \"PK_Descriptor\" PRIMARY KEY (\"DescriptorId\")");
    }

    [Test]
    public void It_should_keep_a_unique_descriptor_document_association()
    {
        _ddl.Should().Contain("ADD CONSTRAINT \"UX_Descriptor_DocumentId\" UNIQUE (\"DocumentId\")");
    }

    [Test]
    public void It_should_have_named_pk_for_document()
    {
        _ddl.Should().Contain("CONSTRAINT \"PK_Document\" PRIMARY KEY (\"DocumentId\")");
    }

    [Test]
    public void It_should_have_named_pk_for_document_cache()
    {
        _ddl.Should().Contain("CONSTRAINT \"PK_DocumentCache\" PRIMARY KEY (\"DocumentId\")");
    }

    [Test]
    public void It_should_have_named_pk_for_document_cache_state()
    {
        _ddl.Should().Contain("CONSTRAINT \"PK_DocumentCacheState\" PRIMARY KEY (\"StateId\")");
    }

    [Test]
    public void It_should_have_named_pk_for_document_projection_work()
    {
        _ddl.Should().Contain("CONSTRAINT \"PK_DocumentProjectionWork\" PRIMARY KEY (\"DocumentId\")");
    }

    [Test]
    public void It_should_have_composite_pk_for_schema_component()
    {
        _ddl.Should()
            .Contain(
                "CONSTRAINT \"PK_SchemaComponent\" PRIMARY KEY (\"EffectiveSchemaHash\", \"ProjectEndpointName\")"
            );
    }

    [Test]
    public void It_should_not_contain_clustered_keyword()
    {
        _ddl.Should().NotContain("CLUSTERED");
    }

    // ── UNIQUE constraints ──────────────────────────────────────────

    [Test]
    public void It_should_not_emit_obsolete_descriptor_uri_indexes()
    {
        _ddl.Should().NotContain("UX_Descriptor_ResourceKeyId_Uri");
        _ddl.Should().NotContain("UX_Descriptor_Uri_Discriminator");
        _ddl.Should().NotContain("IX_Descriptor_Discriminator_ContentVersion");
    }

    [Test]
    public void It_should_have_unique_on_pinned_lowered_whole_uri_and_resource_key()
    {
        _ddl.Should()
            .Contain(
                "CREATE UNIQUE INDEX IF NOT EXISTS \"UX_Descriptor_UriLowered_ResourceKeyId\" ON \"dms\".\"Descriptor\" (lower((\"Namespace\" || '#' || \"CodeValue\") COLLATE \"pg_c_utf8\"), \"ResourceKeyId\");"
            );
        // Folding must not follow the database default collation.
        _ddl.Should().NotContain("lower((\"Namespace\" || '#' || \"CodeValue\"))");
        _ddl.Should().NotContain("lower(\"Namespace\" || '#' || \"CodeValue\")");
    }

    [Test]
    public void It_should_not_store_descriptor_uri_lowered_uri_or_discriminator()
    {
        DescriptorTableColumnExtractor
            .ExtractPgColumns(_ddl)
            .Should()
            .NotContain(["Uri", "UriLowered", "Discriminator"]);
    }

    [Test]
    public void It_should_have_unique_on_document_uuid()
    {
        _ddl.Should().Contain("\"UX_Document_DocumentUuid\" UNIQUE");
    }

    [Test]
    public void It_emits_the_document_resource_candidate_key()
    {
        _ddl.Should()
            .MatchRegex(
                @"conname = 'UX_Document_DocumentId_ResourceKeyId'\s+AND conrelid = to_regclass\('""dms"".""Document""'\)"
            );
        _ddl.Should()
            .MatchRegex(
                @"ALTER TABLE ""dms"".""Document""\s+ADD CONSTRAINT ""UX_Document_DocumentId_ResourceKeyId"" UNIQUE \(""DocumentId"", ""ResourceKeyId""\);"
            );
    }

    [Test]
    public void It_should_not_have_unique_on_document_cache_uuid()
    {
        _ddl.Should().NotContain("\"UX_DocumentCache_DocumentUuid\"");
    }

    [Test]
    public void It_should_have_unique_on_resource_key_project_resource()
    {
        _ddl.Should().Contain("\"UX_ResourceKey_ProjectName_ResourceName\" UNIQUE");
    }

    [Test]
    public void It_should_have_unique_on_effective_schema_hash()
    {
        _ddl.Should().Contain("\"UX_EffectiveSchema_EffectiveSchemaHash\" UNIQUE");
    }

    // ── CHECK constraints ───────────────────────────────────────────

    [Test]
    public void It_should_have_singleton_check_on_data_store_identity()
    {
        _ddl.Should().Contain("\"CK_DataStoreIdentity_Singleton\"");
        _ddl.Should().Contain("\"DataStoreIdentitySingletonId\" = 1");
    }

    [Test]
    public void It_should_have_singleton_check_on_effective_schema()
    {
        _ddl.Should().Contain("\"CK_EffectiveSchema_Singleton\"");
        _ddl.Should().Contain("\"EffectiveSchemaSingletonId\" = 1");
    }

    [Test]
    public void It_should_have_non_blank_api_schema_format_version_check_on_effective_schema()
    {
        _ddl.Should().Contain("\"CK_EffectiveSchema_ApiSchemaFormatVersion_NotBlank\"");
        _ddl.Should().Contain("btrim(\"ApiSchemaFormatVersion\") <> ''");
    }

    [Test]
    public void It_should_have_pg_only_bytea_length_check()
    {
        _ddl.Should().Contain("\"CK_EffectiveSchema_ResourceKeySeedHash_Length\"");
        _ddl.Should().Contain("octet_length(\"ResourceKeySeedHash\") = 32");
    }

    [Test]
    public void It_should_have_pg_jsonb_check_on_document_cache()
    {
        _ddl.Should().Contain("\"CK_DocumentCache_JsonObject\"");
        _ddl.Should().Contain("jsonb_typeof(\"DocumentJson\") = 'object'");
    }

    [Test]
    public void It_should_have_document_cache_state_singleton_and_lifecycle_checks()
    {
        _ddl.Should().Contain("\"CK_DocumentCacheState_Singleton\"");
        _ddl.Should().Contain("\"StateId\" = 1");
        _ddl.Should().Contain("\"CK_DocumentCacheState_Lifecycle\"");
        _ddl.Should()
            .Contain("\"ProjectionLifecycleState\" IN ('Disabled', 'Resetting', 'Rebuilding', 'Tracking')");
    }

    [Test]
    public void It_should_not_have_mssql_json_check()
    {
        _ddl.Should().NotContain("CK_DocumentCache_IsJsonObject");
        _ddl.Should().NotContain("ISJSON");
    }

    // ── Nullable column ─────────────────────────────────────────────

    [Test]
    public void It_should_have_nullable_description_in_descriptor()
    {
        _ddl.Should().Contain("\"Description\" varchar(1024) NULL");
    }

    [Test]
    public void It_should_have_nullable_effective_begin_date_in_descriptor()
    {
        _ddl.Should().Contain("\"EffectiveBeginDate\" date NULL");
    }

    [Test]
    public void It_should_have_nullable_effective_end_date_in_descriptor()
    {
        _ddl.Should().Contain("\"EffectiveEndDate\" date NULL");
    }

    [Test]
    public void It_should_have_nullable_created_by_ownership_token_id_in_document()
    {
        _ddl.Should().Contain("\"CreatedByOwnershipTokenId\" smallint NULL");
    }

    // ── Foreign keys ────────────────────────────────────────────────

    [Test]
    public void It_should_have_composite_fk_descriptor_document_resource_key_with_restrict_delete_action()
    {
        // dms.Descriptor is a safety-net FK on dms.Document like the resource roots: the write path
        // deletes the Descriptor row first, so it must not cascade, and PostgreSQL RESTRICT is the
        // single-probe check (NO ACTION would re-check the parent key before every probe). The
        // composite key also pins the denormalized ResourceKeyId to the owning document.
        var fkStatement = CoreDdlStatements.Extract(
            _ddl,
            "ADD CONSTRAINT \"FK_Descriptor_DocumentResourceKey\""
        );

        fkStatement.Should().Contain("FOREIGN KEY (\"DocumentId\", \"ResourceKeyId\")");
        fkStatement.Should().Contain("REFERENCES \"dms\".\"Document\" (\"DocumentId\", \"ResourceKeyId\")");
        fkStatement.Should().Contain("ON DELETE RESTRICT");
        fkStatement.Should().NotContain("ON DELETE CASCADE");
    }

    [Test]
    public void It_should_not_emit_the_single_column_descriptor_foreign_keys()
    {
        // Exact quoted identifiers: FK_Descriptor_Document is a prefix of the composite FK's name.
        _ddl.Should().NotContain("\"FK_Descriptor_Document\"");
        _ddl.Should().NotContain("\"FK_Descriptor_ResourceKey\"");
    }

    [Test]
    public void It_should_have_fk_document_resource_key()
    {
        _ddl.Should().Contain("\"FK_Document_ResourceKey\"");
    }

    [Test]
    public void It_should_have_fk_document_cache_document()
    {
        _ddl.Should().Contain("\"FK_DocumentCache_Document\"");
    }

    [Test]
    public void It_should_have_fk_document_projection_work_document()
    {
        _ddl.Should().Contain("\"FK_DocumentProjectionWork_Document\"");
    }

    [Test]
    public void It_should_have_fk_schema_component_effective_schema_hash()
    {
        _ddl.Should().Contain("\"FK_SchemaComponent_EffectiveSchemaHash\"");
    }

    // ── Indexes ─────────────────────────────────────────────────────

    [Test]
    public void It_should_not_emit_a_descriptor_uri_discriminator_index()
    {
        // Descriptor identity is indexed by the lowered whole URI and ResourceKeyId.
        _ddl.Should().NotContain("\"IX_Descriptor_Uri_Discriminator\"");
    }

    [Test]
    public void It_should_have_index_descriptor_resource_key_id()
    {
        _ddl.Should().Contain("\"IX_Descriptor_ResourceKeyId_DocumentId\"");
    }

    [Test]
    public void It_should_have_created_by_ownership_token_id_index()
    {
        _ddl.Should()
            .Contain(
                "CREATE INDEX IF NOT EXISTS \"IX_Document_CreatedByOwnershipTokenId\" ON \"dms\".\"Document\" (\"CreatedByOwnershipTokenId\") WHERE \"CreatedByOwnershipTokenId\" IS NOT NULL;"
            );
        _ddl.Should()
            .NotContain(
                "CREATE INDEX IF NOT EXISTS \"IX_Document_CreatedByOwnershipTokenId\" ON \"dms\".\"Document\" (\"CreatedByOwnershipTokenId\");"
            );
    }

    [Test]
    public void It_should_not_emit_a_document_resource_key_id_index()
    {
        // Descriptor paging roots on dms.Descriptor, no other query path filters
        // dms.Document by ResourceKeyId, and dms.ResourceKey rows are never deleted
        // or updated at runtime, so FK_Document_ResourceKey needs no referencing-side
        // index either.
        _ddl.Should().NotContain("\"IX_Document_ResourceKeyId_DocumentId\"");
    }

    [Test]
    public void It_should_not_have_legacy_document_cache_composite_index()
    {
        _ddl.Should().NotContain("\"IX_DocumentCache_ProjectName_ResourceName_LastModifiedAt\"");
    }

    [Test]
    public void It_should_have_index_document_projection_work_first_enqueued()
    {
        _ddl.Should()
            .Contain(
                "CREATE INDEX IF NOT EXISTS \"IX_DocumentProjectionWork_FirstEnqueuedAt_DocumentId\" ON \"dms\".\"DocumentProjectionWork\" (\"FirstEnqueuedAt\", \"DocumentId\");"
            );
    }

    [Test]
    public void It_should_not_emit_a_document_cache_uuid_index()
    {
        _ddl.Should().NotContain("\"IX_DocumentCache_DocumentUuid\"");
    }

    // ── PG DocumentCache UUID validation trigger ────────────────────

    [Test]
    public void It_should_create_document_cache_uuid_validation_function()
    {
        _ddl.Should()
            .Contain("CREATE OR REPLACE FUNCTION \"dms\".\"TF_DocumentCache_ValidateDocumentUuid\"()");
        _ddl.Should().Contain("$func$ LANGUAGE plpgsql SECURITY INVOKER;");
    }

    [Test]
    public void It_should_create_document_cache_uuid_validation_trigger()
    {
        _ddl.Should()
            .Contain(
                "DROP TRIGGER IF EXISTS \"TR_DocumentCache_ValidateDocumentUuid\" ON \"dms\".\"DocumentCache\""
            );
        _ddl.Should().Contain("CREATE TRIGGER \"TR_DocumentCache_ValidateDocumentUuid\"");
        _ddl.Should().Contain("BEFORE INSERT OR UPDATE ON \"dms\".\"DocumentCache\"");
        _ddl.Should().Contain("EXECUTE FUNCTION \"dms\".\"TF_DocumentCache_ValidateDocumentUuid\"()");
    }

    [Test]
    public void It_should_validate_document_cache_uuid_from_document_id_without_json_parsing()
    {
        var functionStart = _ddl.IndexOf(
            "CREATE OR REPLACE FUNCTION \"dms\".\"TF_DocumentCache_ValidateDocumentUuid\"()",
            StringComparison.Ordinal
        );
        functionStart.Should().BeGreaterOrEqualTo(0);
        var functionEnd = _ddl.IndexOf(
            "DROP TRIGGER IF EXISTS \"TR_DocumentCache_ValidateDocumentUuid\"",
            functionStart,
            StringComparison.Ordinal
        );
        functionEnd.Should().BeGreaterThan(functionStart);
        var functionBody = _ddl[functionStart..functionEnd];

        functionBody.Should().Contain("SELECT \"DocumentUuid\" INTO _canonical_document_uuid");
        functionBody.Should().Contain("FROM \"dms\".\"Document\"");
        functionBody.Should().Contain("WHERE \"DocumentId\" = NEW.\"DocumentId\";");
        functionBody.Should().Contain("NEW.\"DocumentUuid\" <> _canonical_document_uuid");
        functionBody
            .Should()
            .Contain(
                $"RAISE EXCEPTION '{DocumentCacheInventoryDefinition.DocumentCacheTriggers.PgsqlValidateDocumentUuidFailureMessage}', NEW.\"DocumentId\";"
            );
        functionBody.Should().NotContain("DocumentJson");
    }

    // ── PG descriptor stamping trigger ──────────────────────────────

    [Test]
    public void It_should_create_descriptor_stamping_function()
    {
        _ddl.Should().Contain("CREATE OR REPLACE FUNCTION \"dms\".\"TF_Descriptor_Stamp_Document\"()");
    }

    [Test]
    public void It_should_drop_existing_descriptor_stamping_trigger_before_creating()
    {
        _ddl.Should()
            .Contain("DROP TRIGGER IF EXISTS \"TR_Descriptor_Stamp_Document\" ON \"dms\".\"Descriptor\"");
    }

    [Test]
    public void It_should_create_descriptor_stamping_trigger()
    {
        _ddl.Should().Contain("CREATE TRIGGER \"TR_Descriptor_Stamp_Document\"");
        _ddl.Should().Contain("AFTER INSERT OR UPDATE OR DELETE ON \"dms\".\"Descriptor\"");
        _ddl.Should().Contain("EXECUTE FUNCTION \"dms\".\"TF_Descriptor_Stamp_Document\"()");
    }

    [Test]
    public void It_should_emit_no_op_guard_in_descriptor_stamping_function()
    {
        _ddl.Should().Contain("IF TG_OP = 'UPDATE' THEN");
        _ddl.Should().Contain("IF NOT (");
        _ddl.Should().Contain("OLD.\"Namespace\" IS DISTINCT FROM NEW.\"Namespace\"");
        _ddl.Should().Contain("OLD.\"CodeValue\" IS DISTINCT FROM NEW.\"CodeValue\"");
        _ddl.Should().Contain("OLD.\"ShortDescription\" IS DISTINCT FROM NEW.\"ShortDescription\"");
        _ddl.Should().Contain("OLD.\"Description\" IS DISTINCT FROM NEW.\"Description\"");
        _ddl.Should().Contain("OLD.\"EffectiveBeginDate\" IS DISTINCT FROM NEW.\"EffectiveBeginDate\"");
        _ddl.Should().Contain("OLD.\"EffectiveEndDate\" IS DISTINCT FROM NEW.\"EffectiveEndDate\"");
        _ddl.Should().NotContain("OLD.\"Discriminator\"");
        _ddl.Should().NotContain("OLD.\"Uri\"");
    }

    [Test]
    public void It_should_open_the_stamping_function_with_the_no_op_guard()
    {
        // FK_Descriptor_DocumentResourceKey owns the ResourceKeyId invariant, so the function carries
        // no equality guard ahead of the no-op guard.
        _ddl.Should()
            .Contain(
                "CREATE OR REPLACE FUNCTION \"dms\".\"TF_Descriptor_Stamp_Document\"()\n"
                    + "RETURNS TRIGGER AS $func$\n"
                    + "BEGIN\n"
                    + "    IF TG_OP = 'UPDATE' THEN\n"
            );
        _ddl.Should().NotContain("IF TG_OP IN ('INSERT', 'UPDATE')");
        _ddl.Should().NotContain("dms.Descriptor.ResourceKeyId");
    }

    [Test]
    public void It_should_copy_the_document_version_and_initialize_the_descriptor_timestamp_on_insert()
    {
        _ddl.Should().Contain("IF TG_OP = 'INSERT' THEN");
        _ddl.Should().Contain("SELECT \"DocumentId\", \"ContentVersion\"");
        _ddl.Should().Contain("FROM \"dms\".\"Document\"");
        _ddl.Should().Contain("WHERE \"DocumentId\" = NEW.\"DocumentId\"");
        _ddl.Should().Contain("UPDATE \"dms\".\"Descriptor\" r");
        _ddl.Should()
            .Contain(
                "SET \"ContentVersion\" = stamped.\"ContentVersion\", \"ContentLastModifiedAt\" = now()"
            );
    }

    [Test]
    public void It_should_initialize_the_descriptor_creation_timestamp_only_on_insert()
    {
        var functionStart = _ddl.IndexOf(
            "CREATE OR REPLACE FUNCTION \"dms\".\"TF_Descriptor_Stamp_Document\"()",
            StringComparison.Ordinal
        );
        functionStart.Should().BeGreaterOrEqualTo(0);
        var functionEnd = _ddl.IndexOf("$func$ LANGUAGE plpgsql;", functionStart, StringComparison.Ordinal);
        var function = _ddl[functionStart..functionEnd];

        var insertStart = function.IndexOf("IF TG_OP = 'INSERT' THEN", StringComparison.Ordinal);
        var updateStart = function.IndexOf("ELSIF TG_OP = 'UPDATE' THEN", StringComparison.Ordinal);
        var deleteStart = function.IndexOf("ELSIF TG_OP = 'DELETE' THEN", StringComparison.Ordinal);
        insertStart.Should().BeGreaterOrEqualTo(0);
        updateStart.Should().BeGreaterThan(insertStart);
        deleteStart.Should().BeGreaterThan(updateStart);

        function[insertStart..updateStart]
            .Should()
            .Contain(
                "SET \"ContentVersion\" = stamped.\"ContentVersion\", \"ContentLastModifiedAt\" = now(), \"ContentCreatedAt\" = now()"
            );
        function[updateStart..].Should().NotContain("ContentCreatedAt");
        function.Split("ContentCreatedAt", StringSplitOptions.None).Length.Should().Be(2);
    }

    [Test]
    public void It_should_allocate_document_stamps_for_descriptor_updates()
    {
        _ddl.Should().Contain("ELSIF TG_OP = 'UPDATE' THEN");
        _ddl.Should().Contain("UPDATE \"dms\".\"Document\"");
        _ddl.Should().Contain("\"ContentVersion\" = nextval('\"dms\".\"ChangeVersionSequence\"')");
        _ddl.Should().Contain("\"ContentLastModifiedAt\" = now()");
        _ddl.Should()
            .NotContain(
                "SET \"ContentVersion\" = nextval('\"dms\".\"ChangeVersionSequence\"'), \"ContentLastModifiedAt\" = now()"
            );
    }

    [Test]
    public void It_should_allocate_document_stamps_for_descriptor_deletes()
    {
        _ddl.Should().Contain("ELSIF TG_OP = 'DELETE' THEN");
        _ddl.Should().Contain("WHERE \"DocumentId\" = OLD.\"DocumentId\"");
        _ddl.Should().Contain("RETURN OLD;");
    }

    [Test]
    public void It_should_not_mirror_descriptor_delete_stamps_to_the_deleted_row()
    {
        // DocumentId is the Descriptor PK and the row is already gone when the AFTER
        // DELETE branch runs, so a mirror update can never match a row. The DELETE
        // branch must stamp dms.Document with a plain UPDATE and nothing else.
        var deleteStart = _ddl.IndexOf("ELSIF TG_OP = 'DELETE' THEN", StringComparison.Ordinal);
        deleteStart.Should().BeGreaterOrEqualTo(0);
        var deleteEnd = _ddl.IndexOf("END IF;", deleteStart, StringComparison.Ordinal);
        deleteEnd.Should().BeGreaterThan(deleteStart);
        var deleteBranch = _ddl[deleteStart..deleteEnd];

        deleteBranch.Should().Contain("UPDATE \"dms\".\"Document\"");
        deleteBranch.Should().Contain("WHERE \"DocumentId\" = OLD.\"DocumentId\";");
        deleteBranch.Should().NotContain("WITH stamped AS (");
        deleteBranch.Should().NotContain("RETURNING");
        deleteBranch.Should().NotContain("UPDATE \"dms\".\"Descriptor\" r");
        deleteBranch.Should().Contain("RETURN OLD;");
    }

    [Test]
    public void It_should_capture_descriptor_document_versions_and_stamp_the_descriptor()
    {
        _ddl.Should().Contain("WITH stamped AS (");
        _ddl.Should().Contain("RETURNING \"DocumentId\", \"ContentVersion\"");
        _ddl.Should().Contain("UPDATE \"dms\".\"Descriptor\" r");
        _ddl.Should()
            .Contain(
                "SET \"ContentVersion\" = stamped.\"ContentVersion\", \"ContentLastModifiedAt\" = now()"
            );
        _ddl.Should().Contain("WHERE r.\"DocumentId\" = stamped.\"DocumentId\";");
    }

    [Test]
    public void It_should_only_stamp_the_descriptor_timestamp_and_join_by_document_id()
    {
        var functionStart = _ddl.IndexOf(
            "CREATE OR REPLACE FUNCTION \"dms\".\"TF_Descriptor_Stamp_Document\"()",
            StringComparison.Ordinal
        );
        functionStart.Should().BeGreaterOrEqualTo(0);
        var functionEnd = _ddl.IndexOf("$func$ LANGUAGE plpgsql;", functionStart, StringComparison.Ordinal);
        functionEnd.Should().BeGreaterThan(functionStart);
        var function = _ddl[functionStart..functionEnd];

        function.Should().NotContain("stamped.\"ContentLastModifiedAt\"");
        function
            .Should()
            .NotContain("RETURNING \"DocumentId\", \"ContentVersion\", \"ContentLastModifiedAt\"");
        function.Should().Contain("\"ContentLastModifiedAt\" = now()");
        function.Should().Contain("WHERE r.\"DocumentId\" = stamped.\"DocumentId\";");
        function.Should().NotContain("WHERE r.\"DescriptorId\" = stamped.\"DocumentId\"");
    }

    [Test]
    public void It_should_diff_every_non_key_descriptor_column_in_stamping_trigger()
    {
        // Drift guard: the trigger's no-op predicate is built from a hand-maintained
        // column list (_descriptorStoredColumns in CoreDdlEmitter). If a future change
        // to EmitDescriptorTable adds or renames a column without updating that list,
        // real value changes to the new column will silently fail to bump stamps.
        // This test re-derives the column set from the emitted Descriptor table and
        // asserts each non-PK, non-stamp column appears as an IS DISTINCT FROM predicate.
        // The change-version mirror columns are stamp targets, not client content, so they are
        // intentionally excluded from the no-op diff (see change-queries.md invariant #5).
        // ResourceKeyId is denormalized at insert and immutable, so it is likewise excluded:
        // a migration backfill UPDATE of that column must not bump stamps.
        // FK_Descriptor_DocumentResourceKey, not the trigger, rejects values that diverge from
        // dms.Document.
        string[] stampColumns = ["ContentVersion", "ContentLastModifiedAt", "ContentCreatedAt"];
        string[] immutableColumns = ["DescriptorId", "DocumentId", "ResourceKeyId"];
        var columns = DescriptorTableColumnExtractor.ExtractPgColumns(_ddl);
        columns.Should().NotBeEmpty("Descriptor CREATE TABLE block must be parseable");
        columns.Should().Contain("DescriptorId", "sanity check the extractor found PK column");

        foreach (var column in columns.Where(c => !stampColumns.Contains(c) && !immutableColumns.Contains(c)))
        {
            _ddl.Should()
                .Contain(
                    $"OLD.\"{column}\" IS DISTINCT FROM NEW.\"{column}\"",
                    $"descriptor stamping trigger must compare {column}; "
                        + "update _descriptorStoredColumns in CoreDdlEmitter when adding columns"
                );
        }

        foreach (var excludedColumn in stampColumns.Concat(immutableColumns))
        {
            _ddl.Should()
                .NotContain(
                    $"OLD.\"{excludedColumn}\" IS DISTINCT FROM NEW.\"{excludedColumn}\"",
                    "stamp targets and immutable columns must not appear in the no-op diff"
                );
        }
    }

    // ── No authorization objects ─────────────────────────────────────

    [Test]
    public void It_should_not_contain_auth_schema_objects()
    {
        _ddl.Should().NotContain("\"auth\"");
        _ddl.Should().NotContain("DocumentSubject");
    }

    // ── Canonicalization ─────────────────────────────────────────────

    [Test]
    public void It_should_use_unix_line_endings()
    {
        _ddl.Should().NotContain("\r");
    }

    [Test]
    public void It_should_not_have_trailing_whitespace_on_any_line()
    {
        var lines = _ddl.Split('\n');
        foreach (var line in lines)
        {
            line.Should().Be(line.TrimEnd(), $"Line has trailing whitespace: [{line}]");
        }
    }
}

// ═══════════════════════════════════════════════════════════════════
// PostgreSQL transactional enqueue
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_CoreDdlEmitter_With_PgsqlDialect_Enqueue
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var emitter = new CoreDdlEmitter(new PgsqlDialect(new PgsqlDialectRules()));
        _ddl = emitter.Emit();
    }

    [Test]
    public void It_should_emit_Postgresql_Enqueue_functions_as_security_definer_with_pg_catalog_search_path()
    {
        foreach (
            string functionName in new[]
            {
                "TF_Document_EnqueueProjectionInsert",
                "TF_Document_EnqueueProjectionUpdate",
            }
        )
        {
            var functionBody = ExtractFunction(_ddl, functionName);

            functionBody
                .Should()
                .Contain(
                    "RETURNS TRIGGER\n"
                        + "LANGUAGE plpgsql\n"
                        + "SECURITY DEFINER\n"
                        + "SET search_path = pg_catalog\n"
                        + "AS $func$"
                );
            functionBody.Should().Contain("FROM \"dms\".\"DocumentCacheState\"");
            functionBody.Should().Contain("INSERT INTO \"dms\".\"DocumentProjectionWork\" AS work");
            functionBody.Should().NotContain("FROM DocumentCacheState");
            functionBody.Should().NotContain("INSERT INTO DocumentProjectionWork");
        }
    }

    [Test]
    public void It_should_emit_Postgresql_Enqueue_insert_and_update_statement_triggers_with_transition_relations()
    {
        _ddl.Should()
            .Contain(
                "DROP TRIGGER IF EXISTS \"TR_Document_EnqueueProjectionInsert\" ON \"dms\".\"Document\""
            );
        _ddl.Should().Contain("CREATE TRIGGER \"TR_Document_EnqueueProjectionInsert\"");
        _ddl.Should().Contain("AFTER INSERT ON \"dms\".\"Document\"");
        _ddl.Should().Contain("REFERENCING NEW TABLE AS new_rows");
        _ddl.Should().Contain("FOR EACH STATEMENT");
        _ddl.Should().Contain("EXECUTE FUNCTION \"dms\".\"TF_Document_EnqueueProjectionInsert\"();");

        _ddl.Should()
            .Contain(
                "DROP TRIGGER IF EXISTS \"TR_Document_EnqueueProjectionUpdate\" ON \"dms\".\"Document\""
            );
        _ddl.Should().Contain("CREATE TRIGGER \"TR_Document_EnqueueProjectionUpdate\"");
        _ddl.Should().Contain("AFTER UPDATE ON \"dms\".\"Document\"");
        _ddl.Should().Contain("REFERENCING OLD TABLE AS old_rows NEW TABLE AS new_rows");
        _ddl.Should().Contain("EXECUTE FUNCTION \"dms\".\"TF_Document_EnqueueProjectionUpdate\"();");
    }

    [Test]
    public void It_should_emit_Postgresql_Enqueue_lifecycle_gate_and_missing_state_failure()
    {
        foreach (
            string functionName in new[]
            {
                "TF_Document_EnqueueProjectionInsert",
                "TF_Document_EnqueueProjectionUpdate",
            }
        )
        {
            var functionBody = ExtractFunction(_ddl, functionName);

            CountOccurrences(functionBody, "WHERE \"StateId\" = 1;").Should().Be(1);
            functionBody.Should().Contain("IF NOT FOUND THEN");
            functionBody
                .Should()
                .Contain(
                    "RAISE EXCEPTION 'dms.DocumentCacheState singleton row is missing or unreadable for projection enqueue.';"
                );
            functionBody
                .Should()
                .Contain(
                    "IF _lifecycle_state NOT IN ('Disabled', 'Resetting', 'Rebuilding', 'Tracking') THEN"
                );
            functionBody
                .Should()
                .Contain(
                    "RAISE EXCEPTION 'dms.DocumentCacheState.ProjectionLifecycleState has unsupported value % for projection enqueue.', _lifecycle_state;"
                );
            functionBody.Should().Contain("IF _lifecycle_state = 'Disabled' THEN");
            functionBody.Should().Contain("RETURN NULL;");
        }
    }

    [Test]
    public void It_should_emit_Postgresql_Enqueue_update_filter_for_changed_content_versions()
    {
        var updateFunction = ExtractFunction(_ddl, "TF_Document_EnqueueProjectionUpdate");

        updateFunction.Should().Contain("FROM new_rows n");
        updateFunction.Should().Contain("INNER JOIN old_rows o ON o.\"DocumentId\" = n.\"DocumentId\"");
        updateFunction.Should().Contain("WHERE n.\"ContentVersion\" <> o.\"ContentVersion\"");
    }

    [Test]
    public void It_should_emit_Postgresql_Enqueue_monotonic_upsert_with_one_statement_timestamp()
    {
        foreach (
            string functionName in new[]
            {
                "TF_Document_EnqueueProjectionInsert",
                "TF_Document_EnqueueProjectionUpdate",
            }
        )
        {
            var functionBody = ExtractFunction(_ddl, functionName);
            CountOccurrences(functionBody, "statement_timestamp()").Should().Be(1);

            var upsertStart = functionBody.IndexOf(
                "ON CONFLICT (\"DocumentId\") DO UPDATE",
                StringComparison.Ordinal
            );
            upsertStart.Should().BeGreaterOrEqualTo(0);
            var upsertBody = functionBody[upsertStart..];

            upsertBody
                .Should()
                .Contain("SET \"RequiredContentVersion\" = EXCLUDED.\"RequiredContentVersion\",");
            upsertBody.Should().Contain("\"LastEnqueuedAt\" = EXCLUDED.\"LastEnqueuedAt\"");
            upsertBody
                .Should()
                .Contain("WHERE work.\"RequiredContentVersion\" < EXCLUDED.\"RequiredContentVersion\";");
            upsertBody.Should().NotContain("\"FirstEnqueuedAt\" =");
        }
    }

    [Test]
    public void It_should_emit_Postgresql_Enqueue_owner_role_membership_ownership_and_grants()
    {
        _ddl.Should()
            .Contain(
                "CREATE ROLE \"edfi_dms_enqueue_owner\" WITH NOLOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;"
            );
        _ddl.Should().Contain("WHEN duplicate_object OR unique_violation THEN");
        _ddl.Should().Contain("WHERE membership.member = _owner_role");
        _ddl.Should()
            .Contain("AND (membership.admin_option OR membership.inherit_option OR membership.set_option)");
        _ddl.Should().Contain("AND NOT membership.admin_option");
        _ddl.Should().Contain("AND NOT membership.inherit_option");
        _ddl.Should().Contain("AND membership.set_option");
        _ddl.Should().Contain("IF NOT EXISTS (");
        _ddl.Should()
            .Contain(
                "GRANT \"edfi_dms_enqueue_owner\" TO SESSION_USER WITH SET TRUE, INHERIT FALSE, ADMIN FALSE;"
            );
        _ddl.Should().Contain("GRANT CREATE ON SCHEMA \"dms\" TO \"edfi_dms_enqueue_owner\"");
        _ddl.Should().Contain("REVOKE CREATE ON SCHEMA \"dms\" FROM \"edfi_dms_enqueue_owner\"");
        _ddl.Should().Contain("SET ROLE \"edfi_dms_enqueue_owner\"");
        _ddl.Should()
            .Contain(
                "GRANT EXECUTE ON FUNCTION \"dms\".\"TF_Document_EnqueueProjectionInsert\"() TO SESSION_USER;"
            );
        _ddl.Should()
            .Contain(
                "GRANT EXECUTE ON FUNCTION \"dms\".\"TF_Document_EnqueueProjectionUpdate\"() TO SESSION_USER;"
            );
        _ddl.Should().Contain("RESET ROLE;");
        _ddl.Should().NotContain("ALTER ROLE \"edfi_dms_enqueue_owner\"");
        _ddl.Should().NotContain("WITH ADMIN OPTION");
        _ddl.Should().NotContain("pg_catalog.pg_has_role");

        foreach (
            string functionName in new[]
            {
                "TF_Document_EnqueueProjectionInsert",
                "TF_Document_EnqueueProjectionUpdate",
            }
        )
        {
            var functionCreateIndex = _ddl.IndexOf(
                $"CREATE OR REPLACE FUNCTION \"dms\".\"{functionName}\"()",
                StringComparison.Ordinal
            );
            functionCreateIndex.Should().BeGreaterOrEqualTo(0);

            var immediatePublicRevokeIndex = _ddl.IndexOf(
                $"REVOKE EXECUTE ON FUNCTION \"dms\".\"{functionName}\"() FROM PUBLIC;",
                functionCreateIndex,
                StringComparison.Ordinal
            );
            var temporarySessionGrantIndex = _ddl.IndexOf(
                $"GRANT EXECUTE ON FUNCTION \"dms\".\"{functionName}\"() TO SESSION_USER;",
                StringComparison.Ordinal
            );

            temporarySessionGrantIndex.Should().BeGreaterOrEqualTo(0);
            immediatePublicRevokeIndex.Should().BeGreaterThan(functionCreateIndex);
            immediatePublicRevokeIndex.Should().BeLessThan(temporarySessionGrantIndex);
        }

        _ddl.Should()
            .Contain(
                "ALTER FUNCTION \"dms\".\"TF_Document_EnqueueProjectionInsert\"() OWNER TO \"edfi_dms_enqueue_owner\""
            );
        _ddl.Should()
            .Contain(
                "ALTER FUNCTION \"dms\".\"TF_Document_EnqueueProjectionUpdate\"() OWNER TO \"edfi_dms_enqueue_owner\""
            );
        _ddl[_ddl.IndexOf("-- Phase 9: Security and Grants", StringComparison.Ordinal)..]
            .Should()
            .Contain(
                """
                GRANT USAGE ON SCHEMA "dms" TO "edfi_dms_enqueue_owner";
                SET ROLE "edfi_dms_enqueue_owner";
                REVOKE EXECUTE ON FUNCTION "dms"."TF_Document_EnqueueProjectionInsert"() FROM PUBLIC;
                REVOKE EXECUTE ON FUNCTION "dms"."TF_Document_EnqueueProjectionUpdate"() FROM PUBLIC;
                REVOKE EXECUTE ON FUNCTION "dms"."TF_Document_EnqueueProjectionInsert"() FROM SESSION_USER;
                REVOKE EXECUTE ON FUNCTION "dms"."TF_Document_EnqueueProjectionUpdate"() FROM SESSION_USER;
                RESET ROLE;
                REVOKE INSERT, UPDATE, DELETE ON TABLE "dms"."DocumentProjectionWork" FROM PUBLIC;
                """
            );
        _ddl.Should()
            .Contain(
                "REVOKE INSERT, UPDATE, DELETE ON TABLE \"dms\".\"DocumentProjectionWork\" FROM PUBLIC;"
            );
        _ddl.Should().Contain("GRANT USAGE ON SCHEMA \"dms\" TO \"edfi_dms_enqueue_owner\";");
        _ddl.Should()
            .Contain("GRANT SELECT ON TABLE \"dms\".\"DocumentCacheState\" TO \"edfi_dms_enqueue_owner\";");
        _ddl.Should()
            .Contain(
                "GRANT SELECT, INSERT, UPDATE ON TABLE \"dms\".\"DocumentProjectionWork\" TO \"edfi_dms_enqueue_owner\";"
            );
    }

    [Test]
    public void It_should_not_emit_Postgresql_Enqueue_runtime_cdc_or_delete_grants()
    {
        _ddl.Should().NotContain("GRANT DELETE ON TABLE \"dms\".\"DocumentProjectionWork\"");
        _ddl.Should().NotContain("cdc");
        _ddl.Should().NotContain("CREATE PUBLICATION");
        _ddl.Should().NotContain("CREATE SUBSCRIPTION");
    }

    private static string ExtractFunction(string ddl, string functionName)
    {
        var start = ddl.IndexOf(
            $"CREATE OR REPLACE FUNCTION \"dms\".\"{functionName}\"()",
            StringComparison.Ordinal
        );
        start.Should().BeGreaterOrEqualTo(0);

        var end = ddl.IndexOf("$func$;", start, StringComparison.Ordinal);
        end.Should().BeGreaterThan(start);

        return ddl[start..(end + "$func$;".Length)];
    }

    private static int CountOccurrences(string value, string pattern)
    {
        var count = 0;
        var index = 0;
        while ((index = value.IndexOf(pattern, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += pattern.Length;
        }

        return count;
    }
}

// ═══════════════════════════════════════════════════════════════════
// Phase 4: Snapshot tests – SQL Server dialect
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_CoreDdlEmitter_With_MssqlDialect
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var emitter = new CoreDdlEmitter(new MssqlDialect(new MssqlDialectRules()));
        _ddl = emitter.Emit();
    }

    // ── Phased ordering ─────────────────────────────────────────────

    [Test]
    public void It_should_emit_phases_in_correct_order()
    {
        var phase1 = _ddl.IndexOf("Phase 1: Schemas", StringComparison.Ordinal);
        var phase3 = _ddl.IndexOf("Phase 3: Sequences", StringComparison.Ordinal);
        var phase4 = _ddl.IndexOf("Phase 4: Functions", StringComparison.Ordinal);
        var phase5 = _ddl.IndexOf("Phase 5: Tables", StringComparison.Ordinal);
        var phase6 = _ddl.IndexOf("Phase 6: Foreign Keys", StringComparison.Ordinal);
        var phase7 = _ddl.IndexOf("Phase 7: Indexes", StringComparison.Ordinal);
        var phase8 = _ddl.IndexOf("Phase 8: Triggers", StringComparison.Ordinal);

        phase1.Should().BeGreaterOrEqualTo(0);
        phase3.Should().BeGreaterThan(phase1);
        phase4.Should().BeGreaterThan(phase3);
        phase5.Should().BeGreaterThan(phase4);
        phase6.Should().BeGreaterThan(phase5);
        phase7.Should().BeGreaterThan(phase6);
        phase8.Should().BeGreaterThan(phase7);
    }

    [Test]
    public void It_should_not_emit_extensions_phase()
    {
        _ddl.Should().NotContain("Phase 2: Extensions");
        _ddl.Should().NotContain("CREATE EXTENSION");
    }

    // ── Schema and sequence ─────────────────────────────────────────

    [Test]
    public void It_should_create_dms_schema_with_catalog_check()
    {
        _ddl.Should().Contain("IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = N'dms')");
    }

    [Test]
    public void It_should_create_change_version_sequence_with_catalog_check()
    {
        _ddl.Should().Contain("sys.sequences");
        _ddl.Should().Contain("[dms].[ChangeVersionSequence]");
    }

    [Test]
    public void It_should_create_collection_item_id_sequence_with_catalog_check()
    {
        _ddl.Should().Contain("sys.sequences");
        _ddl.Should().Contain("[dms].[CollectionItemIdSequence]");
    }

    [Test]
    public void It_should_emit_collection_item_id_sequence_before_tables()
    {
        var sequence = _ddl.IndexOf(
            "CREATE SEQUENCE [dms].[CollectionItemIdSequence]",
            StringComparison.Ordinal
        );
        var firstTable = _ddl.IndexOf("CREATE TABLE [dms].[DataStoreIdentity]", StringComparison.Ordinal);

        sequence.Should().BeGreaterThan(0);
        sequence.Should().BeLessThan(firstTable);
    }

    // ── Functions ───────────────────────────────────────────────────

    [Test]
    public void It_should_emit_go_batch_separator_after_function_batch_before_tables()
    {
        var functionIndex = _ddl.IndexOf("CREATE OR ALTER FUNCTION", StringComparison.Ordinal);
        var phase5Index = _ddl.IndexOf("Phase 5: Tables", StringComparison.Ordinal);
        var goIndex = _ddl.LastIndexOf("GO\n", phase5Index);

        functionIndex.Should().BeGreaterThan(0);
        phase5Index.Should().BeGreaterThan(functionIndex);
        goIndex.Should().BeGreaterThan(functionIndex, "expected GO batch separator after function batch");
        goIndex.Should().BeLessThan(phase5Index);
    }

    [Test]
    public void It_should_create_big_int_table_type()
    {
        _ddl.Should().Contain("CREATE TYPE [dms].[BigIntTable]");
    }

    [Test]
    public void It_should_create_unique_identifier_table_type()
    {
        _ddl.Should().Contain("CREATE TYPE [dms].[UniqueIdentifierTable]");
    }

    [Test]
    public void It_should_not_emit_throw_error_function()
    {
        _ddl.Should().NotContain("throw_error");
    }

    // ── Tables ──────────────────────────────────────────────────────

    [Test]
    public void It_should_create_data_store_identity_table()
    {
        _ddl.Should().Contain("[dms].[DataStoreIdentity]");
        _ddl.Should().Contain("[DataStoreIdentitySingletonId] smallint NOT NULL");
        _ddl.Should().Contain("[SourceIdentity] uniqueidentifier NOT NULL");
    }

    [Test]
    public void It_should_emit_content_version_column_on_document_cache_table()
    {
        // Schema-only column for row-level cache freshness. A row in this table
        // is fresh when its ContentVersion matches dms.Document.ContentVersion.
        // LastModifiedAt remains projected payload metadata.
        // Runtime cache reader/writer lands in a follow-on ticket.
        _ddl.Should().Contain("[ContentVersion] bigint NOT NULL");
    }

    [Test]
    public void It_should_emit_stream_etag_column_on_document_cache_table()
    {
        _ddl.Should().Contain("[StreamEtag] varchar(64) NOT NULL");
        _ddl.Should().NotContain("[Etag] nvarchar(64) NOT NULL");
    }

    [Test]
    public void It_should_emit_the_document_cache_creation_timestamp_after_last_modified_without_a_default()
    {
        var lines = CoreDdlStatements
            .Extract(_ddl, "CREATE TABLE [dms].[DocumentCache]")
            .Split('\n')
            .Select(line => line.Trim())
            .ToList();

        var lastModifiedAt = lines.IndexOf("[LastModifiedAt] datetime2(7) NOT NULL,");
        lastModifiedAt.Should().BeGreaterThan(0);
        lines[lastModifiedAt + 1].Should().Be("[ContentCreatedAt] datetime2(7) NOT NULL,");
        _ddl.Should().NotContain("DF_DocumentCache_ContentCreatedAt");
    }

    [Test]
    public void It_should_keep_other_document_cache_string_columns_unicode()
    {
        _ddl.Should().Contain("[ProjectName] nvarchar(256) NOT NULL");
        _ddl.Should().Contain("[ResourceName] nvarchar(256) NOT NULL");
        _ddl.Should().Contain("[ResourceVersion] nvarchar(32) NOT NULL");
    }

    [Test]
    public void It_should_create_document_cache_state_table()
    {
        _ddl.Should().Contain("[dms].[DocumentCacheState]");
        _ddl.Should().Contain("[StateId] smallint NOT NULL");
        _ddl.Should()
            .Contain("[ProjectionLifecycleState] varchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL");
        _ddl.Should().Contain("[CacheAheadRecoveryRequired] bit NOT NULL");
    }

    [Test]
    public void It_should_create_document_projection_work_table()
    {
        _ddl.Should().Contain("[dms].[DocumentProjectionWork]");
        _ddl.Should().Contain("[RequiredContentVersion] bigint NOT NULL");
        _ddl.Should().Contain("[FirstEnqueuedAt] datetime2(7) NOT NULL");
        _ddl.Should().Contain("[LastEnqueuedAt] datetime2(7) NOT NULL");
    }

    [Test]
    public void It_should_create_the_representation_restamp_operation_manifest_table()
    {
        _ddl.Should().Contain("CREATE TABLE [dms].[RepresentationRestampOperation]");
        _ddl.Should().Contain("[OperationId] uniqueidentifier NOT NULL");
        _ddl.Should().Contain("[DataStoreId] bigint NOT NULL");
        _ddl.Should().Contain("[ScopeJson] nvarchar(max) NOT NULL");
        _ddl.Should().Contain("[Reason] nvarchar(1024) NOT NULL");
        _ddl.Should()
            .Contain("CONSTRAINT [PK_RepresentationRestampOperation] PRIMARY KEY CLUSTERED ([OperationId])");
        _ddl.Should().Contain("[ContractVersion] = 1");
        _ddl.Should().Contain("[Mode] COLLATE Latin1_General_100_BIN2 = 'Tracking'");
        _ddl.Should().Contain("[State] COLLATE Latin1_General_100_BIN2 = 'Incomplete'");
        _ddl.Should().Contain("[PreRestampBoundary] >= 0");
        _ddl.Should().Contain("[CommittedDocumentCount] <= [PreviewDocumentCount]");
    }

    [Test]
    public void It_should_create_all_nine_tables()
    {
        _ddl.Should().Contain("[dms].[DataStoreIdentity]");
        _ddl.Should().Contain("[dms].[Descriptor]");
        _ddl.Should().Contain("[dms].[Document]");
        _ddl.Should().Contain("[dms].[DocumentCache]");
        _ddl.Should().Contain("[dms].[DocumentCacheState]");
        _ddl.Should().Contain("[dms].[DocumentProjectionWork]");
        _ddl.Should().Contain("[dms].[EffectiveSchema]");
        _ddl.Should().Contain("[dms].[ResourceKey]");
        _ddl.Should().Contain("[dms].[SchemaComponent]");
    }

    [Test]
    public void It_should_use_object_id_check_for_tables()
    {
        _ddl.Should().Contain("IF OBJECT_ID(N'dms.DataStoreIdentity', N'U') IS NULL");
        _ddl.Should().Contain("IF OBJECT_ID(N'dms.Descriptor', N'U') IS NULL");
        _ddl.Should().Contain("IF OBJECT_ID(N'dms.Document', N'U') IS NULL");
    }

    // ── MSSQL-specific column types ─────────────────────────────────

    [Test]
    public void It_should_use_mssql_identity_type_for_document_id()
    {
        _ddl.Should().Contain("bigint IDENTITY(1,1)");
    }

    [Test]
    public void It_should_use_uniqueidentifier_type()
    {
        _ddl.Should().Contain("uniqueidentifier NOT NULL");
    }

    [Test]
    public void It_should_use_binary_type_for_resource_key_seed_hash()
    {
        _ddl.Should().Contain("[ResourceKeySeedHash] binary(32) NOT NULL");
    }

    [Test]
    public void It_should_use_native_json_for_document_json()
    {
        _ddl.Should().Contain("[DocumentJson] json NOT NULL");
    }

    [Test]
    public void It_should_create_and_initialize_the_physical_schema_marker_in_the_same_branch()
    {
        _ddl.Should()
            .Contain(
                """
                IF OBJECT_ID(N'[dms].[MssqlPhysicalSchema]', N'U') IS NULL
                BEGIN
                    CREATE TABLE [dms].[MssqlPhysicalSchema]
                    (
                        [SingletonId] smallint NOT NULL,
                        [MssqlPhysicalSchemaVersion] varchar(2) NOT NULL,
                        CONSTRAINT [PK_MssqlPhysicalSchema] PRIMARY KEY CLUSTERED ([SingletonId]),
                        CONSTRAINT [CK_MssqlPhysicalSchema_Singleton] CHECK ([SingletonId] = 1)
                    );

                    INSERT INTO [dms].[MssqlPhysicalSchema] ([SingletonId], [MssqlPhysicalSchemaVersion])
                    VALUES (1, N'v2');
                END;
                """
            );
        _ddl.Should().NotContain("UPDATE [dms].[MssqlPhysicalSchema]");
    }

    [Test]
    public void It_should_use_bit_type_for_is_extension_project()
    {
        _ddl.Should().Contain("[IsExtensionProject] bit NOT NULL");
    }

    [Test]
    public void It_should_use_nvarchar_type()
    {
        _ddl.Should().Contain("nvarchar(");
    }

    [Test]
    public void It_should_use_datetime2_type()
    {
        _ddl.Should().Contain("datetime2(7)");
    }

    // ── MSSQL-specific defaults ─────────────────────────────────────

    [Test]
    public void It_should_use_next_value_for_sequence_defaults()
    {
        _ddl.Should().Contain("(NEXT VALUE FOR [dms].[ChangeVersionSequence])");
    }

    [Test]
    public void It_should_use_sysutcdatetime_for_timestamp_defaults()
    {
        _ddl.Should().Contain("DEFAULT (sysutcdatetime())");
    }

    [Test]
    public void It_should_keep_document_content_defaults_compatible_with_later_same_transaction_restamping()
    {
        _ddl.Should()
            .Contain(
                "CONSTRAINT [DF_Document_ContentVersion] DEFAULT (NEXT VALUE FOR [dms].[ChangeVersionSequence])"
            );
        _ddl.Should().NotContain("DF_Document_ContentLastModifiedAt");
    }

    [Test]
    public void It_should_create_document_with_version_but_without_timestamp()
    {
        _ddl.Should().NotContain("IdentityVersion");
        _ddl.Should().NotContain("IdentityLastModifiedAt");

        var start = _ddl.IndexOf("CREATE TABLE [dms].[Document]", StringComparison.Ordinal);
        var end = _ddl.IndexOf(";", start, StringComparison.Ordinal);
        var document = _ddl[start..end];

        document.Should().Contain("[ContentVersion] bigint NOT NULL");
        document.Should().NotContain("ContentLastModifiedAt");
        document.Should().NotContain("ContentCreatedAt");
        document.Split("ChangeVersionSequence", StringSplitOptions.None).Length.Should().Be(2);
    }

    [Test]
    public void It_should_retain_descriptor_version_and_authoritative_timestamp()
    {
        _ddl.Should().Contain("CONSTRAINT [DF_Descriptor_ContentVersion] DEFAULT 0");
        _ddl.Should()
            .Contain(
                "[ContentLastModifiedAt] datetime2(7) NOT NULL CONSTRAINT [DF_Descriptor_ContentLastModifiedAt] DEFAULT (sysutcdatetime())"
            );
    }

    [Test]
    public void It_should_emit_the_descriptor_creation_timestamp_after_the_last_modified_timestamp()
    {
        _ddl.Should()
            .Contain(
                "[ContentCreatedAt] datetime2(7) NOT NULL CONSTRAINT [DF_Descriptor_ContentCreatedAt] DEFAULT (sysutcdatetime())"
            );

        var columns = DescriptorTableColumnExtractor.ExtractMssqlColumns(_ddl).Select(c => c.Name).ToList();
        columns.IndexOf("ContentCreatedAt").Should().Be(columns.IndexOf("ContentLastModifiedAt") + 1);
    }

    // ── MSSQL named default constraints ─────────────────────────────

    [Test]
    public void It_should_have_named_default_for_document_content_version()
    {
        _ddl.Should().Contain("CONSTRAINT [DF_Document_ContentVersion] DEFAULT");
    }

    [Test]
    public void It_should_not_have_document_content_last_modified_at_default()
    {
        _ddl.Should().NotContain("CONSTRAINT [DF_Document_ContentLastModifiedAt]");
    }

    [Test]
    public void It_should_not_emit_document_created_at()
    {
        var mssqlDocument = CoreDdlStatements.Extract(_ddl, "CREATE TABLE [dms].[Document]");
        mssqlDocument.Should().Contain("[DocumentId] bigint IDENTITY(1,1) NOT NULL");
        mssqlDocument.Should().NotContain("[CreatedAt]");
        mssqlDocument.Should().NotContain("[DF_Document_CreatedAt]");

        var pgsqlDdl = new CoreDdlEmitter(new PgsqlDialect(new PgsqlDialectRules())).Emit();
        var pgsqlDocument = CoreDdlStatements.Extract(
            pgsqlDdl,
            "CREATE TABLE IF NOT EXISTS \"dms\".\"Document\""
        );
        pgsqlDocument.Should().Contain("\"DocumentId\" bigint GENERATED ALWAYS AS IDENTITY NOT NULL");
        pgsqlDocument.Should().NotContain("\"CreatedAt\"");
    }

    [Test]
    public void It_should_have_named_default_for_effective_schema_applied_at()
    {
        _ddl.Should().Contain("CONSTRAINT [DF_EffectiveSchema_AppliedAt] DEFAULT");
    }

    [Test]
    public void It_should_have_named_default_for_document_cache_computed_at()
    {
        _ddl.Should().Contain("CONSTRAINT [DF_DocumentCache_ComputedAt] DEFAULT");
    }

    // ── MSSQL CLUSTERED primary keys ────────────────────────────────

    [Test]
    public void It_should_have_clustered_pk_for_data_store_identity()
    {
        _ddl.Should()
            .Contain(
                "CONSTRAINT [PK_DataStoreIdentity] PRIMARY KEY CLUSTERED ([DataStoreIdentitySingletonId])"
            );
    }

    [Test]
    public void It_should_have_clustered_pk_for_descriptor()
    {
        _ddl.Should().Contain("CONSTRAINT [PK_Descriptor] PRIMARY KEY CLUSTERED ([DescriptorId])");
    }

    [Test]
    public void It_should_keep_a_unique_descriptor_document_association()
    {
        _ddl.Should().Contain("ADD CONSTRAINT [UX_Descriptor_DocumentId] UNIQUE ([DocumentId])");
    }

    [Test]
    public void It_should_keep_the_descriptor_document_mirror_seekable_with_a_compact_primary_key()
    {
        MssqlForceSeekInvariant.AssertMirrorStampsAreHintedAndSeekable(_ddl, "core DDL");
    }

    [Test]
    public void It_should_detect_a_missing_descriptor_document_mirror_seek_key()
    {
        var withoutDocumentKey = _ddl.Replace(
            "ADD CONSTRAINT [UX_Descriptor_DocumentId] UNIQUE ([DocumentId]);",
            string.Empty,
            StringComparison.Ordinal
        );
        Action assertInvariant = () =>
            MssqlForceSeekInvariant.AssertMirrorStampsAreHintedAndSeekable(withoutDocumentKey, "core DDL");

        assertInvariant.Should().Throw<AssertionException>().WithMessage("*key led by [DocumentId]*");
    }

    [Test]
    public void It_should_allocate_an_independent_int_descriptor_identity()
    {
        var start = _ddl.IndexOf("CREATE TABLE [dms].[Descriptor]", StringComparison.Ordinal);
        var end = _ddl.IndexOf(";", start, StringComparison.Ordinal);
        var descriptor = _ddl[start..end];

        descriptor.Should().Contain("[DescriptorId] int IDENTITY(1,1) NOT NULL");
        descriptor.Should().Contain("[DocumentId] bigint NOT NULL");
        descriptor.Should().NotContain("NEXT VALUE FOR");
        descriptor.Split("IDENTITY(1,1)", StringSplitOptions.None).Length.Should().Be(2);
    }

    [Test]
    public void It_should_retain_the_document_owned_content_version()
    {
        var start = _ddl.IndexOf("CREATE TABLE [dms].[Document]", StringComparison.Ordinal);
        var end = _ddl.IndexOf(";", start, StringComparison.Ordinal);
        var document = _ddl[start..end];

        document.Should().Contain("[DocumentId] bigint IDENTITY(1,1) NOT NULL");
        document
            .Should()
            .Contain(
                "[ContentVersion] bigint NOT NULL CONSTRAINT [DF_Document_ContentVersion] DEFAULT (NEXT VALUE FOR [dms].[ChangeVersionSequence])"
            );
        document.Should().NotContain("ContentLastModifiedAt");
    }

    [Test]
    public void It_should_key_the_descriptor_foreign_key_on_the_owning_document_and_resource_key()
    {
        _ddl.Should()
            .Contain(
                "ADD CONSTRAINT [FK_Descriptor_DocumentResourceKey]\nFOREIGN KEY ([DocumentId], [ResourceKeyId])\nREFERENCES [dms].[Document] ([DocumentId], [ResourceKeyId])\nON DELETE NO ACTION"
            );
    }

    [Test]
    public void It_should_have_clustered_pk_for_document()
    {
        _ddl.Should().Contain("CONSTRAINT [PK_Document] PRIMARY KEY CLUSTERED ([DocumentId])");
    }

    [Test]
    public void It_should_have_clustered_pk_for_document_cache()
    {
        _ddl.Should().Contain("CONSTRAINT [PK_DocumentCache] PRIMARY KEY CLUSTERED ([DocumentId])");
    }

    [Test]
    public void It_should_have_clustered_pk_for_document_cache_state()
    {
        _ddl.Should().Contain("CONSTRAINT [PK_DocumentCacheState] PRIMARY KEY CLUSTERED ([StateId])");
    }

    [Test]
    public void It_should_have_clustered_pk_for_document_projection_work()
    {
        _ddl.Should().Contain("CONSTRAINT [PK_DocumentProjectionWork] PRIMARY KEY CLUSTERED ([DocumentId])");
    }

    [Test]
    public void It_should_have_clustered_pk_for_resource_key()
    {
        _ddl.Should().Contain("CONSTRAINT [PK_ResourceKey] PRIMARY KEY CLUSTERED ([ResourceKeyId])");
    }

    [Test]
    public void It_emits_the_document_resource_candidate_key()
    {
        _ddl.Should()
            .Contain(
                "WHERE name = N'UX_Document_DocumentId_ResourceKeyId' AND type = 'UQ' AND parent_object_id = OBJECT_ID(N'dms.Document')"
            );
        _ddl.Should()
            .MatchRegex(
                @"ALTER TABLE \[dms\]\.\[Document\]\s+ADD CONSTRAINT \[UX_Document_DocumentId_ResourceKeyId\] UNIQUE \(\[DocumentId\], \[ResourceKeyId\]\);"
            );
    }

    [Test]
    public void It_should_not_have_unique_on_document_cache_uuid()
    {
        _ddl.Should().NotContain("[UX_DocumentCache_DocumentUuid]");
    }

    // ── CHECK constraints ───────────────────────────────────────────

    [Test]
    public void It_should_have_singleton_check_on_data_store_identity()
    {
        _ddl.Should().Contain("[CK_DataStoreIdentity_Singleton]");
        _ddl.Should().Contain("[DataStoreIdentitySingletonId] = 1");
    }

    [Test]
    public void It_should_have_singleton_check_on_effective_schema()
    {
        _ddl.Should().Contain("[CK_EffectiveSchema_Singleton]");
        _ddl.Should().Contain("[EffectiveSchemaSingletonId] = 1");
    }

    [Test]
    public void It_should_have_non_blank_api_schema_format_version_check_on_effective_schema()
    {
        _ddl.Should().Contain("[CK_EffectiveSchema_ApiSchemaFormatVersion_NotBlank]");
        _ddl.Should().Contain("LEN(LTRIM(RTRIM([ApiSchemaFormatVersion]))) > 0");
    }

    [Test]
    public void It_should_not_have_pg_only_bytea_length_check()
    {
        _ddl.Should().NotContain("CK_EffectiveSchema_ResourceKeySeedHash_Length");
        _ddl.Should().NotContain("octet_length");
    }

    [Test]
    public void It_should_have_mssql_json_check_on_document_cache()
    {
        _ddl.Should().Contain("[CK_DocumentCache_IsJsonObject]");
        _ddl.Should().Contain("ISJSON([DocumentJson], OBJECT) = 1");
    }

    [Test]
    public void It_should_have_document_cache_state_singleton_and_exact_lifecycle_checks()
    {
        _ddl.Should().Contain("[CK_DocumentCacheState_Singleton]");
        _ddl.Should().Contain("[StateId] = 1");
        _ddl.Should().Contain("[CK_DocumentCacheState_Lifecycle]");
        _ddl.Should()
            .Contain(
                "([ProjectionLifecycleState] = 'Disabled' AND DATALENGTH([ProjectionLifecycleState]) = 8)"
            );
        _ddl.Should()
            .Contain(
                "([ProjectionLifecycleState] = 'Resetting' AND DATALENGTH([ProjectionLifecycleState]) = 9)"
            );
        _ddl.Should()
            .Contain(
                "([ProjectionLifecycleState] = 'Rebuilding' AND DATALENGTH([ProjectionLifecycleState]) = 10)"
            );
        _ddl.Should()
            .Contain(
                "([ProjectionLifecycleState] = 'Tracking' AND DATALENGTH([ProjectionLifecycleState]) = 8)"
            );
    }

    [Test]
    public void It_should_not_have_pg_jsonb_check()
    {
        _ddl.Should().NotContain("CK_DocumentCache_JsonObject");
        _ddl.Should().NotContain("jsonb_typeof");
    }

    // ── Nullable column ─────────────────────────────────────────────

    [Test]
    public void It_should_include_resource_key_id_in_descriptor_table()
    {
        // Denormalized from dms.Document so descriptor paging can root on dms.Descriptor.
        DescriptorTableColumnExtractor
            .ExtractMssqlColumns(_ddl)
            .Select(c => c.Name)
            .Should()
            .Contain("ResourceKeyId");
    }

    [Test]
    public void It_should_have_nullable_description_in_descriptor()
    {
        _ddl.Should().Contain("[Description] nvarchar(1024) NULL");
    }

    [Test]
    public void It_should_have_nullable_effective_begin_date_in_descriptor()
    {
        _ddl.Should().Contain("[EffectiveBeginDate] date NULL");
    }

    [Test]
    public void It_should_have_nullable_effective_end_date_in_descriptor()
    {
        _ddl.Should().Contain("[EffectiveEndDate] date NULL");
    }

    [Test]
    public void It_should_have_nullable_created_by_ownership_token_id_in_document()
    {
        _ddl.Should().Contain("[CreatedByOwnershipTokenId] smallint NULL");
    }

    // ── Foreign keys ────────────────────────────────────────────────

    [Test]
    public void It_should_have_all_five_foreign_keys()
    {
        _ddl.Should().Contain("[FK_Descriptor_DocumentResourceKey]");
        _ddl.Should().Contain("[FK_Document_ResourceKey]");
        _ddl.Should().Contain("[FK_DocumentCache_Document]");
        _ddl.Should().Contain("[FK_DocumentProjectionWork_Document]");
        _ddl.Should().Contain("[FK_SchemaComponent_EffectiveSchemaHash]");
    }

    [Test]
    public void It_should_have_composite_fk_descriptor_document_resource_key_with_no_action_delete_action()
    {
        // Same safety-net rule as the resource roots. SQL Server has no RESTRICT; its NO ACTION is the
        // single-probe check, whereas CASCADE compiles the Descriptor delete into the Document DELETE plan.
        var fkStatement = CoreDdlStatements.Extract(
            _ddl,
            "ADD CONSTRAINT [FK_Descriptor_DocumentResourceKey]"
        );

        fkStatement.Should().Contain("FOREIGN KEY ([DocumentId], [ResourceKeyId])");
        fkStatement.Should().Contain("REFERENCES [dms].[Document] ([DocumentId], [ResourceKeyId])");
        fkStatement.Should().Contain("ON DELETE NO ACTION");
        fkStatement.Should().NotContain("CASCADE");
    }

    [Test]
    public void It_should_not_emit_the_single_column_descriptor_foreign_keys()
    {
        // Exact quoted identifiers: FK_Descriptor_Document is a prefix of the composite FK's name.
        _ddl.Should().NotContain("[FK_Descriptor_Document]");
        _ddl.Should().NotContain("[FK_Descriptor_ResourceKey]");
    }

    [Test]
    public void It_should_have_cascade_deletes_where_specified()
    {
        _ddl.Should().Contain("ON DELETE CASCADE");
    }

    [Test]
    public void It_should_have_no_action_where_specified()
    {
        _ddl.Should().Contain("ON DELETE NO ACTION");
    }

    // ── Indexes ─────────────────────────────────────────────────────

    [Test]
    public void It_should_have_created_by_ownership_token_id_index()
    {
        _ddl.Should()
            .Contain(
                "CREATE INDEX [IX_Document_CreatedByOwnershipTokenId] ON [dms].[Document] ([CreatedByOwnershipTokenId]) WHERE [CreatedByOwnershipTokenId] IS NOT NULL;"
            );
        _ddl.Should()
            .NotContain(
                "CREATE INDEX [IX_Document_CreatedByOwnershipTokenId] ON [dms].[Document] ([CreatedByOwnershipTokenId]);"
            );
    }

    [Test]
    public void It_should_have_the_descriptor_identity_and_core_support_indexes()
    {
        _ddl.Should().Contain("[UX_Descriptor_UriLowered_ResourceKeyId]");
        _ddl.Should().Contain("[IX_Descriptor_ResourceKeyId_DocumentId]");
        _ddl.Should().Contain("[IX_Document_CreatedByOwnershipTokenId]");
        _ddl.Should().Contain("[IX_DocumentProjectionWork_FirstEnqueuedAt_DocumentId]");
        // Descriptor identity is covered by UX_Descriptor_UriLowered_ResourceKeyId. Descriptor paging roots
        // on dms.Descriptor, so dms.Document carries no ResourceKeyId index.
        // DocumentCache.DocumentUuid is deliberately non-indexed, and the old
        // ProjectName/ResourceName/LastModifiedAt scan index is no longer emitted.
        _ddl.Should().NotContain("[IX_Descriptor_Uri_Discriminator]");
        _ddl.Should().NotContain("[IX_DocumentCache_DocumentUuid]");
        _ddl.Should().NotContain("[IX_DocumentCache_ProjectName_ResourceName_LastModifiedAt]");
        _ddl.Should().NotContain("[IX_Document_ResourceKeyId_DocumentId]");
    }

    [Test]
    public void It_should_keep_a_non_persisted_descriptor_uri_without_an_index()
    {
        var columns = DescriptorTableColumnExtractor.ExtractMssqlColumns(_ddl);
        columns.Should().Contain(("Uri", "AS"));
        columns.Select(c => c.Name).Should().NotContain("Discriminator");
        _ddl.Should().Contain("[Uri] AS ([Namespace] + N'#' + [CodeValue]),");
        _ddl.Should().NotContain("UX_Descriptor_ResourceKeyId_Uri");
        _ddl.Should().NotContain("[Uri]);");
        _ddl.Should().NotContain("UX_Descriptor_Uri_Discriminator");
        _ddl.Should().NotContain("IX_Descriptor_Discriminator_ContentVersion");
    }

    [Test]
    public void It_should_use_a_non_persisted_lowered_uri_from_the_components_in_the_lowered_index()
    {
        var columns = DescriptorTableColumnExtractor.ExtractMssqlColumns(_ddl);
        columns.Should().Contain(("UriLowered", "AS"));
        _ddl.Should()
            .Contain(
                "[UriLowered] AS LOWER(([Namespace] + N'#' + [CodeValue]) COLLATE SQL_Latin1_General_CP1_CI_AS),"
            );
        _ddl.Should().NotContain("LOWER([Uri]");
        _ddl.Should().NotContain("PERSISTED");
        _ddl.Should()
            .Contain(
                "CREATE UNIQUE INDEX [UX_Descriptor_UriLowered_ResourceKeyId] ON [dms].[Descriptor] ([UriLowered], [ResourceKeyId]);"
            );
    }

    // ── MSSQL DocumentCache UUID validation trigger ─────────────────

    [Test]
    public void It_should_create_or_alter_document_cache_uuid_validation_trigger()
    {
        _ddl.Should().Contain("CREATE OR ALTER TRIGGER [dms].[TR_DocumentCache_ValidateDocumentUuid]");
        _ddl.Should().Contain("ON [dms].[DocumentCache]");
        _ddl.Should().Contain("AFTER INSERT, UPDATE");
    }

    [Test]
    public void It_should_emit_go_batch_separator_around_document_cache_uuid_validation_trigger()
    {
        var triggerIndex = _ddl.IndexOf(
            "CREATE OR ALTER TRIGGER [dms].[TR_DocumentCache_ValidateDocumentUuid]",
            StringComparison.Ordinal
        );
        triggerIndex.Should().BeGreaterThan(0);

        var precedingGo = _ddl.LastIndexOf("GO\n", triggerIndex, StringComparison.Ordinal);
        precedingGo
            .Should()
            .BeGreaterOrEqualTo(
                0,
                "expected GO batch separator before DocumentCache UUID validation trigger"
            );

        var trailingGo = _ddl.IndexOf("GO\n", triggerIndex, StringComparison.Ordinal);
        trailingGo
            .Should()
            .BeGreaterThan(triggerIndex, "expected GO batch separator after validation trigger");
    }

    [Test]
    public void It_should_validate_document_cache_uuid_from_document_id_without_json_parsing_or_execute_as()
    {
        var triggerStart = _ddl.IndexOf(
            "CREATE OR ALTER TRIGGER [dms].[TR_DocumentCache_ValidateDocumentUuid]",
            StringComparison.Ordinal
        );
        triggerStart.Should().BeGreaterOrEqualTo(0);
        var triggerEnd = _ddl.IndexOf("GO\n", triggerStart, StringComparison.Ordinal);
        triggerEnd.Should().BeGreaterThan(triggerStart);
        var triggerBody = _ddl[triggerStart..triggerEnd];

        triggerBody.Should().Contain("FROM inserted i");
        triggerBody.Should().Contain("INNER JOIN [dms].[Document] d ON d.[DocumentId] = i.[DocumentId]");
        triggerBody.Should().Contain("WHERE i.[DocumentUuid] <> d.[DocumentUuid]");
        triggerBody
            .Should()
            .Contain(
                $"THROW 50000, N'{DocumentCacheInventoryDefinition.DocumentCacheTriggers.MssqlValidateDocumentUuidFailureMessage}', 1;"
            );
        triggerBody.Should().NotContain("DocumentJson");
        triggerBody.Should().NotContain("EXECUTE AS");
    }

    // ── MSSQL descriptor stamping trigger ───────────────────────────

    [Test]
    public void It_should_create_or_alter_descriptor_stamping_trigger()
    {
        _ddl.Should().Contain("CREATE OR ALTER TRIGGER [dms].[TR_Descriptor_Stamp_Document]");
        _ddl.Should().Contain("ON [dms].[Descriptor]");
        _ddl.Should().Contain("AFTER INSERT, UPDATE, DELETE");
    }

    [Test]
    public void It_should_emit_go_batch_separator_around_descriptor_stamping_trigger()
    {
        var triggerIndex = _ddl.IndexOf(
            "CREATE OR ALTER TRIGGER [dms].[TR_Descriptor_Stamp_Document]",
            StringComparison.Ordinal
        );
        triggerIndex.Should().BeGreaterThan(0);

        var precedingGo = _ddl.LastIndexOf("GO\n", triggerIndex, StringComparison.Ordinal);
        precedingGo
            .Should()
            .BeGreaterOrEqualTo(0, "expected GO batch separator before descriptor stamping trigger");

        var trailingGo = _ddl.IndexOf("GO\n", triggerIndex, StringComparison.Ordinal);
        trailingGo
            .Should()
            .BeGreaterThan(triggerIndex, "expected GO batch separator after descriptor stamping trigger");
    }

    [Test]
    public void It_should_emit_affected_docs_cte_in_descriptor_stamping_trigger()
    {
        // INSERT rows have no deleted counterpart and copy the dms.Document default stamps.
        // UPDATE rows keep the null-safe diff predicate so no-op updates produce
        // no affected docs, including the recursive mirror-only UPDATE. DELETE rows are
        // included so descriptor deletes allocate the tombstone-facing content stamp.
        var triggerBody = ExtractMssqlTriggerBody(_ddl, "TR_Descriptor_Stamp_Document");
        triggerBody.Should().Contain(";WITH affectedDocs AS (");
        Regex.Replace(triggerBody, @"\s+", " ").Should().Contain("SELECT i.[DocumentId] FROM inserted i");
        triggerBody.Should().Contain("LEFT JOIN deleted del ON del.[DescriptorId] = i.[DescriptorId]");
        triggerBody.Should().Contain("WHERE del.[DescriptorId] IS NOT NULL AND (");
        // The branches are disjoint (changed updates vs pure deletes), so UNION ALL
        // avoids a pointless dedup sort on every descriptor statement.
        triggerBody.Should().Contain("UNION ALL");
        Regex.Replace(triggerBody, @"\s+", " ").Should().Contain("SELECT del.[DocumentId] FROM deleted del");
        triggerBody.Should().Contain("LEFT JOIN inserted i ON i.[DescriptorId] = del.[DescriptorId]");
        triggerBody.Should().Contain("WHERE i.[DescriptorId] IS NULL");
        triggerBody.Should().NotContain("del.[DocumentId] = i.[DocumentId]");
        triggerBody.Should().NotContain("i.[DocumentId] = del.[DocumentId]");
    }

    [Test]
    public void It_should_guard_the_descriptor_mirror_update_against_empty_stamped_worksets()
    {
        // Without this guard the mirror self-UPDATE re-fires the trigger even when
        // @stamped is empty, which recurses to the nesting limit on databases with
        // RECURSIVE_TRIGGERS ON (statement triggers fire on 0 affected rows).
        var guardStart = _ddl.IndexOf("IF EXISTS (SELECT 1 FROM @stamped)", StringComparison.Ordinal);
        guardStart.Should().BeGreaterOrEqualTo(0);

        var mirrorUpdateStart = _ddl.IndexOf("UPDATE r", guardStart, StringComparison.Ordinal);
        mirrorUpdateStart.Should().BeGreaterThan(guardStart);
    }

    [Test]
    public void It_should_emit_null_safe_per_column_diffs_for_descriptor_stamping_trigger()
    {
        // String columns must be wrapped in CAST(... AS varbinary(max)) for byte-level comparison.
        _ddl.Should()
            .Contain("(CAST(i.[Namespace] AS varbinary(max)) <> CAST(del.[Namespace] AS varbinary(max))");
        _ddl.Should()
            .Contain("(CAST(i.[CodeValue] AS varbinary(max)) <> CAST(del.[CodeValue] AS varbinary(max))");
        _ddl.Should()
            .Contain(
                "(CAST(i.[ShortDescription] AS varbinary(max)) <> CAST(del.[ShortDescription] AS varbinary(max))"
            );
        _ddl.Should()
            .Contain("(CAST(i.[Description] AS varbinary(max)) <> CAST(del.[Description] AS varbinary(max))");
        _ddl.Should().NotContain("i.[Discriminator]");
        _ddl.Should().NotContain("i.[Uri]");
        // Date columns must use plain <> (no CAST).
        _ddl.Should().Contain("(i.[EffectiveBeginDate] <> del.[EffectiveBeginDate]");
        _ddl.Should().Contain("(i.[EffectiveEndDate] <> del.[EffectiveEndDate]");
    }

    [Test]
    public void It_should_open_the_stamping_trigger_with_the_stamp_workset()
    {
        // FK_Descriptor_DocumentResourceKey owns the ResourceKeyId invariant, so the trigger carries
        // no equality guard ahead of the stamp workset.
        var triggerBody = ExtractMssqlTriggerBody(_ddl, "TR_Descriptor_Stamp_Document");

        triggerBody.Should().Contain("SET NOCOUNT ON;\n    DECLARE @stamped TABLE (");
        triggerBody.Should().NotContain("<> d.[ResourceKeyId]");
        triggerBody.Should().NotContain("THROW 50000");
        _ddl.Should().NotContain("dms.Descriptor.ResourceKeyId");
    }

    [Test]
    public void It_should_update_document_from_descriptor_stamping_trigger()
    {
        _ddl.Should().Contain("UPDATE d");
        _ddl.Should().Contain("SET d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]");
        ExtractMssqlTriggerBody(_ddl, "TR_Descriptor_Stamp_Document")
            .Should()
            .NotContain("d.[ContentLastModifiedAt]");
        _ddl.Should().Contain("FROM [dms].[Document] d");
        _ddl.Should().Contain("INNER JOIN affectedDocs a ON d.[DocumentId] = a.[DocumentId]");
    }

    [Test]
    public void It_should_copy_existing_document_version_for_descriptor_inserts()
    {
        _ddl.Should().Contain("INSERT INTO @stamped ([DocumentId], [ContentVersion])");
        _ddl.Should().Contain("SELECT d.[DocumentId], d.[ContentVersion]");
        _ddl.Should().Contain("FROM [dms].[Document] d");
        _ddl.Should().Contain("INNER JOIN inserted i ON d.[DocumentId] = i.[DocumentId]");
        _ddl.Should().Contain("LEFT JOIN deleted del ON del.[DescriptorId] = i.[DescriptorId]");
        _ddl.Should().Contain("WHERE del.[DescriptorId] IS NULL;");
    }

    private const string DescriptorStampClock =
        "DECLARE @stampTransactionId bigint = CURRENT_TRANSACTION_ID(); DECLARE @stampedAt datetime2(7); SET @stampedAt = CASE WHEN CAST(SESSION_CONTEXT(N'dms.StampTransactionId') AS bigint) = @stampTransactionId THEN CAST(SESSION_CONTEXT(N'dms.StampedAt') AS datetime2(7)) END; IF @stampedAt IS NULL BEGIN SET @stampedAt = sysutcdatetime(); EXEC sys.sp_set_session_context @key = N'dms.StampedAt', @value = @stampedAt; EXEC sys.sp_set_session_context @key = N'dms.StampTransactionId', @value = @stampTransactionId; END";

    /// <summary>
    /// Only the descriptor INSERT firing (empty deleted set) initializes the creation time, from the
    /// same captured value as the initial last-modified time; update and delete firings keep the
    /// single owner stamp.
    /// </summary>
    [Test]
    public void It_should_initialize_the_descriptor_creation_timestamp_only_in_the_insert_firing_branch()
    {
        var triggerBody = Regex.Replace(
            ExtractMssqlTriggerBody(_ddl, "TR_Descriptor_Stamp_Document"),
            @"\s+",
            " "
        );

        triggerBody
            .Should()
            .Contain(
                "IF EXISTS (SELECT 1 FROM @stamped) BEGIN "
                    + DescriptorStampClock
                    + " IF EXISTS (SELECT 1 FROM deleted) BEGIN UPDATE r SET r.[ContentVersion] = s.[ContentVersion], r.[ContentLastModifiedAt] = @stampedAt FROM [dms].[Descriptor] r WITH (FORCESEEK) INNER JOIN @stamped s ON s.[DocumentId] = r.[DocumentId]; END ELSE BEGIN UPDATE r SET r.[ContentVersion] = s.[ContentVersion], r.[ContentLastModifiedAt] = @stampedAt, r.[ContentCreatedAt] = @stampedAt FROM [dms].[Descriptor] r WITH (FORCESEEK) INNER JOIN @stamped s ON s.[DocumentId] = r.[DocumentId]; END END"
            );
        triggerBody.Split("[ContentCreatedAt]", StringSplitOptions.None).Length.Should().Be(2);
    }

    [Test]
    public void It_should_capture_descriptor_document_versions_and_stamp_the_descriptor()
    {
        _ddl.Should().Contain("DECLARE @stamped TABLE (");
        _ddl.Should().Contain("OUTPUT inserted.[DocumentId], inserted.[ContentVersion] INTO @stamped");
        _ddl.Should().Contain("UPDATE r");
        _ddl.Should().Contain("SET r.[ContentVersion] = s.[ContentVersion],");
        _ddl.Should().Contain("r.[ContentLastModifiedAt] = @stampedAt");
        _ddl.Should().Contain("FROM [dms].[Descriptor] r");
        // FORCESEEK is a table hint on the mirror target, so the join still terminates the statement.
        _ddl.Should().Contain("FROM [dms].[Descriptor] r WITH (FORCESEEK)");
        _ddl.Should().Contain("INNER JOIN @stamped s ON s.[DocumentId] = r.[DocumentId];");

        // A scanning plan for this statement takes update locks across descriptor rows the
        // transaction never touched, which is the measured deadlock cycle. FORCESEEK forbids the
        // scan; RECOMPILE was measured to cost a compile on every descriptor write, and
        // OPTION (LOOP JOIN) was measured not to prevent the contention at all.
        var triggerBody = ExtractMssqlTriggerBody(_ddl, "TR_Descriptor_Stamp_Document");
        triggerBody.Should().NotContain("OPTION (");
        triggerBody.Should().NotContain("d.[ContentLastModifiedAt]");
        triggerBody.Should().NotContain("inserted.[ContentLastModifiedAt]");
        triggerBody.Should().NotContain("s.[ContentLastModifiedAt]");
        triggerBody.Should().NotContain("[ContentLastModifiedAt] datetime2(7) NOT NULL");
    }

    /// <summary>
    /// The whole guard predicate as one literal, so the NOT EXISTS disjunct cannot go missing:
    /// UPDATE() is false for every column on a DELETE, so without it the guard would skip the delete
    /// branch and descriptor deletes would silently stop stamping. The disjunction covers exactly the
    /// stored columns the affectedDocs value diff uses.
    /// </summary>
    [Test]
    public void It_should_guard_the_descriptor_content_stamp_with_a_deleted_probe_and_stored_column_prefilter()
    {
        ExtractMssqlTriggerBody(_ddl, "TR_Descriptor_Stamp_Document")
            .Should()
            .Contain(
                "IF EXISTS (SELECT 1 FROM deleted) AND (NOT EXISTS (SELECT 1 FROM inserted) "
                    + "OR UPDATE([Namespace]) OR UPDATE([CodeValue]) OR UPDATE([ShortDescription]) "
                    + "OR UPDATE([Description]) OR UPDATE([EffectiveBeginDate]) "
                    + "OR UPDATE([EffectiveEndDate]))"
            );
    }

    /// <summary>
    /// The stamp columns are stamp targets rather than client content, and ResourceKeyId is immutable
    /// and denormalized at insert - both are excluded from the no-op diff, so both must stay out of the
    /// pre-filter that shadows it.
    /// </summary>
    [Test]
    public void It_should_not_prefilter_the_descriptor_content_stamp_on_stamp_or_immutable_columns()
    {
        var triggerBody = ExtractMssqlTriggerBody(_ddl, "TR_Descriptor_Stamp_Document");

        triggerBody.Should().NotContain("UPDATE([ContentVersion])");
        triggerBody.Should().NotContain("UPDATE([ContentLastModifiedAt])");
        triggerBody.Should().NotContain("UPDATE([ContentCreatedAt])");
        triggerBody.Should().NotContain("UPDATE([ResourceKeyId])");
        triggerBody.Should().NotContain("UPDATE([DescriptorId])");
        triggerBody.Should().NotContain("UPDATE([DocumentId])");
    }

    [Test]
    public void It_should_place_the_descriptor_affected_docs_workset_inside_the_guard()
    {
        var triggerBody = ExtractMssqlTriggerBody(_ddl, "TR_Descriptor_Stamp_Document");

        var stampedPrepopulationStart = triggerBody.IndexOf(
            "INSERT INTO @stamped ([DocumentId], [ContentVersion])",
            StringComparison.Ordinal
        );
        var guardStart = triggerBody.IndexOf(
            "IF EXISTS (SELECT 1 FROM deleted) AND (NOT EXISTS (SELECT 1 FROM inserted) OR UPDATE(",
            StringComparison.Ordinal
        );
        var worksetStart = triggerBody.IndexOf(";WITH affectedDocs AS (", StringComparison.Ordinal);
        var documentUpdateStart = triggerBody.IndexOf(
            "INNER JOIN affectedDocs a ON d.[DocumentId] = a.[DocumentId];",
            StringComparison.Ordinal
        );
        var mirrorGuardStart = triggerBody.IndexOf(
            "IF EXISTS (SELECT 1 FROM @stamped)",
            StringComparison.Ordinal
        );

        guardStart.Should().BeGreaterThan(0);

        // The pre-population must keep running for a pure INSERT, which the guard skips: it is what
        // carries the document's existing stamps into the mirror.
        stampedPrepopulationStart
            .Should()
            .BeInRange(0, guardStart, "@stamped pre-population must stay outside the guard");

        worksetStart.Should().BeGreaterThan(guardStart);
        documentUpdateStart.Should().BeGreaterThan(worksetStart);
        mirrorGuardStart
            .Should()
            .BeGreaterThan(documentUpdateStart, "the mirror stamp must follow the guarded block");
    }

    [Test]
    public void It_should_diff_every_non_key_descriptor_column_in_stamping_trigger()
    {
        // Drift guard: same intent as the PG sibling test. Strings must be wrapped in
        // CAST(... AS varbinary(max)) so case-only / trailing-space-only changes are
        // detected under default CI collation; non-string columns use plain <>. If a
        // future column addition forgets to wire the right comparator, this test fails.
        // The change-version mirror columns are stamp targets, not client content, so they are
        // intentionally excluded from the no-op diff (see change-queries.md invariant #5).
        // ResourceKeyId is denormalized at insert and immutable, so it is likewise excluded:
        // a migration backfill UPDATE of that column must not bump stamps.
        // FK_Descriptor_DocumentResourceKey, not the trigger, rejects values that diverge from
        // dms.Document.
        string[] stampColumns = ["ContentVersion", "ContentLastModifiedAt", "ContentCreatedAt"];
        string[] immutableColumns = ["DescriptorId", "DocumentId", "ResourceKeyId"];
        var descriptorTriggerBody = ExtractMssqlTriggerBody(_ddl, "TR_Descriptor_Stamp_Document");
        var columns = DescriptorTableColumnExtractor.ExtractMssqlColumns(_ddl);
        columns.Should().NotBeEmpty("Descriptor CREATE TABLE block must be parseable");
        columns
            .Select(c => c.Name)
            .Should()
            .Contain("DescriptorId", "sanity check the extractor found PK column");

        foreach (
            var (name, type) in columns.Where(c =>
                !stampColumns.Contains(c.Name) && !immutableColumns.Contains(c.Name) && c.Type != "AS"
            )
        )
        {
            var isStringType = type.Contains("char", StringComparison.OrdinalIgnoreCase);
            var expected = isStringType
                ? $"CAST(i.[{name}] AS varbinary(max)) <> CAST(del.[{name}] AS varbinary(max))"
                : $"i.[{name}] <> del.[{name}]";
            descriptorTriggerBody
                .Should()
                .Contain(
                    expected,
                    $"descriptor stamping trigger must compare {name} ({type}); "
                        + "update _descriptorStoredColumns in CoreDdlEmitter when adding columns"
                );
        }

        foreach (
            var excludedColumn in stampColumns.Concat(immutableColumns).Append("Uri").Append("UriLowered")
        )
        {
            descriptorTriggerBody
                .Should()
                .NotContain(
                    $"i.[{excludedColumn}] <> del.[{excludedColumn}]",
                    "stamp targets and immutable columns must not appear in the no-op diff"
                );
        }
    }

    // ── No authorization objects ─────────────────────────────────────

    [Test]
    public void It_should_not_contain_auth_schema_objects()
    {
        _ddl.Should().NotContain("[auth]");
        _ddl.Should().NotContain("DocumentSubject");
    }

    // ── Canonicalization ─────────────────────────────────────────────

    [Test]
    public void It_should_use_unix_line_endings()
    {
        _ddl.Should().NotContain("\r");
    }

    [Test]
    public void It_should_not_have_trailing_whitespace_on_any_line()
    {
        var lines = _ddl.Split('\n');
        foreach (var line in lines)
        {
            line.Should().Be(line.TrimEnd(), $"Line has trailing whitespace: [{line}]");
        }
    }

    [Test]
    public void It_should_create_get_max_change_version_function()
    {
        _ddl.Should().Contain("CREATE OR ALTER FUNCTION [dms].[GetMaxChangeVersion]()");
    }

    [Test]
    public void It_should_emit_get_max_change_version_after_change_version_sequence()
    {
        var sequence = _ddl.IndexOf(
            "CREATE SEQUENCE [dms].[ChangeVersionSequence]",
            StringComparison.Ordinal
        );
        var function = _ddl.IndexOf("[dms].[GetMaxChangeVersion]", StringComparison.Ordinal);

        sequence.Should().BeGreaterThan(0);
        function.Should().BeGreaterThan(sequence);
    }

    [Test]
    public void It_should_emit_get_max_change_version_before_phase_5_tables()
    {
        var function = _ddl.IndexOf("[dms].[GetMaxChangeVersion]", StringComparison.Ordinal);
        var phase5 = _ddl.IndexOf("Phase 5: Tables", StringComparison.Ordinal);

        function.Should().BeGreaterThan(0);
        function.Should().BeLessThan(phase5);
    }

    [Test]
    public void It_should_isolate_each_function_in_its_own_go_batch()
    {
        var search = 0;
        var occurrences = 0;
        while (true)
        {
            var idx = _ddl.IndexOf("CREATE OR ALTER FUNCTION", search, StringComparison.Ordinal);
            if (idx < 0)
            {
                break;
            }
            occurrences++;

            var goIdx = _ddl.LastIndexOf("GO\n", idx, StringComparison.Ordinal);
            goIdx
                .Should()
                .BeGreaterOrEqualTo(0, "every CREATE OR ALTER FUNCTION must be preceded by a GO line");
            var between = _ddl.Substring(goIdx + 3, idx - goIdx - 3);
            between.Trim().Should().BeEmpty("GO should immediately precede CREATE OR ALTER FUNCTION");

            search = idx + 1;
        }

        occurrences.Should().Be(1, "expected exactly one function batch: GetMaxChangeVersion");
    }

    [Test]
    public void It_should_bind_get_max_change_version_to_document_content_version_sequence()
    {
        _ddl.Should()
            .Contain(
                "CONSTRAINT [DF_Document_ContentVersion] DEFAULT (NEXT VALUE FOR [dms].[ChangeVersionSequence])"
            );
        _ddl.Should().Contain("seq.name = 'ChangeVersionSequence' AND sch.name = 'dms'");
    }

    private static string ExtractMssqlTriggerBody(string ddl, string triggerName)
    {
        var triggerStart = ddl.IndexOf(
            $"CREATE OR ALTER TRIGGER [dms].[{triggerName}]",
            StringComparison.Ordinal
        );
        triggerStart.Should().BeGreaterOrEqualTo(0);

        var triggerEnd = ddl.IndexOf("\nGO", triggerStart, StringComparison.Ordinal);
        triggerEnd.Should().BeGreaterThan(triggerStart);

        return ddl[triggerStart..triggerEnd];
    }
}

// ═══════════════════════════════════════════════════════════════════
// SQL Server transactional enqueue
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_CoreDdlEmitter_With_MssqlDialect_Enqueue
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var emitter = new CoreDdlEmitter(new MssqlDialect(new MssqlDialectRules()));
        _ddl = emitter.Emit();
    }

    [Test]
    public void It_should_emit_one_Mssql_Enqueue_trigger_without_execute_as()
    {
        var triggerBody = ExtractEnqueueTrigger(_ddl);

        CountOccurrences(_ddl, "CREATE OR ALTER TRIGGER [dms].[TR_Document_EnqueueProjectionWork]")
            .Should()
            .Be(1);
        triggerBody.Should().Contain("ON [dms].[Document]");
        triggerBody.Should().Contain("AFTER INSERT, UPDATE");
        triggerBody.Should().Contain("FROM inserted i");
        triggerBody.Should().Contain("LEFT JOIN deleted del ON del.[DocumentId] = i.[DocumentId]");
        triggerBody.Should().NotContain("EXECUTE AS");
    }

    [Test]
    public void It_should_emit_Mssql_Enqueue_lifecycle_gate_and_missing_state_failure()
    {
        var triggerBody = ExtractEnqueueTrigger(_ddl);

        CountOccurrences(triggerBody, "WHERE [StateId] = 1;").Should().Be(1);
        triggerBody.Should().Contain("DECLARE @lifecycleState varchar(16);");
        triggerBody.Should().Contain("SELECT @lifecycleState = [ProjectionLifecycleState]");
        triggerBody.Should().Contain("FROM [dms].[DocumentCacheState]");
        triggerBody.Should().Contain("IF @lifecycleState IS NULL");
        triggerBody
            .Should()
            .Contain(
                "THROW 50000, N'dms.DocumentCacheState singleton row is missing or unreadable for projection enqueue.', 1;"
            );
        triggerBody.Should().Contain("IF NOT (");
        triggerBody
            .Should()
            .Contain(
                "(@lifecycleState COLLATE Latin1_General_100_BIN2 = 'Disabled' AND DATALENGTH(@lifecycleState) = 8)"
            );
        triggerBody
            .Should()
            .Contain(
                "OR (@lifecycleState COLLATE Latin1_General_100_BIN2 = 'Resetting' AND DATALENGTH(@lifecycleState) = 9)"
            );
        triggerBody
            .Should()
            .Contain(
                "OR (@lifecycleState COLLATE Latin1_General_100_BIN2 = 'Rebuilding' AND DATALENGTH(@lifecycleState) = 10)"
            );
        triggerBody
            .Should()
            .Contain(
                "OR (@lifecycleState COLLATE Latin1_General_100_BIN2 = 'Tracking' AND DATALENGTH(@lifecycleState) = 8)"
            );
        triggerBody
            .Should()
            .Contain(
                "THROW 50000, N'dms.DocumentCacheState.ProjectionLifecycleState has unsupported value for projection enqueue.', 1;"
            );
        triggerBody
            .Should()
            .Contain(
                "IF @lifecycleState COLLATE Latin1_General_100_BIN2 = 'Disabled' AND DATALENGTH(@lifecycleState) = 8"
            );
        triggerBody.Should().Contain("RETURN;");
    }

    [Test]
    public void It_should_emit_Mssql_Enqueue_filter_for_inserts_and_changed_content_versions()
    {
        var triggerBody = ExtractEnqueueTrigger(_ddl);

        triggerBody.Should().Contain("INSERT INTO @required ([DocumentId], [RequiredContentVersion])");
        triggerBody.Should().Contain("SELECT i.[DocumentId], MAX(i.[ContentVersion])");
        triggerBody.Should().Contain("FROM inserted i");
        triggerBody.Should().Contain("LEFT JOIN deleted del ON del.[DocumentId] = i.[DocumentId]");
        triggerBody
            .Should()
            .Contain("WHERE del.[DocumentId] IS NULL OR i.[ContentVersion] <> del.[ContentVersion]");
        triggerBody.Should().Contain("GROUP BY i.[DocumentId];");
    }

    [Test]
    public void It_should_emit_Mssql_Enqueue_monotonic_upsert_with_one_statement_timestamp()
    {
        var triggerBody = ExtractEnqueueTrigger(_ddl);

        CountOccurrences(triggerBody, "SYSUTCDATETIME()").Should().Be(1);
        triggerBody.Should().Contain("DECLARE @enqueuedAt datetime2(7) = SYSUTCDATETIME();");
        triggerBody.Should().Contain("SET work.[RequiredContentVersion] = req.[RequiredContentVersion],");
        triggerBody.Should().Contain("work.[LastEnqueuedAt] = @enqueuedAt");
        triggerBody.Should().Contain("FROM @required req");
        triggerBody
            .Should()
            .Contain(
                "INNER LOOP JOIN [dms].[DocumentProjectionWork] work WITH (UPDLOCK, ROWLOCK) ON work.[DocumentId] = req.[DocumentId]"
            );
        triggerBody.Should().Contain("WHERE work.[RequiredContentVersion] < req.[RequiredContentVersion]");
        triggerBody.Should().Contain("OPTION (FORCE ORDER);");
        triggerBody
            .Should()
            .Contain(
                "INSERT INTO [dms].[DocumentProjectionWork] ([DocumentId], [RequiredContentVersion], [FirstEnqueuedAt], [LastEnqueuedAt])"
            );
        triggerBody
            .Should()
            .Contain("SELECT req.[DocumentId], req.[RequiredContentVersion], @enqueuedAt, @enqueuedAt");
        triggerBody.Should().Contain("WHERE NOT EXISTS (");
        triggerBody
            .Should()
            .Contain("FROM [dms].[DocumentProjectionWork] work WITH (UPDLOCK, HOLDLOCK, ROWLOCK)");

        var updateStart = triggerBody.IndexOf("UPDATE work", StringComparison.Ordinal);
        var insertStart = triggerBody.IndexOf(
            "INSERT INTO [dms].[DocumentProjectionWork]",
            StringComparison.Ordinal
        );
        updateStart.Should().BeGreaterOrEqualTo(0);
        insertStart.Should().BeGreaterThan(updateStart);
        var updateBody = triggerBody[updateStart..insertStart];
        updateBody.Should().NotContain("[FirstEnqueuedAt]");
    }

    [Test]
    public void It_should_not_emit_Mssql_Enqueue_runtime_identity_grants_cdc_or_server_config_reads()
    {
        _ddl.Should().NotContain("edfi_dms_enqueue_owner");
        _ddl.Should().NotContain("CREATE USER");
        _ddl.Should().NotContain("CREATE ROLE");
        _ddl.Should().NotContain("GRANT");
        _ddl.Should().NotContain("cdc");
        _ddl.Should().NotContain("sys.configurations");
        _ddl.Should().NotContain("EXECUTE AS");
    }

    private static string ExtractEnqueueTrigger(string ddl)
    {
        var triggerStart = ddl.IndexOf(
            "CREATE OR ALTER TRIGGER [dms].[TR_Document_EnqueueProjectionWork]",
            StringComparison.Ordinal
        );
        triggerStart.Should().BeGreaterOrEqualTo(0);

        var triggerEnd = ddl.IndexOf("\nGO", triggerStart, StringComparison.Ordinal);
        triggerEnd.Should().BeGreaterThan(triggerStart);

        return ddl[triggerStart..triggerEnd];
    }

    private static int CountOccurrences(string value, string pattern)
    {
        var count = 0;
        var index = 0;
        while ((index = value.IndexOf(pattern, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += pattern.Length;
        }

        return count;
    }
}

// ═══════════════════════════════════════════════════════════════════
// SharedDescriptor tombstone tests
// ═══════════════════════════════════════════════════════════════════

/// <summary>
/// Builds a <see cref="TrackedChangeTableInfo"/> for the shared descriptor tombstone fixture used by
/// <see cref="Given_CoreDdlEmitter_With_SharedDescriptor_TrackedChange_Pgsql"/>,
/// <see cref="Given_CoreDdlEmitter_With_SharedDescriptor_TrackedChange_Mssql"/>, and
/// <see cref="Given_CoreDdlEmitter_With_NonDescriptor_TrackedChange_Kind"/>.
/// </summary>
internal static class SharedDescriptorTrackedChangeFixture
{
    internal static TrackedChangeTableInfo Build() =>
        new(
            new DbTableName(new DbSchemaName("tracked_changes_edfi"), "Descriptor"),
            TrackedChangeTableKind.SharedDescriptor,
            DmsTableNames.Descriptor,
            [
                new TrackedChangeColumnInfo(
                    new DbColumnName("OldNamespace"),
                    new DbColumnName("NewNamespace"),
                    "$.namespace",
                    null,
                    IsOldColumnNullable: false,
                    IsNewColumnNullable: true,
                    new RelationalScalarType(ScalarKind.String),
                    TrackedChangeColumnRole.Scalar,
                    TrackedChangeColumnOrigin.Identity
                ),
                new TrackedChangeColumnInfo(
                    new DbColumnName("OldCodeValue"),
                    new DbColumnName("NewCodeValue"),
                    "$.codeValue",
                    null,
                    IsOldColumnNullable: false,
                    IsNewColumnNullable: true,
                    new RelationalScalarType(ScalarKind.String),
                    TrackedChangeColumnRole.Scalar,
                    TrackedChangeColumnOrigin.Identity
                ),
            ],
            [
                new TrackedChangeSystemColumnInfo(
                    TrackedChangeSystemColumnRole.ResourceKeyId,
                    new DbColumnName("ResourceKeyId"),
                    null,
                    IsNullable: false,
                    IsPrimaryKey: false
                ),
                new TrackedChangeSystemColumnInfo(
                    TrackedChangeSystemColumnRole.Id,
                    new DbColumnName("Id"),
                    null,
                    IsNullable: false,
                    IsPrimaryKey: false
                ),
                new TrackedChangeSystemColumnInfo(
                    TrackedChangeSystemColumnRole.ChangeVersion,
                    new DbColumnName("ChangeVersion"),
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    IsPrimaryKey: true
                ),
                new TrackedChangeSystemColumnInfo(
                    TrackedChangeSystemColumnRole.DocumentId,
                    new DbColumnName("DocumentId"),
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    IsPrimaryKey: false
                ),
                new TrackedChangeSystemColumnInfo(
                    TrackedChangeSystemColumnRole.CreatedAt,
                    new DbColumnName("CreatedAt"),
                    null,
                    IsNullable: false,
                    IsPrimaryKey: false
                ),
            ],
            [new DbColumnName("ChangeVersion")],
            [],
            []
        );
}

[TestFixture]
public class Given_CoreDdlEmitter_With_SharedDescriptor_TrackedChange_Pgsql
{
    private string _ddl = default!;
    private static readonly ISqlDialect _pgsqlDialect = new PgsqlDialect(new PgsqlDialectRules());

    [SetUp]
    public void Setup()
    {
        _ddl = new CoreDdlEmitter(_pgsqlDialect, SharedDescriptorTrackedChangeFixture.Build()).Emit();
    }

    [Test]
    public void It_should_contain_insert_into_tracked_changes_descriptor()
    {
        _ddl.Should().Contain("INSERT INTO \"tracked_changes_edfi\".\"Descriptor\"");
    }

    [Test]
    public void It_should_read_resource_key_id_namespace_and_code_value_from_old_image()
    {
        _ddl.Should().Contain("OLD.\"ResourceKeyId\"");
        _ddl.Should().Contain("OLD.\"Namespace\"");
        _ddl.Should().Contain("OLD.\"CodeValue\"");
    }

    [Test]
    public void It_should_read_the_document_id_system_column_from_the_old_image()
    {
        // Column list ends with Id, ChangeVersion, DocumentId; the DocumentId value is the OLD row's key.
        _ddl.Should()
            .Contain("\"Id\",\n            \"ChangeVersion\",\n            \"DocumentId\"\n        )");
        _ddl.Should().Contain("doc.\"ContentVersion\",\n            OLD.\"DocumentId\"\n        FROM");
    }

    [Test]
    public void It_should_read_document_uuid_and_content_version_from_doc_join()
    {
        _ddl.Should().Contain("doc.\"DocumentUuid\"");
        _ddl.Should().Contain("doc.\"ContentVersion\"");
    }

    [Test]
    public void It_should_place_tombstone_insert_after_document_update_and_before_return_old_in_delete_branch()
    {
        var deleteStart = _ddl.IndexOf("ELSIF TG_OP = 'DELETE' THEN", StringComparison.Ordinal);
        deleteStart.Should().BeGreaterOrEqualTo(0);

        var documentUpdate = _ddl.IndexOf(
            "WHERE \"DocumentId\" = OLD.\"DocumentId\";",
            deleteStart,
            StringComparison.Ordinal
        );
        documentUpdate.Should().BeGreaterThan(deleteStart);

        var tombstoneInsert = _ddl.IndexOf(
            "INSERT INTO \"tracked_changes_edfi\".\"Descriptor\"",
            deleteStart,
            StringComparison.Ordinal
        );
        tombstoneInsert.Should().BeGreaterThan(documentUpdate);

        var returnOld = _ddl.IndexOf("RETURN OLD;", deleteStart, StringComparison.Ordinal);
        returnOld.Should().BeGreaterThan(tombstoneInsert);
    }

    [Test]
    public void It_should_not_contain_tracked_changes_when_no_inventory_provided()
    {
        var noInventoryDdl = new CoreDdlEmitter(_pgsqlDialect).Emit();
        noInventoryDdl.Should().NotContain("tracked_changes_edfi");
    }
}

[TestFixture]
public class Given_CoreDdlEmitter_With_SharedDescriptor_TrackedChange_Mssql
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = new MssqlDialect(new MssqlDialectRules());
        _ddl = new CoreDdlEmitter(dialect, SharedDescriptorTrackedChangeFixture.Build()).Emit();
    }

    [Test]
    public void It_should_guard_tombstone_with_deleted_exists_and_not_inserted_exists()
    {
        _ddl.Should().Contain("IF EXISTS (SELECT 1 FROM deleted) AND NOT EXISTS (SELECT 1 FROM inserted)");
    }

    [Test]
    public void It_should_capture_descriptor_stamp_and_history_rows_and_emit_initialization_observations()
    {
        _ddl.Should().Contain("SET @dmsCanonicalStampRows += ROWCOUNT_BIG();");
        _ddl.Should().Contain("SET @dmsCanonicalHistoryRows += ROWCOUNT_BIG();");
        _ddl.Should().Contain("RAISERROR(N'DMS1017|1|%s|%I64d|%I64d', 10, 1,");
        _ddl.Should()
            .Contain(
                "IF (EXISTS (SELECT 1 FROM inserted) OR EXISTS (SELECT 1 FROM deleted)) AND @dmsCanonicalToken IS NOT NULL"
            );
    }

    [Test]
    public void It_should_contain_insert_into_tracked_changes_descriptor()
    {
        _ddl.Should().Contain("INSERT INTO [tracked_changes_edfi].[Descriptor]");
    }

    [Test]
    public void It_should_read_resource_key_id_namespace_and_code_value_from_del_alias()
    {
        _ddl.Should().Contain("del.[ResourceKeyId]");
        _ddl.Should().Contain("del.[Namespace]");
        _ddl.Should().Contain("del.[CodeValue]");
    }

    [Test]
    public void It_should_read_the_document_id_system_column_from_the_deleted_row()
    {
        _ddl.Should().Contain("[Id],\n            [ChangeVersion],\n            [DocumentId]\n        )");
        _ddl.Should()
            .Contain("doc.[ContentVersion],\n            del.[DocumentId]\n        FROM deleted del");
    }

    [Test]
    public void It_should_read_document_uuid_and_content_version_from_doc_join()
    {
        _ddl.Should().Contain("doc.[DocumentUuid]");
        _ddl.Should().Contain("doc.[ContentVersion]");
    }

    [Test]
    public void It_should_join_deleted_del_and_document_doc_in_from_clause()
    {
        _ddl.Should().Contain("FROM deleted del");
        _ddl.Should().Contain("INNER JOIN [dms].[Document] doc ON doc.[DocumentId] = del.[DocumentId]");
    }

    [Test]
    public void It_should_place_the_tombstone_after_the_document_stamp_update()
    {
        var documentStampUpdate = _ddl.IndexOf(
            "OUTPUT inserted.[DocumentId], inserted.[ContentVersion] INTO @stamped",
            StringComparison.Ordinal
        );
        documentStampUpdate.Should().BeGreaterOrEqualTo(0);

        var tombstoneGuard = _ddl.IndexOf(
            "IF EXISTS (SELECT 1 FROM deleted) AND NOT EXISTS (SELECT 1 FROM inserted)",
            StringComparison.Ordinal
        );
        tombstoneGuard.Should().BeGreaterThan(documentStampUpdate);
    }

    [Test]
    public void It_should_not_have_standalone_semicolon_line_in_tombstone_block()
    {
        // House style: terminator must be on the last content line, not on a line by itself.
        var tombstoneStart = _ddl.IndexOf(
            "IF EXISTS (SELECT 1 FROM deleted) AND NOT EXISTS (SELECT 1 FROM inserted)",
            StringComparison.Ordinal
        );
        tombstoneStart.Should().BeGreaterOrEqualTo(0);
        var tombstoneEnd = _ddl.IndexOf("END", tombstoneStart + 1, StringComparison.Ordinal);
        tombstoneEnd.Should().BeGreaterThan(tombstoneStart);
        var tombstoneBlock = _ddl[tombstoneStart..tombstoneEnd];
        tombstoneBlock.Should().NotContain("\n;\n");
    }
}

[TestFixture]
public class Given_CoreDdlEmitter_With_NonDescriptor_TrackedChange_Kind
{
    [Test]
    public void It_should_throw_when_kind_is_not_shared_descriptor()
    {
        var dialect = new PgsqlDialect(new PgsqlDialectRules());
        var fixture = SharedDescriptorTrackedChangeFixture.Build() with
        {
            Kind = TrackedChangeTableKind.Resource,
        };

        var act = () => new CoreDdlEmitter(dialect, fixture);

        act.Should().Throw<InvalidOperationException>().WithMessage("*SharedDescriptor*");
    }
}

/// <summary>
/// Test fixture for the core-owned descriptor stamping trigger. The trigger is derived into
/// <c>DerivedRelationalModelSet.TriggersInCreateOrder</c> (by <c>DeriveTriggerInventoryPass</c>) so its
/// change-tracking attachment flows through manifests/planners, but <c>dms.Descriptor</c> is a core
/// table whose stamping trigger SQL is rendered by <see cref="CoreDdlEmitter"/>. These tests pin the
/// rendered name and target table; <c>DeriveTriggerInventoryPassTests</c> pins the derived entry to the
/// same literals, and the two together guard against drift between the derivation constants and the
/// rendered DDL.
/// </summary>
[TestFixture]
public class Given_CoreDdlEmitter_Descriptor_Stamping_Trigger_Metadata
{
    private string _pgsqlDdl = default!;

    [SetUp]
    public void Setup()
    {
        _pgsqlDdl = new CoreDdlEmitter(new PgsqlDialect(new PgsqlDialectRules())).Emit();
    }

    [Test]
    public void It_should_render_the_descriptor_stamping_trigger_targeting_dms_Descriptor()
    {
        _pgsqlDdl.Should().Contain("CREATE TRIGGER \"TR_Descriptor_Stamp_Document\"");
        _pgsqlDdl.Should().Contain("AFTER INSERT OR UPDATE OR DELETE ON \"dms\".\"Descriptor\"");
    }

    [Test]
    public void It_should_emit_exactly_one_descriptor_stamping_trigger()
    {
        CountOccurrences(_pgsqlDdl, "CREATE TRIGGER \"TR_Descriptor_Stamp_Document\"").Should().Be(1);
    }

    [Test]
    public void It_should_not_emit_the_derived_descriptor_change_version_index()
    {
        // IX_Descriptor_ResourceKeyId_ContentVersion_DocumentId is derived-inventory-owned and rendered once by the
        // relational DDL emitter; the core emitter must not also emit it (which would duplicate it in the
        // full DDL). The core emitter owns the ResourceKeyId paging and lowered whole-URI identity indexes.
        _pgsqlDdl.Should().NotContain("IX_Descriptor_ResourceKeyId_ContentVersion_DocumentId");
        _pgsqlDdl.Should().NotContain("IX_Descriptor_Discriminator_ContentVersion");
        _pgsqlDdl.Should().NotContain("IX_Descriptor_Uri_Discriminator");
        _pgsqlDdl.Should().NotContain("UX_Descriptor_ResourceKeyId_Uri");
        _pgsqlDdl.Should().Contain("UX_Descriptor_UriLowered_ResourceKeyId");
        _pgsqlDdl.Should().NotContain("UX_Descriptor_Uri_Discriminator");
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;

        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }
}

/// <summary>
/// The full authoritative DS 5.2 DDL installs no referential-identity artifact: no table, trigger,
/// <c>uuidv5</c> function, <c>digest()</c> call, <c>pgcrypto</c> extension or unlowered descriptor URI
/// index. The lowered descriptor URI index stays.
/// </summary>
[TestFixture(SqlDialect.Pgsql)]
[TestFixture(SqlDialect.Mssql)]
public class Given_The_Authoritative_Ds52_Full_Ddl(SqlDialect dialect)
{
    private string _ddl = default!;

    [OneTimeSetUp]
    public void Setup()
    {
        var fixtureDirectory = Path.GetFullPath(
            Path.Combine(FixtureTestHelper.FindProjectRoot(), "..", "Fixtures", "authoritative", "ds-5.2")
        );
        var effectiveSchemaSet = EffectiveSchemaFixtureLoader.LoadEffectiveSchemaSet(
            fixtureDirectory,
            FixtureConfigReader.Read(fixtureDirectory).ApiSchemaFiles
        );

        _ddl = DdlPipelineHelpers.BuildDdlForDialect(effectiveSchemaSet, dialect).CombinedSql;
    }

    [Test]
    public void It_should_not_install_any_referential_identity_artifact()
    {
        _ddl.Should().NotContainAny("ReferentialIdentity", "ReferentialId", "uuidv5", "digest(");
        _ddl.Should().NotContainEquivalentOf("pgcrypto");
    }

    [Test]
    public void It_should_keep_only_the_lowered_descriptor_uri_index()
    {
        _ddl.Should().Contain("UX_Descriptor_UriLowered_ResourceKeyId");
        _ddl.Should().NotContain("UX_Descriptor_ResourceKeyId_Uri");
        _ddl.Should().NotContain("UX_Descriptor_Uri_Discriminator");
        _ddl.Should().NotContain("IX_Descriptor_Discriminator_ContentVersion");
    }
}

/// <summary>
/// Helpers for asserting on one statement inside emitted core DDL.
/// </summary>
internal static class CoreDdlStatements
{
    /// <summary>
    /// Returns the SQL statement that starts at <paramref name="anchor"/> and ends at the next ';'.
    /// </summary>
    public static string Extract(string ddl, string anchor)
    {
        var start = ddl.IndexOf(anchor, StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, $"the DDL should contain '{anchor}'");
        var end = ddl.IndexOf(';', start);
        end.Should().BeGreaterThanOrEqualTo(0, $"the statement starting at '{anchor}' should end with ';'");
        return ddl[start..end];
    }
}
