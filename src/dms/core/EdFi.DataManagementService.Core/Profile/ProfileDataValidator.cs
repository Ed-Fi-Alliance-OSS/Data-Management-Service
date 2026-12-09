// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Utilities;
using Microsoft.Extensions.Logging;
using static EdFi.DataManagementService.Core.Profile.ProfileExtensionSchemaResolver;

namespace EdFi.DataManagementService.Core.Profile;

/// <summary>
/// Validates profile definitions against the API schema to ensure they reference valid resources and members.
/// Provides detailed validation with error and warning severity levels.
/// Errors prevent profile loading, while warnings allow loading but are logged.
/// </summary>
internal class ProfileDataValidator(ILogger<ProfileDataValidator> logger) : IProfileDataValidator
{
    /// <summary>The structural member that holds a resource's extension namespaces.</summary>
    private const string ExtensionWrapperName = "_ext";

    /// <summary>The members that form a descriptor's identity.</summary>
    private static readonly string[] DescriptorIdentityPaths = ["$.namespace", "$.codeValue"];

    /// <summary>
    /// Encapsulates common validation parameters to reduce method parameter counts and improve maintainability.
    /// </summary>
    private sealed record ValidationContext(
        string ProfileName,
        string ResourceName,
        string ContentTypeName,
        string PathPrefix,
        HashSet<string>? IdentityPaths,
        ResourceKeys? Keys,
        IReadOnlyList<CollectionItemKeyPath>? ItemKeyPaths = null,
        MemberSelection Selection = MemberSelection.IncludeAll,
        bool InsideExcludedMember = false,
        bool InsideDisplacedRule = false
    )
    {
        public ValidationContext WithPathPrefix(string newPrefix) => this with { PathPrefix = newPrefix };

        /// <summary>
        /// Moves inside a rule that an earlier rule for the same member displaces, when
        /// <paramref name="displaced"/> is true. The ODS/API applies only the first element that
        /// names a member, so neither it nor DMS reads the rules at that level or under it.
        /// </summary>
        public ValidationContext ForDisplacedRule(bool displaced) =>
            displaced ? this with { InsideDisplacedRule = true } : this;

        /// <summary>
        /// Moves to the rule for a member that the rule at this level lists: sets that rule's
        /// member selection, and the identity paths an ExcludeOnly rule there must not exclude:
        /// those of the resource and those of each collection item. Collection segments are
        /// written <c>[]</c>, the form <see cref="PathPrefix"/> uses. A member that an ExcludeOnly
        /// rule lists is excluded whole, so the new level and every level under it are inside an
        /// excluded member. The root context's own selection is IncludeAll, so the content type's
        /// rule is not.
        /// </summary>
        public ValidationContext ForMemberSelection(MemberSelection memberSelection)
        {
            bool insideExcludedMember = InsideExcludedMember || Selection == MemberSelection.ExcludeOnly;

            if (memberSelection != MemberSelection.ExcludeOnly || Keys is null)
            {
                return this with
                {
                    Selection = memberSelection,
                    IdentityPaths = null,
                    ItemKeyPaths = null,
                    InsideExcludedMember = insideExcludedMember,
                };
            }

            return this with
            {
                Selection = memberSelection,
                IdentityPaths = Keys.IdentityPaths,
                ItemKeyPaths = Keys.ItemKeyPaths,
                InsideExcludedMember = insideExcludedMember,
            };
        }

        /// <summary>
        /// The kind of structure a Property rule that lists <paramref name="memberName"/> would
        /// include under an IncludeOnly rule at this level: a collection, or an object that is not a
        /// reference object. As in the ODS/API, a Property rule cannot include either, so the
        /// profile is invalid. <see cref="ProfileStructuralKind.None"/> under any other member
        /// selection, for a scalar, a descriptor or a reference object, inside a member an
        /// ExcludeOnly rule lists, and inside a rule an earlier rule for the same member displaces:
        /// the ODS/API reads the rules in neither place, because it excludes the member before it
        /// reads them, or applies only the first rule for the member.
        /// </summary>
        public ProfileStructuralKind StructureIncludedByProperty(
            JsonObject schemaProperties,
            string memberName
        ) =>
            Selection == MemberSelection.IncludeOnly
            && Keys is not null
            && !InsideExcludedMember
            && !InsideDisplacedRule
                ? ProfileStructuralMembers.KindOf(
                    schemaProperties,
                    memberName,
                    $"$.{PathPrefix}{memberName}",
                    Keys.ReferenceObjectPaths
                )
                : ProfileStructuralKind.None;

        /// <summary>
        /// Whether an ExcludeOnly rule at this level that lists <paramref name="memberName"/>
        /// excludes an identity member. A listed property, object or collection is excluded in
        /// full, so any identity path at or under it counts. As in the ODS/API, a collection item's
        /// key members are identity members of the item: a rule inside the item cannot exclude
        /// them, while a rule that lists the whole collection can.
        /// </summary>
        public bool ExcludesIdentity(string memberName)
        {
            string memberPath = $"$.{PathPrefix}{memberName}";

            return (IdentityPaths?.Any(identityPath => Covers(memberPath, identityPath)) ?? false)
                || (
                    ItemKeyPaths?.Any(key =>
                        memberPath.StartsWith(key.ItemPrefix, StringComparison.Ordinal)
                        && Covers(memberPath, key.KeyPath)
                    )
                    ?? false
                );
        }

        private static bool Covers(string memberPath, string identityPath) =>
            identityPath == memberPath
            || identityPath.StartsWith($"{memberPath}.", StringComparison.Ordinal)
            || identityPath.StartsWith($"{memberPath}[", StringComparison.Ordinal);
    }

    /// <summary>
    /// The identity members of one resource, resolved once for all of its content types: the
    /// resource's identity paths from the API schema, and the key members of its collection items
    /// from the compiled relational model (see <see cref="ProfileCollectionItemKeys"/>). Also the
    /// paths of the resource's reference objects (see
    /// <see cref="ProfileStructuralMembers.ReferenceObjectPaths"/>), with collection segments
    /// written <c>[]</c>.
    /// </summary>
    private sealed record ResourceKeys(
        HashSet<string> IdentityPaths,
        IReadOnlyList<CollectionItemKeyPath> ItemKeyPaths,
        IReadOnlySet<string> ReferenceObjectPaths
    );

