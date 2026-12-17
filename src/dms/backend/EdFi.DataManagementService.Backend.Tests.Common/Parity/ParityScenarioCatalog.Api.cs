// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Immutable;

namespace EdFi.DataManagementService.Backend.Tests.Common.Parity;

public static partial class ParityScenarioCatalog
{
    /// <summary>
    /// Shared API-level HTTP scenarios driven by mirrored PostgreSQL and SQL Server wrappers.
    /// Includes the DMS-1022 CRUD/profile baseline and DMS-1404 compact descriptor contracts.
    /// All are Both/Covered on the HTTP pipeline boundary.
    /// </summary>
    internal static readonly ImmutableArray<ParityScenario> ApiScenarios =
    [
        Api(
            "Api/CrudRoundTrip/PutBodyId",
            "PUT uses the URL ID for absent, null, matching, different and empty GUID body IDs; rejects malformed IDs without changing either seeded resource.",
            "PutBodyIdScenario.It_uses_the_url_id_for_student_puts",
            "It_uses_the_url_id_for_student_puts"
        ),
        Api(
            "Api/DescriptorRuntime/PutBodyId",
            "Descriptor PUT uses the URL ID and validates supplied body IDs before normalization.",
            "PutBodyIdScenario.It_uses_the_url_id_for_descriptor_puts",
            "It_uses_the_url_id_for_descriptor_puts",
            fixtureSuffix: "DescriptorRuntime"
        ),
        Api(
            "Api/CrudRoundTrip/CreatesAndReadsAStudent",
            "POST create then GET-by-id round-trips the resource and emits an ETag; one row persists.",
            "CrudRoundTripScenario.It_creates_and_reads_a_student",
            "It_creates_and_reads_a_student"
        ),
        Api(
            "Api/CrudRoundTrip/UpdatesAStudentViaPut",
            "PUT with If-Match advances the ETag and the GET reflects the update.",
            "CrudRoundTripScenario.It_updates_a_student_via_put",
            "It_updates_a_student_via_put"
        ),
        Api(
            "Api/CrudRoundTrip/UpsertsAStudentViaPost",
            "POST on an existing natural key upserts through the update path (200), same Location, no duplicate row.",
            "CrudRoundTripScenario.It_upserts_a_student_via_post",
            "It_upserts_a_student_via_post"
        ),
        Api(
            "Api/CrudRoundTrip/DeletesAStudent",
            "DELETE returns 204, a subsequent GET returns 404, and the relational row is removed.",
            "CrudRoundTripScenario.It_deletes_a_student",
            "It_deletes_a_student"
        ),
        Api(
            "Api/CrudRoundTrip/PagesStudentsViaQuery",
            "limit/offset paging returns deterministic DocumentId-ordered windows with complete, non-overlapping coverage of every seeded row, asserted twice after a changed non-identity PUT physically relocates the first row; the natural keys are seeded in non-lexical order, so neither a dropped production ORDER BY nor a wrong deterministic natural-key sort can stay green.",
            "CrudRoundTripScenario.It_pages_students_via_query",
            "It_pages_students_via_query"
        ),
        Api(
            "Api/CrudRoundTrip/RejectsCreateWithMissingReference",
            "An unresolved reference is rejected as a 409 data-conflict unresolved-reference problem.",
            "CrudRoundTripScenario.It_rejects_create_with_missing_reference",
            "It_rejects_create_with_missing_reference"
        ),
        Api(
            "Api/CrudRoundTrip/RejectsDeleteWhenReferenced",
            "Deleting a referenced resource is rejected as 409 and the referenced row remains.",
            "CrudRoundTripScenario.It_rejects_delete_when_referenced",
            "It_rejects_delete_when_referenced"
        ),
        Api(
            "Api/IdentityConflict/PostOnSharedAbstractIdentity",
            "A POST whose identity collides with another subclass on a shared abstract identity is rejected as 409 urn:ed-fi:api:data-conflict:non-unique-identity, naming each duplicate value by its full property path so the two educationOrganizationId values stay distinct.",
            "IdentityConflictScenario.It_reports_non_unique_identity_with_qualified_names_for_a_post_on_a_shared_abstract_identity",
            "It_reports_non_unique_identity_with_qualified_names_for_a_post_on_a_shared_abstract_identity",
            fixtureSuffix: "IdentityConflict"
        ),
        Api(
            "Api/IdentityConflict/PutOnNaturalKey",
            "A PUT that renames a resource onto another resource's natural key is rejected as 409 urn:ed-fi:api:data-conflict:non-unique-identity, naming each duplicate value by its full property path.",
            "IdentityConflictScenario.It_reports_non_unique_identity_with_qualified_names_for_a_put_that_collides_on_a_natural_key",
            "It_reports_non_unique_identity_with_qualified_names_for_a_put_that_collides_on_a_natural_key",
            fixtureSuffix: "IdentityConflict"
        ),
        Api(
            "Api/StampOncePerTransaction/OneVersionForAWriteThatChangesSeveralTables",
            "A create and an update that each change the root and two collection tables allocate one ContentVersion; the write's ETag carries it and, with the projection tracking, the projection work requires it and the create queues the document once.",
            "StampOncePerTransactionScenario.It_allocates_one_version_for_a_write_that_changes_several_tables",
            "It_allocates_one_version_for_a_write_that_changes_several_tables",
            fixtureSuffix: "StampOncePerTransaction"
        ),
        Api(
            "Api/StampOncePerTransaction/TwoVersionsForAnIdentityChangeThatRemovesACollectionRow",
            "A PUT that changes the identity and removes a collection row allocates two ContentVersions, and the key-change row carries the one the document ends on.",
            "StampOncePerTransactionScenario.It_allocates_two_versions_for_an_identity_change_that_also_removes_a_collection_row",
            "It_allocates_two_versions_for_an_identity_change_that_also_removes_a_collection_row",
            fixtureSuffix: "StampOncePerTransaction"
        ),
        Api(
            "Api/StampOncePerTransaction/OneVersionForAnIdentityChangeThatAddsACollectionRow",
            "A PUT that changes the identity and adds a collection row allocates one ContentVersion, carried by the key-change row.",
            "StampOncePerTransactionScenario.It_allocates_one_version_for_an_identity_change_that_also_adds_a_collection_row",
            "It_allocates_one_version_for_an_identity_change_that_also_adds_a_collection_row",
            fixtureSuffix: "StampOncePerTransaction"
        ),
        Api(
            "Api/StampOncePerTransaction/CascadingIdentityChangeThatAddsACollectionRow",
            "A PUT that renames a session with course offerings and adds an academic week stamps every course offering once and leaves each root's version copy equal to its document version.",
            "StampOncePerTransactionScenario.It_stamps_each_document_of_a_cascading_identity_change_that_also_adds_a_collection_row",
            "It_stamps_each_document_of_a_cascading_identity_change_that_also_adds_a_collection_row",
            fixtureSuffix: "StampOncePerTransaction",
            diff: new DialectDifference(
                "PostgreSQL allocates one version more than the documents changed, and the session's key-change row carries the first of its two versions; SQL Server allocates one version per document.",
                "The PostgreSQL root stamp trigger fires before the row is updated, so the cascade's stamps replace the marker and the collection insert stamps the session again. The SQL Server root trigger fires after the cascade, so the session keeps the marker."
            )
        ),
        Api(
            "Api/StampOncePerTransaction/TwoStatementChangeCommitsWithItsFirstVersion",
            "A direct SQL transaction that changes one document in two statements commits it with the version of the first; a Change Query run that starts above a watermark read while the transaction was open does not return the document, and a run that looks back does.",
            "StampOncePerTransactionScenario.It_commits_a_two_statement_change_with_the_version_of_its_first_statement",
            "It_commits_a_two_statement_change_with_the_version_of_its_first_statement",
            fixtureSuffix: "StampOncePerTransaction"
        ),
        Api(
            "Api/ProfileRootOnlyMerge/CreatesAndReadsViaVisibleProfile",
            "Profiled POST+GET via visible content types persists visible columns and never returns the hidden column.",
            "ProfileRootOnlyMergeProfileScenario.It_creates_and_reads_via_visible_profile",
            "It_creates_and_reads_via_visible_profile",
            profiled: true
        ),
        Api(
            "Api/ProfileRootOnlyMerge/PreservesHiddenFieldOnProfiledPut",
            "A profiled PUT that never names the hidden column preserves its stored value.",
            "ProfileRootOnlyMergeProfileScenario.It_preserves_hidden_field_on_profiled_put",
            "It_preserves_hidden_field_on_profiled_put",
            profiled: true
        ),
        Api(
            "Api/ProfileRootOnlyMerge/RejectsWriteAgainstReadOnlyProfile",
            "A write under a read-only profile returns 405 and creates no row.",
            "ProfileRootOnlyMergeProfileScenario.It_rejects_write_against_read_only_profile",
            "It_rejects_write_against_read_only_profile",
            profiled: true
        ),
        Projection(
            "Api/EducationOrganizationProjection/WalksTheHierarchyWithParentPrecedence",
            "Paged and single-page reads return every core education organization in ascending int64 order (negative, beyond int32 and beyond double precision), each parent chosen by precedence, five members per item, edfi.* discriminators only, post-secondary institutions excluded, and an unchanged cursor replays the identical page.",
            "EducationOrganizationProjectionScenario.It_walks_the_hierarchy_in_identifier_order_with_parent_precedence",
            "It_walks_the_hierarchy_in_identifier_order_with_parent_precedence"
        ),
        Projection(
            "Api/EducationOrganizationProjection/RefusesAChangedSetAndHonorsTheCursorLifetime",
            "A committed rename between pages refuses later pages as 409 projection-changed and a restarted read completes; a cursor is honored for its lifetime from the start of its read and refused as invalid-cursor after it.",
            "EducationOrganizationProjectionScenario.It_refuses_a_changed_set_and_honors_the_cursor_lifetime",
            "It_refuses_a_changed_set_and_honors_the_cursor_lifetime"
        ),
        Projection(
            "Api/EducationOrganizationProjection/AnswersTheAuthorizationMatrix",
            "Missing, non-bearer and unknown tokens are 401; resource-only, identity-only, Read-less and unknown claim sets are 403; a Read grant under another strategy is 500 security configuration; unbound and unavailable client bindings are 401 and 503; unknown and malformed tenants are 404 and 400; all before parameters are read. The projection credential reads with no data stores and is denied by the resource API; the smoke claim set never grants the claim.",
            "EducationOrganizationProjectionScenario.It_answers_the_authorization_matrix",
            "It_answers_the_authorization_matrix"
        ),
        Projection(
            "Api/EducationOrganizationProjection/RejectsABearerTokenOutsideItsLifetime",
            "A bearer token signed for the projection credential and checked by the production JWT validator is 401 once expired and before its start, and reads the projection within its lifetime.",
            "EducationOrganizationProjectionScenario.It_rejects_a_bearer_token_outside_its_lifetime",
            "It_rejects_a_bearer_token_outside_its_lifetime"
        ),
        Projection(
            "Api/EducationOrganizationProjection/IsolatesTenantsStoresAndRouteContexts",
            "A store answers only in its own tenant and route context (404 target-not-found otherwise, a qualifier mismatch indistinguishable from an unknown store), a cursor is bound to its tenant and qualifiers, a store id requested before the catalog holds it is 404 after exactly one reload and served after one more reload once registered, and an empty provisioned store reads as one empty page.",
            "EducationOrganizationProjectionScenario.It_isolates_tenants_stores_and_route_contexts",
            "It_isolates_tenants_stores_and_route_contexts"
        ),
        Projection(
            "Api/EducationOrganizationProjection/ServesAChangedRouteContextOnlyAfterACatalogRefresh",
            "A cached store whose route context changes is 404 target-not-found under the new context with no catalog reload, and is served under it once the expiry-driven refresh replaces the cache, the old context then being the mismatch.",
            "EducationOrganizationProjectionScenario.It_serves_a_changed_route_context_only_after_a_catalog_refresh",
            "It_serves_a_changed_route_context_only_after_a_catalog_refresh"
        ),
        Projection(
            "Api/EducationOrganizationProjection/KeepsANotProvisionedVerdictUntilTheHostRestarts",
            "A store whose database is unprovisioned on first use stays 503 database-not-provisioned after provisioning (simulated by redirecting its fingerprint read) with no second fingerprint read, because the production provider retains the verdict; a restarted host reads the fingerprint afresh and serves the store.",
            "EducationOrganizationProjectionScenario.It_keeps_a_not_provisioned_verdict_until_the_host_restarts",
            "It_keeps_a_not_provisioned_verdict_until_the_host_restarts"
        ),
        Projection(
            "Api/EducationOrganizationProjection/AnswersEachTargetState",
            "Missing provider metadata is served by the registered dialect; the other dialect and an unknown token are 409 target-provider-unsupported; no connection string is 503 service-configuration-error; an absent database is 503 target-unavailable; mismatched and malformed fingerprints are 409 target-schema-incompatible; no fingerprint row is 503 database-not-provisioned; an unloadable catalog is 503 service-unavailable; nothing provider-supplied is disclosed.",
            "EducationOrganizationProjectionScenario.It_answers_each_target_state",
            "It_answers_each_target_state"
        ),
        Projection(
            "Api/EducationOrganizationProjection/MapsReadFailuresBehindACachedFingerprintVerdict",
            "With the fingerprint verdict cached, an unresolvable host fails the read's own acquisition as 503 target-unavailable and a dropped column fails its execution as 409 target-schema-incompatible, classified by the provider's code, with neither host nor column disclosed.",
            "EducationOrganizationProjectionScenario.It_maps_read_failures_behind_a_cached_fingerprint_verdict",
            "It_maps_read_failures_behind_a_cached_fingerprint_verdict"
        ),
        Projection(
            "Api/EducationOrganizationProjection/AnswersAnUnavailableMappingWithoutItsDiagnostics",
            "A mapping set that cannot be produced is the fixed 409 projection-unsupported body; its message and diagnostics reach neither the response nor a log.",
            "EducationOrganizationProjectionScenario.It_answers_an_unavailable_mapping_without_its_diagnostics",
            "It_answers_an_unavailable_mapping_without_its_diagnostics"
        ),
        Projection(
            "Api/EducationOrganizationProjection/FailsClosedOnContradictoryRelationships",
            "A parent cycle or a self-parent anywhere in the set refuses every page as 409 projection-data-invalid, including outside the requested page and ahead of the digest comparison, and a repaired set reads again.",
            "EducationOrganizationProjectionScenario.It_fails_closed_on_contradictory_relationships",
            "It_fails_closed_on_contradictory_relationships"
        ),
        Projection(
            "Api/EducationOrganizationProjection/RefusesInvalidParametersCursorsAndVersions",
            "Invalid and repeated parameters are 400 parameter-validation-failed with exact errors; undecodable, padded and other-store cursors are 400 invalid-cursor; an unsupported contract version is 400 unsupported-contract-version; the supported version is echoed.",
            "EducationOrganizationProjectionScenario.It_refuses_invalid_parameters_cursors_and_versions",
            "It_refuses_invalid_parameters_cursors_and_versions"
        ),
        Projection(
            "Api/EducationOrganizationProjection/AbandonsTheReadWhenTheClientDisconnects",
            "A client that disconnects while the read waits on a lock ends the read: its session stops waiting, its transaction ends, and the store serves the next request.",
            "EducationOrganizationProjectionScenario.It_abandons_the_read_when_the_client_disconnects",
            "It_abandons_the_read_when_the_client_disconnects"
        ),
        Projection(
            "Api/EducationOrganizationProjection/ServesStoredNamesUnchanged",
            "A supplementary character, a literal U+FFFD, an empty short name and a null short name are served exactly as stored.",
            "EducationOrganizationProjectionScenario.It_serves_stored_names_unchanged",
            "It_serves_stored_names_unchanged"
        ),
        Projection(
            "Api/EducationOrganizationProjection/BoundsTheResponseBodyWithTheLongestNames",
            "Items with 20-character int64 identifiers and the engine's longest serialized names stay within the 2,048-byte item, 512-byte envelope and page bounds, each name within 6 bytes per UTF-16 unit and decoded unchanged.",
            "EducationOrganizationProjectionScenario.It_bounds_the_response_body",
            "It_bounds_the_response_body_with_the_longest_names"
        ),
        Projection(
            "Api/EducationOrganizationProjection/BoundsTheResponseBodyWithControlCharacters",
            "The same bounds hold for names of 75 control characters, which the serializer escapes.",
            "EducationOrganizationProjectionScenario.It_bounds_the_response_body",
            "It_bounds_the_response_body_with_control_characters"
        ),
        Projection(
            "Api/EducationOrganizationProjection/RefusesASetLargerThanTheRowCap",
            "A set at the configured row cap is served; one more row is 409 projection-too-large.",
            "EducationOrganizationProjectionScenario.It_refuses_a_set_larger_than_the_row_cap",
            "It_refuses_a_set_larger_than_the_row_cap",
            "Limits"
        ),
        Projection(
            "Api/EducationOrganizationProjection/AnswersALockTimeoutAsTargetUnavailable",
            "A read that cannot take its locks within the lock timeout is 503 target-unavailable, classified in the execute stage.",
            "EducationOrganizationProjectionScenario.It_answers_a_lock_timeout_as_target_unavailable",
            "It_answers_a_lock_timeout_as_target_unavailable",
            "Limits"
        ),
        Projection(
            "Api/EducationOrganizationProjection/ReadsThePrimaryWhenTheStorePublishesDerivatives",
            "With a snapshot and a read replica published and unreachable, and the snapshot requested, the read and its fingerprint use only the primary.",
            "EducationOrganizationProjectionScenario.It_reads_the_primary_when_the_store_publishes_derivatives",
            "It_reads_the_primary_when_the_store_publishes_derivatives",
            "Derivatives"
        ),
        Projection(
            "Api/EducationOrganizationProjection/AnswersTheRateLimitWithTheInheritedProblem",
            "A request over the host rate limit is the inherited 429 too-many-requests problem, marked no-store.",
            "EducationOrganizationProjectionScenario.It_answers_the_rate_limit_with_the_inherited_problem",
            "It_answers_the_rate_limit_with_the_inherited_problem",
            "RateLimit"
        ),
        Api(
            "Api/DescriptorRuntime/StoredWinsPostIdentity",
            "An authorized POST matched by descriptor identity keeps the stored components: an equal-URI re-split alone is a no-op with the same ETag, and a descriptive change updates with the stored components, retained IDs and advanced stamps.",
            "DescriptorRuntimeScenario.It_keeps_the_stored_components_for_an_equal_whole_URI_post",
            "It_keeps_the_stored_components_for_an_equal_whole_URI_post",
            fixtureSuffix: "CompactDescriptorRuntime"
        ),
        Api(
            "Api/DescriptorRuntime/StoredWinsCaseVariantPost",
            "An authorized POST that differs from the stored descriptor only in casing keeps the stored casing: alone it is a no-op with the same ETag, and with a descriptive change it updates with the stored identity, retained IDs and advanced stamps.",
            "DescriptorRuntimeScenario.It_keeps_the_stored_casing_for_a_case_variant_post",
            "It_keeps_the_stored_casing_for_a_case_variant_post",
            fixtureSuffix: "CompactDescriptorRuntime"
        ),
        Api(
            "Api/DescriptorRuntime/EqualIdentityPut",
            "A PUT whose components reconstruct the stored whole URI, or differ from it only in casing, keeps the stored identity and returns 204 with unchanged stamps and ETag.",
            "DescriptorRuntimeScenario.It_keeps_the_stored_identity_for_an_equal_identity_put",
            "It_keeps_the_stored_identity_for_an_equal_identity_put",
            fixtureSuffix: "CompactDescriptorRuntime"
        ),
        Api(
            "Api/DescriptorRuntime/IdenticalPostAndPutNoOps",
            "Identical POST returns 200 and PUT 204 with unchanged IDs, ETags, document/mirror stamps and change-query responses.",
            "DescriptorRuntimeScenario.It_preserves_all_stamps_and_change_queries_on_identical_post_and_put",
            "It_preserves_all_stamps_and_change_queries_on_identical_post_and_put",
            fixtureSuffix: "CompactDescriptorRuntime"
        ),
        Api(
            "Api/DescriptorRuntime/QualifiedTypeIsolation",
            "Identical URIs in distinct types and same-named cross-project types create independent rows; updates and deletes route to the qualified type.",
            "DescriptorRuntimeScenario.It_isolates_identical_URIs_across_descriptor_types_and_projects",
            "It_isolates_identical_URIs_across_descriptor_types_and_projects",
            fixtureSuffix: "CompactDescriptorRuntime"
        ),
        Api(
            "Api/DescriptorRuntime/ImmutablePutIdentity",
            "A PUT whose whole URI is a different descriptor identity under the engine's comparison (not a casing change or component re-split) returns 400 with exact problem details and unchanged storage/stamps.",
            "DescriptorRuntimeScenario.It_rejects_descriptor_identity_changes",
            "It_rejects_descriptor_identity_changes",
            fixtureSuffix: "CompactDescriptorRuntime"
        ),
        Api(
            "Api/DescriptorRuntime/DescriptiveAndDateUpdates",
            "Authorized descriptive/date PUT preserves both IDs, advances metadata, and returns the follow-up GET ETag.",
            "DescriptorRuntimeScenario.It_updates_descriptor_non_identity_fields_and_advances_metadata",
            "It_updates_descriptor_non_identity_fields_and_advances_metadata",
            fixtureSuffix: "CompactDescriptorRuntime"
        ),
        Api(
            "Api/DescriptorRuntime/NamespaceAuthorization",
            "Denied descriptor CRUD and equal-whole-URI proposed namespace changes return 403 without storage or stamp side effects.",
            "DescriptorRuntimeScenario.It_enforces_namespace_authorization_without_stamp_side_effects",
            "It_enforces_namespace_authorization_without_stamp_side_effects",
            fixtureSuffix: "CompactDescriptorRuntime"
        ),
        Api(
            "Api/CompactDescriptorResources/StorageAndHydration",
            "Root, nested collections, extensions and copied identities store exact int keys and serve original-case whole URIs across qualified descriptor types.",
            "CompactDescriptorResourceScenario.It_stores_compact_keys_and_hydrates_root_collection_extension_and_copied_URIs",
            "It_stores_compact_keys_and_hydrates_root_collection_extension_and_copied_URIs",
            fixtureSuffix: "CompactDescriptorResources"
        ),
        Api(
            "Api/CompactDescriptorResources/MixedCaseIdentityMatching",
            "Repeated resource POSTs and transitive descriptor-bearing document identities resolve mixed-case URIs by natural key with stable document IDs and exact no-op stamps.",
            "CompactDescriptorResourceScenario.It_matches_repeated_POST_and_transitive_document_identities_with_mixed_case_descriptors",
            "It_matches_repeated_POST_and_transitive_document_identities_with_mixed_case_descriptors",
            fixtureSuffix: "CompactDescriptorResources"
        ),
        Api(
            "Api/CompactDescriptorResources/WholeUriFilters",
            "Direct and copied-identity filters preserve exact/mixed-case matches, missing/wrong-type empty pages, extra delimiters and internal pre-delimiter spaces.",
            "CompactDescriptorResourceScenario.It_filters_whole_descriptor_URIs_on_direct_and_transitive_identity_paths",
            "It_filters_whole_descriptor_URIs_on_direct_and_transitive_identity_paths",
            fixtureSuffix: "CompactDescriptorResources"
        ),
        Api(
            "Api/CompactDescriptorResources/ReferencedDeleteProtection",
            "Referenced descriptor DELETE returns 409 with unchanged compact keys, resource representation and document stamps; deletion succeeds after removing the reference.",
            "CompactDescriptorResourceScenario.It_protects_referenced_descriptors_without_changing_rows_or_stamps",
            "It_protects_referenced_descriptors_without_changing_rows_or_stamps",
            fixtureSuffix: "CompactDescriptorResources"
        ),
        Api(
            "Api/CompactDescriptorResources/IdentityUpdatePropagation",
            "Regular-resource descriptor identity updates propagate compact keys and canonical URIs through two reference levels, advance stamps, keep natural-key matching and reject stale references.",
            "CompactDescriptorResourceScenario.It_maintains_copied_descriptor_keys_after_resource_identity_updates",
            "It_maintains_copied_descriptor_keys_after_resource_identity_updates",
            fixtureSuffix: "CompactDescriptorResources"
        ),
        Api(
            "Api/CompactDescriptorResources/NamespaceAuthorization",
            "Scalar root namespace authorization is preserved on resources with compact descriptor references; denied read/write/delete and paging operations preserve rows and stamps.",
            "CompactDescriptorResourceScenario.It_preserves_scalar_namespace_authorization_with_compact_descriptor_references",
            "It_preserves_scalar_namespace_authorization_with_compact_descriptor_references",
            fixtureSuffix: "CompactDescriptorResources"
        ),
        Api(
            "Api/CompactDescriptorResources/LookupBatching",
            "Repeated root/collection descriptor occurrences share one lookup in the existing two-command create/update stream without an additional ID lookup round trip.",
            "CompactDescriptorResourceScenario.It_batches_repeated_descriptor_lookups_in_the_existing_write_command_stream",
            "It_batches_repeated_descriptor_lookups_in_the_existing_write_command_stream",
            fixtureSuffix: "CompactDescriptorResources"
        ),
        Api(
            "Api/CompactDescriptorResources/CustomViewDocumentBridge",
            "Direct and transitive custom-view bases bridge compact keys to owning bigint document membership; stored/proposed/page denials preserve data and stamps.",
            "CompactDescriptorResourceScenario.It_authorizes_custom_view_membership_by_the_owning_descriptor_document",
            "It_authorizes_custom_view_membership_by_the_owning_descriptor_document",
            fixtureSuffix: "CompactDescriptorCustomView"
        ),
        Api(
            "Api/CompactDescriptorHistory/QualifiedDeleteRouting",
            "Deleted descriptor/document rows retain exact external IDs, type-specific component snapshots and versions; same-named cross-project recreation suppresses only its own ResourceKeyId.",
            "CompactDescriptorHistoryScenario.It_routes_deleted_descriptors_by_qualified_resource_key_without_live_rows",
            "It_routes_deleted_descriptors_by_qualified_resource_key_without_live_rows",
            fixtureSuffix: "DerivativeTrackedChanges_CompactDescriptors"
        ),
        Api(
            "Api/CompactDescriptorHistory/LoweredUriRecreation",
            "Descriptor recreation suppresses by lowered whole URI plus ResourceKeyId on both providers: casing and equal whole URIs with different components suppress, a namespace trailing space does not, and extra delimiters compare exactly.",
            "CompactDescriptorHistoryScenario.It_suppresses_descriptor_recreation_by_lowered_uri_and_resource_key",
            "It_suppresses_descriptor_recreation_by_lowered_uri_and_resource_key",
            fixtureSuffix: "DerivativeTrackedChanges_CompactDescriptors"
        ),
        Api(
            "Api/CompactDescriptorHistory/ResourceIdentitySnapshots",
            "Direct and copied descriptor identity changes snapshot exact old/new URIs from compact keys; no-ops add no history and deletes survive loss of both live descriptors.",
            "CompactDescriptorHistoryScenario.It_snapshots_direct_and_copied_descriptor_identities_for_resource_histories",
            "It_snapshots_direct_and_copied_descriptor_identities_for_resource_histories",
            fixtureSuffix: "DerivativeTrackedChanges_CompactDescriptors"
        ),
        Api(
            "Api/CompactDescriptorHistory/ResourceRecreation",
            "Recreated resources suppress their old deletes through the qualified descriptor compact key found by lowered whole URI, preserving mixed-case natural-key matching and exact stored int values.",
            "CompactDescriptorHistoryScenario.It_recreates_resources_using_compact_descriptor_identity_joins",
            "It_recreates_resources_using_compact_descriptor_identity_joins",
            fixtureSuffix: "DerivativeTrackedChanges_CompactDescriptors"
        ),
        Api(
            "Api/CompactDescriptorHistory/ComponentUpdateAndNoOpHistory",
            "An equal-whole-URI descriptor component POST or PUT keeps the stored components and is a no-op without stamps, ETag change or key history; delete snapshots retain the stored components.",
            "CompactDescriptorHistoryScenario.It_keeps_descriptor_component_updates_and_no_ops_out_of_delete_and_key_history",
            "It_keeps_descriptor_component_updates_and_no_ops_out_of_delete_and_key_history",
            fixtureSuffix: "DerivativeTrackedChanges_CompactDescriptors"
        ),
        Api(
            "Api/CompactDescriptorHistory/NamespaceHistoryAuthorization",
            "ReadChanges namespace filters use retained descriptor components and old resource identities after all live rows are deleted, with exact allow/deny results and counts.",
            "CompactDescriptorHistoryScenario.It_authorizes_retained_namespaces_and_old_descriptor_identity_snapshots",
            "It_authorizes_retained_namespaces_and_old_descriptor_identity_snapshots",
            fixtureSuffix: "DerivativeTrackedChanges_CompactDescriptors"
        ),
        Api(
            "Api/CompactDescriptorHistory/CustomViewLiveSeek",
            "Descriptor-basis custom views use owning DocumentId for live seeks and old-key authorization; compact keys or equal-URI cross-project membership cannot authorize histories.",
            "CompactDescriptorHistoryScenario.It_authorizes_descriptor_history_live_seeks_by_owning_document_membership",
            "It_authorizes_descriptor_history_live_seeks_by_owning_document_membership",
            fixtureSuffix: "DerivativeTrackedChanges_CustomView"
        ),
        Api(
            "Api/CompactDescriptorHistory/CustomViewTombstoneProbe",
            "IncludingDeletes seeks qualified descriptor tombstones and checks retained owning DocumentId membership after basis deletion, with cross-project and compact-key denial cases.",
            "CompactDescriptorHistoryScenario.It_authorizes_descriptor_history_tombstone_probes_by_qualified_document_membership",
            "It_authorizes_descriptor_history_tombstone_probes_by_qualified_document_membership",
            fixtureSuffix: "DerivativeTrackedChanges_CustomViewIncludingDeletes"
        ),
        Api(
            "Api/CaseVariantIdentity/ResolvesCaseVariantPostByIdentityCollation",
            "A POST whose root identity differs from a stored document's only in case targets the stored document where the identity collation equates them, keeps the stored casing, and is a guarded no-op that records no key change and leaves the referrer's copy unchanged.",
            "CaseVariantIdentityScenario.It_resolves_a_case_variant_class_period_post_by_the_identity_collation",
            "It_resolves_a_case_variant_class_period_post_by_the_identity_collation",
            fixtureSuffix: "CaseVariantIdentity",
            diff: new DialectDifference(
                "SQL Server answers 200 against the stored document with its stored casing; PostgreSQL answers 201 with a second document.",
                "SQL Server identity text columns use the case-insensitive SQL_Latin1_General_CP1_CI_AS collation, so the natural-key capture finds the stored document and the identity-stability guard rebinds the CI-equal value; PostgreSQL identity text compares ordinally, so the case variant is a different identity."
            )
        ),
        IdentificationCode(
            "SameElementSchools",
            "School identification-code filters match on one collection element, case-insensitively by name, with exact items, Total-Count and no ignored-parameter warning.",
            "It_filters_schools_on_one_collection_element"
        ),
        IdentificationCode(
            "OneResultPerResource",
            "A school matched by two collection elements is returned and counted once.",
            "It_returns_a_school_once_when_several_elements_match"
        ),
        IdentificationCode(
            "StaffAssigningOrganization",
            "Staff filters by assigningOrganizationIdentificationCode alone and with a code on the same element.",
            "It_filters_staffs_by_assigning_organization_alone_and_with_a_code"
        ),
        IdentificationCode(
            "StudentEducationOrganizationAssociations",
            "StudentEducationOrganizationAssociation filters by code and by code plus system on the same element.",
            "It_filters_student_education_organization_associations_by_code_and_system"
        ),
        IdentificationCode(
            "UnresolvedDescriptor",
            "An unresolved well-formed descriptor URI filter answers 200 with an empty page and Total-Count 0.",
            "It_returns_an_empty_page_for_an_unresolved_descriptor_uri"
        ),
        IdentificationCode(
            "DescriptorWithoutFragment",
            "A descriptor filter value without '#' is a lookup miss: 200 with an empty page and Total-Count 0.",
            "It_returns_an_empty_page_for_a_descriptor_value_without_a_fragment"
        ),
        IdentificationCode(
            "NulDescriptor",
            "A NUL-containing descriptor filter value answers 400 with the DescriptorText message keyed by the item path, also beside an emptying filter and on partitions.",
            "It_rejects_a_descriptor_value_containing_nul"
        ),
        IdentificationCode(
            "CourseTranscriptRootPrecedence",
            "courseTranscripts keeps the root meaning of assigningOrganizationIdentificationCode and courseCatalogURL while its two collection names filter the alternative codes.",
            "It_keeps_the_root_meaning_of_the_course_transcript_collision_names"
        ),
        IdentificationCode(
            "CursorWalk",
            "A pageToken walk with an identification-code filter returns exactly the filtered set, once each.",
            "It_walks_only_the_filtered_set_with_page_tokens"
        ),
        IdentificationCode(
            "Partitions",
            "Partitions with an identification-code filter cover exactly the filtered set and return no token when nothing matches.",
            "It_partitions_only_the_filtered_set"
        ),
        IdentificationCode(
            "ChangeVersionWindow",
            "A change-version window combines with an identification-code filter on GET-many.",
            "It_combines_a_change_version_window_with_the_filter"
        ),
        IdentificationCode(
            "NonQualifyingWarning",
            "students?identificationCode stays unfiltered and is reported in X-EdFi-Warning, because no collection qualifies.",
            "It_warns_only_where_no_collection_qualifies"
        ),
        IdentificationCode(
            "ServedMetadata",
            "The served resources document publishes the accepted identification-code names on GET-many and partitions, each accepted without a warning, and none on students.",
            "It_serves_metadata_publishing_the_accepted_parameters"
        ),
        IdentificationCode(
            "ProfileHiddenCollection",
            "A read profile that hides the identificationCodes collection still filters by it and projects the collection out.",
            "It_filters_through_a_profile_that_hides_the_collection",
            "IdentificationCodeQueries_With_A_Profile"
        ),
        IdentificationCode(
            "ProfileDocument",
            "The profile document hides the collection from the readable schema and still publishes the identification-code parameters.",
            "It_serves_the_parameters_in_the_profile_document",
            "IdentificationCodeQueries_With_A_Profile"
        ),
        IdentificationCode(
            "DocumentCachePageHit",
            "With cache read acceleration, a filtered GET-many is a cache page hit with no miss or fallback, matching the relational cursor walk; the unfiltered collection returns more.",
            "It_serves_a_filtered_page_from_the_cache",
            "IdentificationCodeQueries_From_The_DocumentCache"
        ),
        ListedMembers(
            "ListedCollectionsOnRead",
            "A read rule that lists collections leaves them out of the response.",
            "It_leaves_out_the_listed_collections_on_read"
        ),
        ListedMembers(
            "ListedCollectionsKeptOnPut",
            "A PUT keeps the listed collections as stored while it updates the visible members.",
            "It_keeps_the_listed_collections_as_stored_on_put"
        ),
        ListedMembers(
            "ListedCollectionsKeptOnItemCountChange",
            "A PUT that changes the item count of listed collections keeps them as stored.",
            "It_keeps_the_listed_collections_when_a_put_changes_their_item_count"
        ),
        ListedMembers(
            "CreateRefusedUpdateByPostAccepted",
            "A profile that lists a required collection refuses a create and accepts a POST that updates.",
            "It_refuses_a_create_and_accepts_an_update_by_post"
        ),
        ListedMembers(
            "OmittedRequiredCollections",
            "A write may omit required collections that the rule lists.",
            "It_accepts_a_write_that_omits_the_listed_required_collections"
        ),
        ListedMembers(
            "ListedObject",
            "A listed object is left out of reads and kept as stored on writes.",
            "It_leaves_out_and_keeps_the_listed_object"
        ),
        ListedMembers(
            "RequiredListedObjectCreateRefused",
            "A create is refused when the rule lists a required object.",
            "It_refuses_to_create_a_resource_whose_listed_object_is_required"
        ),
        ListedMembers(
            "OmittedRequiredObject",
            "A write may omit a required object that the rule lists.",
            "It_accepts_a_write_that_omits_the_listed_required_object"
        ),
        ListedMembers(
            "ListedIdentityObjectRejected",
            "A profile whose ExcludeOnly rule lists an object carrying the resource identity is rejected, and a request naming it is refused.",
            "It_rejects_a_profile_whose_listed_object_carries_the_identity"
        ),
        ListedMembers(
            "ListedExtension",
            "A listed extension is left out of reads and kept as stored on PUT, also when its rule declares an object.",
            "It_leaves_out_and_keeps_the_listed_extension"
        ),
        ListedMembers(
            "ListedExtensionUpdateByPost",
            "A POST that updates keeps the listed extension as stored, also when its rule declares an object.",
            "It_accepts_an_update_by_post_and_keeps_the_listed_extension"
        ),
        ListedMembers(
            "VisibleExtensionListingItsOnlyReference",
            "PUT and a POST that updates keep a visible extension's listed reference, its only member, whether the request sends or omits it, while a visible field changes.",
            "It_updates_a_school_whose_visible_extension_lists_its_only_reference"
        ),
        ListedMembers(
            "OmittedObjectKeptByListedCollection",
            "PUT and a POST that updates, omitting an optional object whose ExcludeOnly rule lists a collection with stored items, keep the listed collection and the object's required title, and remove an object that holds nothing hidden, leaving a document that validates on readback.",
            "It_keeps_the_required_title_when_an_update_omits_a_content_standard_with_listed_authors"
        ),
        ListedMembers(
            "ListedKeyUnifiedReference",
            "PUT and a POST that updates keep a Survey's listed schoolYearTypeReference, whose school year shares a non-nullable column with an absent sessionReference, whether the request sends or omits it.",
            "It_keeps_the_stored_school_year_when_an_update_lists_a_key_unified_reference"
        ),
        ListedMembers(
            "ListedKeyUnifiedReferenceProperty",
            "A POST that would create a Survey returns 400 data-policy-enforced and stores nothing. PUT and a POST that updates keep the stored school year when a Property rule hides schoolYearTypeReference and there is no sessionReference.",
            "It_keeps_the_stored_school_year_when_an_update_lists_a_key_unified_reference_as_a_property"
        ),
        ListedMembers(
            "UnnamedObjectCollectionUpdateByPut",
            "A PUT through an ExcludeOnly rule that names no rule for an object replaces the rows of the collection inside it, and keeps a listed collection as stored.",
            "It_updates_by_put_a_collection_inside_an_object_the_profile_does_not_name"
        ),
        ListedMembers(
            "UnnamedObjectCollectionUpdateByPost",
            "A POST that updates through an ExcludeOnly rule that names no rule for an object replaces the rows of the collection inside it, and keeps a listed collection as stored.",
            "It_updates_by_post_a_collection_inside_an_object_the_profile_does_not_name"
        ),
        ListedMembers(
            "IncludeOnlyHiddenObjectCollectionKeptOnPut",
            "A PUT through an IncludeOnly rule that names no rule for an object keeps the object and the rows of the collection inside it as stored.",
            "It_keeps_on_put_a_collection_inside_an_object_an_IncludeOnly_rule_does_not_name"
        ),
        ListedMembers(
            "IncludeOnlyHiddenObjectCollectionKeptOnPost",
            "A POST that updates through an IncludeOnly rule that names no rule for an object keeps the object and the rows of the collection inside it as stored.",
            "It_keeps_on_post_a_collection_inside_an_object_an_IncludeOnly_rule_does_not_name"
        ),
        ListedMembers(
            "IncludeOnlyHiddenObjectRequiredScalarCreate",
            "A POST that creates without the required scalar of an object an IncludeOnly rule does not name is refused by the data policy and stores nothing.",
            "It_refuses_a_create_omitting_the_title_of_an_object_an_IncludeOnly_rule_does_not_name"
        ),
        ListedMembers(
            "IncludeOnlyObjectRuleInlinedObjectUpdateByPut",
            "A PUT through an IncludeOnly rule that names an object stored in its parent's table with an Object rule updates the object and keeps the members the rule leaves out as stored.",
            "It_updates_by_put_through_an_IncludeOnly_rule_that_names_an_inlined_object"
        ),
        ListedMembers(
            "IncludeOnlyObjectRuleInlinedObjectUpdateByPost",
            "A POST that updates through an IncludeOnly rule that names an object stored in its parent's table with an Object rule updates the object and keeps the members the rule leaves out as stored.",
            "It_updates_by_post_through_an_IncludeOnly_rule_that_names_an_inlined_object"
        ),
        ListedMembers(
            "ListedExtensionCreate",
            "A create through the profile does not write the listed extension.",
            "It_creates_a_school_without_the_listed_extension"
        ),
        ListedMembers(
            "ListedObjectInCollectionItem",
            "An object listed inside a visible collection item is left out and kept as stored.",
            "It_leaves_out_and_keeps_a_listed_object_inside_a_collection_item"
        ),
        ListedMembers(
            "AnotherKindKeptAsStored",
            "A PUT keeps every member that an element of another kind lists as stored, whether it omits or changes it.",
            "It_keeps_every_member_listed_as_another_kind_as_stored"
        ),
        ListedMembers(
            "AnotherKindCreateRefused",
            "A create is refused when the rule lists required members under elements of another kind.",
            "It_refuses_a_create_whose_rule_lists_required_members_as_another_kind"
        ),
        ListedMembers(
            "IncludeOnlyCollectionAsObjectCreate",
            "A create succeeds and stores the collection when an IncludeOnly rule lists a required collection as an object.",
            "It_creates_a_school_whose_IncludeOnly_rule_lists_a_required_collection_as_an_object"
        ),
        ListedMembers(
            "InvalidSubmittedListedObject",
            "A submitted listed object that would fail validation is ignored.",
            "It_ignores_a_submitted_listed_object_that_would_fail_validation"
        ),
        ListedMembers(
            "ExcludedCollectionItemKey",
            "A write is refused when the profile excludes the collection item key.",
            "It_refuses_a_write_whose_profile_excludes_the_collection_item_key"
        ),
        ListedMembers(
            "IncludeOnlyKeyReferenceAsObject",
            "A collection whose IncludeOnly rule lists its key reference as an object is written.",
            "It_writes_a_collection_whose_IncludeOnly_rule_lists_its_key_reference_as_an_object"
        ),
        ListedMembers(
            "IncludeOnlyOmittedItemKeyRead",
            "A GET keeps the collection item key that an IncludeOnly rule leaves out and omits the members it does not list.",
            "It_reads_the_item_key_an_IncludeOnly_rule_leaves_out"
        ),
        ListedMembers(
            "IncludeOnlyOmittedItemKeyPut",
            "A PUT through an IncludeOnly rule that leaves out the item key matches items by it, keeps each stored hidden member with its own item, and drops and adds items.",
            "It_updates_by_put_the_items_an_IncludeOnly_rule_keys_by_a_member_it_leaves_out"
        ),
        ListedMembers(
            "IncludeOnlyOmittedItemKeyPost",
            "A POST that updates through an IncludeOnly rule that leaves out the item key matches items by it, keeps each stored hidden member with its own item, and drops and adds items.",
            "It_updates_by_post_the_items_an_IncludeOnly_rule_keys_by_a_member_it_leaves_out"
        ),
        ListedMembers(
            "IncludeOnlyOmittedItemKeyCreate",
            "A create through an IncludeOnly rule that leaves out the item key stores each item under its key without the hidden members.",
            "It_creates_through_an_IncludeOnly_rule_that_leaves_out_the_item_key"
        ),
        ListedMembers(
            "IncludeOnlyObjectRuleOmittedKeyMember",
            "A GET, PUT, POST that updates and POST that creates keep the key member that an IncludeOnly object rule on the key reference leaves out.",
            "It_reads_and_writes_the_key_member_an_IncludeOnly_object_rule_leaves_out_of_the_reference"
        ),
        ListedMembers(
            "ExcludeOnlyHiddenRequiredScalarUpdate",
            "A PUT and a POST that updates may omit the required scalar an ExcludeOnly rule lists, and keep its stored value.",
            "It_updates_a_school_omitting_the_required_scalar_an_ExcludeOnly_rule_lists"
        ),
        ListedMembers(
            "ExcludeOnlyHiddenRequiredScalarCreate",
            "A POST that creates without the required scalar an ExcludeOnly rule lists is refused by the data policy.",
            "It_refuses_a_create_omitting_the_required_scalar_an_ExcludeOnly_rule_lists"
        ),
        ListedMembers(
            "IncludeOnlyHiddenRequiredScalarUpdate",
            "A PUT and a POST that updates may omit the required scalar an IncludeOnly rule leaves out, and keep its stored value.",
            "It_updates_a_school_omitting_the_required_scalar_an_IncludeOnly_rule_leaves_out"
        ),
        ListedMembers(
            "IncludeOnlyHiddenRequiredScalarCreate",
            "A POST that creates without the required scalar an IncludeOnly rule leaves out is refused by the data policy.",
            "It_refuses_a_create_omitting_the_required_scalar_an_IncludeOnly_rule_leaves_out"
        ),
        ListedMembers(
            "IncludeOnlyHiddenItemScalarUpdate",
            "A PUT and a POST that update may send an item of a collection an IncludeOnly rule leaves out with its key and without its required scalar, and keep the stored item, while an item without its key is refused.",
            "It_updates_a_course_omitting_the_hidden_scalar_of_an_item_an_IncludeOnly_rule_leaves_out"
        ),
        ListedMembers(
            "IncludeOnlyHiddenItemScalarCreate",
            "A POST that creates with an item of a collection an IncludeOnly rule leaves out, omitting the item's required scalar, is refused by the data policy and stores nothing.",
            "It_refuses_a_create_omitting_the_hidden_scalar_of_an_item_an_IncludeOnly_rule_leaves_out"
        ),
        ListedMembers(
            "HiddenRequiredItemDescriptor",
            "A matched collection item may omit the required descriptor its rule excludes and keeps the stored value, while a new item without it is refused.",
            "It_keeps_the_excluded_required_descriptor_of_a_matched_item_and_refuses_a_new_item"
        ),
        ListedMembers(
            "HiddenFilterMemberItemPut",
            "A PUT through a collection rule that filters items on a member it hides applies the visible change of an item that passes the filter and keeps the stored hidden member.",
            "It_updates_by_put_an_item_whose_filter_tests_a_member_the_rule_hides"
        ),
        ListedMembers(
            "HiddenFilterMemberItemPost",
            "A POST that updates through a collection rule that filters items on a member it hides applies the visible change of an item that passes the filter and keeps the stored hidden member.",
            "It_updates_by_post_an_item_whose_filter_tests_a_member_the_rule_hides"
        ),
        ListedMembers(
            "MissingFilterValueItemRead",
            "A GET through a collection rule whose IncludeOnly filter tests an optional member leaves out an item without a value for it, even when the rule shows only the item key besides that member.",
            "It_leaves_out_on_read_an_item_without_the_value_its_IncludeOnly_filter_tests"
        ),
        ListedMembers(
            "HiddenRequiredObjectMemberItemAdd",
            "A PUT, or a POST that updates, that adds an object to a stored collection item is refused when the profile hides a member the object requires, whether the request sends the member or not.",
            "It_refuses_an_object_a_write_adds_to_a_stored_item_when_the_profile_hides_its_required_member"
        ),
        ListedMembers(
            "HiddenRequiredObjectMemberItemUpdate",
            "A PUT, or a POST that updates, may omit a required member the profile hides from an object a stored collection item has, and keeps the stored member.",
            "It_updates_the_object_a_stored_item_has_omitting_the_required_member_the_profile_hides"
        ),
        ListedMembers(
            "HiddenRequiredObjectMemberItemRecasedKey",
            "A PUT or a POST that updates may name a stored collection item by a reference in another letter case: it may omit the hidden required member of the object the item has and update the item's visible nested items, but may not add the object to an item that has none.",
            "It_matches_a_stored_item_whose_reference_a_write_names_in_another_letter_case",
            diff: new DialectDifference(
                "SQL Server matches the stored item, answers 204 or 200 to each update and 400 data-policy-enforced to the add; PostgreSQL answers 409 unresolved-reference to every request.",
                "SQL Server identity text columns use the case-insensitive SQL_Latin1_General_CP1_CI_AS collation, so the recased reference resolves to the stored assessment; PostgreSQL identity text compares ordinally, so the recased reference resolves to no assessment."
            )
        ),
        ListedMembers(
            "HiddenRequiredObjectMemberItemCollationEquatedKey",
            "A PUT or a POST that updates may name a stored collection item by a reference in another spelling the database resolves to the same document, such as STRASSE for STRAßE: it may omit the hidden required member of the object the item has, but may not add the object to an item that has none.",
            "It_matches_a_stored_item_whose_reference_a_write_names_in_a_spelling_the_collation_equates",
            diff: new DialectDifference(
                "SQL Server matches the stored item by the document its reference resolves to, answers 204 or 200 to each update and 400 data-policy-enforced to the add; PostgreSQL answers 409 unresolved-reference to every request.",
                "SQL Server identity text columns use the SQL_Latin1_General_CP1_CI_AS collation, which equates STRASSE and STRAßE, so the reference resolves to the stored assessment; PostgreSQL identity text compares ordinally, so it resolves to no assessment."
            )
        ),
        ListedMembers(
            "ExcludeOnlyPropertyCollection",
            "A GET leaves out the collection an ExcludeOnly Property element names, and a PUT and a POST that update keep its stored items whether they omit or replace it.",
            "It_leaves_out_and_keeps_the_collection_an_ExcludeOnly_property_names"
        ),
        ListedMembers(
            "ExcludeOnlyPropertyCollectionCreate",
            "A POST that creates through an ExcludeOnly Property element naming a required collection is refused by the data policy.",
            "It_refuses_a_create_missing_the_collection_an_ExcludeOnly_property_names"
        ),
        ListedMembers(
            "ExcludeOnlyPropertyObject",
            "A GET leaves out the embedded object an ExcludeOnly Property element names, and a PUT and a POST that update keep it and its child collection whether they omit or replace it.",
            "It_leaves_out_and_keeps_the_object_an_ExcludeOnly_property_names"
        ),
        ListedMembers(
            "IncludeOnlyPropertyCollection",
            "A GET through a profile whose IncludeOnly Property element names a collection answers 406 as an invalid profile.",
            "It_refuses_a_read_through_an_IncludeOnly_property_that_names_a_collection"
        ),
        ListedMembers(
            "IncludeOnlyExtensionPropertyReference",
            "A GET through a profile whose IncludeOnly extension rule names a reference object in a Property element succeeds.",
            "It_reads_through_an_IncludeOnly_extension_property_that_names_a_reference"
        ),
        ListedMembers(
            "IncludeOnlyPropertyObject",
            "A PUT and a POST through a profile whose IncludeOnly Property element names an embedded object answer 406 as an invalid profile and change nothing.",
            "It_refuses_a_write_through_an_IncludeOnly_property_that_names_an_object"
        ),
        ListedMembers(
            "MalformedExtensionWrapper",
            "A malformed extension wrapper is rejected as invalid data on POST and PUT.",
            "It_rejects_a_malformed_extension_wrapper_as_invalid_data"
        ),
        DescriptorKeyedItemExtension(
            "Resent",
            "PUT and a POST that updates through a profile that does not name a descriptor-keyed address keep its resent Sample extension unchanged.",
            "It_updates_a_contact_whose_address_has_a_stored_extension"
        ),
        DescriptorKeyedItemExtension(
            "OmittedVisible",
            "PUT and a POST that updates, omitting a descriptor-keyed address's fully visible Sample extension, delete the extension and keep the address.",
            "It_deletes_the_visible_address_extension_that_an_update_omits"
        ),
        DescriptorKeyedItemExtension(
            "OmittedWithHiddenCollection",
            "PUT and a POST that updates, omitting a descriptor-keyed address's Sample extension whose schoolDistricts the profile excludes, keep the hidden schoolDistricts and the required onBusRoute and clear the visible complex.",
            "It_keeps_the_hidden_school_districts_and_required_on_bus_route_when_an_update_omits_the_extension"
        ),
        DescriptorKeyedItemExtension(
            "AddedItem",
            "PUT and a POST that updates add a descriptor-keyed address with a Sample extension beside a stored one.",
            "It_adds_a_second_address_with_an_extension_through_the_profile"
        ),
        DescriptorKeyedItemExtension(
            "OmittedSiblingItem",
            "PUT and a POST that updates, omitting one of two descriptor-keyed addresses that differ only by descriptor, delete it with its Sample extension and keep the other's.",
            "It_deletes_an_omitted_address_and_its_extension_beside_a_kept_address"
        ),
        InlinedCommonExtension(
            "RoundTrip",
            "POST then GET of a StudentAcademicRecord returns both its resource extension and the ClassRanking common extension, each stored in its own extension table.",
            "It_round_trips_the_resource_and_class_ranking_extensions"
        ),
        InlinedCommonExtension(
            "ResourceExtensionRemoved",
            "A PUT that omits the resource extension deletes its row and keeps the ClassRanking common extension.",
            "It_keeps_the_class_ranking_extension_when_an_update_removes_the_resource_extension"
        ),
        InlinedCommonExtension(
            "ClassRankingExtensionRemoved",
            "A PUT that omits the ClassRanking common extension deletes its row and keeps the resource extension and the ClassRanking values.",
            "It_keeps_the_resource_extension_when_an_update_removes_the_class_ranking_extension"
        ),
        InlinedCommonExtension(
            "ClassRankingRemoved",
            "A PUT that omits ClassRanking deletes its common extension row and keeps the resource extension.",
            "It_removes_the_class_ranking_extension_with_the_class_ranking"
        ),
        InlinedCommonExtension(
            "RequiredDescriptorMissing",
            "A POST whose ClassRanking common extension omits its required descriptor is rejected with 400 and stores no extension row.",
            "It_rejects_a_class_ranking_extension_without_its_required_descriptor"
        ),
        InlinedCommonExtension(
            "RequiredDescriptorColumnNotNull",
            "The provisioned ClassRanking common extension table stores its required descriptor in a NOT NULL column, although ClassRanking, _ext and the project object are optional.",
            "It_stores_the_required_class_ranking_extension_descriptor_in_a_not_null_column"
        ),
        ListedMembers(
            "NewItemRefusedWithoutChange",
            "A PUT and a POST that updates, through an internationalAddresses rule that excludes the required countryDescriptor, are refused with data-policy-enforced when they add an item without it, and change neither the matched item nor nameOfInstitution.",
            "It_refuses_a_new_item_without_the_excluded_required_descriptor_and_changes_nothing"
        ),
        ListedMembers(
            "OmittedObjectKeptByHiddenRequiredMember",
            "A PUT and a POST that updates, omitting the performanceLevel of a matched requiredAssessments item whose required assessmentReportingMethodDescriptor the profile hides, keep the object with its required and hidden descriptors, clear its minimumScore and keep the hidden scores.",
            "It_keeps_the_required_members_of_a_performance_level_an_update_omits_when_the_profile_hides_its_reporting_method"
        ),
        ProfiledInlinedCommonExtension(
            "NamedObjectExtensionChangedAndDeleted",
            "Through a profile that explicitly includes classRanking, PUT and update-by-POST change its common extension, then delete only that extension on omission and keep the hidden certification.",
            "It_changes_and_deletes_the_class_ranking_extension_through_a_profile_that_names_the_class_ranking"
        ),
        ProfiledInlinedCommonExtension(
            "NamedObjectExtensionCreated",
            "A profiled POST that explicitly includes classRanking creates the record with its common extension.",
            "It_creates_a_class_ranking_extension_through_a_profile_that_names_the_class_ranking"
        ),
        ProfiledInlinedCommonExtension(
            "HiddenExtensionKept",
            "A PUT and a POST that updates, through a classRanking rule that excludes its common extension, change classRanking and keep the extension.",
            "It_keeps_the_hidden_class_ranking_extension_when_an_update_changes_the_class_ranking"
        ),
        ProfiledInlinedCommonExtension(
            "OmittedObjectKeptByHiddenExtension",
            "A PUT and a POST that updates, omitting a classRanking whose common extension the profile hides, keep classRanking with its required classRank and totalNumberInClass and the extension, and clear its optional members.",
            "It_keeps_the_required_class_ranking_members_when_an_update_omits_a_class_ranking_whose_extension_is_hidden"
        ),
        ProfiledInlinedCommonExtension(
            "HiddenObjectKeptWithExtension",
            "A PUT and a POST that updates, through a profile that excludes classRanking, change the resource extension and keep classRanking with its common extension.",
            "It_keeps_a_hidden_class_ranking_with_its_extension"
        ),
        ProfiledInlinedCommonExtension(
            "NewObjectRefusedWithHiddenRequiredMember",
            "A PUT and a POST that updates, adding classRanking through a profile that hides its required totalNumberInClass, are refused with data-policy-enforced and change nothing.",
            "It_refuses_a_class_ranking_an_update_adds_when_the_profile_hides_its_required_total"
        ),
        ProfiledInlinedCommonExtension(
            "HiddenRequiredMemberKept",
            "A PUT and a POST that updates a stored classRanking without the totalNumberInClass the profile hides change its visible members and common extension and keep the total.",
            "It_keeps_the_hidden_required_total_when_an_update_changes_the_class_ranking"
        ),
        ProfiledInlinedCommonExtension(
            "OmittedObjectKeptByHiddenMember",
            "A PUT and a POST that updates, omitting a classRanking whose totalNumberInClass the profile hides, keep classRanking with classRank and the total, clear its optional members and delete its visible common extension row.",
            "It_keeps_the_required_rank_beside_the_hidden_total_and_deletes_the_visible_extension_when_an_update_omits_the_class_ranking"
        ),
        PartiallyHiddenExtension(
            "RootExtensionHiddenScalarKept",
            "A PUT and a POST that updates the Contact's Sample extension without the luckyNumber the profile hides change its visible scalars, object and collections and keep luckyNumber.",
            "It_updates_the_contact_extension_and_keeps_its_hidden_lucky_number"
        ),
        PartiallyHiddenExtension(
            "RootExtensionOmittedKeptByHiddenScalar",
            "A PUT and a POST that updates, omitting the Contact's Sample extension whose luckyNumber the profile hides, keep the row with luckyNumber, clear the visible gpa and delete the visible authors.",
            "It_keeps_only_the_hidden_lucky_number_when_an_update_omits_the_contact_extension"
        ),
        PartiallyHiddenExtension(
            "AddressExtensionHiddenScalarKept",
            "A PUT and a POST that updates a Contact address's Sample extension without the complex the profile hides change onBusRoute, schoolDistricts and terms and keep complex.",
            "It_updates_the_address_extension_and_keeps_its_hidden_complex"
        ),
        PartiallyHiddenExtension(
            "AddressExtensionOmittedKeepsRequiredMembers",
            "A PUT and a POST that updates, omitting a matched address's Sample extension whose complex the profile hides, keep the row with complex, the required onBusRoute and the required schoolDistricts rows, and delete the optional terms.",
            "It_keeps_the_required_address_extension_members_beside_its_hidden_complex_when_an_update_omits_the_extension"
        ),
        PartiallyHiddenExtension(
            "AddressExtensionHiddenRequiredCollectionKept",
            "A PUT and a POST that updates a Contact address's Sample extension without the required schoolDistricts the profile excludes change onBusRoute and complex and keep schoolDistricts.",
            "It_updates_an_address_extension_sent_without_its_hidden_required_school_districts"
        ),
        PartiallyHiddenExtension(
            "ExtensionCollectionFilterKeepsHiddenItem",
            "A PUT and a POST that updates, through a filter that shows only Fall and Winter terms of an address extension, insert Winter immediately after Fall and before the hidden Spring.",
            "It_keeps_a_term_the_filter_hides_while_an_update_adds_a_term_it_shows"
        ),
        PartiallyHiddenExtension(
            "ExtensionCollectionFilterRefusesItem",
            "A PUT and a POST that updates, sending an address extension term the filter excludes, are refused with data-validation-failed and change nothing.",
            "It_refuses_a_term_the_filter_excludes"
        ),
        PartiallyHiddenExtension(
            "NewExtensionRefusedWithHiddenRequiredMember",
            "A PUT and a POST that updates, adding an address Sample extension through a profile that hides its required onBusRoute, to a stored address or with a new address, are refused with data-policy-enforced and change nothing.",
            "It_refuses_an_address_extension_an_update_adds_when_the_profile_hides_its_required_on_bus_route"
        ),
        PartiallyHiddenExtension(
            "ExtensionHiddenRequiredMemberKept",
            "A PUT and a POST that updates a stored address Sample extension without the onBusRoute the profile hides change complex and keep onBusRoute.",
            "It_keeps_the_hidden_required_on_bus_route_when_an_update_changes_the_address_extension"
        ),
        PartiallyHiddenExtension(
            "UnprofiledControlClearsHiddenMembers",
            "A PUT and a POST that updates without a profile, omitting luckyNumber from the Contact's Sample extension and complex from its address extension, clear both.",
            "It_clears_the_members_the_profiles_hide_through_an_unprofiled_update_that_omits_them"
        ),
        PartiallyHiddenExtension(
            "KeyOnlyExtensionRowReused",
            "A PUT and a POST that updates, supplying the Student's Sample extension with no favoriteBooks, keep its row with only its key and read back without the extension; supplying the extension again reuses that row.",
            "It_reuses_the_key_only_student_extension_row_when_an_update_supplies_the_extension_again"
        ),
        KeyUnifiedHiddenMember(
            "DisagreementRefused",
            "A PUT and a POST that updates, whose visible primarySchoolTypeDescriptor differs from the stored hidden secondarySchoolTypeDescriptor it is unified with, are refused with data-validation-failed and change nothing.",
            "It_refuses_an_update_whose_visible_school_type_disagrees_with_the_hidden_one"
        ),
        KeyUnifiedHiddenMember(
            "AgreementAccepted",
            "A PUT and a POST that updates, whose visible primarySchoolTypeDescriptor equals the stored hidden secondarySchoolTypeDescriptor, succeed and keep both.",
            "It_accepts_an_update_whose_visible_school_type_agrees_with_the_hidden_one"
        ),
        KeyUnifiedHiddenMember(
            "VisibleMemberOmitted",
            "A PUT and a POST that updates, omitting the visible primarySchoolTypeDescriptor, remove it and keep the hidden secondarySchoolTypeDescriptor.",
            "It_keeps_the_hidden_school_type_when_an_update_omits_the_visible_one"
        ),
        KeyUnifiedHiddenMember(
            "HiddenMemberAbsent",
            "A PUT and a POST that updates change the visible primarySchoolTypeDescriptor when no hidden secondarySchoolTypeDescriptor is stored, and the secondary stays absent.",
            "It_changes_the_visible_school_type_when_the_hidden_one_is_absent"
        ),
        KeyUnifiedHiddenMember(
            "UnprofiledControlRemovesSecondary",
            "A PUT and a POST that updates without a profile, sending primarySchoolTypeDescriptor and omitting secondarySchoolTypeDescriptor, remove the secondary.",
            "It_removes_the_secondary_school_type_through_an_unprofiled_update_that_omits_it"
        ),
        NestedHiddenRequiredMember(
            "NewParentWithoutNestedItems",
            "PUT and update-by-POST add an objective assessment without score results and update the existing result while keeping its hidden datatype.",
            "It_adds_an_objective_assessment_without_score_results"
        ),
        NestedHiddenRequiredMember(
            "MatchedNestedItemKeepsHiddenMember",
            "A PUT and a POST that updates a matched nested score result without the resultDatatypeTypeDescriptor the profile hides change its result and keep the datatype.",
            "It_keeps_the_hidden_required_datatype_of_a_matched_nested_score_result"
        ),
        NestedHiddenRequiredMember(
            "NewNestedItemRefused",
            "A PUT and a POST that updates, adding a nested score result under a stored objective assessment through a profile that hides its required datatype, are refused with data-policy-enforced and change nothing.",
            "It_refuses_a_nested_score_result_an_update_adds_under_a_stored_objective_assessment"
        ),
        NestedHiddenRequiredMember(
            "NewNestedItemUnderNewParentRefused",
            "A PUT and a POST that updates, adding an objective assessment that carries a score result through a profile that hides its required datatype, are refused with data-policy-enforced and change nothing.",
            "It_refuses_a_nested_score_result_under_an_objective_assessment_an_update_adds"
        ),
        NestedCollection(
            "MatchedItemKeepsListedCollection",
            "A PUT that resends a favorite book keeps its art media, which an ExcludeOnly rule lists.",
            "It_keeps_the_excluded_art_media_of_a_matched_favorite_book"
        ),
        NestedCollection(
            "OmittedExtensionDeletesListedCollection",
            "A PUT that omits the Student's Sample extension deletes its favorite books with their listed art media.",
            "It_deletes_the_excluded_art_media_with_the_favorite_books_of_an_omitted_extension"
        ),
        NestedCollection(
            "EmptyCollectionDeletesListedCollection",
            "A PUT that sends no favorite books deletes them with their listed art media and keeps the visible petPreference.",
            "It_deletes_the_excluded_art_media_with_the_favorite_books_of_an_empty_collection"
        ),
        ReferenceAndDescriptorKeyedItem(
            "IncludeOnlyFilterHidesSibling",
            "A PUT and a POST that updates, sending only item B of a holder whose items are keyed by a target reference and a kindDescriptor through a profile whose IncludeOnly filter on kindDescriptor hides item X, delete item A with its subItems, store B as sent and keep X with its subItems.",
            "It_deletes_an_omitted_item_and_its_sub_items_beside_an_item_an_include_only_filter_hides"
        ),
        ReferenceAndDescriptorKeyedItem(
            "ExcludeOnlyFilterHidesSibling",
            "A PUT and a POST that updates, sending only item B of a holder whose items are keyed by a target reference and a kindDescriptor through a profile that excludes itemExtra and whose ExcludeOnly filter on kindDescriptor hides item X, delete item A with its subItems, store B as sent with its stored itemExtra and keep X with its subItems.",
            "It_deletes_an_omitted_item_and_its_sub_items_beside_an_item_an_exclude_only_filter_hides"
        ),
        Api(
            "Api/RejectedProfile/NamedRejectedProfileRefused",
            "GET, PUT and POST requests naming a rejected profile return 406 invalid-profile-usage. The stored school keeps its name after the refused PUT, and the refused POST stores nothing.",
            "RejectedProfileScenario.It_refuses_requests_naming_the_rejected_profile_and_changes_nothing",
            "It_refuses_requests_naming_the_rejected_profile_and_changes_nothing",
            fixtureSuffix: "RejectedProfile"
        ),
    ];

