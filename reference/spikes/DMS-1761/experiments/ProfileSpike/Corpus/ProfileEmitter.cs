// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Xml.Linq;

namespace ProfileSpike.Corpus;

/// <summary>
/// Writes a <see cref="ProfileShape"/> as write-only profile XML. Child rules are emitted as Object,
/// Collection or Extension elements according to the member kind in the resource shape.
/// </summary>
public static class ProfileEmitter
{
    public static string ContentType(ResourceShape shape, ProfileShape profile) =>
        $"application/vnd.ed-fi.{shape.ResourceName.ToLowerInvariant()}.{profile.Name.ToLowerInvariant()}.writable+json";

    public static string Emit(ResourceShape shape, ProfileShape profile)
    {
        var content = new XElement("WriteContentType");
        WriteRule(content, profile.Root, shape.Members);

        var document = new XDocument(
            new XElement(
                "Profile",
                new XAttribute("name", profile.Name),
                new XElement("Resource", new XAttribute("name", shape.ResourceName), content)
            )
        );
        return document.ToString() + Environment.NewLine;
    }

    private static void WriteRule(XElement element, ScopeRule rule, IReadOnlyList<ShapeNode> members)
    {
        element.Add(new XAttribute("memberSelection", rule.Selection.ToString()));

        foreach (string property in rule.Properties)
        {
            element.Add(new XElement("Property", new XAttribute("name", property)));
        }

        foreach (string kind in new[] { "Object", "Collection", "Extension" })
        {
            foreach ((string childName, ScopeRule childRule) in rule.Children)
            {
                ShapeNode member = members.Single(candidate => candidate.Name == childName);
                string memberKind = member switch
                {
                    ObjectNode => "Object",
                    CollectionNode => "Collection",
                    ExtensionNode => "Extension",
                    _ => throw new InvalidOperationException($"'{childName}' cannot carry a rule."),
                };
                if (memberKind != kind)
                {
                    continue;
                }

                var child = new XElement(kind, new XAttribute("name", childName));
                WriteRule(child, childRule, ChildMembers(member));
                element.Add(child);
            }
        }

        if (rule.Filter is { } filter)
        {
            element.Add(
                new XElement(
                    "Filter",
                    new XAttribute("propertyName", filter.PropertyName),
                    new XAttribute("filterMode", filter.Mode.ToString()),
                    filter.Values.Select(value => new XElement("Value", value))
                )
            );
        }
    }

    private static IReadOnlyList<ShapeNode> ChildMembers(ShapeNode member) =>
        member switch
        {
            ObjectNode objectNode => objectNode.Members,
            CollectionNode collection => collection.Members,
            ExtensionNode extension => extension.Members,
            _ => [],
        };
}
