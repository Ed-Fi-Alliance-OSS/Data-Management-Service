// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;

/// <summary>
/// What a baseline database is provisioned from, derived from the sources without a database.
/// </summary>
/// <param name="Schema">The effective schema.</param>
/// <param name="MappingSet">The mapping its statements are compiled with.</param>
/// <param name="Ddl">The strict DDL.</param>
/// <param name="DdlSha256">The hash of that DDL.</param>
internal sealed record PerfTrackedChangeIndexSchema(
    EffectiveSchemaSet Schema,
    MappingSet MappingSet,
    string Ddl,
    string DdlSha256
)
{
    public static PerfTrackedChangeIndexSchema Derive(PerfProvider provider)
    {
        EffectiveSchemaSet schema = EffectiveSchemaFixtureLoader.LoadFromFixtureDirectory(
            FixturePathResolver.ResolveRepositoryRelativePath(
                AppContext.BaseDirectory,
                PerfTrackedChangeIndexInputs.BaselineFixtureDirectory
            )
        );
        (DerivedRelationalModelSet modelSet, string ddl) = DdlPipelineHelpers.BuildDdlForDialect(
            schema,
            provider == PerfProvider.Postgresql ? SqlDialect.Pgsql : SqlDialect.Mssql,
            strict: true
        );
        string baselineSha256 = PerfTrackedChangeIndexInputs.ComputeSha256(
            PerfTrackedChangeIndexInputs.SelectBaselineObjects(ddl)
        );
        if (baselineSha256 != PerfTrackedChangeIndexInputs.BaselineObjectsSha256(provider))
        {
            throw new InvalidOperationException("The generated DDL is not the pinned baseline.");
        }

        return new(
            schema,
            new MappingSetCompiler().Compile(modelSet),
            ddl,
            PerfTrackedChangeIndexInputs.ComputeSha256([ddl])
        );
    }
}