    /// <summary>
    /// An identification-code query row, covered by mirrored fixtures declared in the
    /// <c>Given_{Engine}_IdentificationCodeQueries.cs</c> wrapper files.
    /// </summary>
    private static ParityScenario IdentificationCode(
        string name,
        string contract,
        string method,
        string fixtureSuffix = "IdentificationCodeQueries"
    ) =>
        Api(
            $"Api/IdentificationCodeQueries/{name}",
            contract,
            $"IdentificationCodeQueryScenario.{method}",
            method,
            fixtureSuffix: fixtureSuffix,
            fileSuffix: "IdentificationCodeQueries"
        );

    /// <summary>
    /// A row for members that an ExcludeOnly rule lists, covered by mirrored fixtures declared in the
    /// <c>Given_{Engine}_ExcludeOnlyListedMembersProfile.cs</c> wrapper files.
    /// </summary>
    private static ParityScenario ListedMembers(
        string name,
        string contract,
        string method,
        DialectDifference? diff = null
    ) =>
        Api(
            $"Api/ExcludeOnlyListedMembersProfile/{name}",
            contract,
            $"ExcludeOnlyListedMembersProfileScenario.{method}",
            method,
            fixtureSuffix: "ExcludeOnlyListedMembersProfile",
            diff: diff
        );

