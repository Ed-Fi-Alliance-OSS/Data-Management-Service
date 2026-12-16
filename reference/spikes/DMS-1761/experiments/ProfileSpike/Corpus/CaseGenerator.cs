// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace ProfileSpike.Corpus;

public enum CorpusVersion
{
    Original = 1,
    ExtendedChecks = 2,
    SubmittedHiddenValues = 3,
}

/// <summary>One step of an identity address: a member name, plus the item key for a collection.</summary>
public sealed record AddressStep(string Name, IReadOnlyDictionary<string, string>? Key = null);

/// <summary>
/// An expected fact about the stored document after the update. Kind is <c>value</c>,
/// <c>present</c>, <c>absent</c> or <c>hidden-count</c>. Origin is <c>hidden</c> (data the profile
/// hides), <c>visible</c> (what the request says) or <c>marker</c> (the change that proves the
/// update reached storage). A hidden count with no filter covers the whole collection.
/// </summary>
public sealed record Expectation(
    string Kind,
    string Origin,
    IReadOnlyList<AddressStep> Address,
    string? Value,
    ItemFilter? Filter = null,
    CorpusVersion Since = CorpusVersion.Original
);

public sealed record GeneratedCase(
    string CaseId,
    ResourceShape Shape,
    ProfileShape Profile,
    string StoredVariant,
    string Operation,
    string Method,
    JsonObject Stored,
    JsonObject Request,
    IReadOnlyList<Expectation> Expectations
);

/// <summary>
/// Builds the stored document, the profiled update and the expectations for each combination of
/// resource, profile, stored variant and update operation. Expectations are computed from the
/// shape, the rule and the two documents alone: hidden values are kept unless a visible ancestor
/// item is deleted, visible values are what the request sends, and an omitted visible item is gone.
/// </summary>
public static class CaseGenerator
{
    public static readonly IReadOnlyList<string> StoredVariants = ["full", "sparse"];

    private static readonly IReadOnlyList<string> _originalOperations =
    [
        "resend",
        "change",
        "omit-values",
        "omit-item",
        "add-item",
        "omit-nested",
        "omit-object",
        "omit-rootext",
        "send-hidden",
    ];

    public static readonly IReadOnlyList<string> TargetCodes = ["T01", "T02", "T03", "T09"];

    public static IEnumerable<GeneratedCase> Cases(
        ResourceShape shape,
        ProfileShape profile,
        CorpusVersion version
    )
    {
        foreach (string variant in StoredVariants)
        {
            IEnumerable<string> operations = _originalOperations;
            if (version >= CorpusVersion.SubmittedHiddenValues)
            {
                operations = operations.Append("add-item-hidden");
                if (variant == "sparse")
                {
                    operations = operations.Append("send-absent");
                }
            }
            foreach (string operation in operations)
            {
                string caseId = $"{shape.ResourceName}.{profile.Family}.{variant}.{operation}";
                JsonObject stored = BuildStored(shape, variant, caseId);
                JsonObject? request = BuildRequest(shape, profile, stored, operation);
                if (request is null)
                {
                    continue;
                }

                string method = Sha256Hex(caseId)[0] < '8' ? "PUT" : "POST";
                List<Expectation> expectations = [];
                ExpectScope(shape.Members, profile.Root, stored, request, [], expectations, isRoot: true);
                yield return new GeneratedCase(
                    caseId,
                    shape,
                    profile,
                    variant,
                    operation,
                    method,
                    stored,
                    request,
                    expectations.Where(expectation => expectation.Since <= version).ToArray()
                );
            }
        }
    }