    /// <summary>
    /// Validates a profile definition against the effective API schema.
    /// Performs comprehensive validation of all resources, properties, and extensions
    /// according to IncludeOnly and ExcludeOnly rules.
    /// </summary>
    /// <param name="profileDefinition">The parsed profile definition to validate.</param>
    /// <param name="effectiveApiSchemaProvider">Provider for accessing the effective API schema documents.</param>
    /// <param name="collectionItemKeys">
    /// The key members of each resource's collection items, from the compiled relational model.
    /// </param>
    /// <returns>A validation result containing any errors or warnings found.</returns>
    /// <remarks>
    /// Validation Rules:
    /// - IncludeOnly mode: All references must exist (errors if not)
    /// - ExcludeOnly mode: All references must exist and none may be or contain an identity
    ///   member (errors if not): a resource identity member, or a key member of a collection
    ///   item from <paramref name="collectionItemKeys"/>
    /// - IncludeOnly mode, at any level: a Property rule must not name a collection or an object
    ///   that is not a reference object (errors if it does), as in the ODS/API. A rule inside a
    ///   member that an ExcludeOnly rule lists is exempt, because that member is excluded whole,
    ///   as is a rule inside a rule that an earlier rule for the same member displaces, because
    ///   only the first rule for a member applies. Other checks still cover both.
    /// - A Collection or Object rule must name a member of that kind (errors if not). Profiles are
    ///   loaded through <see cref="ProfileMemberKindCanonicalizer" /> first, which moves each such
    ///   rule to the kind of the member it names, so this guards only definitions not canonicalized.
    ///   The catalog validates the form that keeps a displaced rule after the rule that wins,
    ///   and checks invalid rule names (server-generated names and <c>_ext</c> wrapper selectors)
    ///   on the parsed profile with
    ///   <see cref="CollectInvalidRuleNameFailures(ProfileDefinition)" />
    /// - Empty profiles are valid
    /// - Multiple resources are validated independently
    /// - Both ReadContentType and WriteContentType are validated
    ///
    /// This method intentionally continues to return
    /// <see cref="ProfileValidationResult" /> until category-1
    /// <see cref="ProfileFailure" /> wiring lands. Keep any future adaptation at
    /// this validator boundary or its immediate caller rather than in
    /// middleware/API mapping.
    /// </remarks>
    public ProfileValidationResult Validate(
        ProfileDefinition profileDefinition,
        IEffectiveApiSchemaProvider effectiveApiSchemaProvider,
        ProfileCollectionItemKeys collectionItemKeys
    )
    {
        string sanitizedProfileName = LoggingSanitizer.SanitizeInternalValueForLogging(
            profileDefinition.ProfileName
        );

        using var scope = logger.BeginScope("Profile validation for '{ProfileName}'", sanitizedProfileName);

        logger.LogDebug("Starting validation of profile '{ProfileName}'", sanitizedProfileName);

        var failures = ValidateResources(profileDefinition, effectiveApiSchemaProvider, collectionItemKeys);

        if (failures.Count == 0)
        {
            logger.LogDebug(
                "Profile '{ProfileName}' validation successful - no errors or warnings",
                sanitizedProfileName
            );
            return ProfileValidationResult.Success;
        }

        var errorCount = failures.Count(f => f.Severity == ValidationSeverity.Error);
        var warningCount = failures.Count(f => f.Severity == ValidationSeverity.Warning);

        logger.LogInformation(
            "Profile '{ProfileName}' validation completed with {ErrorCount} errors and {WarningCount} warnings",
            sanitizedProfileName,
            errorCount,
            warningCount
        );

        // Log individual failures
        foreach (var failure in failures)
        {
            var logLevel = failure.Severity == ValidationSeverity.Error ? LogLevel.Error : LogLevel.Warning;
            string sanitizedMessage = LoggingSanitizer.SanitizeInternalValueForLogging(failure.Message);
            string sanitizedFailureProfile = LoggingSanitizer.SanitizeInternalValueForLogging(
                failure.ProfileName
            );
            string sanitizedResource = LoggingSanitizer.SanitizeInternalValueForLogging(
                failure.ResourceName ?? "N/A"
            );
            string sanitizedMember = LoggingSanitizer.SanitizeInternalValueForLogging(
                failure.MemberName ?? "N/A"
            );
            logger.Log(
                logLevel,
                "Profile validation {Severity}: {Message} (Profile: {ProfileName}, Resource: {ResourceName}, Member: {MemberName})",
                failure.Severity switch
                {
                    ValidationSeverity.Error => "error",
                    ValidationSeverity.Warning => "warning",
                    _ => "unknown",
                },
                sanitizedMessage,
                sanitizedFailureProfile,
                sanitizedResource,
                sanitizedMember
            );
        }

        return ProfileValidationResult.Failure(failures);
    }

    /// <summary>
    /// Validates all resources in the profile definition in a single pass.
    /// Checks both resource existence and member selection validation.
    /// </summary>
    private static List<ValidationFailure> ValidateResources(
        ProfileDefinition profileDefinition,
        IEffectiveApiSchemaProvider effectiveApiSchemaProvider,
        ProfileCollectionItemKeys collectionItemKeys
    )
    {
        var failures = new List<ValidationFailure>();
        var apiSchemaDocuments = effectiveApiSchemaProvider.Documents;

        foreach (var resourceProfile in profileDefinition.Resources)
        {
            // The resource the element names: by its logicalSchema, or else the core resource or the
            // one extension resource of its name.
            ProfileResourceBinding? binding = ProfileResourceBinder.Bind(
                resourceProfile,
                apiSchemaDocuments,
                out string bindingFailure
            );

            // Resource doesn't exist - add error and skip member validation
            if (binding is null)
            {
                failures.Add(
                    new ValidationFailure(
                        ValidationSeverity.Error,
                        profileDefinition.ProfileName,
                        resourceProfile.ResourceName,
                        null,
                        bindingFailure
                    )
                );
                continue;
            }

            // Resource exists - validate member selection
            failures.AddRange(
                ValidateResourceMemberSelection(
                    resourceProfile,
                    binding.ResourceSchemaNode,
                    binding.ProjectSchema.ProjectName,
                    profileDefinition.ProfileName,
                    collectionItemKeys
                )
            );
        }

        return failures;
    }