    /// <summary>
    /// A row for a profiled update of a Sample Contact address, keyed by descriptors, with a stored
    /// extension row, covered by mirrored fixtures declared in the
    /// <c>Given_{Engine}_AlignedExtensionUnderDescriptorKeyedItemProfile.cs</c> wrapper files.
    /// </summary>
    private static ParityScenario DescriptorKeyedItemExtension(string name, string contract, string method) =>
        Api(
            $"Api/AlignedExtensionUnderDescriptorKeyedItemProfile/{name}",
            contract,
            $"AlignedExtensionUnderDescriptorKeyedItemProfileScenario.{method}",
            method,
            fixtureSuffix: "AlignedExtensionUnderDescriptorKeyedItemProfile"
        );

    /// <summary>
    /// A row for a StudentAcademicRecord with both its resource extension and a ClassRanking common
    /// extension, covered by mirrored fixtures declared in the
    /// <c>Given_{Engine}_InlinedCommonExtension.cs</c> wrapper files.
    /// </summary>
    private static ParityScenario InlinedCommonExtension(string name, string contract, string method) =>
        Api(
            $"Api/InlinedCommonExtension/{name}",
            contract,
            $"InlinedCommonExtensionScenario.{method}",
            method,
            fixtureSuffix: "InlinedCommonExtension"
        );

