// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.Profile;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Profile;

[TestFixture]
public class ProfileDataValidatorTests
{
    public class Given_ProfileDataValidator
    {
        private ILogger<ProfileDataValidator> _logger = null!;
        private IEffectiveApiSchemaProvider _effectiveApiSchemaProvider = null!;
        private ApiSchemaDocuments _apiSchemaDocuments = null!;

        private static ApiSchemaDocuments CreateSchemaWithReferenceObject(
            string resourceName,
            string referenceName,
            params string[] referencePropertyNames
        )
        {
            var refProperties = new JsonObject();
            foreach (var name in referencePropertyNames)
            {
                refProperties[name] = new JsonObject { ["type"] = "string" };
            }

            var referenceObject = new JsonObject { ["type"] = "object", ["properties"] = refProperties };

            var jsonSchemaForInsert = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { [referenceName] = referenceObject },
            };

            var apiSchemaDocuments = new ApiSchemaBuilder()
                .WithStartProject()
                .WithStartResource(resourceName)
                .WithEndResource()
                .WithEndProject()
                .ToApiSchemaDocuments();

            var resourceNode = apiSchemaDocuments
                .GetCoreProjectSchema()
                .FindResourceSchemaNodeByResourceName(new(resourceName));

            if (resourceNode is JsonObject resourceObj)
            {
                resourceObj["jsonSchemaForInsert"] = jsonSchemaForInsert;
                resourceObj["identityJsonPaths"] = new JsonArray
                {
                    $"$.{referenceName}.{referencePropertyNames[0]}",
                };
            }

            return apiSchemaDocuments;
        }

        private static ApiSchemaDocuments CreateSchemaWithCollection(
            string resourceName,
            string collectionName,
            params string[] itemPropertyNames
        )
        {
            var itemProperties = new JsonObject();
            foreach (var name in itemPropertyNames)
            {
                itemProperties[name] = new JsonObject { ["type"] = "string" };
            }

            var itemSchema = new JsonObject { ["type"] = "object", ["properties"] = itemProperties };

            var collectionSchema = new JsonObject { ["type"] = "array", ["items"] = itemSchema };

            var jsonSchemaForInsert = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { [collectionName] = collectionSchema },
            };

            var apiSchemaDocuments = new ApiSchemaBuilder()
                .WithStartProject()
                .WithStartResource(resourceName)
                .WithEndResource()
                .WithEndProject()
                .ToApiSchemaDocuments();

            var resourceNode = apiSchemaDocuments
                .GetCoreProjectSchema()
                .FindResourceSchemaNodeByResourceName(new(resourceName));

            if (resourceNode is JsonObject resourceObj)
            {
                resourceObj["jsonSchemaForInsert"] = jsonSchemaForInsert;
            }