    /// <summary>
    /// Validates member selection for a single resource profile.
    /// </summary>
    private static List<ValidationFailure> ValidateResourceMemberSelection(
        ResourceProfile resourceProfile,
        JsonNode resourceSchemaNode,
        ProjectName projectName,
        string profileName,
        ProfileCollectionItemKeys collectionItemKeys
    )
    {
        var failures = new List<ValidationFailure>();

        // The resource's identity paths come from the API schema; its collection items' keys come
        // from the compiled relational model, which every resource in the API schema is part of.
        var resourceSchema = new ResourceSchema(resourceSchemaNode);
        if (
            !collectionItemKeys.TryGetKeyPaths(
                new QualifiedResourceName(projectName.Value, resourceSchema.ResourceName.Value),
                out IReadOnlyList<CollectionItemKeyPath> itemKeyPaths
            )
        )
        {
            failures.Add(
                new ValidationFailure(
                    ValidationSeverity.Error,
                    profileName,
                    resourceProfile.ResourceName,
                    null,
                    $"Resource '{resourceProfile.ResourceName}' does not exist in the compiled relational model."
                )
            );
            return failures;
        }

        // Get the JSON schema properties
        var jsonSchema = resourceSchemaNode["jsonSchemaForInsert"] as JsonObject;
        var propertiesNode = jsonSchema?["properties"] as JsonObject;

        if (propertiesNode is null)
        {
            return failures;
        }

        HashSet<string> identityPaths = resourceSchema
            .IdentityJsonPaths.Select(jp => jp.Value.Replace("[*]", "[]"))
            .ToHashSet();

        // A descriptor's identity is its namespace and codeValue (see DescriptorDocument), which
        // its API schema does not list in identityJsonPaths.
        if (resourceSchema.IsDescriptor)
        {
            identityPaths.UnionWith(DescriptorIdentityPaths);
        }

        var resourceKeys = new ResourceKeys(
            identityPaths,
            itemKeyPaths,
            ProfileStructuralMembers
                .ReferenceObjectPaths(resourceSchemaNode)
                .Select(path => path.Replace("[*]", "[]"))
                .ToHashSet(StringComparer.Ordinal)
        );

        // Validate ReadContentType members
        if (resourceProfile.ReadContentType is not null)
        {
            failures.AddRange(
                ValidateContentTypeMembers(
                    resourceProfile.ReadContentType,
                    propertiesNode,
                    profileName,
                    resourceProfile.ResourceName,
                    "read",
                    resourceKeys
                )
            );
        }

        // Validate WriteContentType members
        if (resourceProfile.WriteContentType is not null)
        {
            failures.AddRange(
                ValidateContentTypeMembers(
                    resourceProfile.WriteContentType,
                    propertiesNode,
                    profileName,
                    resourceProfile.ResourceName,
                    "write",
                    resourceKeys
                )
            );
        }

        return failures;
    }

    /// <summary>
    /// Server-generated field names are outside the profile DSL namespace and cannot
    /// be referenced by any MemberSelection mode. Returns a <see cref="ValidationFailure"/>
    /// with <see cref="ValidationSeverity.Error"/> if the member name is server-generated,
    /// otherwise null. Severity is always Error, independent of <paramref name="context"/>.
    /// </summary>
    private static ValidationFailure? CheckServerGeneratedField(
        string memberName,
        string memberKindLabel,
        ValidationContext context
    )
    {
        if (!ServerGeneratedFieldNames.Contains(memberName))
        {
            return null;
        }

        return new ValidationFailure(
            ValidationSeverity.Error,
            context.ProfileName,
            context.ResourceName,
            $"{context.PathPrefix}{memberName}",
            $"{memberKindLabel} '{memberName}' in {context.ContentTypeName} content type "
                + "is a server-generated field and is not profile-addressable."
        );
    }

    /// <summary>
    /// The <c>_ext</c> member is the structural wrapper of a resource's extensions, not a member a
    /// Property, Object or Collection rule can select: reads project it through Extension rules,
    /// while writes would treat a rule naming it as an ordinary member, so the two would disagree.
    /// Returns an Error for such a rule, otherwise null. The message does not name the rule's kind,
    /// so the rule as parsed and as moved to the member's kind by
    /// <see cref="ProfileMemberKindCanonicalizer"/> report the same failure.
    /// </summary>
    private static ValidationFailure? CheckExtensionWrapperSelector(
        string memberName,
        ValidationContext context
    )
    {
        if (memberName != ExtensionWrapperName)
        {
            return null;
        }

        return new ValidationFailure(
            ValidationSeverity.Error,
            context.ProfileName,
            context.ResourceName,
            $"{context.PathPrefix}{memberName}",
            $"Member '{memberName}' in {context.ContentTypeName} content type is the extension wrapper "
                + "and is not profile-addressable. Select an extension namespace with an Extension element instead."
        );
    }

    /// <summary>
    /// Returns a failure for every explicit rule name in <paramref name="profileDefinition"/> that
    /// is not profile-addressable, without consulting the schema: a server-generated name, or a
    /// Property, Object or Collection rule naming the <c>_ext</c> wrapper. Run it on the profile as
    /// parsed: <see cref="ProfileMemberKindCanonicalizer"/> drops the child rules of a rule that
    /// names a scalar, so <see cref="Validate"/> does not see their names.
    /// </summary>
    internal static IReadOnlyList<ValidationFailure> CollectInvalidRuleNameFailures(
        ProfileDefinition profileDefinition
    )
    {
        List<ValidationFailure> failures = [];

        foreach (ResourceProfile resourceProfile in profileDefinition.Resources)
        {
            foreach (
                (ContentTypeDefinition? contentType, string contentTypeName) in new[]
                {
                    (resourceProfile.ReadContentType, "read"),
                    (resourceProfile.WriteContentType, "write"),
                }
            )
            {
                if (contentType is null)
                {
                    continue;
                }

                failures.AddRange(
                    CollectInvalidRuleNameFailures(
                        contentType,
                        new ValidationContext(
                            profileDefinition.ProfileName,
                            resourceProfile.ResourceName,
                            contentTypeName,
                            string.Empty,
                            null,
                            null
                        )
                    )
                );
            }
        }

        return failures;
    }

    /// <summary>
    /// Recursive walk over every explicit rule name in a content type, emitting a
    /// server-generated-field failure for any rule whose name is server-generated, and an
    /// extension-wrapper failure for any Property, Object or Collection rule naming <c>_ext</c>.
    /// Runs ahead of schema/member-selection validation so the rejection contract
    /// applies regardless of <see cref="MemberSelection"/>, and so siblings deeper
    /// in the tree are not silently skipped by an IncludeAll ancestor. When a rule
    /// name is invalid the walk does not descend into its children: the outer name
    /// is already invalid, so reporting failures from its bogus subtree would be
    /// noise. Only invalid-name failures are produced here — schema existence and
    /// identity-path checks remain on their original code paths.
    /// </summary>
    private static List<ValidationFailure> CollectInvalidRuleNameFailures(
        ContentTypeDefinition contentType,
        ValidationContext context
    )
    {
        var failures = new List<ValidationFailure>();

        foreach (var property in contentType.Properties)
        {
            AddIfInvalidRuleName(property.Name, "Property", isMemberRule: true, context, failures);
        }
        foreach (var obj in contentType.Objects)
        {
            WalkObjectRuleNames(obj, context, failures);
        }
        foreach (var collection in contentType.Collections)
        {
            WalkCollectionRuleNames(collection, context, failures);
        }
        foreach (var extension in contentType.Extensions)
        {
            WalkExtensionRuleNames(extension, context, failures);
        }

        return failures;
    }

