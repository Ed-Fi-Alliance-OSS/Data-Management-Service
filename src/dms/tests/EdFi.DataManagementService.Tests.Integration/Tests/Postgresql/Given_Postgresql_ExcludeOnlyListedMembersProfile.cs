// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Tests.Integration.Fixtures;
using EdFi.DataManagementService.Tests.Integration.Postgresql;
using EdFi.DataManagementService.Tests.Integration.Scenarios;

namespace EdFi.DataManagementService.Tests.Integration.Tests.Postgresql;

/// <summary>
/// Collections, objects and extensions listed in an ExcludeOnly rule, through the HTTP surface on Postgresql.
/// </summary>
public sealed class Given_Postgresql_ExcludeOnlyListedMembersProfile : PostgresqlApiIntegrationTestBase
{
    protected override FixtureKey Fixture => FixtureKey.AuthoritativeDs52Tpdm;

    [Test]
    public Task It_leaves_out_the_listed_collections_on_read() =>
        ExcludeOnlyListedMembersProfileScenario.It_leaves_out_the_listed_collections_on_read(Harness);

    [Test]
    public Task It_keeps_the_listed_collections_as_stored_on_put() =>
        ExcludeOnlyListedMembersProfileScenario.It_keeps_the_listed_collections_as_stored_on_put(Harness);

    [Test]
    public Task It_keeps_the_listed_collections_when_a_put_changes_their_item_count() =>
        ExcludeOnlyListedMembersProfileScenario.It_keeps_the_listed_collections_when_a_put_changes_their_item_count(
            Harness
        );

    [Test]
    public Task It_refuses_a_create_and_accepts_an_update_by_post() =>
        ExcludeOnlyListedMembersProfileScenario.It_refuses_a_create_and_accepts_an_update_by_post(Harness);

    [Test]
    public Task It_accepts_a_write_that_omits_the_listed_required_collections() =>
        ExcludeOnlyListedMembersProfileScenario.It_accepts_a_write_that_omits_the_listed_required_collections(
            Harness
        );

    [Test]
    public Task It_leaves_out_and_keeps_the_listed_object() =>
        ExcludeOnlyListedMembersProfileScenario.It_leaves_out_and_keeps_the_listed_object(Harness);

    [Test]
    public Task It_refuses_to_create_a_resource_whose_listed_object_is_required() =>
        ExcludeOnlyListedMembersProfileScenario.It_refuses_to_create_a_resource_whose_listed_object_is_required(
            Harness
        );

    [Test]
    public Task It_accepts_a_write_that_omits_the_listed_required_object() =>
        ExcludeOnlyListedMembersProfileScenario.It_accepts_a_write_that_omits_the_listed_required_object(
            Harness
        );

    [Test]
    public Task It_rejects_a_profile_whose_listed_object_carries_the_identity() =>
        ExcludeOnlyListedMembersProfileScenario.It_rejects_a_profile_whose_listed_object_carries_the_identity(
            Harness
        );

    [Test]
    public Task It_leaves_out_and_keeps_the_listed_extension() =>
        ExcludeOnlyListedMembersProfileScenario.It_leaves_out_and_keeps_the_listed_extension(Harness);

    [Test]
    public Task It_accepts_an_update_by_post_and_keeps_the_listed_extension() =>
        ExcludeOnlyListedMembersProfileScenario.It_accepts_an_update_by_post_and_keeps_the_listed_extension(
            Harness
        );

    [Test]
    public Task It_updates_a_school_whose_visible_extension_lists_its_only_reference() =>
        ExcludeOnlyListedMembersProfileScenario.It_updates_a_school_whose_visible_extension_lists_its_only_reference(
            Harness
        );

    [Test]
    public Task It_keeps_the_required_title_when_an_update_omits_a_content_standard_with_listed_authors() =>
        ExcludeOnlyListedMembersProfileScenario.It_keeps_the_required_title_when_an_update_omits_a_content_standard_with_listed_authors(
            Harness
        );

    [Test]
    public Task It_keeps_the_stored_school_year_when_an_update_lists_a_key_unified_reference() =>
        ExcludeOnlyListedMembersProfileScenario.It_keeps_the_stored_school_year_when_an_update_lists_a_key_unified_reference(
            Harness
        );

