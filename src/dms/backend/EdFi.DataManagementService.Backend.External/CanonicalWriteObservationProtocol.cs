// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace EdFi.DataManagementService.Backend.External;

public static class CanonicalWriteObservationProtocol
{
    public const int Version = 1;
    public const string SessionContextKey = "edfi.dms.canonical_write";
    public const string MessageNamespace = "DMS1017|";
    public const string MessagePrefix = MessageNamespace + "1|";
}