    private static void WalkObjectRuleNames(
        ObjectRule objectRule,
        ValidationContext context,
        List<ValidationFailure> failures
    )
    {
        if (AddIfInvalidRuleName(objectRule.Name, "Object", isMemberRule: true, context, failures))
        {
            return;
        }

        var childContext = context.WithPathPrefix($"{context.PathPrefix}{objectRule.Name}.");
        foreach (var property in objectRule.Properties ?? [])
        {
            AddIfInvalidRuleName(property.Name, "Property", isMemberRule: true, childContext, failures);
        }
        foreach (var nested in objectRule.NestedObjects ?? [])
        {
            WalkObjectRuleNames(nested, childContext, failures);
        }
        foreach (var nestedCollection in objectRule.Collections ?? [])
        {
            WalkCollectionRuleNames(nestedCollection, childContext, failures);
        }
        foreach (var nestedExtension in objectRule.Extensions ?? [])
        {
            WalkExtensionRuleNames(nestedExtension, childContext, failures);
        }
    }

    private static void WalkCollectionRuleNames(
        CollectionRule collectionRule,
        ValidationContext context,
        List<ValidationFailure> failures
    )
    {
        if (AddIfInvalidRuleName(collectionRule.Name, "Collection", isMemberRule: true, context, failures))
        {
            return;
        }

        var childContext = context.WithPathPrefix($"{context.PathPrefix}{collectionRule.Name}[].");
        if (collectionRule.ItemFilter is not null)
        {
            AddIfInvalidRuleName(
                collectionRule.ItemFilter.PropertyName,
                "Collection item filter property",
                isMemberRule: false,
                childContext,
                failures
            );
        }
        foreach (var property in collectionRule.Properties ?? [])
        {
            AddIfInvalidRuleName(property.Name, "Property", isMemberRule: true, childContext, failures);
        }
        foreach (var nested in collectionRule.NestedObjects ?? [])
        {
            WalkObjectRuleNames(nested, childContext, failures);
        }
        foreach (var nestedCollection in collectionRule.NestedCollections ?? [])
        {
            WalkCollectionRuleNames(nestedCollection, childContext, failures);
        }
        foreach (var nestedExtension in collectionRule.Extensions ?? [])
        {
            WalkExtensionRuleNames(nestedExtension, childContext, failures);
        }
    }

    private static void WalkExtensionRuleNames(
        ExtensionRule extensionRule,
        ValidationContext context,
        List<ValidationFailure> failures
    )
    {
        if (AddIfInvalidRuleName(extensionRule.Name, "Extension", isMemberRule: false, context, failures))
        {
            return;
        }

        var childContext = context.WithPathPrefix($"{context.PathPrefix}_ext.{extensionRule.Name}.");
        foreach (var property in extensionRule.Properties ?? [])
        {
            AddIfInvalidRuleName(property.Name, "Property", isMemberRule: true, childContext, failures);
        }
        foreach (var nested in extensionRule.Objects ?? [])
        {
            WalkObjectRuleNames(nested, childContext, failures);
        }
        foreach (var nestedCollection in extensionRule.Collections ?? [])
        {
            WalkCollectionRuleNames(nestedCollection, childContext, failures);
        }
    }

    /// <summary>
    /// Adds the failure for a rule name that is not profile-addressable: any server-generated name,
    /// and, for a Property, Object or Collection rule (<paramref name="isMemberRule"/>), the
    /// <c>_ext</c> wrapper. Extension rules name a namespace inside the wrapper, and item filters
    /// name a value, so neither is a wrapper selector.
    /// </summary>
    private static bool AddIfInvalidRuleName(
        string memberName,
        string memberKindLabel,
        bool isMemberRule,
        ValidationContext context,
        List<ValidationFailure> failures
    )
    {
        ValidationFailure? failure = CheckServerGeneratedField(memberName, memberKindLabel, context);
        if (failure is null && isMemberRule)
        {
            failure = CheckExtensionWrapperSelector(memberName, context);
        }
        if (failure is null)
        {
            return false;
        }
        failures.Add(failure);
        return true;
    }

    /// <summary>
    /// Returns an error when an IncludeOnly rule at <paramref name="context"/>'s level lists
    /// <paramref name="memberName"/> in a Property rule and the member is a collection or an object
    /// that is not a reference object, otherwise null. As in the ODS/API, such a profile is invalid:
    /// a Collection or Object rule includes the member. Null inside a member an ExcludeOnly rule
    /// lists, which the ODS/API excludes without reading the rules under it, and inside a rule an
    /// earlier rule for the same member displaces, which the ODS/API never applies.
    /// </summary>
    private static ValidationFailure? CheckStructureIncludedByProperty(
        string memberName,
        JsonObject schemaProperties,
        string location,
        ValidationContext context
    )
    {
        string? description = context.StructureIncludedByProperty(schemaProperties, memberName) switch
        {
            ProfileStructuralKind.Collection =>
                "a collection, which a Property rule cannot include. Use a Collection rule",
            ProfileStructuralKind.Object =>
                "an object that is not a reference, which a Property rule cannot include. Use an Object rule",
            _ => null,
        };

        return description is null
            ? null
            : new ValidationFailure(
                ValidationSeverity.Error,
                context.ProfileName,
                context.ResourceName,
                $"{context.PathPrefix}{memberName}",
                $"Property '{memberName}' in {location} IncludeOnly names {description}."
            );
    }

    /// <summary>
    /// Pairs each of <paramref name="rules"/> with whether an earlier one names the same member. As
    /// in the ODS/API, only the first rule for a member applies, and the validated profile keeps
    /// each rule that <see cref="ProfileMemberKindCanonicalizer"/> displaces after the rule that
    /// wins. Several rules of one kind that the canonicalizer leaves for a member are marked after
    /// the first as well, although the profile runtime keys rules by name and fails a request that
    /// reaches them.
    /// </summary>
    private static IEnumerable<(T Rule, bool Displaced)> WithDisplacement<T>(
        IEnumerable<T> rules,
        Func<T, string> nameOf
    )
    {
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (T rule in rules)
        {
            yield return (rule, !names.Add(nameOf(rule)));
        }
    }

