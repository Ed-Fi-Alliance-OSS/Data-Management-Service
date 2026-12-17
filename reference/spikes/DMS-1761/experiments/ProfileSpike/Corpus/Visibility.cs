// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;

namespace ProfileSpike.Corpus;

/// <summary>
/// The spike's own reading of writable profile rules, written from the profile documentation and
/// the ODS/API semantics rather than from DMS code paths. Expectations come from this model, so a
/// disagreement with DMS is a finding to triage, not a test bug by definition.
/// </summary>
public static class Visibility
{
    /// <summary>
    /// The rule that governs a child object, collection or extension, or null when the child is
    /// hidden. IncludeOnly shows only listed children; ExcludeOnly hides listed children entirely and
    /// shows the rest in full; IncludeAll applies a listed child's rule and shows the rest in full.
    /// </summary>
    public static ScopeRule? ChildRule(ScopeRule parent, string childName) =>
        parent.Selection switch
        {
            Selection.IncludeOnly => parent.Children.TryGetValue(childName, out ScopeRule? rule)
                ? rule
                : null,
            Selection.ExcludeOnly => parent.Children.ContainsKey(childName) ? null : ScopeRule.IncludeAll(),
            _ => parent.Children.TryGetValue(childName, out ScopeRule? rule) ? rule : ScopeRule.IncludeAll(),
        };

    /// <summary>Whether a scalar, descriptor or reference member is visible under the scope's rule.</summary>
    public static bool IsLeafVisible(ScopeRule rule, string name) =>
        rule.Selection switch
        {
            Selection.IncludeOnly => rule.Properties.Contains(name),
            Selection.ExcludeOnly => !rule.Properties.Contains(name),
            _ => true,
        };

    /// <summary>
    /// Whether a collection item passes the collection rule's item filter. An item without a value
    /// for the filtered member fails an IncludeOnly filter and passes an ExcludeOnly filter.
    /// </summary>
    public static bool IsItemVisible(ScopeRule collectionRule, JsonObject item) =>
        collectionRule.Filter is null || IsItemVisible(collectionRule.Filter, item);

    public static bool IsItemVisible(ItemFilter filter, JsonObject item)
    {
        string? value = item[filter.PropertyName]?.GetValue<string>();
        if (value is null)
        {
            return filter.Mode == FilterMode.ExcludeOnly;
        }

        bool listed = filter.Values.Contains(value, StringComparer.OrdinalIgnoreCase);
        return filter.Mode == FilterMode.IncludeOnly ? listed : !listed;
    }
}