    [Test]
    public Task It_keeps_the_stored_school_year_when_an_update_lists_a_key_unified_reference_as_a_property() =>
        ExcludeOnlyListedMembersProfileScenario.It_keeps_the_stored_school_year_when_an_update_lists_a_key_unified_reference_as_a_property(
            Harness
        );

    [Test]
    public Task It_updates_by_put_a_collection_inside_an_object_the_profile_does_not_name() =>
        ExcludeOnlyListedMembersProfileScenario.It_updates_by_put_a_collection_inside_an_object_the_profile_does_not_name(
            Harness
        );

    [Test]
    public Task It_updates_by_post_a_collection_inside_an_object_the_profile_does_not_name() =>
        ExcludeOnlyListedMembersProfileScenario.It_updates_by_post_a_collection_inside_an_object_the_profile_does_not_name(
            Harness
        );

    [Test]
    public Task It_keeps_on_put_a_collection_inside_an_object_an_IncludeOnly_rule_does_not_name() =>
        ExcludeOnlyListedMembersProfileScenario.It_keeps_on_put_a_collection_inside_an_object_an_IncludeOnly_rule_does_not_name(
            Harness
        );

    [Test]
    public Task It_keeps_on_post_a_collection_inside_an_object_an_IncludeOnly_rule_does_not_name() =>
        ExcludeOnlyListedMembersProfileScenario.It_keeps_on_post_a_collection_inside_an_object_an_IncludeOnly_rule_does_not_name(
            Harness
        );

    [Test]
    public Task It_refuses_a_create_omitting_the_title_of_an_object_an_IncludeOnly_rule_does_not_name() =>
        ExcludeOnlyListedMembersProfileScenario.It_refuses_a_create_omitting_the_title_of_an_object_an_IncludeOnly_rule_does_not_name(
            Harness
        );

    [Test]
    public Task It_updates_by_put_through_an_IncludeOnly_rule_that_names_an_inlined_object() =>
        ExcludeOnlyListedMembersProfileScenario.It_updates_by_put_through_an_IncludeOnly_rule_that_names_an_inlined_object(
            Harness
        );

    [Test]
    public Task It_updates_by_post_through_an_IncludeOnly_rule_that_names_an_inlined_object() =>
        ExcludeOnlyListedMembersProfileScenario.It_updates_by_post_through_an_IncludeOnly_rule_that_names_an_inlined_object(
            Harness
        );

    [Test]
    public Task It_creates_a_school_without_the_listed_extension() =>
        ExcludeOnlyListedMembersProfileScenario.It_creates_a_school_without_the_listed_extension(Harness);

    [Test]
    public Task It_leaves_out_and_keeps_a_listed_object_inside_a_collection_item() =>
        ExcludeOnlyListedMembersProfileScenario.It_leaves_out_and_keeps_a_listed_object_inside_a_collection_item(
            Harness
        );

    [Test]
    public Task It_keeps_every_member_listed_as_another_kind_as_stored() =>
        ExcludeOnlyListedMembersProfileScenario.It_keeps_every_member_listed_as_another_kind_as_stored(
            Harness
        );

    [Test]
    public Task It_refuses_a_create_whose_rule_lists_required_members_as_another_kind() =>
        ExcludeOnlyListedMembersProfileScenario.It_refuses_a_create_whose_rule_lists_required_members_as_another_kind(
            Harness
        );

    [Test]
    public Task It_creates_a_school_whose_IncludeOnly_rule_lists_a_required_collection_as_an_object() =>
        ExcludeOnlyListedMembersProfileScenario.It_creates_a_school_whose_IncludeOnly_rule_lists_a_required_collection_as_an_object(
            Harness
        );

    [Test]
    public Task It_ignores_a_submitted_listed_object_that_would_fail_validation() =>
        ExcludeOnlyListedMembersProfileScenario.It_ignores_a_submitted_listed_object_that_would_fail_validation(
            Harness
        );

    [Test]
    public Task It_refuses_a_write_whose_profile_excludes_the_collection_item_key() =>
        ExcludeOnlyListedMembersProfileScenario.It_refuses_a_write_whose_profile_excludes_the_collection_item_key(
            Harness
        );

    [Test]
    public Task It_refuses_a_write_whose_profile_excludes_the_reference_keying_the_collection_items() =>
        ExcludeOnlyListedMembersProfileScenario.It_refuses_a_write_whose_profile_excludes_the_reference_keying_the_collection_items(
            Harness
        );