    /// <summary>
    /// Adds an error when an ExcludeOnly rule lists an object or collection that holds a resource
    /// identity member. The rule excludes the listed member in full, identity included.
    /// </summary>
    private static void AddIfExcludesIdentity(
        string memberName,
        string memberKindLabel,
        string location,
        ValidationContext context,
        List<ValidationFailure> failures
    )
    {
        if (!context.ExcludesIdentity(memberName))
        {
            return;
        }

        failures.Add(
            new ValidationFailure(
                ValidationSeverity.Error,
                context.ProfileName,
                context.ResourceName,
                $"{context.PathPrefix}{memberName}",
                $"{memberKindLabel} '{memberName}' in {location} ExcludeOnly contains an identity member and cannot be excluded."
            )
        );
    }

    private static List<ValidationFailure> ValidateContentTypeMembers(
        ContentTypeDefinition contentType,
        JsonObject schemaProperties,
        string profileName,
        string resourceName,
        string contentTypeName,
        ResourceKeys resourceKeys
    )
    {
        var baseContext = new ValidationContext(
            profileName,
            resourceName,
            contentTypeName,
            string.Empty,
            null,
            resourceKeys
        );

        // Reject invalid rule names (server-generated names and _ext wrapper
        // selectors) everywhere before any schema or member-selection pruning. Schema validation below skips server-gen
        // names so the pre-pass is the single source of those failures.
        var failures = CollectInvalidRuleNameFailures(contentType, baseContext);

        // Resolve every extension rule against the schema at its own location, regardless
        // of member selection (canonicalization walks the whole tree and drops unmatched
        // rules, so this is the single source of extension feedback). An unknown extension
        // is an error when the rule is non-IncludeAll (it explicitly selects/deselects
        // members) or when it sits under an IncludeOnly parent; an IncludeAll rule under a
        // tolerant parent is a warning. Two rules that resolve to the same schema key would
        // throw when ExtensionRulesByName is built, so that collision is always an error.
        failures.AddRange(CollectExtensionResolutionFailures(contentType, schemaProperties, baseContext));

        failures.AddRange(
            ValidateMembers(
                contentType,
                schemaProperties,
                baseContext.ForMemberSelection(contentType.MemberSelection)
            )
        );

        return failures;
    }

    /// <summary>
    /// Validates the root rules of a content type. Property rules are checked under IncludeOnly
    /// and ExcludeOnly; IncludeAll ignores its explicit Property rules, as the projector does.
    /// Object and Collection rules are checked in every mode, because scope discovery compiles
    /// a scope for each one whatever its member selection.
    /// </summary>
    private static List<ValidationFailure> ValidateMembers(
        ContentTypeDefinition contentType,
        JsonObject schemaProperties,
        ValidationContext context
    )
    {
        var failures = new List<ValidationFailure>();

        // Validate properties. Server-generated names are emitted by the
        // pre-pass; skip them here so they do not double-fail or surface a
        // misleading "does not exist" message.
        IEnumerable<PropertyRule> propertyRules =
            contentType.MemberSelection == MemberSelection.IncludeAll ? [] : contentType.Properties;
        failures.AddRange(
            propertyRules.SelectMany(property =>
            {
                if (ServerGeneratedFieldNames.Contains(property.Name))
                {
                    return Enumerable.Empty<ValidationFailure>();
                }

                var propertyFailures = new List<ValidationFailure>();

                if (!schemaProperties.ContainsKey(property.Name))
                {
                    propertyFailures.Add(
                        new ValidationFailure(
                            ValidationSeverity.Error,
                            context.ProfileName,
                            context.ResourceName,
                            $"{context.PathPrefix}{property.Name}",
                            $"Property '{property.Name}' in {context.ContentTypeName} content type does not exist in resource '{context.ResourceName}'."
                        )
                    );
                }
                else if (context.ExcludesIdentity(property.Name))
                {
                    propertyFailures.Add(
                        new ValidationFailure(
                            ValidationSeverity.Error,
                            context.ProfileName,
                            context.ResourceName,
                            $"{context.PathPrefix}{property.Name}",
                            $"Property '{property.Name}' in {context.ContentTypeName} content type ExcludeOnly is an identity member and cannot be excluded."
                        )
                    );
                }
                else if (
                    CheckStructureIncludedByProperty(
                        property.Name,
                        schemaProperties,
                        $"{context.ContentTypeName} content type",
                        context
                    )
                    is ValidationFailure structureFailure
                )
                {
                    propertyFailures.Add(structureFailure);
                }

                return propertyFailures;
            })
        );

        // Validate objects
        foreach (var (obj, displaced) in WithDisplacement(contentType.Objects, rule => rule.Name))
        {
            if (ServerGeneratedFieldNames.Contains(obj.Name))
            {
                continue;
            }

            JsonObject? nestedProperties = MemberProperties(schemaProperties, obj.Name);
            if (nestedProperties is null)
            {
                failures.Add(
                    new ValidationFailure(
                        ValidationSeverity.Error,
                        context.ProfileName,
                        context.ResourceName,
                        obj.Name,
                        schemaProperties.ContainsKey(obj.Name)
                            ? $"Object '{obj.Name}' in {context.ContentTypeName} content type is not an object in resource '{context.ResourceName}'."
                            : $"Object '{obj.Name}' in {context.ContentTypeName} content type does not exist in resource '{context.ResourceName}'."
                    )
                );
            }
            else
            {
                AddIfExcludesIdentity(
                    obj.Name,
                    "Object",
                    $"{context.ContentTypeName} content type",
                    context,
                    failures
                );
                failures.AddRange(
                    ValidateObjectRuleMembers(
                        obj,
                        nestedProperties,
                        context
                            .WithPathPrefix($"{obj.Name}.")
                            .ForMemberSelection(obj.MemberSelection)
                            .ForDisplacedRule(displaced)
                    )
                );
            }
        }

        // Validate collections
        foreach (var (collection, displaced) in WithDisplacement(contentType.Collections, rule => rule.Name))
        {
            if (ServerGeneratedFieldNames.Contains(collection.Name))
            {
                continue;
            }

            JsonObject? itemProperties = CollectionItemProperties(schemaProperties, collection.Name);
            if (itemProperties is null)
            {
                failures.Add(
                    new ValidationFailure(
                        ValidationSeverity.Error,
                        context.ProfileName,
                        context.ResourceName,
                        collection.Name,
                        schemaProperties.ContainsKey(collection.Name)
                            ? $"Collection '{collection.Name}' in {context.ContentTypeName} content type is not a collection in resource '{context.ResourceName}'."
                            : $"Collection '{collection.Name}' in {context.ContentTypeName} content type does not exist in resource '{context.ResourceName}'."
                    )
                );
            }
            else
            {
                AddIfExcludesIdentity(
                    collection.Name,
                    "Collection",
                    $"{context.ContentTypeName} content type",
                    context,
                    failures
                );
                failures.AddRange(
                    ValidateCollectionRuleMembers(
                        collection,
                        itemProperties,
                        context
                            .WithPathPrefix($"{collection.Name}[].")
                            .ForMemberSelection(collection.MemberSelection)
                            .ForDisplacedRule(displaced)
                    )
                );
            }
        }

        // Validate extensions
        foreach (var extension in contentType.Extensions)
        {
            failures.AddRange(ValidateExtensionRule(extension, schemaProperties, context));
        }

        return failures;
    }

