// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace EdFi.DataManagementService.Core.External.Backend;

/// <summary>
/// The bounded database failure class behind a retryable write conflict. It is a diagnostic label
/// only and never affects retry eligibility.
/// </summary>
public enum WriteConflictCause
{
    /// <summary>
    /// The conflict was not raised by a classified database failure.
    /// </summary>
    Unspecified,

    /// <summary>
    /// The transaction was chosen as a deadlock victim.
    /// </summary>
    Deadlock,

    /// <summary>
    /// A serialization, snapshot-update, or isolation validation failure.
    /// </summary>
    SerializationFailure,

    /// <summary>
    /// A lock request timed out or the lock was not available.
    /// </summary>
    LockTimeout,
}
