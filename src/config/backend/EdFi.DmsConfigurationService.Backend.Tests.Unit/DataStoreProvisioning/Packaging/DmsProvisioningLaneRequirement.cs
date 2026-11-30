// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Diagnostics.CodeAnalysis;

namespace EdFi.DmsConfigurationService.Backend.Tests.Unit.DataStoreProvisioning.Packaging;

/// <summary>
/// Missing settings skip a fixture locally and fail it under GitHub Actions. The
/// <c>run-dms-provisioning-integration-tests</c> (PostgreSQL) and
/// <c>run-dms-provisioning-integration-tests-mssql</c> (SQL Server) jobs run
/// <c>DmsProvisioning</c> while excluding <c>DmsProvisioningCrossEngine</c>. The
/// <c>run-dms-provisioning-integration-tests-cross-engine</c> job runs the cross-engine
/// category with both providers' inputs. Other CI test runs exclude provisioning fixtures.
/// </summary>
public static class DmsProvisioningLaneRequirement
{
    /// <summary>
    /// Marks fixtures that need both engines' lane inputs (a second engine's package or admin server). They stay in
    /// <c>DmsProvisioning</c>, which keeps every other lane from running them, and the single-engine provisioning
    /// lanes exclude this category. Only the <c>run-dms-provisioning-integration-tests-cross-engine</c> job runs it.
    /// </summary>
    public const string CrossEngineCategory = "DmsProvisioningCrossEngine";

    public static bool IsGitHubActions =>
        string.Equals(
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS"),
            "true",
            StringComparison.OrdinalIgnoreCase
        );

    /// <summary>Skips the fixture locally; fails it under GitHub Actions. Never returns.</summary>
    [DoesNotReturn]
    public static void SkipLocallyOrFailInCi(string reason)
    {
        if (IsGitHubActions)
        {
            Assert.Fail($"{reason} The DMS provisioning lane must export it under GitHub Actions.");
        }

        Assert.Ignore(reason);
    }
}
