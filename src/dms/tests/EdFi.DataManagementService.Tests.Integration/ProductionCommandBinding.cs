// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using EdFi.DataManagementService.Backend;

namespace EdFi.DataManagementService.Tests.Integration;

/// <summary>
/// Gives the tracked-index benchmark production's own binding of a <see cref="RelationalCommand"/>, so a
/// statement it measures has the parameter types a request would send.
/// </summary>
internal static class ProductionCommandBinding
{
    public static DbCommand CreateCommand(
        DbConnection connection,
        DbTransaction transaction,
        RelationalCommand command
    ) => SessionRelationalCommandFactory.CreateCommand(connection, transaction, command);
}