    /// <summary>
    /// A row for a profiled write of a StudentAcademicRecord whose inlined classRanking carries a common
    /// extension, covered by mirrored fixtures declared in the
    /// <c>Given_{Engine}_ProfiledInlinedCommonExtension.cs</c> wrapper files.
    /// </summary>
    private static ParityScenario ProfiledInlinedCommonExtension(
        string name,
        string contract,
        string method
    ) =>
        Api(
            $"Api/ProfiledInlinedCommonExtension/{name}",
            contract,
            $"ProfiledInlinedCommonExtensionScenario.{method}",
            method,
            fixtureSuffix: "ProfiledInlinedCommonExtension"
        );

    /// <summary>
    /// A row for a profiled update that sends a Sample extension whose profile hides part of it, covered
    /// by mirrored fixtures declared in the <c>Given_{Engine}_PartiallyHiddenExtensionProfile.cs</c>
    /// wrapper files.
    /// </summary>
    private static ParityScenario PartiallyHiddenExtension(string name, string contract, string method) =>
        Api(
            $"Api/PartiallyHiddenExtensionProfile/{name}",
            contract,
            $"PartiallyHiddenExtensionProfileScenario.{method}",
            method,
            fixtureSuffix: "PartiallyHiddenExtensionProfile"
        );