    /// <summary>
    /// Resolves every extension rule against the schema's <c>_ext.properties</c> at that rule's
    /// own location — at the root and inside objects, collections, and extensions — regardless of
    /// member selection. Canonicalization walks the whole tree and drops any unmatched extension
    /// rule, so this is the single source of extension-namespace feedback and the traversal mirrors it. Two kinds
    /// of failure are produced:
    /// <list type="bullet">
    /// <item>An extension whose name does not resolve to a schema key: a non-IncludeAll rule
    /// (the author explicitly selected/deselected members of the extension), or any rule under an
    /// IncludeOnly parent, is an error; an IncludeAll rule under a tolerant parent is a warning,
    /// and canonicalization then drops the rule so the profile loads without an unresolved scope.</item>
    /// <item>Two sibling rules that resolve to the <em>same</em> schema key (e.g. "sample" and
    /// "Sample"): always an error, because both survive canonicalization and the cached
    /// ExtensionRulesByName dictionary would throw on the duplicate key.</item>
    /// </list>
    /// Unresolved names are never treated as duplicates: each is dropped, so case-variant unknown
    /// names keep the missing-reference severity rather than being rejected as a collision.
    /// </summary>
    private static List<ValidationFailure> CollectExtensionResolutionFailures(
        ContentTypeDefinition contentType,
        JsonObject schemaProperties,
        ValidationContext context
    )
    {
        var failures = new List<ValidationFailure>();

        CheckExtensions(
            contentType.Extensions,
            schemaProperties,
            context,
            contentType.MemberSelection,
            failures
        );
        foreach (var obj in contentType.Objects)
        {
            WalkObjectExtensions(obj, schemaProperties, context, failures);
        }
        foreach (var collection in contentType.Collections)
        {
            WalkCollectionExtensions(collection, schemaProperties, context, failures);
        }

        return failures;
    }

    /// <summary>
    /// Severity for an extension rule that names an extension absent from the schema. An explicit
    /// non-IncludeAll rule selects or deselects specific members, which only makes sense if the
    /// extension exists, so it is an error regardless of parent; a reference under an IncludeOnly
    /// parent must also exist (error). An IncludeAll rule under a tolerant (ExcludeOnly/IncludeAll)
    /// parent is a warning — it asserts nothing specific and canonicalization drops it safely.
    /// </summary>
    private static ValidationSeverity SeverityForMissingExtension(
        MemberSelection parentSelection,
        MemberSelection extensionSelection
    ) =>
        parentSelection != MemberSelection.IncludeOnly && extensionSelection == MemberSelection.IncludeAll
            ? ValidationSeverity.Warning
            : ValidationSeverity.Error;

    private static void CheckExtensions(
        IReadOnlyList<ExtensionRule> extensions,
        JsonObject? schemaProperties,
        ValidationContext context,
        MemberSelection parentSelection,
        List<ValidationFailure> failures
    )
    {
        JsonObject? extProperties = ExtensionPropertiesAt(schemaProperties);
        HashSet<string>? resolvedKeys = null;

        foreach (var extension in extensions)
        {
            // Server-generated extension names are rejected by the dedicated pre-pass.
            if (ServerGeneratedFieldNames.Contains(extension.Name))
            {
                continue;
            }

            if (!TryResolveExtensionKey(extProperties, extension.Name, out string canonicalKey))
            {
                // Unknown name: severity per the missing-reference contract. Not a duplicate — an
                // unmatched rule is dropped by canonicalization, so case-variant unknown names
                // cannot collide.
                failures.Add(
                    new ValidationFailure(
                        SeverityForMissingExtension(parentSelection, extension.MemberSelection),
                        context.ProfileName,
                        context.ResourceName,
                        $"{context.PathPrefix}_ext.{extension.Name}",
                        $"Extension '{extension.Name}' in {context.ContentTypeName} content type does not exist in resource '{context.ResourceName}'."
                    )
                );
                continue;
            }

            resolvedKeys ??= new HashSet<string>(StringComparer.Ordinal);
            if (!resolvedKeys.Add(canonicalKey))
            {
                // Two sibling rules resolve to the same schema key: both survive canonicalization
                // and ExtensionRulesByName would throw on the duplicate key, so this is an error.
                failures.Add(
                    new ValidationFailure(
                        ValidationSeverity.Error,
                        context.ProfileName,
                        context.ResourceName,
                        $"{context.PathPrefix}_ext.{extension.Name}",
                        $"Extension '{extension.Name}' in {context.ContentTypeName} content type resolves to schema extension key "
                            + $"'{canonicalKey}', which is already used by another extension rule at the same level; extension names are "
                            + "matched to the schema key case-insensitively, so these collapse to the same key."
                    )
                );
                continue;
            }

            // Resolved and unique: recurse into the extension's own objects/collections at the
            // extension's child schema location.
            JsonObject? extensionProperties =
                (extProperties?[canonicalKey] as JsonObject)?["properties"] as JsonObject;
            ValidationContext childContext = context.WithPathPrefix(
                $"{context.PathPrefix}_ext.{extension.Name}."
            );
            foreach (var nestedObject in extension.Objects ?? [])
            {
                WalkObjectExtensions(nestedObject, extensionProperties, childContext, failures);
            }
            foreach (var nestedCollection in extension.Collections ?? [])
            {
                WalkCollectionExtensions(nestedCollection, extensionProperties, childContext, failures);
            }
        }
    }