    [Test]
    public Task It_writes_a_collection_whose_IncludeOnly_rule_lists_its_key_reference_as_an_object() =>
        ExcludeOnlyListedMembersProfileScenario.It_writes_a_collection_whose_IncludeOnly_rule_lists_its_key_reference_as_an_object(
            Harness
        );

    [Test]
    public Task It_reads_the_item_key_an_IncludeOnly_rule_leaves_out() =>
        ExcludeOnlyListedMembersProfileScenario.It_reads_the_item_key_an_IncludeOnly_rule_leaves_out(Harness);

    [Test]
    public Task It_updates_by_put_the_items_an_IncludeOnly_rule_keys_by_a_member_it_leaves_out() =>
        ExcludeOnlyListedMembersProfileScenario.It_updates_by_put_the_items_an_IncludeOnly_rule_keys_by_a_member_it_leaves_out(
            Harness
        );

    [Test]
    public Task It_updates_by_post_the_items_an_IncludeOnly_rule_keys_by_a_member_it_leaves_out() =>
        ExcludeOnlyListedMembersProfileScenario.It_updates_by_post_the_items_an_IncludeOnly_rule_keys_by_a_member_it_leaves_out(
            Harness
        );

    [Test]
    public Task It_creates_through_an_IncludeOnly_rule_that_leaves_out_the_item_key() =>
        ExcludeOnlyListedMembersProfileScenario.It_creates_through_an_IncludeOnly_rule_that_leaves_out_the_item_key(
            Harness
        );

    [Test]
    public Task It_reads_and_writes_the_key_member_an_IncludeOnly_object_rule_leaves_out_of_the_reference() =>
        ExcludeOnlyListedMembersProfileScenario.It_reads_and_writes_the_key_member_an_IncludeOnly_object_rule_leaves_out_of_the_reference(
            Harness
        );

    [Test]
    public Task It_updates_a_school_omitting_the_required_scalar_an_ExcludeOnly_rule_lists() =>
        ExcludeOnlyListedMembersProfileScenario.It_updates_a_school_omitting_the_required_scalar_an_ExcludeOnly_rule_lists(
            Harness
        );

    [Test]
    public Task It_refuses_a_create_omitting_the_required_scalar_an_ExcludeOnly_rule_lists() =>
        ExcludeOnlyListedMembersProfileScenario.It_refuses_a_create_omitting_the_required_scalar_an_ExcludeOnly_rule_lists(
            Harness
        );

    [Test]
    public Task It_updates_a_school_omitting_the_required_scalar_an_IncludeOnly_rule_leaves_out() =>
        ExcludeOnlyListedMembersProfileScenario.It_updates_a_school_omitting_the_required_scalar_an_IncludeOnly_rule_leaves_out(
            Harness
        );

    [Test]
    public Task It_refuses_a_create_omitting_the_required_scalar_an_IncludeOnly_rule_leaves_out() =>
        ExcludeOnlyListedMembersProfileScenario.It_refuses_a_create_omitting_the_required_scalar_an_IncludeOnly_rule_leaves_out(
            Harness
        );

    [Test]
    public Task It_updates_a_course_omitting_the_hidden_scalar_of_an_item_an_IncludeOnly_rule_leaves_out() =>
        ExcludeOnlyListedMembersProfileScenario.It_updates_a_course_omitting_the_hidden_scalar_of_an_item_an_IncludeOnly_rule_leaves_out(
            Harness
        );

    [Test]
    public Task It_refuses_a_create_omitting_the_hidden_scalar_of_an_item_an_IncludeOnly_rule_leaves_out() =>
        ExcludeOnlyListedMembersProfileScenario.It_refuses_a_create_omitting_the_hidden_scalar_of_an_item_an_IncludeOnly_rule_leaves_out(
            Harness
        );

    [Test]
    public Task It_keeps_the_excluded_required_descriptor_of_a_matched_item_and_refuses_a_new_item() =>
        ExcludeOnlyListedMembersProfileScenario.It_keeps_the_excluded_required_descriptor_of_a_matched_item_and_refuses_a_new_item(
            Harness
        );

    [Test]
    public Task It_refuses_a_new_item_without_the_excluded_required_descriptor_and_changes_nothing() =>
        ExcludeOnlyListedMembersProfileScenario.It_refuses_a_new_item_without_the_excluded_required_descriptor_and_changes_nothing(
            Harness
        );