    /// <summary>
    /// A row for a profiled update of two key-unified members of which the profile shows one, covered by
    /// mirrored fixtures declared in the <c>Given_{Engine}_KeyUnifiedHiddenMemberProfile.cs</c> wrapper
    /// files.
    /// </summary>
    private static ParityScenario KeyUnifiedHiddenMember(string name, string contract, string method) =>
        Api(
            $"Api/KeyUnifiedHiddenMemberProfile/{name}",
            contract,
            $"KeyUnifiedHiddenMemberProfileScenario.{method}",
            method,
            fixtureSuffix: "KeyUnifiedHiddenMemberProfile"
        );

    /// <summary>
    /// A row for a profiled update that hides a required member of a nested collection item, covered by
    /// mirrored fixtures declared in the <c>Given_{Engine}_NestedHiddenRequiredMemberProfile.cs</c>
    /// wrapper files.
    /// </summary>
    private static ParityScenario NestedHiddenRequiredMember(string name, string contract, string method) =>
        Api(
            $"Api/NestedHiddenRequiredMemberProfile/{name}",
            contract,
            $"NestedHiddenRequiredMemberProfileScenario.{method}",
            method,
            fixtureSuffix: "NestedHiddenRequiredMemberProfile"
        );

    /// <summary>
    /// A row for a collection that an ExcludeOnly rule lists inside a visible collection item, covered by
    /// mirrored fixtures declared in the <c>Given_{Engine}_ExcludeOnlyNestedCollectionProfile.cs</c>
    /// wrapper files.
    /// </summary>
    private static ParityScenario NestedCollection(string name, string contract, string method) =>
        Api(
            $"Api/ExcludeOnlyNestedCollectionProfile/{name}",
            contract,
            $"ExcludeOnlyNestedCollectionProfileScenario.{method}",
            method,
            fixtureSuffix: "ExcludeOnlyNestedCollectionProfile"
        );

