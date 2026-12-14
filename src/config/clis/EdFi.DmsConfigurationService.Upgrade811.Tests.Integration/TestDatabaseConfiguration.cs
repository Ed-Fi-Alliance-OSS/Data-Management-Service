// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

internal static class TestDatabaseConfiguration
{
    internal static string AdminConnectionString(DatabaseProvider provider) =>
        AdminConnectionString(provider, Environment.GetEnvironmentVariable);

    internal static string AdminConnectionString(
        DatabaseProvider provider,
        Func<string, string?> readVariable
    )
    {
        var variable =
            provider == DatabaseProvider.Postgresql
                ? "ConnectionStrings__PostgresAdmin"
                : "ConnectionStrings__MssqlAdmin";
        var settings = readVariable(variable);
        if (!string.IsNullOrWhiteSpace(settings))
        {
            return settings;
        }

        var message = $"Set {variable} for disposable upgrade databases.";
        if (string.Equals(readVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase))
        {
            throw new AssertionException(message);
        }

        throw new IgnoreException(message);
    }
}