    public static string Sha256Hex(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    // ---------------------------------------------------------------- stored documents

    private static JsonObject BuildStored(ResourceShape shape, string variant, string documentKey)
    {
        if (documentKey.Length > 60)
        {
            throw new InvalidOperationException($"Document key '{documentKey}' exceeds the identity length.");
        }

        bool full = variant == "full";
        var root = new JsonObject
        {
            [ResourceShape.IdentityName] = documentKey,
            [ResourceShape.MarkerName] = "m0",
        };
        FillMembers(root, shape, shape.Members, tag: "r", full, itemHidden: false);
        return root;
    }

    private static void FillMembers(
        JsonObject target,
        ResourceShape shape,
        IReadOnlyList<ShapeNode> members,
        string tag,
        bool full,
        bool itemHidden,
        int itemIndex = 0
    )
    {
        foreach (ShapeNode member in members)
        {
            switch (member)
            {
                case ScalarNode:
                    target[member.Name] = ScalarValue(member.Name, tag);
                    break;
                case DescriptorNode descriptor:
                    target[member.Name] = SchemaEmitter.DescriptorUri(
                        descriptor.DescriptorResource,
                        itemHidden && IsFilterProperty(shape, member.Name)
                            ? ShapeCatalog.HiddenCode
                            : ShapeCatalog.VisibleCodes[itemIndex % ShapeCatalog.VisibleCodes.Count]
                    );
                    break;
                case ReferenceNode:
                    target[member.Name] = new JsonObject
                    {
                        [ReferenceNode.TargetIdentityName] = TargetFor(itemIndex),
                    };
                    break;
                case ObjectNode objectNode when full:
                {
                    var child = new JsonObject();
                    FillMembers(child, shape, objectNode.Members, $"{tag}o", full, false);
                    target[member.Name] = child;
                    break;
                }
                case ExtensionNode extension when full || tag != "r":
                {
                    var child = new JsonObject();
                    FillMembers(child, shape, extension.Members, $"{tag}e", full, false);
                    target["_ext"] = new JsonObject { [ExtensionNode.ProjectKey] = child };
                    break;
                }
                case CollectionNode collection:
                {
                    var array = new JsonArray();
                    foreach (
                        (int index, bool hidden, bool withChildren) in PlanItems(shape, collection, tag, full)
                    )
                    {
                        var item = new JsonObject();
                        FillMembers(
                            item,
                            shape,
                            withChildren
                                ? collection.Members
                                :
                                [
                                    .. collection.Members.Where(child =>
                                        child is not CollectionNode and not ExtensionNode
                                    ),
                                ],
                            $"{tag}{collection.Name[0]}{index}",
                            full,
                            hidden,
                            index
                        );
                        array.Add(item);
                    }
                    if (array.Count > 0)
                    {
                        target[member.Name] = array;
                    }
                    break;
                }
            }
        }
    }

    /// <summary>
    /// The root items: two visible items with their nested rows when full, one visible item without
    /// them when sparse, and, when the resource has an item filter, one item the filter hides, which
    /// always carries nested rows. Nested collections get two rows.
    /// </summary>
    private static IEnumerable<(int Index, bool Hidden, bool WithChildren)> PlanItems(
        ResourceShape shape,
        CollectionNode collection,
        string tag,
        bool full
    )
    {
        if (collection.Name != "items")
        {
            yield return (0, false, true);
            yield return (1, false, true);
            yield break;
        }

        yield return (0, false, full);
        if (full)
        {
            yield return (1, false, true);
        }
        if (shape.Factors["itemFilter"] != "none")
        {
            yield return (2, true, true);
        }
    }

    private static bool IsFilterProperty(ResourceShape shape, string memberName) =>
        shape.Factors["itemFilter"] switch
        {
            "key-descriptor" => memberName == "kindDescriptor",
            "category" => memberName == "categoryDescriptor",
            _ => false,
        };

    /// <summary>
    /// ReferenceArrayUniquenessValidationMiddleware rejects duplicate targets in one request.
    /// See "DMS-1753 and shared references" in the spike README for the two-request setup.
    /// </summary>
    private static string TargetFor(int itemIndex) => TargetCodes[Math.Min(itemIndex, TargetCodes.Count - 1)];

    private static string ScalarValue(string memberName, string tag) =>
        memberName switch
        {
            "itemCode" or "subCode" or "lineCode" or "extDetailCode" =>
                $"{memberName[0]}-{tag}".ToUpperInvariant(),
            _ => $"{memberName}-{tag}",
        };

    // ---------------------------------------------------------------- requests

    private static JsonObject? BuildRequest(
        ResourceShape shape,
        ProfileShape profile,
        JsonObject stored,
        string operation
    )
    {
        JsonObject request =
            operation == "send-hidden"
                ? SendHidden(shape.Members, profile.Root, stored)
                : Project(shape.Members, profile.Root, stored);
        request[ResourceShape.MarkerName] = $"m-{operation}";

        CollectionNode items = (CollectionNode)shape.Members.Single(member => member.Name == "items");
        ScopeRule? itemsRule = Visibility.ChildRule(profile.Root, "items");
        JsonArray? requestItems = request["items"] as JsonArray;
        ShapeNode? nested = items.Members.FirstOrDefault(member => member is CollectionNode or ExtensionNode);

        switch (operation)
        {
            case "resend":
                return request;
            case "change":
                return ChangeVisibleScalars(shape.Members, profile.Root, request) ? request : null;
            case "omit-values":
                return RemoveNotes(request) ? request : null;
            case "omit-item":
                if (requestItems is not { Count: > 0 })
                {
                    return null;
                }
                requestItems.RemoveAt(0);
                if (requestItems.Count == 0)
                {
                    request.Remove("items");
                }
                return request;
            case "add-item":
            case "add-item-hidden":
            {
                if (itemsRule is null)
                {
                    return null;
                }
                JsonObject full = NewItem(shape, items, itemsRule, stored);
                JsonObject projected = Project(items.Members, itemsRule, full, isRoot: false);
                if (operation == "add-item-hidden" && JsonNode.DeepEquals(full, projected))
                {
                    return null;
                }
                if (requestItems is null)
                {
                    requestItems = [];
                    request["items"] = requestItems;
                }
                requestItems.Add(operation == "add-item" ? projected : full);
                return request;
            }
            case "send-absent":
            {
                // Sparse documents omit the root object, root extension and first item's children.
                bool changed = SubmitHiddenScalars(shape.Members, profile.Root, request);
                if (itemsRule is not null && requestItems is { Count: > 0 })
                {
                    changed |= SubmitHiddenScalars(items.Members, itemsRule, requestItems[0]!.AsObject());
                }
                return changed ? request : null;
            }
            case "omit-nested":
            {
                if (nested is null || requestItems is not { Count: > 0 })
                {
                    return null;
                }
                var first = (JsonObject)requestItems[0]!;
                string jsonName = nested is ExtensionNode ? "_ext" : nested.Name;
                return first.Remove(jsonName) ? request : null;
            }
            case "omit-object":
                return request.Remove("detail") ? request : null;
            case "omit-rootext":
                return request.Remove("_ext") ? request : null;
            case "send-hidden":
                return JsonNode.DeepEquals(
                    request,
                    Project(shape.Members, profile.Root, stored).WithMarker(request)
                )
                    ? null
                    : request;
            default:
                throw new InvalidOperationException(operation);
        }
    }

    /// <summary>
    /// Removes every visible "…Note" scalar from the request, at every depth, so that each scope
    /// with one sends its other members but omits a value it could have sent. Keys, the identity and
    /// the marker never end in "Note". An object or extension left empty is dropped.
    /// </summary>
    private static bool RemoveNotes(JsonObject node)
    {
        bool removed = false;
        foreach (string name in node.Select(pair => pair.Key).ToList())
        {
            switch (node[name])
            {
                case JsonValue when name.EndsWith("Note", StringComparison.Ordinal):
                    node.Remove(name);
                    removed = true;
                    break;
                case JsonObject child:
                    removed |= RemoveNotes(child);
                    if (child.Count == 0)
                    {
                        node.Remove(name);
                    }
                    break;
                case JsonArray array:
                    foreach (JsonObject item in array.OfType<JsonObject>())
                    {
                        removed |= RemoveNotes(item);
                    }
                    break;
            }
        }
        return removed;
    }

    private static JsonObject WithMarker(this JsonObject projected, JsonObject request)
    {
        projected[ResourceShape.MarkerName] = request[ResourceShape.MarkerName]!.DeepClone();
        return projected;
    }

    /// <summary>The visible part of a document under a rule: what a client of the profile would send back.</summary>
    private static JsonObject Project(
        IReadOnlyList<ShapeNode> members,
        ScopeRule rule,
        JsonObject source,
        bool isRoot = true
    )
    {
        var target = new JsonObject();
        if (isRoot)
        {
            target[ResourceShape.IdentityName] = source[ResourceShape.IdentityName]!.DeepClone();
            target[ResourceShape.MarkerName] = source[ResourceShape.MarkerName]!.DeepClone();
        }

        foreach (ShapeNode member in members)
        {
            switch (member)
            {
                case ScalarNode or DescriptorNode or ReferenceNode:
                    if (Visibility.IsLeafVisible(rule, member.Name) && source[member.Name] is { } value)
                    {
                        target[member.Name] = value.DeepClone();
                    }
                    break;
                case ObjectNode objectNode:
                    if (
                        Visibility.ChildRule(rule, member.Name) is { } objectRule
                        && source[member.Name] is JsonObject objectSource
                    )
                    {
                        JsonObject projected = Project(objectNode.Members, objectRule, objectSource, false);
                        if (projected.Count > 0)
                        {
                            target[member.Name] = projected;
                        }
                    }
                    break;
                case ExtensionNode extension:
                    if (
                        Visibility.ChildRule(rule, member.Name) is { } extensionRule
                        && (source["_ext"]?[ExtensionNode.ProjectKey]) is JsonObject extensionSource
                    )
                    {
                        JsonObject projected = Project(
                            extension.Members,
                            extensionRule,
                            extensionSource,
                            false
                        );
                        if (projected.Count > 0)
                        {
                            target["_ext"] = new JsonObject { [ExtensionNode.ProjectKey] = projected };
                        }
                    }
                    break;
                case CollectionNode collection:
                    if (
                        Visibility.ChildRule(rule, member.Name) is { } collectionRule
                        && source[member.Name] is JsonArray items
                    )
                    {
                        var projectedItems = new JsonArray();
                        foreach (JsonObject item in items.Cast<JsonObject>())
                        {
                            if (Visibility.IsItemVisible(collectionRule, item))
                            {
                                projectedItems.Add(Project(collection.Members, collectionRule, item, false));
                            }
                        }
                        if (projectedItems.Count > 0)
                        {
                            target[member.Name] = projectedItems;
                        }
                    }
                    break;
            }
        }
        return target;
    }

    /// <summary>
    /// The whole stored document except the items a filter hides, with every hidden scalar and every
    /// scalar in a hidden scope changed. DMS strips hidden members from the request, so none of these
    /// changes may reach storage.
    /// </summary>
    private static JsonObject SendHidden(IReadOnlyList<ShapeNode> members, ScopeRule? rule, JsonObject source)
    {
        var target = new JsonObject();
        foreach ((string name, JsonNode? value) in source)
        {
            if (name is ResourceShape.IdentityName or ResourceShape.MarkerName)
            {
                target[name] = value?.DeepClone();
            }
        }

        foreach (ShapeNode member in members)
        {
            switch (member)
            {
                case ScalarNode:
                    if (source[member.Name] is { } scalar)
                    {
                        bool visible = rule is not null && Visibility.IsLeafVisible(rule, member.Name);
                        target[member.Name] = visible ? scalar.DeepClone() : scalar.GetValue<string>() + "-h";
                    }
                    break;
                case DescriptorNode or ReferenceNode:
                    if (source[member.Name] is { } leaf)
                    {
                        target[member.Name] = leaf.DeepClone();
                    }
                    break;
                case ObjectNode objectNode:
                    if (source[member.Name] is JsonObject objectSource)
                    {
                        target[member.Name] = SendHidden(
                            objectNode.Members,
                            rule is null ? null : Visibility.ChildRule(rule, member.Name),
                            objectSource
                        );
                    }
                    break;
                case ExtensionNode extension:
                    if ((source["_ext"]?[ExtensionNode.ProjectKey]) is JsonObject extensionSource)
                    {
                        target["_ext"] = new JsonObject
                        {
                            [ExtensionNode.ProjectKey] = SendHidden(
                                extension.Members,
                                rule is null ? null : Visibility.ChildRule(rule, member.Name),
                                extensionSource
                            ),
                        };
                    }
                    break;
                case CollectionNode collection:
                    if (source[member.Name] is JsonArray items)
                    {
                        ScopeRule? collectionRule = rule is null
                            ? null
                            : Visibility.ChildRule(rule, member.Name);
                        var sent = new JsonArray();
                        foreach (JsonObject item in items.Cast<JsonObject>())
                        {
                            if (collectionRule is null || Visibility.IsItemVisible(collectionRule, item))
                            {
                                sent.Add(SendHidden(collection.Members, collectionRule, item));
                            }
                        }
                        if (sent.Count > 0)
                        {
                            target[member.Name] = sent;
                        }
                    }
                    break;
            }
        }
        return target;
    }

    private static bool ChangeVisibleScalars(
        IReadOnlyList<ShapeNode> members,
        ScopeRule rule,
        JsonObject request,
        IReadOnlyList<string>? keyNames = null
    )
    {
        bool changed = false;
        foreach (ShapeNode member in members)
        {
            switch (member)
            {
                case ScalarNode
                    when keyNames?.Contains(member.Name) != true && request[member.Name] is { } value:
                    request[member.Name] = value.GetValue<string>() + "-u";
                    changed = true;
                    break;
                case ObjectNode objectNode
                    when request[member.Name] is JsonObject child
                        && Visibility.ChildRule(rule, member.Name) is { } childRule:
                    changed |= ChangeVisibleScalars(objectNode.Members, childRule, child);
                    break;
                case ExtensionNode extension
                    when (request["_ext"]?[ExtensionNode.ProjectKey]) is JsonObject child
                        && Visibility.ChildRule(rule, member.Name) is { } childRule:
                    changed |= ChangeVisibleScalars(extension.Members, childRule, child);
                    break;
                case CollectionNode collection
                    when request[member.Name] is JsonArray items
                        && Visibility.ChildRule(rule, member.Name) is { } childRule:
                    foreach (JsonObject item in items.Cast<JsonObject>())
                    {
                        changed |= ChangeVisibleScalars(
                            collection.Members,
                            childRule,
                            item,
                            collection.KeyNames
                        );
                    }
                    break;
            }
        }
        return changed;
    }

    private static bool SubmitHiddenScalars(
        IReadOnlyList<ShapeNode> members,
        ScopeRule rule,
        JsonObject request
    )
    {
        bool changed = false;
        foreach (ShapeNode member in members)
        {
            IReadOnlyList<ShapeNode> children = member switch
            {
                ObjectNode obj => obj.Members,
                ExtensionNode extension => extension.Members,
                _ => [],
            };
            if (children.Count == 0)
            {
                continue;
            }
            ScopeRule? childRule = Visibility.ChildRule(rule, member.Name);
            var submitted = new JsonObject();
            foreach (ScalarNode scalar in children.OfType<ScalarNode>())
            {
                if (childRule is null || !Visibility.IsLeafVisible(childRule, scalar.Name))
                {
                    submitted[scalar.Name] = ScalarValue(scalar.Name, "new");
                }
            }
            if (submitted.Count == 0)
            {
                continue;
            }
            if (member is ExtensionNode)
            {
                request["_ext"] = new JsonObject { [ExtensionNode.ProjectKey] = submitted };
            }
            else
            {
                request[member.Name] = submitted;
            }
            changed = true;
        }
        return changed;
    }

    /// <summary>A complete item that passes the filter and has a key no stored item has.</summary>
    private static JsonObject NewItem(
        ResourceShape shape,
        CollectionNode items,
        ScopeRule itemsRule,
        JsonObject stored
    )
    {
        HashSet<string> usedKinds = [];
        foreach (JsonObject item in (stored["items"] as JsonArray ?? []).Cast<JsonObject>())
        {
            if (item["kindDescriptor"]?.GetValue<string>() is { } kind)
            {
                usedKinds.Add(kind);
            }
        }

        string[] candidates =
            shape.Factors["itemFilter"] == "key-descriptor"
                ? [.. ShapeCatalog.VisibleCodes]
                : [.. ShapeCatalog.VisibleCodes, ShapeCatalog.HiddenCode];
        string kindCode = candidates.First(code =>
            !usedKinds.Contains(SchemaEmitter.DescriptorUri("KindDescriptor", code))
        );

        var full = new JsonObject();
        foreach (ShapeNode member in items.Members)
        {
            switch (member)
            {
                case ScalarNode:
                    full[member.Name] = ScalarValue(member.Name, "new");
                    break;
                case DescriptorNode descriptor:
                    full[member.Name] = SchemaEmitter.DescriptorUri(
                        descriptor.DescriptorResource,
                        member.Name == "kindDescriptor" ? kindCode : ShapeCatalog.VisibleCodes[1]
                    );
                    break;
                case ReferenceNode:
                    full[member.Name] = new JsonObject
                    {
                        [ReferenceNode.TargetIdentityName] = TargetCodes[^1],
                    };
                    break;
                case CollectionNode collection:
                    full[member.Name] = new JsonArray(
                        new JsonObject
                        {
                            [collection.KeyNames[0]] = $"{collection.KeyNames[0][0]}-NEW".ToUpperInvariant(),
                            [collection.Members[1].Name] = ScalarValue(collection.Members[1].Name, "new"),
                        }
                    );
                    break;
                case ExtensionNode extension:
                {
                    var child = new JsonObject();
                    foreach (ShapeNode extensionMember in extension.Members)
                    {
                        if (extensionMember is CollectionNode extensionCollection)
                        {
                            child[extensionMember.Name] = new JsonArray(
                                new JsonObject
                                {
                                    [extensionCollection.KeyNames[0]] = "E-NEW",
                                    [extensionCollection.Members[1].Name] = ScalarValue(
                                        extensionCollection.Members[1].Name,
                                        "new"
                                    ),
                                }
                            );
                        }
                        else
                        {
                            child[extensionMember.Name] = ScalarValue(extensionMember.Name, "new");
                        }
                    }
                    full["_ext"] = new JsonObject { [ExtensionNode.ProjectKey] = child };
                    break;
                }
            }
        }

        if (!Visibility.IsItemVisible(itemsRule, full))
        {
            throw new InvalidOperationException(
                $"Generated new item fails the filter for {shape.ResourceName}."
            );
        }
        return full;
    }

    // ---------------------------------------------------------------- expectations

    private static void ExpectScope(
        IReadOnlyList<ShapeNode> members,
        ScopeRule? rule,
        JsonObject? stored,
        JsonObject? request,
        IReadOnlyList<AddressStep> prefix,
        List<Expectation> expectations,
        bool isRoot = false
    )
    {
        if (isRoot)
        {
            ExpectLeaf(
                ResourceShape.MarkerName,
                [],
                rule,
                stored,
                request,
                prefix,
                expectations,
                origin: "marker"
            );
        }

        foreach (ShapeNode member in members)
        {
            switch (member)
            {
                case ScalarNode or DescriptorNode:
                    ExpectLeaf(member.Name, [], rule, stored, request, prefix, expectations);
                    break;
                case ReferenceNode:
                    ExpectLeaf(
                        member.Name,
                        [ReferenceNode.TargetIdentityName],
                        rule,
                        stored,
                        request,
                        prefix,
                        expectations
                    );
                    break;
                case ObjectNode objectNode:
                {
                    ScopeRule? childRule = rule is null ? null : Visibility.ChildRule(rule, member.Name);
                    ExpectScope(
                        objectNode.Members,
                        childRule,
                        stored?[member.Name] as JsonObject,
                        childRule is null ? null : request?[member.Name] as JsonObject,
                        [.. prefix, new AddressStep(member.Name)],
                        expectations
                    );
                    break;
                }
                case ExtensionNode extension:
                {
                    ScopeRule? childRule = rule is null ? null : Visibility.ChildRule(rule, member.Name);
                    ExpectScope(
                        extension.Members,
                        childRule,
                        stored?["_ext"]?[ExtensionNode.ProjectKey] as JsonObject,
                        childRule is null ? null : request?["_ext"]?[ExtensionNode.ProjectKey] as JsonObject,
                        [.. prefix, new AddressStep("_ext"), new AddressStep(ExtensionNode.ProjectKey)],
                        expectations
                    );
                    break;
                }
                case CollectionNode collection:
                    ExpectCollection(collection, rule, stored, request, prefix, expectations);
                    break;
            }
        }
    }

    private static void ExpectLeaf(
        string name,
        IReadOnlyList<string> valuePath,
        ScopeRule? rule,
        JsonObject? stored,
        JsonObject? request,
        IReadOnlyList<AddressStep> prefix,
        List<Expectation> expectations,
        string origin = "visible"
    )
    {
        IReadOnlyList<AddressStep> address =
        [
            .. prefix,
            new AddressStep(name),
            .. valuePath.Select(step => new AddressStep(step)),
        ];
        string? storedValue = Read(stored?[name], valuePath);

        if (rule is null || !Visibility.IsLeafVisible(rule, name))
        {
            expectations.Add(
                storedValue is null
                    ? new Expectation("absent", "hidden", address, null, Since: CorpusVersion.ExtendedChecks)
                    : new Expectation("value", "hidden", address, storedValue)
            );
            return;
        }

        string? requestValue = Read(request?[name], valuePath);
        if (requestValue is not null)
        {
            expectations.Add(new Expectation("value", origin, address, requestValue));
        }
        else if (storedValue is not null)
        {
            expectations.Add(new Expectation("absent", origin, address, null));
        }
    }

    private static void ExpectCollection(
        CollectionNode collection,
        ScopeRule? rule,
        JsonObject? stored,
        JsonObject? request,
        IReadOnlyList<AddressStep> prefix,
        List<Expectation> expectations
    )
    {
        ScopeRule? collectionRule = rule is null ? null : Visibility.ChildRule(rule, collection.Name);
        List<JsonObject> storedItems = [.. (stored?[collection.Name] as JsonArray ?? []).Cast<JsonObject>()];
        List<JsonObject> requestItems = collectionRule is null
            ? []
            : [.. (request?[collection.Name] as JsonArray ?? []).Cast<JsonObject>()];
        HashSet<JsonObject> matchedRequestItems = [];
        int hiddenCount = 0;

        foreach (JsonObject storedItem in storedItems)
        {
            IReadOnlyDictionary<string, string> key = KeyOf(collection, storedItem);
            IReadOnlyList<AddressStep> itemAddress = [.. prefix, new AddressStep(collection.Name, key)];

            if (collectionRule is null || !Visibility.IsItemVisible(collectionRule, storedItem))
            {
                hiddenCount++;
                expectations.Add(new Expectation("present", "hidden", itemAddress, null));
                ExpectScope(collection.Members, null, storedItem, null, itemAddress, expectations);
                continue;
            }

            JsonObject? requestItem = requestItems.FirstOrDefault(candidate =>
                SameKey(KeyOf(collection, candidate), key)
            );
            if (requestItem is null)
            {
                // Deleting an omitted visible item deletes everything under it, hidden data included.
                expectations.Add(new Expectation("absent", "visible", itemAddress, null));
                continue;
            }

            matchedRequestItems.Add(requestItem);
            expectations.Add(
                new Expectation("present", "visible", itemAddress, null, Since: CorpusVersion.ExtendedChecks)
            );
            ExpectScope(
                collection.Members,
                collectionRule,
                storedItem,
                requestItem,
                itemAddress,
                expectations
            );
        }

        // Every stored hidden key must match exactly once. The count also rules out new
        // hidden keys, including rows added to a previously empty collection.
        if (collectionRule is null || collectionRule.Filter is not null)
        {
            expectations.Add(
                new Expectation(
                    "hidden-count",
                    "hidden",
                    [.. prefix, new AddressStep(collection.Name)],
                    hiddenCount.ToString(CultureInfo.InvariantCulture),
                    collectionRule?.Filter,
                    CorpusVersion.ExtendedChecks
                )
            );
        }

        foreach (JsonObject requestItem in requestItems.Where(item => !matchedRequestItems.Contains(item)))
        {
            IReadOnlyList<AddressStep> itemAddress =
            [
                .. prefix,
                new AddressStep(collection.Name, KeyOf(collection, requestItem)),
            ];
            expectations.Add(new Expectation("present", "visible", itemAddress, null));
            ExpectScope(collection.Members, collectionRule, null, requestItem, itemAddress, expectations);
        }
    }

    public static IReadOnlyDictionary<string, string> KeyOf(CollectionNode collection, JsonObject item)
    {
        var key = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (string keyName in collection.KeyNames)
        {
            bool isReference = collection.Members.Single(member => member.Name == keyName) is ReferenceNode;
            string path = isReference ? $"{keyName}.{ReferenceNode.TargetIdentityName}" : keyName;
            key[path] = Read(item[keyName], isReference ? [ReferenceNode.TargetIdentityName] : [])
                ?? throw new InvalidOperationException(
                    $"Item lacks key member '{keyName}': {item.ToJsonString()}"
                );
        }
        return key;
    }

    private static bool SameKey(
        IReadOnlyDictionary<string, string> left,
        IReadOnlyDictionary<string, string> right
    ) =>
        left.Count == right.Count
        && left.All(pair =>
            right.TryGetValue(pair.Key, out string? value)
            && string.Equals(value, pair.Value, StringComparison.OrdinalIgnoreCase)
        );

    private static string? Read(JsonNode? node, IReadOnlyList<string> path)
    {
        foreach (string step in path)
        {
            node = node?[step];
        }
        return node?.GetValue<string>();
    }
}