            return apiSchemaDocuments;
        }

        private static ApiSchemaDocuments CreateSchemaWithExtension(
            string resourceName,
            string extensionName,
            params string[] extensionPropertyNames
        )
        {
            var extProperties = new JsonObject();
            foreach (var name in extensionPropertyNames)
            {
                extProperties[name] = new JsonObject { ["type"] = "string" };
            }

            var extensionSchema = new JsonObject { ["type"] = "object", ["properties"] = extProperties };

            var extSchema = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { [extensionName] = extensionSchema },
            };

            var jsonSchemaForInsert = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { ["_ext"] = extSchema },
            };

            var apiSchemaDocuments = new ApiSchemaBuilder()
                .WithStartProject()
                .WithStartResource(resourceName)
                .WithEndResource()
                .WithEndProject()
                .ToApiSchemaDocuments();

            var resourceNode = apiSchemaDocuments
                .GetCoreProjectSchema()
                .FindResourceSchemaNodeByResourceName(new(resourceName));

            if (resourceNode is JsonObject resourceObj)
            {
                resourceObj["jsonSchemaForInsert"] = jsonSchemaForInsert;
            }

            return apiSchemaDocuments;
        }

        /// <summary>
        /// Builds a schema whose insert schema exposes <c>_ext.sample</c> containing a nested
        /// object (<c>petPreference</c>) and a nested collection (<c>pets</c>), used to exercise
        /// unknown-extension detection inside an extension's own object/collection children.
        /// </summary>
        private static ApiSchemaDocuments CreateSchemaWithExtensionChildren(string resourceName)
        {
            var jsonSchemaForInsert = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["_ext"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["sample"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject
                                {
                                    ["petPreference"] = new JsonObject
                                    {
                                        ["type"] = "object",
                                        ["properties"] = new JsonObject
                                        {
                                            ["minimumWeight"] = new JsonObject { ["type"] = "number" },
                                        },
                                    },
                                    ["pets"] = new JsonObject
                                    {
                                        ["type"] = "array",
                                        ["items"] = new JsonObject
                                        {
                                            ["type"] = "object",
                                            ["properties"] = new JsonObject
                                            {
                                                ["petName"] = new JsonObject { ["type"] = "string" },
                                            },
                                        },
                                    },
                                },
                            },
                        },
                    },
                },
            };

            var apiSchemaDocuments = new ApiSchemaBuilder()
                .WithStartProject()
                .WithStartResource(resourceName)
                .WithEndResource()
                .WithEndProject()
                .ToApiSchemaDocuments();

            var resourceNode = apiSchemaDocuments
                .GetCoreProjectSchema()
                .FindResourceSchemaNodeByResourceName(new(resourceName));

            if (resourceNode is JsonObject resourceObj)
            {
                resourceObj["jsonSchemaForInsert"] = jsonSchemaForInsert;
            }

            return apiSchemaDocuments;
        }

        private static ApiSchemaDocuments CreateSchemaWithProperties(
            string resourceName,
            params string[] propertyNames
        )
        {
            // Create JSON schema with specified properties
            var properties = new JsonObject();
            foreach (var propName in propertyNames)
            {
                properties[propName] = new JsonObject { ["type"] = "string" };
            }

            var jsonSchemaForInsert = new JsonObject { ["type"] = "object", ["properties"] = properties };

            // Build the resource schema with the JSON schema
            var builder = new ApiSchemaBuilder().WithStartProject().WithStartResource(resourceName);

            // Directly modify the current resource node to add the JSON schema
            var apiSchemaDocuments = builder.WithEndResource().WithEndProject().ToApiSchemaDocuments();

            // Get the project schema node and add the JSON schema
            var projectSchemaNode = apiSchemaDocuments
                .GetCoreProjectSchema()
                .FindResourceSchemaNodeByResourceName(new(resourceName));

            if (projectSchemaNode is JsonObject resourceObj)
            {
                resourceObj["jsonSchemaForInsert"] = jsonSchemaForInsert;
                // Set first property as identity member
                if (propertyNames.Length > 0)
                {
                    resourceObj["identityJsonPaths"] = new JsonArray { $"$.{propertyNames[0]}" };
                }
            }

            return apiSchemaDocuments;
        }

        [SetUp]
        public void Setup()
        {
            _logger = A.Fake<ILogger<ProfileDataValidator>>();
            _effectiveApiSchemaProvider = A.Fake<IEffectiveApiSchemaProvider>();

            // Create a real ApiSchemaDocuments using ApiSchemaBuilder with a Student resource
            _apiSchemaDocuments = new ApiSchemaBuilder()
                .WithStartProject()
                .WithStartResource("Student")
                .WithEndResource()
                .WithEndProject()
                .ToApiSchemaDocuments();

            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);
        }

        [TestCase("object", MemberSelection.IncludeOnly, false, "property")]
        [TestCase("object", MemberSelection.ExcludeOnly, true, "property")]
        [TestCase("collection", MemberSelection.IncludeOnly, true, "property")]
        [TestCase("collection", MemberSelection.ExcludeOnly, false, "property")]
        [TestCase("extension", MemberSelection.IncludeOnly, false, "property")]
        [TestCase("extension", MemberSelection.ExcludeOnly, true, "property")]
        [TestCase("object", MemberSelection.IncludeOnly, false, "serverGenerated")]
        [TestCase("object", MemberSelection.ExcludeOnly, true, "serverGenerated")]
        [TestCase("collection", MemberSelection.IncludeOnly, true, "serverGenerated")]
        [TestCase("collection", MemberSelection.ExcludeOnly, false, "serverGenerated")]
        [TestCase("extension", MemberSelection.IncludeOnly, false, "serverGenerated")]
        [TestCase("extension", MemberSelection.ExcludeOnly, true, "serverGenerated")]
        [TestCase("object", MemberSelection.IncludeOnly, false, "extension")]
        [TestCase("object", MemberSelection.ExcludeOnly, true, "extension")]
        [TestCase("collection", MemberSelection.IncludeOnly, true, "extension")]
        [TestCase("collection", MemberSelection.ExcludeOnly, false, "extension")]
        [TestCase("extension", MemberSelection.IncludeOnly, false, "extension")]
        [TestCase("extension", MemberSelection.ExcludeOnly, true, "extension")]
        public void It_reports_nested_member_failures_with_their_full_paths_and_content_type(
            string container,
            MemberSelection memberSelection,
            bool writable,
            string invalidKind
        )
        {
            JsonNode parentSchema = JsonNode.Parse(
                """
                { "type": "object", "properties": {
                    "child": { "type": "object", "properties": { "known": { "type": "string" } } },
                    "rows": { "type": "array", "items": { "type": "object",
                        "properties": { "known": { "type": "string" } } } }
                } }
                """
            )!;
            bool serverGenerated = invalidKind == "serverGenerated";
            bool unknownExtension = invalidKind == "extension";
            string memberName = serverGenerated ? "link" : "missing";
            string memberPath = unknownExtension ? "_ext.missing" : memberName;
            IReadOnlyList<ExtensionRule>? extensions = unknownExtension
                ? [new ExtensionRule("missing", MemberSelection.IncludeAll, null, null, null, null)]
                : null;
            var child = new ObjectRule(
                "child",
                memberSelection,
                null,
                unknownExtension ? null : [new PropertyRule(memberName)],
                null,
                null,
                extensions
            );
            var rows = new CollectionRule(
                "rows",
                memberSelection,
                null,
                unknownExtension ? null : [new PropertyRule(memberName)],
                null,
                null,
                extensions,
                null
            );
            ContentTypeDefinition content;
            JsonObject schemaProperties;
            string prefix;
            switch (container)
            {
                case "object":
                    content = new(
                        MemberSelection.IncludeOnly,
                        [],
                        [
                            new ObjectRule(
                                "parent",
                                MemberSelection.IncludeOnly,
                                null,
                                null,
                                [child],
                                [rows],
                                null
                            ),
                        ],
                        [],
                        []
                    );
                    schemaProperties = new JsonObject { ["parent"] = parentSchema };
                    prefix = "parent.";
                    break;
                case "collection":
                    content = new(
                        MemberSelection.IncludeOnly,
                        [],
                        [],
                        [
                            new CollectionRule(
                                "parents",
                                MemberSelection.IncludeOnly,
                                null,
                                null,
                                [child],
                                [rows],
                                null,
                                null
                            ),
                        ],
                        []
                    );
                    schemaProperties = new JsonObject
                    {
                        ["parents"] = new JsonObject { ["type"] = "array", ["items"] = parentSchema },
                    };
                    prefix = "parents[].";
                    break;
                default:
                    content = new(
                        MemberSelection.IncludeOnly,
                        [],
                        [],
                        [],
                        [
                            new ExtensionRule(
                                "sample",
                                MemberSelection.IncludeOnly,
                                null,
                                null,
                                [child],
                                [rows]
                            ),
                        ]
                    );
                    schemaProperties = new JsonObject
                    {
                        ["_ext"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject { ["sample"] = parentSchema },
                        },
                    };
                    prefix = "_ext.sample.";
                    break;
            }
            var resourceNode = _apiSchemaDocuments
                .GetCoreProjectSchema()
                .FindResourceSchemaNodeByResourceName(new("Student"));
            resourceNode!["jsonSchemaForInsert"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = schemaProperties,
            };
            var resourceProfile = new ResourceProfile(
                "Student",
                null,
                writable ? null : content,
                writable ? content : null
            );
            var profile = new ProfileDefinition("TestProfile", [resourceProfile]);

            var result = new ProfileDataValidator(_logger).Validate(
                profile,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Only an unknown IncludeAll extension under an ExcludeOnly parent is tolerated.
            bool tolerated = unknownExtension && memberSelection == MemberSelection.ExcludeOnly;
            var severity = tolerated ? ValidationSeverity.Warning : ValidationSeverity.Error;
            string contentType = writable ? "write" : "read";
            string? sharedMessage = invalidKind switch
            {
                "extension" =>
                    $"Extension 'missing' in {contentType} content type does not exist in resource 'Student'.",
                "serverGenerated" =>
                    $"Property 'link' in {contentType} content type is a server-generated field and is not profile-addressable.",
                _ => null,
            };
            result
                .Failures.Should()
                .BeEquivalentTo(
                    new[]
                    {
                        new ValidationFailure(
                            severity,
                            "TestProfile",
                            "Student",
                            prefix + "child." + memberPath,
                            sharedMessage
                                ?? $"Property 'missing' in object 'child' ({contentType} content type) does not exist."
                        ),
                        new ValidationFailure(
                            severity,
                            "TestProfile",
                            "Student",
                            prefix + "rows[]." + memberPath,
                            sharedMessage
                                ?? $"Property 'missing' in collection 'rows' ({contentType} content type) does not exist."
                        ),
                    }
                );
            result.HasErrors.Should().Be(!tolerated);
        }

        [Test]
        public void Should_construct_successfully()
        {
            // Act
            var validator = new ProfileDataValidator(_logger);

            // Assert
            validator.Should().NotBeNull();
        }

        [Test]
        public void Validate_should_return_success_for_empty_profile()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);
            var profileDefinition = new ProfileDefinition("TestProfile", []);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.Should().NotBeNull();
            result.IsValid.Should().BeTrue();
            result.HasErrors.Should().BeFalse();
            result.HasWarnings.Should().BeFalse();
            result.Failures.Should().BeEmpty();
        }

        [Test]
        public void Validate_should_return_success_for_valid_resource()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);
            var resourceProfile = new ResourceProfile("Student", null, null, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeTrue();
            result.HasErrors.Should().BeFalse();
            result.Failures.Should().BeEmpty();
        }

        [Test]
        public void Validate_should_return_error_for_invalid_resource()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);
            var resourceProfile = new ResourceProfile("InvalidResource", null, null, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeFalse();
            result.HasErrors.Should().BeTrue();
            result.Failures.Should().HaveCount(1);
            result.Failures[0].Severity.Should().Be(ValidationSeverity.Error);
            result.Failures[0].ProfileName.Should().Be("TestProfile");
            result.Failures[0].ResourceName.Should().Be("InvalidResource");
            result.Failures[0].Message.Should().Contain("does not exist in the API schema");
        }

        [Test]
        public void Validate_should_check_extension_schemas_for_resource()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);

            // Create a schema with Student in core and ExtensionResource in an extension
            _apiSchemaDocuments = new ApiSchemaBuilder()
                .WithStartProject()
                .WithStartResource("Student")
                .WithEndResource()
                .WithEndProject()
                .WithStartProject("TestExtension")
                .WithStartResource("ExtensionResource")
                .WithEndResource()
                .WithEndProject()
                .ToApiSchemaDocuments();

            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var resourceProfile = new ResourceProfile("ExtensionResource", null, null, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeFalse();
            result.Failures.Should().BeEmpty();
        }

        [Test]
        public void Validate_should_return_success_for_IncludeAll_member_selection()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);

            // Create schema with Student having firstName property
            _apiSchemaDocuments = CreateSchemaWithProperties("Student", "firstName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            // IncludeAll mode doesn't validate members
            var contentType = new ContentTypeDefinition(MemberSelection.IncludeAll, [], [], [], []);
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeTrue();
            result.HasErrors.Should().BeFalse();
            result.Failures.Should().BeEmpty();
        }

        [Test]
        public void Validate_should_return_success_for_valid_IncludeOnly_property()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);

            // Create schema with Student having firstName property
            _apiSchemaDocuments = CreateSchemaWithProperties("Student", "firstName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            // Profile references existing firstName property
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [new PropertyRule("firstName")],
                [],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeTrue();
            result.HasErrors.Should().BeFalse();
            result.Failures.Should().BeEmpty();
        }

        [Test]
        public void Validate_should_return_error_for_invalid_IncludeOnly_property()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);

            // Create schema with Student having firstName property
            _apiSchemaDocuments = CreateSchemaWithProperties("Student", "firstName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            // Profile references non-existent invalidProperty
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [new PropertyRule("invalidProperty")],
                [],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeFalse();
            result.HasErrors.Should().BeTrue();
            result.Failures.Should().HaveCount(1);
            result.Failures[0].Severity.Should().Be(ValidationSeverity.Error);
            result.Failures[0].ProfileName.Should().Be("TestProfile");
            result.Failures[0].ResourceName.Should().Be("Student");
            result.Failures[0].MemberName.Should().Be("invalidProperty");
            result.Failures[0].Message.Should().Contain("invalidProperty");
            result.Failures[0].Message.Should().Contain("does not exist");
        }

        [Test]
        public void Validate_should_return_error_for_invalid_IncludeOnly_object()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);

            // Create schema with Student having firstName property
            _apiSchemaDocuments = CreateSchemaWithProperties("Student", "firstName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            // Profile references non-existent object
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [new ObjectRule("invalidObject", MemberSelection.IncludeAll, null, null, null, null, null)],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeFalse();
            result.HasErrors.Should().BeTrue();
            result.Failures.Should().HaveCount(1);
            result.Failures[0].MemberName.Should().Be("invalidObject");
            result.Failures[0].Message.Should().Contain("invalidObject");
        }

        [Test]
        public void Validate_should_return_error_for_invalid_IncludeOnly_collection()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);

            // Create schema with Student having firstName property
            _apiSchemaDocuments = CreateSchemaWithProperties("Student", "firstName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            // Profile references non-existent collection
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [],
                [
                    new CollectionRule(
                        "invalidCollection",
                        MemberSelection.IncludeAll,
                        null,
                        null,
                        null,
                        null,
                        null,
                        null
                    ),
                ],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeFalse();
            result.HasErrors.Should().BeTrue();
            result.Failures.Should().HaveCount(1);
            result.Failures[0].MemberName.Should().Be("invalidCollection");
            result.Failures[0].Message.Should().Contain("invalidCollection");
        }

        [Test]
        public void Validate_should_succeed_for_valid_ExcludeOnly_with_non_identity_members()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);

            // Create schema with Student having firstName and lastName properties, firstName is identity
            _apiSchemaDocuments = CreateSchemaWithProperties("Student", "firstName", "lastName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            // Profile excludes non-identity member (lastName)
            var contentType = new ContentTypeDefinition(
                MemberSelection.ExcludeOnly,
                [new PropertyRule("lastName")],
                [],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeTrue();
            result.HasErrors.Should().BeFalse();
            result.Failures.Should().BeEmpty();
        }

        [Test]
        public void It_rejects_an_ExcludeOnly_rule_that_excludes_an_identity_property()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);

            // Create schema with Student having firstName property (identity)
            _apiSchemaDocuments = CreateSchemaWithProperties("Student", "firstName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            // Profile attempts to exclude identity member
            var contentType = new ContentTypeDefinition(
                MemberSelection.ExcludeOnly,
                [new PropertyRule("firstName")],
                [],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeFalse();
            result.HasErrors.Should().BeTrue();
            result.Failures.Should().HaveCount(1);
            result.Failures[0].Severity.Should().Be(ValidationSeverity.Error);
            result.Failures[0].ProfileName.Should().Be("TestProfile");
            result.Failures[0].ResourceName.Should().Be("Student");
            result.Failures[0].MemberName.Should().Be("firstName");
            result.Failures[0].Message.Should().Contain("firstName");
            result.Failures[0].Message.Should().Contain("identity member");
            result.Failures[0].Message.Should().Contain("cannot be excluded");
        }

        [Test]
        public void It_rejects_an_ExcludeOnly_rule_naming_a_property_the_resource_lacks()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);

            // Create schema with Student having firstName property
            _apiSchemaDocuments = CreateSchemaWithProperties("Student", "firstName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            // Profile excludes non-existent member
            var contentType = new ContentTypeDefinition(
                MemberSelection.ExcludeOnly,
                [new PropertyRule("nonExistentProperty")],
                [],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeFalse();
            result.HasErrors.Should().BeTrue();
            result.Failures.Should().HaveCount(1);
            result.Failures[0].Severity.Should().Be(ValidationSeverity.Error);
            result.Failures[0].ProfileName.Should().Be("TestProfile");
            result.Failures[0].ResourceName.Should().Be("Student");
            result.Failures[0].MemberName.Should().Be("nonExistentProperty");
            result.Failures[0].Message.Should().Contain("nonExistentProperty");
            result.Failures[0].Message.Should().Contain("does not exist");
        }

        [Test]
        public void Validate_should_return_error_for_IncludeOnly_nested_object_with_nonexistent_property()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);

            // Create schema with Student having address object with street and city properties
            var addressProps = new JsonObject
            {
                ["street"] = new JsonObject { ["type"] = "string" },
                ["city"] = new JsonObject { ["type"] = "string" },
            };
            var properties = new JsonObject
            {
                ["firstName"] = new JsonObject { ["type"] = "string" },
                ["address"] = new JsonObject { ["type"] = "object", ["properties"] = addressProps },
            };
            var jsonSchemaForInsert = new JsonObject { ["type"] = "object", ["properties"] = properties };

            var builder = new ApiSchemaBuilder().WithStartProject().WithStartResource("Student");
            _apiSchemaDocuments = builder.WithEndResource().WithEndProject().ToApiSchemaDocuments();
            var projectSchemaNode = _apiSchemaDocuments
                .GetCoreProjectSchema()
                .FindResourceSchemaNodeByResourceName(new("Student"));
            if (projectSchemaNode is JsonObject resourceObj)
            {
                resourceObj["jsonSchemaForInsert"] = jsonSchemaForInsert;
                resourceObj["identityJsonPaths"] = new JsonArray { "$.firstName" };
            }
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            // Profile includes nested object property that doesn't exist
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeAll,
                [],
                [
                    new ObjectRule(
                        "address",
                        MemberSelection.IncludeOnly,
                        null,
                        [new PropertyRule("nonExistentStreet")],
                        null,
                        null,
                        null
                    ),
                ],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeFalse();
            result.HasErrors.Should().BeTrue();
            result.Failures.Should().HaveCount(1);
            result.Failures[0].Severity.Should().Be(ValidationSeverity.Error);
            result.Failures[0].ProfileName.Should().Be("TestProfile");
            result.Failures[0].ResourceName.Should().Be("Student");
            result.Failures[0].MemberName.Should().Be("address.nonExistentStreet");
            result.Failures[0].Message.Should().Contain("nonExistentStreet");
            result.Failures[0].Message.Should().Contain("does not exist");
        }

        [Test]
        public void It_rejects_an_ExcludeOnly_object_rule_naming_a_property_the_object_lacks()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);

            // Create schema with Student having address object with street and city properties
            var addressProps = new JsonObject
            {
                ["street"] = new JsonObject { ["type"] = "string" },
                ["city"] = new JsonObject { ["type"] = "string" },
            };
            var properties = new JsonObject
            {
                ["firstName"] = new JsonObject { ["type"] = "string" },
                ["address"] = new JsonObject { ["type"] = "object", ["properties"] = addressProps },
            };
            var jsonSchemaForInsert = new JsonObject { ["type"] = "object", ["properties"] = properties };

            var builder = new ApiSchemaBuilder().WithStartProject().WithStartResource("Student");
            _apiSchemaDocuments = builder.WithEndResource().WithEndProject().ToApiSchemaDocuments();
            var projectSchemaNode = _apiSchemaDocuments
                .GetCoreProjectSchema()
                .FindResourceSchemaNodeByResourceName(new("Student"));
            if (projectSchemaNode is JsonObject resourceObj)
            {
                resourceObj["jsonSchemaForInsert"] = jsonSchemaForInsert;
                resourceObj["identityJsonPaths"] = new JsonArray { "$.firstName" };
            }
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            // Profile excludes nested object property that doesn't exist
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeAll,
                [],
                [
                    new ObjectRule(
                        "address",
                        MemberSelection.ExcludeOnly,
                        null,
                        [new PropertyRule("nonExistentStreet")],
                        null,
                        null,
                        null
                    ),
                ],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeFalse();
            result.HasErrors.Should().BeTrue();
            result.Failures.Should().HaveCount(1);
            result.Failures[0].Severity.Should().Be(ValidationSeverity.Error);
            result.Failures[0].ProfileName.Should().Be("TestProfile");
            result.Failures[0].ResourceName.Should().Be("Student");
            result.Failures[0].MemberName.Should().Be("address.nonExistentStreet");
            result.Failures[0].Message.Should().Contain("nonExistentStreet");
            result.Failures[0].Message.Should().Contain("does not exist");
        }

        [Test]
        public void It_rejects_an_ExcludeOnly_object_rule_that_excludes_an_identity_property()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);

            // Create schema with Student having address object with street and city properties
            var addressProps = new JsonObject
            {
                ["street"] = new JsonObject { ["type"] = "string" },
                ["city"] = new JsonObject { ["type"] = "string" },
            };
            var properties = new JsonObject
            {
                ["firstName"] = new JsonObject { ["type"] = "string" },
                ["address"] = new JsonObject { ["type"] = "object", ["properties"] = addressProps },
            };
            var jsonSchemaForInsert = new JsonObject { ["type"] = "object", ["properties"] = properties };

            var builder = new ApiSchemaBuilder().WithStartProject().WithStartResource("Student");
            _apiSchemaDocuments = builder.WithEndResource().WithEndProject().ToApiSchemaDocuments();
            var projectSchemaNode = _apiSchemaDocuments
                .GetCoreProjectSchema()
                .FindResourceSchemaNodeByResourceName(new("Student"));
            if (projectSchemaNode is JsonObject resourceObj)
            {
                resourceObj["jsonSchemaForInsert"] = jsonSchemaForInsert;
                // Make address.street an identity path
                resourceObj["identityJsonPaths"] = new JsonArray { "$.firstName", "$.address.street" };
            }
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            // Profile attempts to exclude identity member in nested object
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeAll,
                [],
                [
                    new ObjectRule(
                        "address",
                        MemberSelection.ExcludeOnly,
                        null,
                        [new PropertyRule("street")],
                        null,
                        null,
                        null
                    ),
                ],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeFalse();
            result.HasErrors.Should().BeTrue();
            result.Failures.Should().HaveCount(1);
            result.Failures[0].Severity.Should().Be(ValidationSeverity.Error);
            result.Failures[0].ProfileName.Should().Be("TestProfile");
            result.Failures[0].ResourceName.Should().Be("Student");
            result.Failures[0].MemberName.Should().Be("address.street");
            result.Failures[0].Message.Should().Contain("street");
            result.Failures[0].Message.Should().Contain("identity member");
            result.Failures[0].Message.Should().Contain("cannot be excluded");
        }

        [Test]
        public void Validate_should_return_error_for_IncludeOnly_nested_collection_with_nonexistent_property()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);

            // Create schema with Student having addresses collection
            var addressItemProps = new JsonObject
            {
                ["street"] = new JsonObject { ["type"] = "string" },
                ["city"] = new JsonObject { ["type"] = "string" },
            };
            var properties = new JsonObject
            {
                ["firstName"] = new JsonObject { ["type"] = "string" },
                ["addresses"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "object", ["properties"] = addressItemProps },
                },
            };
            var jsonSchemaForInsert = new JsonObject { ["type"] = "object", ["properties"] = properties };

            var builder = new ApiSchemaBuilder().WithStartProject().WithStartResource("Student");
            _apiSchemaDocuments = builder.WithEndResource().WithEndProject().ToApiSchemaDocuments();
            var projectSchemaNode = _apiSchemaDocuments
                .GetCoreProjectSchema()
                .FindResourceSchemaNodeByResourceName(new("Student"));
            if (projectSchemaNode is JsonObject resourceObj)
            {
                resourceObj["jsonSchemaForInsert"] = jsonSchemaForInsert;
                resourceObj["identityJsonPaths"] = new JsonArray { "$.firstName" };
            }
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            // Profile includes nested collection property that doesn't exist
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeAll,
                [],
                [],
                [
                    new CollectionRule(
                        "addresses",
                        MemberSelection.IncludeOnly,
                        null,
                        [new PropertyRule("nonExistentZipCode")],
                        null,
                        null,
                        null,
                        null
                    ),
                ],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeFalse();
            result.HasErrors.Should().BeTrue();
            result.Failures.Should().HaveCount(1);
            result.Failures[0].Severity.Should().Be(ValidationSeverity.Error);
            result.Failures[0].ProfileName.Should().Be("TestProfile");
            result.Failures[0].ResourceName.Should().Be("Student");
            result.Failures[0].MemberName.Should().Be("addresses[].nonExistentZipCode");
            result.Failures[0].Message.Should().Contain("nonExistentZipCode");
            result.Failures[0].Message.Should().Contain("does not exist");
        }

        [Test]
        public void It_rejects_an_ExcludeOnly_collection_rule_naming_a_property_its_items_lack()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);

            // Create schema with Student having addresses collection
            var addressItemProps = new JsonObject
            {
                ["street"] = new JsonObject { ["type"] = "string" },
                ["city"] = new JsonObject { ["type"] = "string" },
            };
            var properties = new JsonObject
            {
                ["firstName"] = new JsonObject { ["type"] = "string" },
                ["addresses"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "object", ["properties"] = addressItemProps },
                },
            };
            var jsonSchemaForInsert = new JsonObject { ["type"] = "object", ["properties"] = properties };

            var builder = new ApiSchemaBuilder().WithStartProject().WithStartResource("Student");
            _apiSchemaDocuments = builder.WithEndResource().WithEndProject().ToApiSchemaDocuments();
            var projectSchemaNode = _apiSchemaDocuments
                .GetCoreProjectSchema()
                .FindResourceSchemaNodeByResourceName(new("Student"));
            if (projectSchemaNode is JsonObject resourceObj)
            {
                resourceObj["jsonSchemaForInsert"] = jsonSchemaForInsert;
                resourceObj["identityJsonPaths"] = new JsonArray { "$.firstName" };
            }
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            // Profile excludes nested collection property that doesn't exist
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeAll,
                [],
                [],
                [
                    new CollectionRule(
                        "addresses",
                        MemberSelection.ExcludeOnly,
                        null,
                        [new PropertyRule("nonExistentZipCode")],
                        null,
                        null,
                        null,
                        null
                    ),
                ],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeFalse();
            result.HasErrors.Should().BeTrue();
            result.Failures.Should().HaveCount(1);
            result.Failures[0].Severity.Should().Be(ValidationSeverity.Error);
            result.Failures[0].ProfileName.Should().Be("TestProfile");
            result.Failures[0].ResourceName.Should().Be("Student");
            result.Failures[0].MemberName.Should().Be("addresses[].nonExistentZipCode");
            result.Failures[0].Message.Should().Contain("nonExistentZipCode");
            result.Failures[0].Message.Should().Contain("does not exist");
        }

        [Test]
        public void It_rejects_an_ExcludeOnly_collection_rule_that_excludes_an_identity_property()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);

            // Create schema with Student having addresses collection
            var addressItemProps = new JsonObject
            {
                ["street"] = new JsonObject { ["type"] = "string" },
                ["city"] = new JsonObject { ["type"] = "string" },
            };
            var properties = new JsonObject
            {
                ["firstName"] = new JsonObject { ["type"] = "string" },
                ["addresses"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "object", ["properties"] = addressItemProps },
                },
            };
            var jsonSchemaForInsert = new JsonObject { ["type"] = "object", ["properties"] = properties };

            var builder = new ApiSchemaBuilder().WithStartProject().WithStartResource("Student");
            _apiSchemaDocuments = builder.WithEndResource().WithEndProject().ToApiSchemaDocuments();
            var projectSchemaNode = _apiSchemaDocuments
                .GetCoreProjectSchema()
                .FindResourceSchemaNodeByResourceName(new("Student"));
            if (projectSchemaNode is JsonObject resourceObj)
            {
                resourceObj["jsonSchemaForInsert"] = jsonSchemaForInsert;
                // Make addresses[].street an identity path
                resourceObj["identityJsonPaths"] = new JsonArray { "$.firstName", "$.addresses[].street" };
            }
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            // Profile attempts to exclude identity member in nested collection
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeAll,
                [],
                [],
                [
                    new CollectionRule(
                        "addresses",
                        MemberSelection.ExcludeOnly,
                        null,
                        [new PropertyRule("street")],
                        null,
                        null,
                        null,
                        null
                    ),
                ],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeFalse();
            result.HasErrors.Should().BeTrue();
            result.Failures.Should().HaveCount(1);
            result.Failures[0].Severity.Should().Be(ValidationSeverity.Error);
            result.Failures[0].ProfileName.Should().Be("TestProfile");
            result.Failures[0].ResourceName.Should().Be("Student");
            result.Failures[0].MemberName.Should().Be("addresses[].street");
            result.Failures[0].Message.Should().Contain("street");
            result.Failures[0].Message.Should().Contain("identity member");
            result.Failures[0].Message.Should().Contain("cannot be excluded");
        }

        [Test]
        public void Validate_should_return_success_for_valid_IncludeOnly_extension_property()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);

            // Create schema with Student having _ext with Sample extension
            var extensionProps = new JsonObject { ["customField"] = new JsonObject { ["type"] = "string" } };
            var extProperties = new JsonObject
            {
                ["Sample"] = new JsonObject { ["type"] = "object", ["properties"] = extensionProps },
            };
            var properties = new JsonObject
            {
                ["firstName"] = new JsonObject { ["type"] = "string" },
                ["_ext"] = new JsonObject { ["type"] = "object", ["properties"] = extProperties },
            };
            var jsonSchemaForInsert = new JsonObject { ["type"] = "object", ["properties"] = properties };

            var builder = new ApiSchemaBuilder().WithStartProject().WithStartResource("Student");
            _apiSchemaDocuments = builder.WithEndResource().WithEndProject().ToApiSchemaDocuments();
            var projectSchemaNode = _apiSchemaDocuments
                .GetCoreProjectSchema()
                .FindResourceSchemaNodeByResourceName(new("Student"));
            if (projectSchemaNode is JsonObject resourceObj)
            {
                resourceObj["jsonSchemaForInsert"] = jsonSchemaForInsert;
                resourceObj["identityJsonPaths"] = new JsonArray { "$.firstName" };
            }
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            // Profile includes valid extension property
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeAll,
                [],
                [],
                [],
                [
                    new ExtensionRule(
                        "Sample",
                        MemberSelection.IncludeOnly,
                        null,
                        [new PropertyRule("customField")],
                        null,
                        null
                    ),
                ]
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeTrue();
            result.HasErrors.Should().BeFalse();
            result.Failures.Should().BeEmpty();
        }

        [Test]
        public void Validate_should_return_error_for_invalid_IncludeOnly_extension_property()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);

            // Create schema with Student having _ext with Sample extension
            var extensionProps = new JsonObject { ["customField"] = new JsonObject { ["type"] = "string" } };
            var extProperties = new JsonObject
            {
                ["Sample"] = new JsonObject { ["type"] = "object", ["properties"] = extensionProps },
            };
            var properties = new JsonObject
            {
                ["firstName"] = new JsonObject { ["type"] = "string" },
                ["_ext"] = new JsonObject { ["type"] = "object", ["properties"] = extProperties },
            };
            var jsonSchemaForInsert = new JsonObject { ["type"] = "object", ["properties"] = properties };

            var builder = new ApiSchemaBuilder().WithStartProject().WithStartResource("Student");
            _apiSchemaDocuments = builder.WithEndResource().WithEndProject().ToApiSchemaDocuments();
            var projectSchemaNode = _apiSchemaDocuments
                .GetCoreProjectSchema()
                .FindResourceSchemaNodeByResourceName(new("Student"));
            if (projectSchemaNode is JsonObject resourceObj)
            {
                resourceObj["jsonSchemaForInsert"] = jsonSchemaForInsert;
                resourceObj["identityJsonPaths"] = new JsonArray { "$.firstName" };
            }
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            // Profile includes non-existent extension property
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeAll,
                [],
                [],
                [],
                [
                    new ExtensionRule(
                        "Sample",
                        MemberSelection.IncludeOnly,
                        null,
                        [new PropertyRule("nonExistentField")],
                        null,
                        null
                    ),
                ]
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeFalse();
            result.HasErrors.Should().BeTrue();
            result.Failures.Should().HaveCount(1);
            result.Failures[0].Severity.Should().Be(ValidationSeverity.Error);
            result.Failures[0].MemberName.Should().Be("_ext.Sample.nonExistentField");
            result.Failures[0].Message.Should().Contain("nonExistentField");
            result.Failures[0].Message.Should().Contain("does not exist");
        }

        [TestCase("Sample")]
        [TestCase("sample")]
        public void It_rejects_an_ExcludeOnly_extension_rule_that_excludes_an_identity_property(
            string authoredExtensionName
        )
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);

            // Create schema with Student having _ext with Sample extension
            var extensionProps = new JsonObject
            {
                ["identityField"] = new JsonObject { ["type"] = "string" },
            };
            var extProperties = new JsonObject
            {
                ["Sample"] = new JsonObject { ["type"] = "object", ["properties"] = extensionProps },
            };
            var properties = new JsonObject
            {
                ["firstName"] = new JsonObject { ["type"] = "string" },
                ["_ext"] = new JsonObject { ["type"] = "object", ["properties"] = extProperties },
            };
            var jsonSchemaForInsert = new JsonObject { ["type"] = "object", ["properties"] = properties };

            var builder = new ApiSchemaBuilder().WithStartProject().WithStartResource("Student");
            _apiSchemaDocuments = builder.WithEndResource().WithEndProject().ToApiSchemaDocuments();
            var projectSchemaNode = _apiSchemaDocuments
                .GetCoreProjectSchema()
                .FindResourceSchemaNodeByResourceName(new("Student"));
            if (projectSchemaNode is JsonObject resourceObj)
            {
                resourceObj["jsonSchemaForInsert"] = jsonSchemaForInsert;
                // Make extension field an identity member
                resourceObj["identityJsonPaths"] = new JsonArray
                {
                    "$.firstName",
                    "$._ext.Sample.identityField",
                };
            }
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            // Profile attempts to exclude identity member in extension
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeAll,
                [],
                [],
                [],
                [
                    new ExtensionRule(
                        authoredExtensionName,
                        MemberSelection.ExcludeOnly,
                        null,
                        [new PropertyRule("identityField")],
                        null,
                        null
                    ),
                ]
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeFalse();
            result.HasErrors.Should().BeTrue();
            result.Failures.Should().HaveCount(1);
            result.Failures[0].Severity.Should().Be(ValidationSeverity.Error);
            result.Failures[0].MemberName.Should().Be("_ext.Sample.identityField");
            result.Failures[0].Message.Should().Contain("identityField");
            result.Failures[0].Message.Should().Contain("identity member");
            result.Failures[0].Message.Should().Contain("cannot be excluded");
        }

        [Test]
        public void Validate_should_validate_multiple_resources_in_profile()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);

            // Create schema with Student and School resources
            _apiSchemaDocuments = new ApiSchemaBuilder()
                .WithStartProject()
                .WithStartResource("Student")
                .WithEndResource()
                .WithStartResource("School")
                .WithEndResource()
                .WithEndProject()
                .ToApiSchemaDocuments();

            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            // Profile with multiple resources, one invalid
            var studentProfile = new ResourceProfile("Student", null, null, null);
            var schoolProfile = new ResourceProfile("School", null, null, null);
            var invalidProfile = new ResourceProfile("InvalidResource", null, null, null);
            var profileDefinition = new ProfileDefinition(
                "TestProfile",
                [studentProfile, schoolProfile, invalidProfile]
            );

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeFalse();
            result.HasErrors.Should().BeTrue();
            result.Failures.Should().HaveCount(1);
            result.Failures[0].Severity.Should().Be(ValidationSeverity.Error);
            result.Failures[0].ResourceName.Should().Be("InvalidResource");
            result.Failures[0].Message.Should().Contain("does not exist in the API schema");
        }

        [Test]
        public void Validate_should_validate_both_ReadContentType_and_WriteContentType()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);

            // Create schema with Student having firstName and lastName properties
            _apiSchemaDocuments = CreateSchemaWithProperties("Student", "firstName", "lastName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            // Profile with both read and write content types, write has invalid property
            var readContentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [new PropertyRule("firstName")],
                [],
                [],
                []
            );
            var writeContentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [new PropertyRule("invalidProperty")],
                [],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, readContentType, writeContentType);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeFalse();
            result.HasErrors.Should().BeTrue();
            result.Failures.Should().HaveCount(1);
            result.Failures[0].Severity.Should().Be(ValidationSeverity.Error);
            result.Failures[0].MemberName.Should().Be("invalidProperty");
            result.Failures[0].Message.Should().Contain("write content type");
        }

        [Test]
        public void Validate_should_handle_extension_not_existing_in_resource()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);

            // Create schema with Student but no _ext property
            _apiSchemaDocuments = CreateSchemaWithProperties("Student", "firstName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            // Profile references an extension that doesn't exist
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [],
                [],
                [
                    new ExtensionRule(
                        "SampleExtension",
                        MemberSelection.IncludeOnly,
                        null,
                        [new PropertyRule("customField")],
                        null,
                        null
                    ),
                ]
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert — the unknown extension is reported once, as an error, by the
            // mode-independent unknown-extension pre-pass.
            result.IsValid.Should().BeFalse();
            result.HasErrors.Should().BeTrue();
            result.Failures.Should().HaveCount(1);
            result.Failures[0].Severity.Should().Be(ValidationSeverity.Error);
            result.Failures[0].MemberName.Should().Be("_ext.SampleExtension");
            result.Failures[0].Message.Should().Contain("does not exist");
        }

        [Test]
        public void Validate_should_return_error_for_server_generated_field_in_IncludeOnly_properties()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);
            // Schema has firstName so "ordinary members would validate" baseline holds.
            _apiSchemaDocuments = CreateSchemaWithProperties("Student", "firstName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [new PropertyRule("link")],
                [],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeFalse();
            result.HasErrors.Should().BeTrue();
            result.Failures.Should().HaveCount(1);
            result.Failures[0].Severity.Should().Be(ValidationSeverity.Error);
            result.Failures[0].MemberName.Should().Be("link");
            result.Failures[0].Message.Should().Contain("server-generated field");
            result.Failures[0].Message.Should().Contain("not profile-addressable");
        }

        [TestCase("id")]
        [TestCase("link")]
        [TestCase("_etag")]
        [TestCase("_lastModifiedDate")]
        public void Validate_should_return_error_for_each_server_generated_field_in_IncludeOnly_properties(
            string serverGeneratedFieldName
        )
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithProperties("Student", "firstName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [new PropertyRule(serverGeneratedFieldName)],
                [],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == serverGeneratedFieldName
                    && f.Message.Contains("server-generated field")
                    && f.Message.Contains("not profile-addressable")
                );
        }

        [TestCase("id")]
        [TestCase("link")]
        [TestCase("_etag")]
        [TestCase("_lastModifiedDate")]
        public void Validate_should_return_error_for_each_server_generated_field_in_ExcludeOnly_properties(
            string serverGeneratedFieldName
        )
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithProperties("Student", "firstName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var contentType = new ContentTypeDefinition(
                MemberSelection.ExcludeOnly,
                [new PropertyRule(serverGeneratedFieldName)],
                [],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeFalse();
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == serverGeneratedFieldName
                    && f.Message.Contains("server-generated field")
                    && f.Message.Contains("not profile-addressable")
                );
        }

        [Test]
        public void Validate_should_return_error_for_server_generated_field_as_object_rule_name()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithProperties("Student", "firstName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [new ObjectRule("link", MemberSelection.IncludeAll, null, null, null, null, null)],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "link"
                    && f.Message.Contains("server-generated field")
                );
        }

        [Test]
        public void Validate_should_return_error_for_server_generated_field_as_collection_rule_name()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithProperties("Student", "firstName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [],
                [new CollectionRule("link", MemberSelection.IncludeAll, null, null, null, null, null, null)],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "link"
                    && f.Message.Contains("server-generated field")
                );
        }

        [Test]
        public void Validate_should_return_error_for_server_generated_field_as_extension_rule_name()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithProperties("Student", "firstName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [],
                [],
                [new ExtensionRule("link", MemberSelection.IncludeAll, null, null, null, null)]
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "link"
                    && f.Message.Contains("server-generated field")
                );
        }

        [Test]
        public void Validate_should_succeed_for_profile_with_all_member_selection_modes()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);

            // Create comprehensive schema
            var addressProps = new JsonObject
            {
                ["street"] = new JsonObject { ["type"] = "string" },
                ["city"] = new JsonObject { ["type"] = "string" },
            };
            var properties = new JsonObject
            {
                ["firstName"] = new JsonObject { ["type"] = "string" },
                ["lastName"] = new JsonObject { ["type"] = "string" },
                ["email"] = new JsonObject { ["type"] = "string" },
                ["address"] = new JsonObject { ["type"] = "object", ["properties"] = addressProps },
            };
            var jsonSchemaForInsert = new JsonObject { ["type"] = "object", ["properties"] = properties };

            var builder = new ApiSchemaBuilder().WithStartProject().WithStartResource("Student");
            _apiSchemaDocuments = builder.WithEndResource().WithEndProject().ToApiSchemaDocuments();
            var projectSchemaNode = _apiSchemaDocuments
                .GetCoreProjectSchema()
                .FindResourceSchemaNodeByResourceName(new("Student"));
            if (projectSchemaNode is JsonObject resourceObj)
            {
                resourceObj["jsonSchemaForInsert"] = jsonSchemaForInsert;
                resourceObj["identityJsonPaths"] = new JsonArray { "$.firstName" };
            }
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            // Profile using all member selection modes correctly
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [new PropertyRule("firstName"), new PropertyRule("lastName")],
                [
                    new ObjectRule(
                        "address",
                        MemberSelection.ExcludeOnly,
                        null,
                        [new PropertyRule("city")], // Exclude city, include street
                        null,
                        null,
                        null
                    ),
                ],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeTrue();
            result.HasErrors.Should().BeFalse();
            result.Failures.Should().BeEmpty();
        }

        [Test]
        public void Validate_should_return_error_for_link_in_nested_object_rule_properties()
        {
            // Arrange — schema must contain schoolReference.schoolId so the failure
            // is the server-gen rule, not "object does not exist".
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithReferenceObject("Student", "schoolReference", "schoolId");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var schoolReferenceRule = new ObjectRule(
                Name: "schoolReference",
                MemberSelection: MemberSelection.IncludeOnly,
                LogicalSchema: null,
                Properties: [new PropertyRule("schoolId"), new PropertyRule("link")],
                NestedObjects: null,
                Collections: null,
                Extensions: null
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [schoolReferenceRule],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "schoolReference.link"
                    && f.Message.Contains("server-generated field")
                );
        }

        [Test]
        public void Validate_should_return_error_for_link_in_nested_collection_rule_properties()
        {
            // Arrange — schema has addresses[].streetAddress
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithCollection("Student", "addresses", "streetAddress");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var addressesRule = new CollectionRule(
                Name: "addresses",
                MemberSelection: MemberSelection.IncludeOnly,
                LogicalSchema: null,
                Properties: [new PropertyRule("link")],
                NestedObjects: null,
                NestedCollections: null,
                Extensions: null,
                ItemFilter: null
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [],
                [addressesRule],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "addresses[].link"
                    && f.Message.Contains("server-generated field")
                );
        }

        [Test]
        public void Validate_should_return_error_for_link_in_extension_rule_properties()
        {
            // Arrange — schema has _ext.sample.sampleField
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithExtension("Student", "sample", "sampleField");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var extensionRule = new ExtensionRule(
                Name: "sample",
                MemberSelection: MemberSelection.IncludeOnly,
                LogicalSchema: null,
                Properties: [new PropertyRule("link")],
                Objects: null,
                Collections: null
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [],
                [],
                [extensionRule]
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "_ext.sample.link"
                    && f.Message.Contains("server-generated field")
                );
        }

        [Test]
        public void Validate_should_resolve_mixed_case_extension_name_to_schema_key()
        {
            // Arrange — schema exposes the extension under the lower-case project key sample
            // while the profile authors it as Sample.
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithExtension("Student", "sample", "sampleField");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var extensionRule = new ExtensionRule(
                Name: "Sample",
                MemberSelection: MemberSelection.IncludeOnly,
                LogicalSchema: null,
                Properties: [new PropertyRule("sampleField")],
                Objects: null,
                Collections: null
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [],
                [],
                [extensionRule]
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert — Sample resolves to schema key sample, so there is no missing-extension failure.
            result.IsValid.Should().BeTrue();
            result.Failures.Should().BeEmpty();
        }

        [Test]
        public void Validate_should_error_for_unknown_extension_under_include_only_parent()
        {
            // Arrange — schema only has the sample extension, profile references an unknown one.
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithExtension("Student", "sample", "sampleField");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var extensionRule = new ExtensionRule(
                Name: "Nonexistent",
                MemberSelection: MemberSelection.IncludeAll,
                LogicalSchema: null,
                Properties: null,
                Objects: null,
                Collections: null
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [],
                [],
                [extensionRule]
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert — unknown extension under IncludeOnly is an error (profile is dropped at load).
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "_ext.Nonexistent"
                    && f.Message.Contains("does not exist")
                );
        }

        [Test]
        public void Validate_should_warn_for_unknown_extension_under_exclude_only_parent()
        {
            // Arrange — schema only has the sample extension, profile excludes an unknown one.
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithExtension("Student", "sample", "sampleField");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var extensionRule = new ExtensionRule(
                Name: "Nonexistent",
                MemberSelection: MemberSelection.IncludeAll,
                LogicalSchema: null,
                Properties: null,
                Objects: null,
                Collections: null
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.ExcludeOnly,
                [],
                [],
                [],
                [extensionRule]
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert — ExcludeOnly tolerates a missing reference: a warning is emitted (so the
            // profile still loads), and canonicalization drops the rule so no unresolved runtime
            // scope is created. This preserves the existing missing-reference contract.
            result.HasErrors.Should().BeFalse();
            result.HasWarnings.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Warning && f.MemberName == "_ext.Nonexistent"
                );
        }

        [TestCase(true, false, MemberSelection.IncludeAll)]
        [TestCase(false, false, MemberSelection.IncludeAll)]
        [TestCase(true, true, MemberSelection.IncludeAll)]
        [TestCase(false, true, MemberSelection.IncludeAll)]
        [TestCase(true, false, MemberSelection.IncludeOnly)]
        [TestCase(false, false, MemberSelection.IncludeOnly)]
        [TestCase(true, true, MemberSelection.IncludeOnly)]
        [TestCase(false, true, MemberSelection.IncludeOnly)]
        public void It_validates_members_of_a_known_extension_inside_a_selected_child(
            bool readable,
            bool collection,
            MemberSelection parentSelection
        )
        {
            _apiSchemaDocuments = collection
                ? CreateSchemaWithCollection("Student", "children", "childId")
                : CreateSchemaWithReferenceObject("Student", "children", "childId");
            var resource = _apiSchemaDocuments
                .GetCoreProjectSchema()
                .FindResourceSchemaNodeByResourceName(new("Student"))!;
            var childSchema = resource["jsonSchemaForInsert"]!["properties"]!["children"]!;
            var childProperties = (collection ? childSchema["items"] : childSchema)![
                "properties"
            ]!.AsObject();
            childProperties["_ext"] = JsonNode.Parse(
                """
                {"type":"object","properties":{"sample":{"type":"object","properties":{"known":{"type":"string"}}}}}
                """
            );
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var extension = new ExtensionRule(
                "sample",
                MemberSelection.IncludeOnly,
                null,
                [new PropertyRule("missing")],
                null,
                null
            );
            var contentType = new ContentTypeDefinition(
                parentSelection,
                [],
                collection
                    ? []
                    :
                    [
                        new ObjectRule(
                            "children",
                            MemberSelection.IncludeOnly,
                            null,
                            null,
                            null,
                            null,
                            [extension]
                        ),
                    ],
                collection
                    ?
                    [
                        new CollectionRule(
                            Name: "children",
                            MemberSelection: MemberSelection.IncludeOnly,
                            LogicalSchema: null,
                            Properties: null,
                            NestedObjects: null,
                            NestedCollections: null,
                            Extensions: [extension],
                            ItemFilter: null
                        ),
                    ]
                    : [],
                []
            );
            var profile = new ProfileDefinition(
                "NestedExtension",
                [
                    new ResourceProfile(
                        "Student",
                        null,
                        readable ? contentType : null,
                        readable ? null : contentType
                    ),
                ]
            );

            var result = new ProfileDataValidator(_logger).Validate(
                profile,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            result.IsValid.Should().BeFalse();
            result.HasWarnings.Should().BeFalse();
            var path = collection ? "children[]._ext.sample.missing" : "children._ext.sample.missing";
            var contentName = readable ? "read" : "write";
            result
                .Failures.Should()
                .Equal(
                    new ValidationFailure(
                        ValidationSeverity.Error,
                        "NestedExtension",
                        "Student",
                        path,
                        $"Property 'missing' in extension 'sample' ({contentName} content type) does not exist."
                    )
                );
        }

        [Test]
        public void It_reports_unknown_members_inside_each_selected_container(
            [Values("object", "collection", "extension")] string container,
            [Values("property", "object", "collection")] string missingKind,
            [Values(false, true)] bool readable,
            [Values(MemberSelection.IncludeAll, MemberSelection.IncludeOnly)] MemberSelection parentSelection
        )
        {
            _apiSchemaDocuments = container switch
            {
                "object" => CreateSchemaWithReferenceObject("Student", "children", "childId"),
                "collection" => CreateSchemaWithCollection("Student", "children", "childId"),
                "extension" => CreateSchemaWithExtension("Student", "sample", "childId"),
                _ => throw new ArgumentOutOfRangeException(nameof(container)),
            };
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);
            PropertyRule[] properties = missingKind == "property" ? [new("missing")] : [];
            ObjectRule[] objects =
                missingKind == "object"
                    ? [new("missing", MemberSelection.IncludeOnly, null, null, null, null, null)]
                    : [];
            CollectionRule[] collections =
                missingKind == "collection"
                    ? [new("missing", MemberSelection.IncludeOnly, null, null, null, null, null, null)]
                    : [];
            var contentType = new ContentTypeDefinition(
                parentSelection,
                [],
                container == "object"
                    ?
                    [
                        new ObjectRule(
                            "children",
                            MemberSelection.IncludeOnly,
                            null,
                            properties,
                            objects,
                            collections,
                            null
                        ),
                    ]
                    : [],
                container == "collection"
                    ?
                    [
                        new CollectionRule(
                            "children",
                            MemberSelection.IncludeOnly,
                            null,
                            properties,
                            objects,
                            collections,
                            null,
                            null
                        ),
                    ]
                    : [],
                container == "extension"
                    ?
                    [
                        new ExtensionRule(
                            "sample",
                            MemberSelection.IncludeOnly,
                            null,
                            properties,
                            objects,
                            collections
                        ),
                    ]
                    : []
            );
            var profile = new ProfileDefinition(
                "NestedMembers",
                [
                    new ResourceProfile(
                        "Student",
                        null,
                        readable ? contentType : null,
                        readable ? null : contentType
                    ),
                ]
            );

            var result = new ProfileDataValidator(_logger).Validate(
                profile,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            string prefix = container switch
            {
                "object" => "children.",
                "collection" => "children[].",
                _ => "_ext.sample.",
            };
            string memberLabel = missingKind switch
            {
                "property" => "Property",
                "object" => "Nested object",
                _ => "Collection",
            };
            var containerName = container == "extension" ? "sample" : "children";
            var contentName = readable ? "read" : "write";
            result.IsValid.Should().BeFalse();
            result.HasWarnings.Should().BeFalse();
            result
                .Failures.Should()
                .Equal(
                    new ValidationFailure(
                        ValidationSeverity.Error,
                        "NestedMembers",
                        "Student",
                        prefix + "missing",
                        $"{memberLabel} 'missing' in {container} '{containerName}' ({contentName} content type) does not exist."
                    )
                );
        }

        [Test]
        public void Validate_should_warn_for_unknown_extension_under_include_all_parent()
        {
            // Arrange — an IncludeAll extension under an IncludeAll parent must still be
            // existence-checked, because canonicalization would otherwise drop it silently.
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithExtension("Student", "sample", "sampleField");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var extensionRule = new ExtensionRule(
                Name: "DoesNotExist",
                MemberSelection: MemberSelection.IncludeAll,
                LogicalSchema: null,
                Properties: null,
                Objects: null,
                Collections: null
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeAll,
                [],
                [],
                [],
                [extensionRule]
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert — IncludeAll tolerates a missing reference: a warning (clear feedback)
            // rather than a silent drop, and the rule is dropped by canonicalization.
            result.HasErrors.Should().BeFalse();
            result.HasWarnings.Should().BeTrue();
            result
                .Failures.Should()
                .Contain(f =>
                    f.Severity == ValidationSeverity.Warning
                    && f.MemberName == "_ext.DoesNotExist"
                    && f.Message.Contains("does not exist")
                );
        }

        [Test]
        public void Validate_should_error_for_unknown_include_only_extension_under_include_all_parent()
        {
            // Arrange — an explicit IncludeOnly extension rule selects specific members of the
            // extension, so the extension must exist even under an IncludeAll parent. An unknown
            // such rule is an error and must not be downgraded to a warning the parent tolerates,
            // which would silently drop the explicit restriction.
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithExtension("Student", "sample", "sampleField");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var extensionRule = new ExtensionRule(
                Name: "Smaple",
                MemberSelection: MemberSelection.IncludeOnly,
                LogicalSchema: null,
                Properties: [new PropertyRule("sampleField")],
                Objects: null,
                Collections: null
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeAll,
                [],
                [],
                [],
                [extensionRule]
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert — error (profile rejected), not a warning that loads the profile with the
            // explicit IncludeOnly restriction silently dropped.
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .Contain(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "_ext.Smaple"
                    && f.Message.Contains("does not exist")
                );
        }

        [Test]
        public void Validate_should_report_unknown_extension_nested_in_include_all_object()
        {
            // Arrange — an unknown extension nested inside an IncludeAll object under an
            // IncludeAll parent. The member-selection validation short-circuits on IncludeAll,
            // so only the mode-independent unknown-extension pre-pass can surface this; without
            // it the rule would be dropped by canonicalization with no feedback.
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithReferenceObject("Student", "schoolReference", "schoolId");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var objectRule = new ObjectRule(
                Name: "schoolReference",
                MemberSelection: MemberSelection.IncludeAll,
                LogicalSchema: null,
                Properties: null,
                NestedObjects: null,
                Collections: null,
                Extensions:
                [
                    new ExtensionRule("DoesNotExist", MemberSelection.IncludeAll, null, null, null, null),
                ]
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeAll,
                Properties: [],
                Objects: [objectRule],
                Collections: [],
                Extensions: []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert — feedback is emitted (not silently dropped) with the nested rule's full
            // path; severity follows the enclosing IncludeAll object, so it is a warning.
            result
                .Failures.Should()
                .Contain(f =>
                    f.Severity == ValidationSeverity.Warning
                    && f.MemberName == "schoolReference._ext.DoesNotExist"
                    && f.Message.Contains("does not exist")
                );
        }

        [Test]
        public void Validate_should_report_unknown_extension_under_collection_item()
        {
            // Arrange — an unknown extension declared on a collection item. The collection-item
            // _ext has no such key, so canonicalization would drop the rule; the pre-pass must
            // report it (collections use their own traversal path).
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithCollection("Student", "studentPets", "petName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var collectionRule = new CollectionRule(
                Name: "studentPets",
                MemberSelection: MemberSelection.IncludeOnly,
                LogicalSchema: null,
                Properties: null,
                NestedObjects: null,
                NestedCollections: null,
                Extensions:
                [
                    new ExtensionRule("DoesNotExist", MemberSelection.IncludeAll, null, null, null, null),
                ],
                ItemFilter: null
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeAll,
                Properties: [],
                Objects: [],
                Collections: [collectionRule],
                Extensions: []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert — reported with the collection-item path; severity follows the IncludeOnly
            // collection, so it is an error.
            result
                .Failures.Should()
                .Contain(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "studentPets[]._ext.DoesNotExist"
                    && f.Message.Contains("does not exist")
                );
        }

        [Test]
        public void Validate_should_report_unknown_extension_inside_resolved_extension_object()
        {
            // Arrange — an unknown extension nested inside an object that lives within a resolved
            // extension (_ext.sample.petPreference._ext.DoesNotExist). Exercises the recursion
            // from the extension into its object children.
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithExtensionChildren("Student");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var nestedObject = new ObjectRule(
                Name: "petPreference",
                MemberSelection: MemberSelection.IncludeOnly,
                LogicalSchema: null,
                Properties: null,
                NestedObjects: null,
                Collections: null,
                Extensions:
                [
                    new ExtensionRule("DoesNotExist", MemberSelection.IncludeAll, null, null, null, null),
                ]
            );
            var sampleExtension = new ExtensionRule(
                Name: "sample",
                MemberSelection: MemberSelection.IncludeAll,
                LogicalSchema: null,
                Properties: null,
                Objects: [nestedObject],
                Collections: null
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeAll,
                [],
                [],
                [],
                [sampleExtension]
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert — reported with the full extension-child object path; severity follows the
            // IncludeOnly object, so it is an error.
            result
                .Failures.Should()
                .Contain(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "_ext.sample.petPreference._ext.DoesNotExist"
                    && f.Message.Contains("does not exist")
                );
        }

        [Test]
        public void Validate_should_report_unknown_extension_inside_resolved_extension_collection()
        {
            // Arrange — an unknown extension nested inside a collection within a resolved
            // extension (_ext.sample.pets[]._ext.DoesNotExist). Exercises the recursion from the
            // extension into its collection children.
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithExtensionChildren("Student");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var nestedCollection = new CollectionRule(
                Name: "pets",
                MemberSelection: MemberSelection.IncludeOnly,
                LogicalSchema: null,
                Properties: null,
                NestedObjects: null,
                NestedCollections: null,
                Extensions:
                [
                    new ExtensionRule("DoesNotExist", MemberSelection.IncludeAll, null, null, null, null),
                ],
                ItemFilter: null
            );
            var sampleExtension = new ExtensionRule(
                Name: "sample",
                MemberSelection: MemberSelection.IncludeAll,
                LogicalSchema: null,
                Properties: null,
                Objects: null,
                Collections: [nestedCollection]
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeAll,
                [],
                [],
                [],
                [sampleExtension]
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert — reported with the full extension-child collection path; severity follows
            // the IncludeOnly collection, so it is an error.
            result
                .Failures.Should()
                .Contain(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "_ext.sample.pets[]._ext.DoesNotExist"
                    && f.Message.Contains("does not exist")
                );
        }

        [Test]
        public void Validate_should_error_for_duplicate_extension_names_differing_only_by_case()
        {
            // Arrange — sample and Sample both resolve to the schema key sample and would
            // collapse to a duplicate key in ExtensionRulesByName at runtime.
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithExtension("Student", "sample", "sampleField");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var contentType = new ContentTypeDefinition(
                MemberSelection.ExcludeOnly,
                [],
                [],
                [],
                [
                    new ExtensionRule("sample", MemberSelection.IncludeAll, null, null, null, null),
                    new ExtensionRule("Sample", MemberSelection.IncludeAll, null, null, null, null),
                ]
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert — both resolve to schema key "sample", so the collision is rejected with an
            // error rather than throwing during navigation.
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .Contain(f =>
                    f.Severity == ValidationSeverity.Error && f.Message.Contains("collapse to the same key")
                );
        }

        [Test]
        public void Validate_should_warn_not_error_for_unresolved_case_variant_extensions_under_exclude_only()
        {
            // Arrange — Foo and foo are both unknown (schema only has sample). Neither resolves,
            // so canonicalization drops both; they must keep the ExcludeOnly missing-reference
            // contract (warnings) rather than be rejected as a duplicate collision.
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithExtension("Student", "sample", "sampleField");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var contentType = new ContentTypeDefinition(
                MemberSelection.ExcludeOnly,
                [],
                [],
                [],
                [
                    new ExtensionRule("Foo", MemberSelection.IncludeAll, null, null, null, null),
                    new ExtensionRule("foo", MemberSelection.IncludeAll, null, null, null, null),
                ]
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert — two missing-reference warnings (one per unresolved name), no error, and no
            // duplicate-collision failure.
            result.HasErrors.Should().BeFalse();
            result.HasWarnings.Should().BeTrue();
            result.Failures.Should().HaveCount(2);
            result.Failures.Should().OnlyContain(f => f.Severity == ValidationSeverity.Warning);
            result.Failures.Should().Contain(f => f.MemberName == "_ext.Foo");
            result.Failures.Should().Contain(f => f.MemberName == "_ext.foo");
            result.Failures.Should().NotContain(f => f.Message.Contains("collapse to the same key"));
        }

        [Test]
        public void It_reports_a_missing_ExcludeOnly_object_but_not_its_extensions()
        {
            // Arrange — an ExcludeOnly profile references an object absent from the schema, and
            // that object contains an IncludeOnly extension. The missing object is reported by
            // member-selection validation as an error; the extension pre-pass must not descend
            // into the missing object and report its nested extension as well.
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithProperties("Student", "firstName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var objectRule = new ObjectRule(
                Name: "nonexistentObject",
                MemberSelection: MemberSelection.ExcludeOnly,
                LogicalSchema: null,
                Properties: null,
                NestedObjects: null,
                Collections: null,
                Extensions:
                [
                    new ExtensionRule(
                        "X",
                        MemberSelection.IncludeOnly,
                        null,
                        [new PropertyRule("a")],
                        null,
                        null
                    ),
                ]
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.ExcludeOnly,
                Properties: [],
                Objects: [objectRule],
                Collections: [],
                Extensions: []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert — the profile is rejected for the missing object alone.
            result.IsValid.Should().BeFalse();
            result
                .Failures.Should()
                .ContainSingle()
                .Which.Should()
                .Match<ValidationFailure>(f =>
                    f.Severity == ValidationSeverity.Error && f.MemberName == "nonexistentObject"
                );
        }

        [Test]
        public void It_reports_a_missing_ExcludeOnly_collection_but_not_its_extensions()
        {
            // Arrange — same as the missing-object case, for a collection absent from the schema.
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithProperties("Student", "firstName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var collectionRule = new CollectionRule(
                Name: "nonexistentCollection",
                MemberSelection: MemberSelection.ExcludeOnly,
                LogicalSchema: null,
                Properties: null,
                NestedObjects: null,
                NestedCollections: null,
                Extensions:
                [
                    new ExtensionRule(
                        "X",
                        MemberSelection.IncludeOnly,
                        null,
                        [new PropertyRule("a")],
                        null,
                        null
                    ),
                ],
                ItemFilter: null
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.ExcludeOnly,
                Properties: [],
                Objects: [],
                Collections: [collectionRule],
                Extensions: []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert — the profile is rejected for the missing collection alone.
            result.IsValid.Should().BeFalse();
            result
                .Failures.Should()
                .ContainSingle()
                .Which.Should()
                .Match<ValidationFailure>(f =>
                    f.Severity == ValidationSeverity.Error && f.MemberName == "nonexistentCollection"
                );
        }

        [Test]
        public void Validate_should_resolve_extension_name_to_non_lowercase_schema_key()
        {
            // Arrange — schema key is camelCase sampleStaff (not all-lowercase). The canonical
            // key must come from the schema, so a differently-cased authored name resolves.
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithExtension("Student", "sampleStaff", "field");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var extensionRule = new ExtensionRule(
                Name: "samplestaff",
                MemberSelection: MemberSelection.IncludeAll,
                LogicalSchema: null,
                Properties: null,
                Objects: null,
                Collections: null
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.ExcludeOnly,
                [],
                [],
                [],
                [extensionRule]
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert — samplestaff resolves to schema key sampleStaff; no missing-extension failure.
            result.IsValid.Should().BeTrue();
            result.Failures.Should().BeEmpty();
        }

        [Test]
        public void Validate_should_return_error_for_nested_object_named_link()
        {
            // Arrange — schema has schoolReference.schoolId; profile defines a nested object named "link"
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithReferenceObject("Student", "schoolReference", "schoolId");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var nestedRule = new ObjectRule(
                Name: "link",
                MemberSelection: MemberSelection.IncludeAll,
                LogicalSchema: null,
                Properties: null,
                NestedObjects: null,
                Collections: null,
                Extensions: null
            );
            var schoolReferenceRule = new ObjectRule(
                Name: "schoolReference",
                MemberSelection: MemberSelection.IncludeOnly,
                LogicalSchema: null,
                Properties: [new PropertyRule("schoolId")],
                NestedObjects: [nestedRule],
                Collections: null,
                Extensions: null
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [schoolReferenceRule],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "schoolReference.link"
                    && f.Message.Contains("server-generated field")
                );
        }

        [Test]
        public void Validate_should_return_error_for_nested_collection_named_link()
        {
            // Arrange — schema has schoolReference.schoolId; profile defines a nested collection named "link"
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithReferenceObject("Student", "schoolReference", "schoolId");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var nestedCollectionNamedLink = new CollectionRule(
                Name: "link",
                MemberSelection: MemberSelection.IncludeAll,
                LogicalSchema: null,
                Properties: null,
                NestedObjects: null,
                NestedCollections: null,
                Extensions: null,
                ItemFilter: null
            );
            var schoolReferenceRule = new ObjectRule(
                Name: "schoolReference",
                MemberSelection: MemberSelection.IncludeOnly,
                LogicalSchema: null,
                Properties: [new PropertyRule("schoolId")],
                NestedObjects: null,
                Collections: [nestedCollectionNamedLink],
                Extensions: null
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [schoolReferenceRule],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "schoolReference.link"
                    && f.Message.Contains("server-generated field")
                );
        }

        [Test]
        public void Validate_link_in_IncludeOnly_produces_server_generated_error_not_does_not_exist_error()
        {
            // Arrange — schema intentionally omits "link"; if the server-gen check did
            // not run first, the validator would emit "Property 'link' does not exist".
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithProperties("Student", "firstName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [new PropertyRule("link")],
                [],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert — exactly one failure, the server-gen message
            result.Failures.Should().HaveCount(1);
            result.Failures[0].Message.Should().Contain("server-generated field");
            result.Failures[0].Message.Should().NotContain("does not exist");
        }

        [Test]
        public void Validate_should_succeed_for_profile_addressing_only_ordinary_schema_members()
        {
            // Arrange — profile references schoolReference.schoolId only.
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithReferenceObject("Student", "schoolReference", "schoolId");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var schoolReferenceRule = new ObjectRule(
                Name: "schoolReference",
                MemberSelection: MemberSelection.IncludeOnly,
                LogicalSchema: null,
                Properties: [new PropertyRule("schoolId")],
                NestedObjects: null,
                Collections: null,
                Extensions: null
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [schoolReferenceRule],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.IsValid.Should().BeTrue();
            result.HasErrors.Should().BeFalse();
            result.Failures.Should().BeEmpty();
        }

        [Test]
        public void Validate_IncludeAll_content_type_should_return_error_for_object_rule_named_link()
        {
            // Arrange — parent content type is IncludeAll; server-gen names are
            // not profile-addressable regardless of parent member selection.
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithProperties("Student", "firstName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeAll,
                [],
                [new ObjectRule("link", MemberSelection.IncludeAll, null, null, null, null, null)],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "link"
                    && f.Message.Contains("server-generated field")
                );
        }

        [Test]
        public void Validate_IncludeAll_content_type_should_return_error_for_collection_rule_named_link()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithProperties("Student", "firstName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeAll,
                [],
                [],
                [new CollectionRule("link", MemberSelection.IncludeAll, null, null, null, null, null, null)],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "link"
                    && f.Message.Contains("server-generated field")
                );
        }

        [Test]
        public void Validate_IncludeAll_content_type_should_return_error_for_extension_rule_named_link()
        {
            // Arrange
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithProperties("Student", "firstName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeAll,
                [],
                [],
                [],
                [new ExtensionRule("link", MemberSelection.IncludeAll, null, null, null, null)]
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "link"
                    && f.Message.Contains("server-generated field")
                );
        }

        [Test]
        public void Validate_should_return_error_for_link_in_object_rule_extensions()
        {
            // Arrange — ObjectRule.Extensions is populated by the parser and
            // consumed by both projectors; the validator must traverse it too.
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithReferenceObject("Student", "schoolReference", "schoolId");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var schoolReferenceRule = new ObjectRule(
                Name: "schoolReference",
                MemberSelection: MemberSelection.IncludeOnly,
                LogicalSchema: null,
                Properties: [new PropertyRule("schoolId")],
                NestedObjects: null,
                Collections: null,
                Extensions:
                [
                    new ExtensionRule(
                        Name: "link",
                        MemberSelection: MemberSelection.IncludeAll,
                        LogicalSchema: null,
                        Properties: null,
                        Objects: null,
                        Collections: null
                    ),
                ]
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [schoolReferenceRule],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "schoolReference.link"
                    && f.Message.Contains("server-generated field")
                );
        }

        [Test]
        public void Validate_should_return_error_for_link_in_collection_rule_nested_collections()
        {
            // Arrange — CollectionRule.NestedCollections is populated by the
            // parser and consumed by both projectors; the validator must
            // traverse it too.
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithCollection("Student", "addresses", "streetAddress");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var addressesRule = new CollectionRule(
                Name: "addresses",
                MemberSelection: MemberSelection.IncludeOnly,
                LogicalSchema: null,
                Properties: [new PropertyRule("streetAddress")],
                NestedObjects: null,
                NestedCollections:
                [
                    new CollectionRule(
                        Name: "link",
                        MemberSelection: MemberSelection.IncludeAll,
                        LogicalSchema: null,
                        Properties: null,
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: null
                    ),
                ],
                Extensions: null,
                ItemFilter: null
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [],
                [addressesRule],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "addresses[].link"
                    && f.Message.Contains("server-generated field")
                );
        }

        [Test]
        public void Validate_should_return_error_for_link_in_collection_rule_extensions()
        {
            // Arrange — CollectionRule.Extensions is populated by the parser
            // and consumed by both projectors; the validator must traverse it.
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithCollection("Student", "addresses", "streetAddress");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var addressesRule = new CollectionRule(
                Name: "addresses",
                MemberSelection: MemberSelection.IncludeOnly,
                LogicalSchema: null,
                Properties: [new PropertyRule("streetAddress")],
                NestedObjects: null,
                NestedCollections: null,
                Extensions:
                [
                    new ExtensionRule(
                        Name: "link",
                        MemberSelection: MemberSelection.IncludeAll,
                        LogicalSchema: null,
                        Properties: null,
                        Objects: null,
                        Collections: null
                    ),
                ],
                ItemFilter: null
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [],
                [addressesRule],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "addresses[].link"
                    && f.Message.Contains("server-generated field")
                );
        }

        [TestCase("id")]
        [TestCase("link")]
        [TestCase("_etag")]
        [TestCase("_lastModifiedDate")]
        public void Validate_IncludeAll_content_type_should_return_error_for_property_rule_named_server_gen(
            string serverGeneratedFieldName
        )
        {
            // Arrange — top-level IncludeAll with a Property naming a server-generated
            // field. The dispatched IncludeAll path does not look at Properties, so the
            // server-gen rejection has to come from the recursive name pre-pass.
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithProperties("Student", "firstName");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeAll,
                [new PropertyRule(serverGeneratedFieldName)],
                [],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == serverGeneratedFieldName
                    && f.Message.Contains("server-generated field")
                );
        }

        [Test]
        public void Validate_IncludeAll_object_rule_should_return_error_for_child_property_named_link()
        {
            // Arrange — IncludeAll object containing an explicit Property("link").
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithReferenceObject("Student", "schoolReference", "schoolId");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var schoolReferenceRule = new ObjectRule(
                Name: "schoolReference",
                MemberSelection: MemberSelection.IncludeAll,
                LogicalSchema: null,
                Properties: [new PropertyRule("link")],
                NestedObjects: null,
                Collections: null,
                Extensions: null
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [schoolReferenceRule],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "schoolReference.link"
                    && f.Message.Contains("server-generated field")
                );
        }

        [Test]
        public void Validate_IncludeAll_object_rule_should_return_error_for_child_nested_object_named_link()
        {
            // Arrange — IncludeAll object containing an explicit nested Object("link").
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithReferenceObject("Student", "schoolReference", "schoolId");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var schoolReferenceRule = new ObjectRule(
                Name: "schoolReference",
                MemberSelection: MemberSelection.IncludeAll,
                LogicalSchema: null,
                Properties: null,
                NestedObjects:
                [
                    new ObjectRule("link", MemberSelection.IncludeAll, null, null, null, null, null),
                ],
                Collections: null,
                Extensions: null
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [schoolReferenceRule],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "schoolReference.link"
                    && f.Message.Contains("server-generated field")
                );
        }

        [Test]
        public void Validate_IncludeAll_object_rule_should_return_error_for_child_collection_named_link()
        {
            // Arrange — IncludeAll object containing an explicit Collection("link").
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithReferenceObject("Student", "schoolReference", "schoolId");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var schoolReferenceRule = new ObjectRule(
                Name: "schoolReference",
                MemberSelection: MemberSelection.IncludeAll,
                LogicalSchema: null,
                Properties: null,
                NestedObjects: null,
                Collections:
                [
                    new CollectionRule(
                        "link",
                        MemberSelection.IncludeAll,
                        null,
                        null,
                        null,
                        null,
                        null,
                        null
                    ),
                ],
                Extensions: null
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [schoolReferenceRule],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "schoolReference.link"
                    && f.Message.Contains("server-generated field")
                );
        }

        [Test]
        public void Validate_IncludeAll_object_rule_should_return_error_for_child_extension_named_link()
        {
            // Arrange — IncludeAll object containing an explicit Extension("link").
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithReferenceObject("Student", "schoolReference", "schoolId");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var schoolReferenceRule = new ObjectRule(
                Name: "schoolReference",
                MemberSelection: MemberSelection.IncludeAll,
                LogicalSchema: null,
                Properties: null,
                NestedObjects: null,
                Collections: null,
                Extensions: [new ExtensionRule("link", MemberSelection.IncludeAll, null, null, null, null)]
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [schoolReferenceRule],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "schoolReference.link"
                    && f.Message.Contains("server-generated field")
                );
        }

        [Test]
        public void Validate_IncludeAll_collection_rule_should_return_error_for_child_property_named_link()
        {
            // Arrange — IncludeAll collection containing an explicit Property("link") on its items.
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithCollection("Student", "addresses", "streetAddress");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var addressesRule = new CollectionRule(
                Name: "addresses",
                MemberSelection: MemberSelection.IncludeAll,
                LogicalSchema: null,
                Properties: [new PropertyRule("link")],
                NestedObjects: null,
                NestedCollections: null,
                Extensions: null,
                ItemFilter: null
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [],
                [addressesRule],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "addresses[].link"
                    && f.Message.Contains("server-generated field")
                );
        }

        [Test]
        public void Validate_IncludeAll_extension_rule_should_return_error_for_child_property_named_link()
        {
            // Arrange — IncludeAll extension containing an explicit Property("link").
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithExtension("Student", "sample", "sampleField");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var sampleExtensionRule = new ExtensionRule(
                Name: "sample",
                MemberSelection: MemberSelection.IncludeAll,
                LogicalSchema: null,
                Properties: [new PropertyRule("link")],
                Objects: null,
                Collections: null
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [],
                [],
                [sampleExtensionRule]
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "_ext.sample.link"
                    && f.Message.Contains("server-generated field")
                );
        }

        [Test]
        public void Validate_extension_inside_object_should_report_full_enclosing_path_for_link_property()
        {
            // Arrange — Object("schoolReference") -> Extension("sample") -> Property("link").
            // Failure path must preserve the enclosing object prefix and surface as
            // "schoolReference._ext.sample.link", not "_ext.sample.link".
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithReferenceObject("Student", "schoolReference", "schoolId");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var schoolReferenceRule = new ObjectRule(
                Name: "schoolReference",
                MemberSelection: MemberSelection.IncludeOnly,
                LogicalSchema: null,
                Properties: [new PropertyRule("schoolId")],
                NestedObjects: null,
                Collections: null,
                Extensions:
                [
                    new ExtensionRule(
                        Name: "sample",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("link")],
                        Objects: null,
                        Collections: null
                    ),
                ]
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [schoolReferenceRule],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert — server-gen failure carries the full path.
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "schoolReference._ext.sample.link"
                    && f.Message.Contains("server-generated field")
                );
        }

        [TestCase("id")]
        [TestCase("link")]
        [TestCase("_etag")]
        [TestCase("_lastModifiedDate")]
        public void Validate_should_return_error_for_item_filter_property_named_server_gen(
            string serverGeneratedFieldName
        )
        {
            // Arrange — root collection rule whose ItemFilter selects a
            // server-generated field. The parser accepts any propertyName, so
            // the namespace contract has to be enforced by the validator.
            var validator = new ProfileDataValidator(_logger);
            _apiSchemaDocuments = CreateSchemaWithCollection("Student", "addresses", "streetAddress");
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var addressesRule = new CollectionRule(
                Name: "addresses",
                MemberSelection: MemberSelection.IncludeAll,
                LogicalSchema: null,
                Properties: null,
                NestedObjects: null,
                NestedCollections: null,
                Extensions: null,
                ItemFilter: new CollectionItemFilter(
                    serverGeneratedFieldName,
                    FilterMode.IncludeOnly,
                    ["uri://ed-fi.org/AddressTypeDescriptor#Home"]
                )
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [],
                [addressesRule],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert
            result.HasErrors.Should().BeTrue();
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == $"addresses[].{serverGeneratedFieldName}"
                    && f.Message.Contains("server-generated field")
                );
        }

        [Test]
        public void Validate_should_return_error_for_item_filter_property_on_nested_collection()
        {
            // Arrange — Object("schoolReference") -> Collection("addresses")
            // with an ItemFilter.PropertyName of "link". Failure path must
            // preserve the enclosing object prefix. The schema declares
            // schoolReference.{ schoolId, addresses[].streetAddress } so the
            // only failure surfaced is the server-generated one.
            var validator = new ProfileDataValidator(_logger);
            var addressesSchema = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["streetAddress"] = new JsonObject { ["type"] = "string" },
                    },
                },
            };
            var schoolReferenceSchema = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["schoolId"] = new JsonObject { ["type"] = "string" },
                    ["addresses"] = addressesSchema,
                },
            };
            var jsonSchemaForInsert = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { ["schoolReference"] = schoolReferenceSchema },
            };
            _apiSchemaDocuments = new ApiSchemaBuilder()
                .WithStartProject()
                .WithStartResource("Student")
                .WithEndResource()
                .WithEndProject()
                .ToApiSchemaDocuments();
            var studentNode =
                _apiSchemaDocuments
                    .GetCoreProjectSchema()
                    .FindResourceSchemaNodeByResourceName(new("Student")) as JsonObject;
            studentNode!["jsonSchemaForInsert"] = jsonSchemaForInsert;
            studentNode["identityJsonPaths"] = new JsonArray { "$.schoolReference.schoolId" };
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(_apiSchemaDocuments);

            var addressesRule = new CollectionRule(
                Name: "addresses",
                MemberSelection: MemberSelection.IncludeAll,
                LogicalSchema: null,
                Properties: null,
                NestedObjects: null,
                NestedCollections: null,
                Extensions: null,
                ItemFilter: new CollectionItemFilter(
                    "link",
                    FilterMode.IncludeOnly,
                    ["uri://ed-fi.org/AddressTypeDescriptor#Home"]
                )
            );
            var schoolReferenceRule = new ObjectRule(
                Name: "schoolReference",
                MemberSelection: MemberSelection.IncludeOnly,
                LogicalSchema: null,
                Properties: [new PropertyRule("schoolId")],
                NestedObjects: null,
                Collections: [addressesRule],
                Extensions: null
            );
            var contentType = new ContentTypeDefinition(
                MemberSelection.IncludeOnly,
                [],
                [schoolReferenceRule],
                [],
                []
            );
            var resourceProfile = new ResourceProfile("Student", null, contentType, null);
            var profileDefinition = new ProfileDefinition("TestProfile", [resourceProfile]);

            // Act
            var result = validator.Validate(
                profileDefinition,
                _effectiveApiSchemaProvider,
                TestProfileCollectionItemKeys.For(_effectiveApiSchemaProvider)
            );

            // Assert — exactly one failure: the server-generated item filter.
            result.HasErrors.Should().BeTrue();
            result.Failures.Should().HaveCount(1);
            result
                .Failures.Should()
                .ContainSingle(f =>
                    f.Severity == ValidationSeverity.Error
                    && f.MemberName == "schoolReference.addresses[].link"
                    && f.Message.Contains("server-generated field")
                );
        }
    }

    /// <summary>
    /// ExcludeOnly rules the ODS/API rejects at load time (DMS-1703): a rule that names a member
    /// the resource does not have, or that excludes an identity member, is an error at any level.
    /// </summary>
    public class Given_ExcludeOnly_rules_the_ODS_API_rejects
    {
        // School: schoolId is an identity member; localEducationAgencyReference holds one too.
        // addresses is a collection, webSite a scalar, and parent an object holding both kinds.
        private const string SchoolSchema = """
            { "type": "object", "properties": {
                "schoolId": { "type": "integer" },
                "webSite": { "type": "string" },
                "localEducationAgencyReference": { "type": "object", "properties": {
                    "localEducationAgencyId": { "type": "integer" } } },
                "addresses": { "type": "array", "items": { "type": "object", "properties": {
                    "city": { "type": "string" },
                    "zoneReference": { "type": "object", "properties": {
                        "zoneId": { "type": "integer" } } },
                    "periods": { "type": "array", "items": { "type": "object",
                        "properties": { "beginDate": { "type": "string" } } } } } } },
                "keys": { "type": "array", "items": { "type": "object", "properties": {
                    "keyCode": { "type": "string" } } } },
                "assessments": { "type": "array", "items": { "type": "object", "properties": {
                    "note": { "type": "string" },
                    "assessmentReference": { "type": "object", "properties": {
                        "assessmentIdentifier": { "type": "string" } } } } } },
                "classPeriods": { "type": "array", "items": { "type": "object", "properties": {
                    "note": { "type": "string" },
                    "classPeriodReference": { "type": "object", "properties": {
                        "classPeriodName": { "type": "string" },
                        "schoolId": { "type": "integer" } } } } } },
                "programs": { "type": "array", "items": { "type": "object", "properties": {
                    "programReference": { "type": "object", "properties": {
                        "programName": { "type": "string" } } },
                    "staffReference": { "type": "object", "properties": {
                        "staffUniqueId": { "type": "string" } } } } } },
                "parent": { "type": "object", "properties": {
                    "note": { "type": "string" },
                    "rows": { "type": "array", "items": { "type": "object",
                        "properties": { "known": { "type": "string" } } } },
                    "parentReference": { "type": "object", "properties": {
                        "parentId": { "type": "integer" } } } } }
            } }
            """;

        private static readonly string[] _identityPaths =
        [
            "$.schoolId",
            "$.localEducationAgencyReference.localEducationAgencyId",
            "$.keys[*].keyCode",
            "$.parent.parentReference.parentId",
        ];

        private IEffectiveApiSchemaProvider _effectiveApiSchemaProvider = null!;
        private ProfileCollectionItemKeys _collectionItemKeys = null!;

        [SetUp]
        public void Setup()
        {
            var apiSchemaDocuments = new ApiSchemaBuilder()
                .WithStartProject()
                .WithStartResource("School")
                .WithEndResource()
                .WithEndProject()
                .ToApiSchemaDocuments();
            var resourceNode = (JsonObject)
                apiSchemaDocuments
                    .GetCoreProjectSchema()
                    .FindResourceSchemaNodeByResourceName(new("School"))!;
            resourceNode["jsonSchemaForInsert"] = JsonNode.Parse(SchoolSchema);
            resourceNode["identityJsonPaths"] = new JsonArray([
                .. _identityPaths.Select(path => (JsonNode)JsonValue.Create(path)),
            ]);
            _effectiveApiSchemaProvider = A.Fake<IEffectiveApiSchemaProvider>();
            A.CallTo(() => _effectiveApiSchemaProvider.Documents).Returns(apiSchemaDocuments);

            // The collection item keys as the compiled relational model resolves them: addresses
            // items are keyed by city and each address's periods by beginDate; assessments items by
            // the identifier in their assessmentReference; classPeriods items, which have no
            // uniqueness constraint, by the identity of their one reference. programs and keys have
            // none here, and addresses is not keyed by its zoneReference.
            _collectionItemKeys = TestProfileCollectionItemKeys.For(
                apiSchemaDocuments,
                ("School", "$.addresses[].city"),
                ("School", "$.addresses[].periods[].beginDate"),
                ("School", "$.assessments[].assessmentReference.assessmentIdentifier"),
                ("School", "$.classPeriods[].classPeriodReference.classPeriodName"),
                ("School", "$.classPeriods[].classPeriodReference.schoolId")
            );
        }

        private ProfileValidationResult Validate(ContentTypeDefinition content, bool writable = false) =>
            new ProfileDataValidator(A.Fake<ILogger<ProfileDataValidator>>()).Validate(
                new ProfileDefinition(
                    "Repro",
                    [
                        new ResourceProfile(
                            "School",
                            null,
                            writable ? null : content,
                            writable ? content : null
                        ),
                    ]
                ),
                _effectiveApiSchemaProvider,
                _collectionItemKeys
            );

        private static ContentTypeDefinition ExcludeOnly(
            IReadOnlyList<PropertyRule>? properties = null,
            IReadOnlyList<ObjectRule>? objects = null,
            IReadOnlyList<CollectionRule>? collections = null
        ) => new(MemberSelection.ExcludeOnly, properties ?? [], objects ?? [], collections ?? [], []);

        private static ContentTypeDefinition IncludeAll(
            IReadOnlyList<ObjectRule>? objects = null,
            IReadOnlyList<CollectionRule>? collections = null
        ) => new(MemberSelection.IncludeAll, [], objects ?? [], collections ?? [], []);

        private static ObjectRule Object(
            string name,
            MemberSelection memberSelection = MemberSelection.IncludeAll,
            IReadOnlyList<PropertyRule>? properties = null,
            IReadOnlyList<ObjectRule>? objects = null,
            IReadOnlyList<CollectionRule>? collections = null
        ) => new(name, memberSelection, null, properties, objects, collections, null);

        private static CollectionRule Collection(
            string name,
            MemberSelection memberSelection = MemberSelection.IncludeAll,
            IReadOnlyList<PropertyRule>? properties = null,
            IReadOnlyList<CollectionRule>? collections = null,
            IReadOnlyList<ObjectRule>? objects = null
        ) => new(name, memberSelection, null, properties, objects, collections, null, null);

        private static void ShouldRejectFor(ProfileValidationResult result, string memberName, string message)
        {
            result.IsValid.Should().BeFalse();
            result
                .Failures.Should()
                .ContainSingle()
                .Which.Should()
                .BeEquivalentTo(
                    new ValidationFailure(ValidationSeverity.Error, "Repro", "School", memberName, message)
                );
        }

        [TestCase(false)]
        [TestCase(true)]
        public void It_rejects_an_unknown_collection_with_its_own_IncludeAll_rule(bool writable)
        {
            string contentType = writable ? "write" : "read";

            var result = Validate(ExcludeOnly(collections: [Collection("NoSuchCollection")]), writable);

            ShouldRejectFor(
                result,
                "NoSuchCollection",
                $"Collection 'NoSuchCollection' in {contentType} content type does not exist in resource 'School'."
            );
        }

        [Test]
        public void It_rejects_an_unknown_object()
        {
            var result = Validate(ExcludeOnly(objects: [Object("NoSuchObject")]));

            ShouldRejectFor(
                result,
                "NoSuchObject",
                "Object 'NoSuchObject' in read content type does not exist in resource 'School'."
            );
        }

        [Test]
        public void It_rejects_an_unknown_collection_inside_an_ExcludeOnly_collection()
        {
            var result = Validate(
                IncludeAll(
                    collections:
                    [
                        Collection(
                            "addresses",
                            MemberSelection.ExcludeOnly,
                            collections: [Collection("NoSuchCollection")]
                        ),
                    ]
                )
            );

            ShouldRejectFor(
                result,
                "addresses[].NoSuchCollection",
                "Collection 'NoSuchCollection' in collection 'addresses' (read content type) does not exist."
            );
        }

        [Test]
        public void It_rejects_a_property_rule_naming_a_reference_that_holds_an_identity_member()
        {
            var result = Validate(
                ExcludeOnly(properties: [new PropertyRule("localEducationAgencyReference")])
            );

            ShouldRejectFor(
                result,
                "localEducationAgencyReference",
                "Property 'localEducationAgencyReference' in read content type ExcludeOnly is an identity member and cannot be excluded."
            );
        }

        [Test]
        public void It_rejects_a_listed_object_that_holds_an_identity_member()
        {
            var result = Validate(ExcludeOnly(objects: [Object("localEducationAgencyReference")]));

            ShouldRejectFor(
                result,
                "localEducationAgencyReference",
                "Object 'localEducationAgencyReference' in read content type ExcludeOnly contains an identity member and cannot be excluded."
            );
        }

        [Test]
        public void It_rejects_a_listed_collection_that_holds_an_identity_member()
        {
            var result = Validate(ExcludeOnly(collections: [Collection("keys")]));

            ShouldRejectFor(
                result,
                "keys",
                "Collection 'keys' in read content type ExcludeOnly contains an identity member and cannot be excluded."
            );
        }

        [Test]
        public void It_rejects_a_nested_listed_object_that_holds_an_identity_member()
        {
            var result = Validate(
                IncludeAll(
                    objects:
                    [
                        Object("parent", MemberSelection.ExcludeOnly, objects: [Object("parentReference")]),
                    ]
                )
            );

            ShouldRejectFor(
                result,
                "parent.parentReference",
                "Nested object 'parentReference' in object 'parent' (read content type) ExcludeOnly contains an identity member and cannot be excluded."
            );
        }

        [Test]
        public void It_rejects_an_identity_property_inside_an_ExcludeOnly_collection()
        {
            var result = Validate(
                IncludeAll(
                    collections:
                    [
                        Collection(
                            "keys",
                            MemberSelection.ExcludeOnly,
                            properties: [new PropertyRule("keyCode")]
                        ),
                    ]
                )
            );

            ShouldRejectFor(
                result,
                "keys[].keyCode",
                "Property 'keyCode' in collection 'keys' (read content type) is an identity member and cannot be excluded."
            );
        }

        [Test]
        public void It_accepts_members_that_exist_and_hold_no_identity_member()
        {
            var result = Validate(
                ExcludeOnly(
                    properties: [new PropertyRule("webSite")],
                    collections:
                    [
                        Collection(
                            "addresses",
                            MemberSelection.ExcludeOnly,
                            collections: [Collection("periods")]
                        ),
                    ]
                )
            );

            result.Failures.Should().BeEmpty();
            result.IsValid.Should().BeTrue();
        }

        [Test]
        public void It_accepts_an_ExcludeOnly_object_listing_members_that_hold_no_identity_member()
        {
            // parent itself holds an identity member, so only its own ExcludeOnly rule may list
            // members; listing parent under an ExcludeOnly parent would exclude it in full.
            var result = Validate(
                IncludeAll(
                    objects:
                    [
                        Object(
                            "parent",
                            MemberSelection.ExcludeOnly,
                            properties: [new PropertyRule("note")],
                            collections: [Collection("rows")]
                        ),
                    ]
                )
            );

            result.Failures.Should().BeEmpty();
            result.IsValid.Should().BeTrue();
        }

        [TestCase("NoSuchCollection", "does not exist in resource 'School'")]
        [TestCase("webSite", "is not a collection in resource 'School'")]
        public void It_rejects_a_collection_rule_that_does_not_resolve_under_an_IncludeAll_root(
            string name,
            string reason
        )
        {
            var result = Validate(IncludeAll(collections: [Collection(name)]), writable: true);

            ShouldRejectFor(result, name, $"Collection '{name}' in write content type {reason}.");
        }

        [Test]
        public void It_rejects_an_ExcludeOnly_rule_beneath_a_nested_IncludeAll_collection()
        {
            var result = Validate(
                IncludeAll(
                    collections:
                    [
                        Collection(
                            "addresses",
                            collections:
                            [
                                Collection(
                                    "periods",
                                    MemberSelection.ExcludeOnly,
                                    properties: [new PropertyRule("NoSuchProperty")]
                                ),
                            ]
                        ),
                    ]
                )
            );

            ShouldRejectFor(
                result,
                "addresses[].periods[].NoSuchProperty",
                "Property 'NoSuchProperty' in collection 'periods' (read content type) does not exist."
            );
        }

        [Test]
        public void It_still_ignores_Property_rules_of_an_IncludeAll_rule()
        {
            var result = Validate(
                IncludeAll(
                    objects: [Object("parent", properties: [new PropertyRule("NoSuchProperty")])],
                    collections: [Collection("addresses", properties: [new PropertyRule("NoSuchProperty")])]
                )
            );

            result.Failures.Should().BeEmpty();
            result.IsValid.Should().BeTrue();
        }

        [TestCase(MemberSelection.ExcludeOnly)]
        [TestCase(MemberSelection.IncludeOnly)]
        public void It_rejects_a_collection_rule_naming_a_member_that_is_not_a_collection(
            MemberSelection memberSelection
        )
        {
            var content = new ContentTypeDefinition(memberSelection, [], [], [Collection("webSite")], []);

            var result = Validate(content);

            ShouldRejectFor(
                result,
                "webSite",
                "Collection 'webSite' in read content type is not a collection in resource 'School'."
            );
        }

        [TestCase(MemberSelection.ExcludeOnly)]
        [TestCase(MemberSelection.IncludeOnly)]
        public void It_rejects_an_object_rule_naming_a_member_that_is_not_an_object(
            MemberSelection memberSelection
        )
        {
            var content = new ContentTypeDefinition(memberSelection, [], [Object("addresses")], [], []);

            var result = Validate(content);

            ShouldRejectFor(
                result,
                "addresses",
                "Object 'addresses' in read content type is not an object in resource 'School'."
            );
        }

        [Test]
        public void It_rejects_a_nested_collection_rule_naming_a_member_that_is_not_a_collection()
        {
            var result = Validate(
                IncludeAll(
                    objects:
                    [
                        Object("parent", MemberSelection.ExcludeOnly, collections: [Collection("note")]),
                    ]
                )
            );

            ShouldRejectFor(
                result,
                "parent.note",
                "Collection 'note' in object 'parent' (read content type) is not a collection."
            );
        }

        private static void ShouldRejectExcludedItemKey(ProfileValidationResult result, string memberName)
        {
            result.IsValid.Should().BeFalse();
            result
                .Failures.Should()
                .ContainSingle()
                .Which.Should()
                .Match<ValidationFailure>(failure =>
                    failure.Severity == ValidationSeverity.Error
                    && failure.MemberName == memberName
                    && failure.Message.Contains("identity member")
                );
        }

        [Test]
        public void It_rejects_a_collection_rule_that_excludes_its_item_key()
        {
            var result = Validate(
                IncludeAll(
                    collections:
                    [
                        Collection(
                            "addresses",
                            MemberSelection.ExcludeOnly,
                            properties: [new PropertyRule("city")]
                        ),
                    ]
                ),
                writable: true
            );

            ShouldRejectExcludedItemKey(result, "addresses[].city");
        }

        [Test]
        public void It_rejects_a_collection_rule_that_excludes_the_object_holding_its_item_key()
        {
            var result = Validate(
                IncludeAll(
                    collections:
                    [
                        Collection(
                            "assessments",
                            MemberSelection.ExcludeOnly,
                            objects: [Object("assessmentReference")]
                        ),
                    ]
                ),
                writable: true
            );

            ShouldRejectExcludedItemKey(result, "assessments[].assessmentReference");
        }

        [Test]
        public void It_rejects_an_object_rule_that_excludes_an_item_key_inside_it()
        {
            var result = Validate(
                IncludeAll(
                    collections:
                    [
                        Collection(
                            "assessments",
                            objects:
                            [
                                Object(
                                    "assessmentReference",
                                    MemberSelection.ExcludeOnly,
                                    properties: [new PropertyRule("assessmentIdentifier")]
                                ),
                            ]
                        ),
                    ]
                ),
                writable: true
            );

            ShouldRejectExcludedItemKey(result, "assessments[].assessmentReference.assessmentIdentifier");
        }

        [Test]
        public void It_rejects_a_nested_collection_rule_that_excludes_its_item_key()
        {
            var result = Validate(
                IncludeAll(
                    collections:
                    [
                        Collection(
                            "addresses",
                            collections:
                            [
                                Collection(
                                    "periods",
                                    MemberSelection.ExcludeOnly,
                                    properties: [new PropertyRule("beginDate")]
                                ),
                            ]
                        ),
                    ]
                )
            );

            ShouldRejectExcludedItemKey(result, "addresses[].periods[].beginDate");
        }

        [Test]
        public void It_accepts_excluding_a_whole_collection_whose_items_have_keys()
        {
            Validate(
                IncludeAll(
                    collections:
                    [
                        Collection(
                            "addresses",
                            MemberSelection.ExcludeOnly,
                            collections: [Collection("periods")]
                        ),
                    ]
                )
            )
                .Failures.Should()
                .BeEmpty();

            Validate(ExcludeOnly(collections: [Collection("addresses"), Collection("assessments")]))
                .Failures.Should()
                .BeEmpty();
        }

        [Test]
        public void It_accepts_an_IncludeOnly_collection_rule_that_leaves_out_its_item_key()
        {
            var result = Validate(
                IncludeAll(
                    collections:
                    [
                        Collection(
                            "assessments",
                            MemberSelection.IncludeOnly,
                            properties: [new PropertyRule("note")]
                        ),
                    ]
                ),
                writable: true
            );

            result.Failures.Should().BeEmpty();
        }

        [Test]
        public void It_rejects_a_collection_rule_that_excludes_the_reference_keying_its_items()
        {
            var asObject = Validate(
                IncludeAll(
                    collections:
                    [
                        Collection(
                            "classPeriods",
                            MemberSelection.ExcludeOnly,
                            objects: [Object("classPeriodReference")]
                        ),
                    ]
                ),
                writable: true
            );
            var asProperty = Validate(
                IncludeAll(
                    collections:
                    [
                        Collection(
                            "classPeriods",
                            MemberSelection.ExcludeOnly,
                            properties: [new PropertyRule("classPeriodReference")]
                        ),
                    ]
                )
            );

            ShouldRejectExcludedItemKey(asObject, "classPeriods[].classPeriodReference");
            ShouldRejectExcludedItemKey(asProperty, "classPeriods[].classPeriodReference");
        }

        [Test]
        public void It_rejects_an_object_rule_that_excludes_a_reference_derived_item_key()
        {
            var result = Validate(
                IncludeAll(
                    collections:
                    [
                        Collection(
                            "classPeriods",
                            objects:
                            [
                                Object(
                                    "classPeriodReference",
                                    MemberSelection.ExcludeOnly,
                                    properties: [new PropertyRule("schoolId")]
                                ),
                            ]
                        ),
                    ]
                ),
                writable: true
            );

            ShouldRejectExcludedItemKey(result, "classPeriods[].classPeriodReference.schoolId");
        }

        [Test]
        public void It_accepts_excluding_a_reference_that_does_not_key_its_items()
        {
            // programs items hold two references, so neither keys them; addresses items are
            // keyed by city, not by their zoneReference.
            Validate(
                IncludeAll(
                    collections:
                    [
                        Collection(
                            "programs",
                            MemberSelection.ExcludeOnly,
                            objects: [Object("programReference")]
                        ),
                        Collection(
                            "addresses",
                            MemberSelection.ExcludeOnly,
                            objects: [Object("zoneReference")]
                        ),
                    ]
                ),
                writable: true
            )
                .Failures.Should()
                .BeEmpty();
        }

        [Test]
        public void It_accepts_excluding_a_whole_collection_keyed_by_its_reference()
        {
            Validate(ExcludeOnly(collections: [Collection("classPeriods")]), writable: true)
                .Failures.Should()
                .BeEmpty();
            Validate(
                IncludeAll(
                    collections:
                    [
                        Collection(
                            "classPeriods",
                            MemberSelection.ExcludeOnly,
                            properties: [new PropertyRule("note")]
                        ),
                    ]
                ),
                writable: true
            )
                .Failures.Should()
                .BeEmpty();
        }
    }

    /// <summary>
    /// Every resource in the API schema is part of the compiled relational model. A resource the
    /// model lacks has no known collection keys, so its profile is rejected rather than loaded
    /// without key validation.
    /// </summary>
    [TestFixture]
    public class Given_A_Resource_Missing_From_The_Compiled_Model : ProfileDataValidatorTests
    {
        [Test]
        public void It_rejects_the_profile()
        {
            var apiSchemaDocuments = new ApiSchemaBuilder()
                .WithStartProject()
                .WithStartResource("School")
                .WithEndResource()
                .WithEndProject()
                .ToApiSchemaDocuments();
            var effectiveApiSchemaProvider = A.Fake<IEffectiveApiSchemaProvider>();
            A.CallTo(() => effectiveApiSchemaProvider.Documents).Returns(apiSchemaDocuments);
            var definition = new ProfileDefinition(
                "Repro",
                [
                    new ResourceProfile(
                        "School",
                        null,
                        new ContentTypeDefinition(MemberSelection.IncludeAll, [], [], [], []),
                        null
                    ),
                ]
            );

            var result = new ProfileDataValidator(A.Fake<ILogger<ProfileDataValidator>>()).Validate(
                definition,
                effectiveApiSchemaProvider,
                ProfileCollectionItemKeys.From(
                    new Dictionary<QualifiedResourceName, IReadOnlyList<CollectionItemKeyPath>>()
                )
            );

            result
                .Failures.Should()
                .ContainSingle()
                .Which.Should()
                .BeEquivalentTo(
                    new ValidationFailure(
                        ValidationSeverity.Error,
                        "Repro",
                        "School",
                        null,
                        "Resource 'School' does not exist in the compiled relational model."
                    )
                );
        }
    }

    /// <summary>
    /// A collection of descriptor URIs has scalar items keyed by their own value. A rule naming the
    /// collection validates against the compiled model's keys, with no named members inside its
    /// items, and a rule of the wrong kind or for an absent item member is still an error.
    /// Definitions here are parsed but not canonicalized, so wrong-kind rules reach validation.
    /// </summary>
    [TestFixture]
    public class Given_A_Scalar_Descriptor_Array_In_The_Compiled_Model : ProfileDataValidatorTests
    {
        private ProfileCollectionItemKeys _keys = null!;

        [SetUp]
        public async Task Setup()
        {
            var compiler = ScalarDescriptorArrayKeyFixture.CreateRuntimeCompiler();
            _keys = ProfileCollectionItemKeys.FromModel(
                (await compiler.CompileAsync(compiler.GetCurrentKey(), CancellationToken.None)).Model
            );
        }

        [TestCase("ExcludeOnly", "IncludeAll")]
        [TestCase("ExcludeOnly", "ExcludeOnly")]
        [TestCase("IncludeOnly", "IncludeAll")]
        [TestCase("IncludeOnly", "IncludeOnly")]
        public void It_accepts_a_rule_for_the_collection(string parentSelection, string collectionSelection)
        {
            Validate(
                $"""
                <ReadContentType memberSelection="{parentSelection}">
                    <Collection name="gradeLevelDescriptors" memberSelection="{collectionSelection}"/>
                </ReadContentType>
                <WriteContentType memberSelection="{parentSelection}">
                    <Collection name="gradeLevelDescriptors" memberSelection="{collectionSelection}"/>
                </WriteContentType>
                """
            )
                .Failures.Should()
                .BeEmpty();
        }

        [Test]
        public void It_rejects_a_member_rule_inside_the_scalar_items()
        {
            Validate(
                """
                <WriteContentType memberSelection="IncludeAll">
                    <Collection name="gradeLevelDescriptors" memberSelection="ExcludeOnly">
                        <Property name="codeValue"/>
                    </Collection>
                </WriteContentType>
                """
            )
                .Failures.Should()
                .ContainSingle()
                .Which.Should()
                .Match<ValidationFailure>(failure =>
                    failure.Severity == ValidationSeverity.Error
                    && failure.Message.Contains("'codeValue'")
                    && failure.Message.Contains("does not exist")
                );
        }

        [Test]
        public void It_warns_of_an_extension_rule_inside_the_scalar_items()
        {
            Validate(
                """
                <ReadContentType memberSelection="IncludeAll">
                    <Collection name="gradeLevelDescriptors" memberSelection="IncludeAll">
                        <Extension name="sample" memberSelection="IncludeAll"/>
                    </Collection>
                </ReadContentType>
                """
            )
                .Failures.Select(failure => $"{failure.Severity}: {failure.Message}")
                .Should()
                .Equal(
                    "Warning: Extension 'sample' in read content type does not exist in resource 'School'."
                );
        }

        [Test]
        public void It_rejects_an_object_rule_naming_the_collection()
        {
            Validate(
                """
                <ReadContentType memberSelection="ExcludeOnly">
                    <Object name="gradeLevelDescriptors" memberSelection="IncludeAll"/>
                </ReadContentType>
                """
            )
                .Failures.Should()
                .ContainSingle()
                .Which.Message.Should()
                .Be(
                    "Object 'gradeLevelDescriptors' in read content type is not an object in resource 'School'."
                );
        }

        [Test]
        public void It_rejects_a_collection_rule_naming_a_scalar_property()
        {
            Validate(
                """
                <ReadContentType memberSelection="ExcludeOnly">
                    <Collection name="nameOfInstitution" memberSelection="IncludeAll"/>
                </ReadContentType>
                """
            )
                .Failures.Should()
                .ContainSingle()
                .Which.Message.Should()
                .Be(
                    "Collection 'nameOfInstitution' in read content type is not a collection in resource 'School'."
                );
        }

        private ProfileValidationResult Validate(string contentTypes)
        {
            ProfileDefinition definition = ProfileDefinitionParser
                .Parse(
                    $"""
                    <Profile name="ScalarArray">
                        <Resource name="School">{contentTypes}</Resource>
                    </Profile>
                    """
                )
                .Definition!;

            return new ProfileDataValidator(A.Fake<ILogger<ProfileDataValidator>>()).Validate(
                definition,
                ScalarDescriptorArrayKeyFixture.CreateEffectiveApiSchemaProvider(),
                _keys
            );
        }
    }
}