    private static void WalkObjectExtensions(
        ObjectRule objectRule,
        JsonObject? schemaProperties,
        ValidationContext context,
        List<ValidationFailure> failures
    )
    {
        if (ServerGeneratedFieldNames.Contains(objectRule.Name))
        {
            return;
        }

        JsonObject? objectProperties = MemberProperties(schemaProperties, objectRule.Name);

        // Stop when the object itself does not resolve in the schema. The missing object is
        // reported by the member-selection validation (which, like this, descends only into a
        // resolved node); descending here would also report the object's child extensions as
        // missing, which only repeats that failure.
        if (objectProperties is null)
        {
            return;
        }

        ValidationContext childContext = context.WithPathPrefix($"{context.PathPrefix}{objectRule.Name}.");

        if (objectRule.Extensions is not null)
        {
            CheckExtensions(
                objectRule.Extensions,
                objectProperties,
                childContext,
                objectRule.MemberSelection,
                failures
            );
        }
        foreach (var nested in objectRule.NestedObjects ?? [])
        {
            WalkObjectExtensions(nested, objectProperties, childContext, failures);
        }
        foreach (var collection in objectRule.Collections ?? [])
        {
            WalkCollectionExtensions(collection, objectProperties, childContext, failures);
        }
    }

    private static void WalkCollectionExtensions(
        CollectionRule collectionRule,
        JsonObject? schemaProperties,
        ValidationContext context,
        List<ValidationFailure> failures
    )
    {
        if (ServerGeneratedFieldNames.Contains(collectionRule.Name))
        {
            return;
        }

        JsonObject? itemProperties = CollectionItemProperties(schemaProperties, collectionRule.Name);

        // Stop when the collection itself does not resolve in the schema (see WalkObjectExtensions):
        // the missing collection is reported by member-selection validation, and descending here
        // would only repeat that failure for its child extensions.
        if (itemProperties is null)
        {
            return;
        }

        ValidationContext childContext = context.WithPathPrefix(
            $"{context.PathPrefix}{collectionRule.Name}[]."
        );

        if (collectionRule.Extensions is not null)
        {
            CheckExtensions(
                collectionRule.Extensions,
                itemProperties,
                childContext,
                collectionRule.MemberSelection,
                failures
            );
        }
        foreach (var nested in collectionRule.NestedObjects ?? [])
        {
            WalkObjectExtensions(nested, itemProperties, childContext, failures);
        }
        foreach (var nestedCollection in collectionRule.NestedCollections ?? [])
        {
            WalkCollectionExtensions(nestedCollection, itemProperties, childContext, failures);
        }
    }

    private static List<ValidationFailure> ValidateExtensionRule(
        ExtensionRule extension,
        JsonObject schemaProperties,
        ValidationContext context
    )
    {
        var failures = new List<ValidationFailure>();

        if (ServerGeneratedFieldNames.Contains(extension.Name))
        {
            return failures;
        }

        // Existence of the extension namespace is validated independently of member
        // selection by CollectExtensionResolutionFailures, which walks every extension rule
        // in the tree (the same traversal canonicalization uses to drop unmatched rules).
        // Here we only validate the members of an extension that resolves; an unresolved
        // extension has no members to check and is reported by that pre-pass.
        JsonObject? extProperties = ExtensionPropertiesAt(schemaProperties);
        JsonObject? extensionProperties = TryResolveExtensionKey(
            extProperties,
            extension.Name,
            out string canonicalKey
        )
            ? MemberProperties(extProperties, canonicalKey)
            : null;

        if (extensionProperties is null)
        {
            return failures;
        }

        // Preserve the enclosing context prefix so error paths under a nested
        // extension (e.g. an Extensions rule inside an Object or Collection)
        // report as "schoolReference._ext.sample.x" rather than "_ext.sample.x".
        // Use the resolved schema key, as runtime canonicalization does, so identity
        // paths match whatever casing the profile author used.
        failures.AddRange(
            ValidateExtensionRuleMembers(
                extension,
                extensionProperties,
                context
                    .WithPathPrefix($"{context.PathPrefix}_ext.{canonicalKey}.")
                    .ForMemberSelection(extension.MemberSelection)
            )
        );

        return failures;
    }

    private static List<ValidationFailure> ValidateObjectRuleMembers(
        ObjectRule objectRule,
        JsonObject schemaProperties,
        ValidationContext context
    )
    {
        var failures = new List<ValidationFailure>();
        var containerName = $"object '{objectRule.Name}'";

        // Validate properties in the object. IncludeAll ignores its explicit Property rules.
        if (objectRule.MemberSelection != MemberSelection.IncludeAll && objectRule.Properties is not null)
        {
            failures.AddRange(
                ValidateNestedPropertyRules(objectRule.Properties, schemaProperties, context, containerName)
            );
        }

        // Validate nested objects (recursive)
        if (objectRule.NestedObjects is not null)
        {
            failures.AddRange(
                ValidateNestedObjectRules(objectRule.NestedObjects, schemaProperties, context, containerName)
            );
        }

        // Validate collections in the object
        if (objectRule.Collections is not null)
        {
            failures.AddRange(
                ValidateNestedCollectionRules(
                    objectRule.Collections,
                    schemaProperties,
                    context,
                    containerName
                )
            );
        }

        // Validate extensions declared inside the object. Mirrors
        // ValidateExtensionRuleMembers' completeness so server-generated names
        // and existence errors apply on every branch the parser populates.
        if (objectRule.Extensions is not null)
        {
            foreach (var extension in objectRule.Extensions)
            {
                failures.AddRange(ValidateExtensionRule(extension, schemaProperties, context));
            }
        }

        return failures;
    }

    private static List<ValidationFailure> ValidateNestedPropertyRules(
        IEnumerable<PropertyRule> properties,
        JsonObject schemaProperties,
        ValidationContext context,
        string containerName
    )
    {
        var failures = new List<ValidationFailure>();

        failures.AddRange(
            properties.SelectMany(property =>
            {
                if (ServerGeneratedFieldNames.Contains(property.Name))
                {
                    return Enumerable.Empty<ValidationFailure>();
                }

                var propertyFailures = new List<ValidationFailure>();

                if (!schemaProperties.ContainsKey(property.Name))
                {
                    propertyFailures.Add(
                        new ValidationFailure(
                            ValidationSeverity.Error,
                            context.ProfileName,
                            context.ResourceName,
                            $"{context.PathPrefix}{property.Name}",
                            $"Property '{property.Name}' in {containerName} ({context.ContentTypeName} content type) does not exist."
                        )
                    );
                }
                else if (context.ExcludesIdentity(property.Name))
                {
                    propertyFailures.Add(
                        new ValidationFailure(
                            ValidationSeverity.Error,
                            context.ProfileName,
                            context.ResourceName,
                            $"{context.PathPrefix}{property.Name}",
                            $"Property '{property.Name}' in {containerName} ({context.ContentTypeName} content type) is an identity member and cannot be excluded."
                        )
                    );
                }
                else if (
                    CheckStructureIncludedByProperty(
                        property.Name,
                        schemaProperties,
                        $"{containerName} ({context.ContentTypeName} content type)",
                        context
                    )
                    is ValidationFailure structureFailure
                )
                {
                    propertyFailures.Add(structureFailure);
                }

                return propertyFailures;
            })
        );

        return failures;
    }

