// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace EdFi.DmsConfigurationService.Backend.Tests.Unit.DataStoreProvisioning.Packaging;

/// <summary>
/// What <see cref="TestTemplatePackageBuilder.Build"/> wrote to a catalog directory and the values a test
/// asserts against: the package and
/// the artifact bytes and hashes it was built from.
/// </summary>
public sealed record TestTemplatePackage(
    string PackagePath,
    string PackageId,
    string PackageVersion,
    string PackageSha256,
    byte[] ArtifactBytes,
    string ArtifactSha256,
    string ArtifactFileName
);