    /// <summary>
    /// A row for a profiled update that omits an item keyed by a document reference and a descriptor
    /// beside an item the profile hides, covered by mirrored fixtures declared in the
    /// <c>Given_{Engine}_ReferenceAndDescriptorKeyedItemProfile.cs</c> wrapper files.
    /// </summary>
    private static ParityScenario ReferenceAndDescriptorKeyedItem(
        string name,
        string contract,
        string method
    ) =>
        Api(
            $"Api/ReferenceAndDescriptorKeyedItemProfile/{name}",
            contract,
            $"ReferenceAndDescriptorKeyedItemProfileScenario.{method}",
            method,
            fixtureSuffix: "ReferenceAndDescriptorKeyedItemProfile"
        );

    private static ParityScenario Api(
        string id,
        string contract,
        string sharedEntryPoint,
        string method,
        bool profiled = false,
        string fixtureSuffix = "",
        DialectDifference? diff = null,
        string fileSuffix = ""
    )
    {
        string suffix = fixtureSuffix;
        if (suffix.Length == 0)
        {
            suffix = profiled ? "ProfileRootOnlyMerge_ProfiledHttp" : "CrudRoundTrip";
        }
        string pgFixture = $"Given_Postgresql_{suffix}";
        string mssqlFixture = $"Given_Mssql_{suffix}";

        // A fixture class that shares its engine's wrapper file with sibling fixtures names that file here.
        string fileStem = fileSuffix.Length == 0 ? suffix : fileSuffix;

        return new ParityScenario
        {
            Id = id,
            Layer = ParityLayer.Api,
            BehavioralContract = contract,
            SharedEntryPoint = sharedEntryPoint,
            Boundary = ProductionBoundary.HttpPipeline,
            PgsqlLocations = [new ScenarioLocation($"Given_Postgresql_{fileStem}.cs", pgFixture, [method])],
            MssqlLocations = [new ScenarioLocation($"Given_Mssql_{fileStem}.cs", mssqlFixture, [method])],
            PgsqlCoverage = EngineCoverage.Covered,
            MssqlCoverage = EngineCoverage.Covered,
            Classification = ParityClassification.Both,
            DialectDifference = diff,
        };
    }

    /// <summary>
    /// A DMS-1440 education-organization projection row, covered by the mirrored
    /// <c>Given_{Engine}_EducationOrganizationProjection{fixtureSuffix}</c> fixtures.
    /// </summary>
    private static ParityScenario Projection(
        string id,
        string contract,
        string sharedEntryPoint,
        string method,
        string fixtureSuffix = ""
    )
    {
        string pgFixture = $"Given_Postgresql_EducationOrganizationProjection{fixtureSuffix}";
        string mssqlFixture = $"Given_Mssql_EducationOrganizationProjection{fixtureSuffix}";

        return new ParityScenario
        {
            Id = id,
            Layer = ParityLayer.Api,
            BehavioralContract = contract,
            SharedEntryPoint = sharedEntryPoint,
            Boundary = ProductionBoundary.HttpPipeline,
            PgsqlLocations = [new ScenarioLocation($"{pgFixture}.cs", pgFixture, [method])],
            MssqlLocations = [new ScenarioLocation($"{mssqlFixture}.cs", mssqlFixture, [method])],
            PgsqlCoverage = EngineCoverage.Covered,
            MssqlCoverage = EngineCoverage.Covered,
            Classification = ParityClassification.Both,
        };
    }
}
