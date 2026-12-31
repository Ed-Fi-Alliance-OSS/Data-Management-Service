// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("EdFi.DataManagementService.Backend.Plans.Tests.Unit")]
[assembly: InternalsVisibleTo("EdFi.DataManagementService.Backend.Tests.Unit")]
[assembly: InternalsVisibleTo("EdFi.DataManagementService.Backend")]
[assembly: InternalsVisibleTo("EdFi.DataManagementService.Backend.Mssql")]
[assembly: InternalsVisibleTo("EdFi.DataManagementService.Backend.Postgresql.Tests.Integration")]
[assembly: InternalsVisibleTo("EdFi.DataManagementService.Backend.Mssql.Tests.Integration")]

// Lets FakeItEasy's Castle proxy generator fake the internal dialect interfaces from the test
// assemblies above, as EdFi.DataManagementService.Backend and .Core already allow.
[assembly: InternalsVisibleTo("DynamicProxyGenAssembly2")]