    private static List<ValidationFailure> ValidateNestedObjectRules(
        IEnumerable<ObjectRule> nestedObjects,
        JsonObject schemaProperties,
        ValidationContext context,
        string containerName
    )
    {
        var failures = new List<ValidationFailure>();

        foreach (var (nestedObj, displaced) in WithDisplacement(nestedObjects, rule => rule.Name))
        {
            if (ServerGeneratedFieldNames.Contains(nestedObj.Name))
            {
                continue;
            }

            JsonObject? nestedProperties = MemberProperties(schemaProperties, nestedObj.Name);
            if (nestedProperties is null)
            {
                failures.Add(
                    new ValidationFailure(
                        ValidationSeverity.Error,
                        context.ProfileName,
                        context.ResourceName,
                        $"{context.PathPrefix}{nestedObj.Name}",
                        schemaProperties.ContainsKey(nestedObj.Name)
                            ? $"Nested object '{nestedObj.Name}' in {containerName} ({context.ContentTypeName} content type) is not an object."
                            : $"Nested object '{nestedObj.Name}' in {containerName} ({context.ContentTypeName} content type) does not exist."
                    )
                );
                continue;
            }

            AddIfExcludesIdentity(
                nestedObj.Name,
                "Nested object",
                $"{containerName} ({context.ContentTypeName} content type)",
                context,
                failures
            );

            failures.AddRange(
                ValidateObjectRuleMembers(
                    nestedObj,
                    nestedProperties,
                    context
                        .WithPathPrefix($"{context.PathPrefix}{nestedObj.Name}.")
                        .ForMemberSelection(nestedObj.MemberSelection)
                        .ForDisplacedRule(displaced)
                )
            );
        }

        return failures;
    }

    private static List<ValidationFailure> ValidateNestedCollectionRules(
        IEnumerable<CollectionRule> collections,
        JsonObject schemaProperties,
        ValidationContext context,
        string containerName
    )
    {
        var failures = new List<ValidationFailure>();

        foreach (var (collection, displaced) in WithDisplacement(collections, rule => rule.Name))
        {
            if (ServerGeneratedFieldNames.Contains(collection.Name))
            {
                continue;
            }

            JsonObject? itemProperties = CollectionItemProperties(schemaProperties, collection.Name);
            if (itemProperties is null)
            {
                failures.Add(
                    new ValidationFailure(
                        ValidationSeverity.Error,
                        context.ProfileName,
                        context.ResourceName,
                        $"{context.PathPrefix}{collection.Name}",
                        schemaProperties.ContainsKey(collection.Name)
                            ? $"Collection '{collection.Name}' in {containerName} ({context.ContentTypeName} content type) is not a collection."
                            : $"Collection '{collection.Name}' in {containerName} ({context.ContentTypeName} content type) does not exist."
                    )
                );
                continue;
            }

            AddIfExcludesIdentity(
                collection.Name,
                "Collection",
                $"{containerName} ({context.ContentTypeName} content type)",
                context,
                failures
            );

            failures.AddRange(
                ValidateCollectionRuleMembers(
                    collection,
                    itemProperties,
                    context
                        .WithPathPrefix($"{context.PathPrefix}{collection.Name}[].")
                        .ForMemberSelection(collection.MemberSelection)
                        .ForDisplacedRule(displaced)
                )
            );
        }

        return failures;
    }

    private static List<ValidationFailure> ValidateCollectionRuleMembers(
        CollectionRule collectionRule,
        JsonObject itemSchemaProperties,
        ValidationContext context
    )
    {
        var failures = new List<ValidationFailure>();
        var containerName = $"collection '{collectionRule.Name}'";

        // Validate properties in collection items. IncludeAll ignores its explicit Property rules.
        if (
            collectionRule.MemberSelection != MemberSelection.IncludeAll
            && collectionRule.Properties is not null
        )
        {
            failures.AddRange(
                ValidateNestedPropertyRules(
                    collectionRule.Properties,
                    itemSchemaProperties,
                    context,
                    containerName
                )
            );
        }

        // Validate nested objects in collection items
        if (collectionRule.NestedObjects is not null)
        {
            failures.AddRange(
                ValidateNestedObjectRules(
                    collectionRule.NestedObjects,
                    itemSchemaProperties,
                    context,
                    containerName
                )
            );
        }

        // Validate nested collections in collection items
        if (collectionRule.NestedCollections is not null)
        {
            failures.AddRange(
                ValidateNestedCollectionRules(
                    collectionRule.NestedCollections,
                    itemSchemaProperties,
                    context,
                    containerName
                )
            );
        }

        // Validate extensions declared inside collection items
        if (collectionRule.Extensions is not null)
        {
            foreach (var extension in collectionRule.Extensions)
            {
                failures.AddRange(ValidateExtensionRule(extension, itemSchemaProperties, context));
            }
        }

        return failures;
    }

    private static List<ValidationFailure> ValidateExtensionRuleMembers(
        ExtensionRule extensionRule,
        JsonObject extensionSchemaProperties,
        ValidationContext context
    )
    {
        var failures = new List<ValidationFailure>();
        var containerName = $"extension '{extensionRule.Name}'";

        // Validate properties in the extension. IncludeAll ignores its explicit Property rules.
        if (
            extensionRule.MemberSelection != MemberSelection.IncludeAll
            && extensionRule.Properties is not null
        )
        {
            failures.AddRange(
                ValidateNestedPropertyRules(
                    extensionRule.Properties,
                    extensionSchemaProperties,
                    context,
                    containerName
                )
            );
        }

        // Validate objects in the extension
        if (extensionRule.Objects is not null)
        {
            failures.AddRange(
                ValidateNestedObjectRules(
                    extensionRule.Objects,
                    extensionSchemaProperties,
                    context,
                    containerName
                )
            );
        }

        // Validate collections in the extension
        if (extensionRule.Collections is not null)
        {
            failures.AddRange(
                ValidateNestedCollectionRules(
                    extensionRule.Collections,
                    extensionSchemaProperties,
                    context,
                    containerName
                )
            );
        }

        return failures;
    }
}