    [Test]
    public Task It_updates_by_put_an_item_whose_filter_tests_a_member_the_rule_hides() =>
        ExcludeOnlyListedMembersProfileScenario.It_updates_by_put_an_item_whose_filter_tests_a_member_the_rule_hides(
            Harness
        );

    [Test]
    public Task It_updates_by_post_an_item_whose_filter_tests_a_member_the_rule_hides() =>
        ExcludeOnlyListedMembersProfileScenario.It_updates_by_post_an_item_whose_filter_tests_a_member_the_rule_hides(
            Harness
        );

    [Test]
    public Task It_leaves_out_on_read_an_item_without_the_value_its_IncludeOnly_filter_tests() =>
        ExcludeOnlyListedMembersProfileScenario.It_leaves_out_on_read_an_item_without_the_value_its_IncludeOnly_filter_tests(
            Harness
        );

    [Test]
    public Task It_refuses_an_object_a_write_adds_to_a_stored_item_when_the_profile_hides_its_required_member() =>
        ExcludeOnlyListedMembersProfileScenario.It_refuses_an_object_a_write_adds_to_a_stored_item_when_the_profile_hides_its_required_member(
            Harness
        );

    [Test]
    public Task It_updates_the_object_a_stored_item_has_omitting_the_required_member_the_profile_hides() =>
        ExcludeOnlyListedMembersProfileScenario.It_updates_the_object_a_stored_item_has_omitting_the_required_member_the_profile_hides(
            Harness
        );

    [Test]
    public Task It_keeps_the_required_members_of_a_performance_level_an_update_omits_when_the_profile_hides_its_reporting_method() =>
        ExcludeOnlyListedMembersProfileScenario.It_keeps_the_required_members_of_a_performance_level_an_update_omits_when_the_profile_hides_its_reporting_method(
            Harness
        );

    [Test]
    public Task It_matches_a_stored_item_whose_reference_a_write_names_in_another_letter_case() =>
        ExcludeOnlyListedMembersProfileScenario.It_matches_a_stored_item_whose_reference_a_write_names_in_another_letter_case(
            Harness
        );

    [Test]
    public Task It_matches_a_stored_item_whose_reference_a_write_names_in_a_spelling_the_collation_equates() =>
        ExcludeOnlyListedMembersProfileScenario.It_matches_a_stored_item_whose_reference_a_write_names_in_a_spelling_the_collation_equates(
            Harness
        );

    [Test]
    public Task It_leaves_out_and_keeps_the_collection_an_ExcludeOnly_property_names() =>
        ExcludeOnlyListedMembersProfileScenario.It_leaves_out_and_keeps_the_collection_an_ExcludeOnly_property_names(
            Harness
        );

    [Test]
    public Task It_refuses_a_create_missing_the_collection_an_ExcludeOnly_property_names() =>
        ExcludeOnlyListedMembersProfileScenario.It_refuses_a_create_missing_the_collection_an_ExcludeOnly_property_names(
            Harness
        );

    [Test]
    public Task It_leaves_out_and_keeps_the_object_an_ExcludeOnly_property_names() =>
        ExcludeOnlyListedMembersProfileScenario.It_leaves_out_and_keeps_the_object_an_ExcludeOnly_property_names(
            Harness
        );

    [Test]
    public Task It_refuses_a_read_through_an_IncludeOnly_property_that_names_a_collection() =>
        ExcludeOnlyListedMembersProfileScenario.It_refuses_a_read_through_an_IncludeOnly_property_that_names_a_collection(
            Harness
        );

    [Test]
    public Task It_reads_through_an_IncludeOnly_extension_property_that_names_a_reference() =>
        ExcludeOnlyListedMembersProfileScenario.It_reads_through_an_IncludeOnly_extension_property_that_names_a_reference(
            Harness
        );

    [Test]
    public Task It_refuses_a_write_through_an_IncludeOnly_property_that_names_an_object() =>
        ExcludeOnlyListedMembersProfileScenario.It_refuses_a_write_through_an_IncludeOnly_property_that_names_an_object(
            Harness
        );

    [Test]
    public Task It_rejects_a_malformed_extension_wrapper_as_invalid_data() =>
        ExcludeOnlyListedMembersProfileScenario.It_rejects_a_malformed_extension_wrapper_as_invalid_data(
            Harness
        );
}
