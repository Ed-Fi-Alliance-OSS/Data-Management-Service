// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Security.Cryptography;
using System.Text.Json;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Results;

/// <param name="Path">Relative to the directory of the run, with forward slashes.</param>
/// <param name="Bytes">Its size.</param>
/// <param name="Sha256">The hash of its bytes.</param>
internal sealed record PerfTrackedIndexFile(string Path, long Bytes, string Sha256);

/// <summary>
/// What the gates say of one configuration. An index needs all three, in every configuration.
/// </summary>
/// <param name="Writes">The write gate.</param>
/// <param name="Reads">The read gates.</param>
/// <param name="ReadFailures">Every read gate that failed. The files of the shapes have the numbers.</param>
/// <param name="StoragePassed">The storage gate.</param>
/// <param name="StorageCeilingPercent">Its ceiling.</param>
/// <param name="Storage">What each table grows by.</param>
internal sealed record PerfTrackedIndexRunDecision(
    PerfWriteStatus Writes,
    PerfReadStatus Reads,
    IReadOnlyList<PerfReadGateFailure> ReadFailures,
    bool StoragePassed,
    int StorageCeilingPercent,
    IReadOnlyList<PerfTrackedTableStorage> Storage
);

/// <summary>
/// The last file of a run, which makes a package of the others.
/// </summary>
/// <param name="Format">Tells the file from any other.</param>
/// <param name="Version">The layout of the package.</param>
/// <param name="RunId">The run, as every one of its files names it.</param>
/// <param name="Configuration">The one configuration that was measured.</param>
/// <param name="Scale">The plan: <c>full</c>, or <c>smoke</c>, which is not evidence.</param>
/// <param name="CompletedAt">When the last shape was done and the databases were checked again.</param>
/// <param name="Decision">The gates of a full run. Always null for a smoke run.</param>
/// <param name="Files">Every other file of the package.</param>
internal sealed record PerfTrackedIndexManifest(
    string Format,
    int Version,
    string RunId,
    PerfReadConfiguration Configuration,
    string Scale,
    DateTimeOffset CompletedAt,
    PerfTrackedIndexRunDecision? Decision,
    IReadOnlyList<PerfTrackedIndexFile> Files
);

/// <summary>
/// The directory of one run. It is named <c>&lt;run&gt;.incomplete</c> until every file of the plan is there
/// and was verified, and stays so when anything goes wrong. A finished one is never replaced.
/// </summary>
internal sealed class PerfTrackedIndexPackage
{
    private const string Format = "tracked-change-index-run";
    private const int Version = 1;
    private const string SetupFile = "setup.json";
    private const string ManifestFile = "manifest.json";

    private readonly PerfTrackedIndexPlan _plan;
    private readonly PerfReadConfiguration _configuration;
    private readonly string _finalDirectory;

    private PerfTrackedIndexPackage(
        PerfTrackedIndexPlan plan,
        PerfReadConfiguration configuration,
        string resultsDirectory,
        string runId
    )
    {
        _plan = plan;
        _configuration = configuration;
        _finalDirectory = Path.Combine(resultsDirectory, runId);
        RunId = runId;
        WorkingDirectory = $"{_finalDirectory}.incomplete";
    }

    public string RunId { get; }

    /// <summary>
    /// Where the files go while the run lasts.
    /// </summary>
    public string WorkingDirectory { get; }

    /// <summary>
    /// What the run is doing, for the record of a failure.
    /// </summary>
    public string Stage { get; set; } = "setup";

    public static PerfTrackedIndexPackage Create(PerfTrackedIndexRunSettings settings)
    {
        string runId = string.Join(
            '-',
            "tracked-index",
            settings.Configuration.ArtifactName(),
            settings.Plan.Scale,
            DateTimeOffset.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'"),
            Guid.NewGuid().ToString("N")[..8]
        );
        PerfTrackedIndexPackage package = new(
            settings.Plan,
            settings.Configuration,
            settings.ResultsDirectory,
            runId
        );
        Directory.CreateDirectory(package.WorkingDirectory);
        return package;
    }

    /// <summary>
    /// Pins what everything else in the package depends on. A full run on code that is not committed or on
    /// data that is too small ends here, before it measures.
    /// </summary>
    public Task WriteSetupAsync(PerfTrackedIndexSetup setup)
    {
        RequireSetup(setup, RunId, _configuration, _plan);
        return WriteAsync(SetupFile, setup.Serialize());
    }

    /// <summary>
    /// Adds how the inserts into one table were prepared.
    /// </summary>
    public Task WriteWriteSetupAsync<T>(string resourceName, T setup) =>
        WriteAsync(
            WriteSetupFile(_configuration, resourceName),
            JsonSerializer.Serialize(setup, PerfShapeArtifact.IndentedJson)
        );

    /// <summary>
    /// Leaves the kind of failure beside what was measured until then. This directory is for whoever ran it:
    /// it is not evidence and not meant to be published. The caller rethrows the failure, so one that cannot
    /// be written here is not lost.
    /// </summary>
    public void RecordFailure(Exception failure)
    {
        try
        {
            File.WriteAllText(
                Path.Combine(WorkingDirectory, "failure.json"),
                JsonSerializer.Serialize(
                    new { Stage, Causes = PerfFailureCause.Of(failure) },
                    PerfShapeArtifact.IndentedJson
                ),
                PerfShapeArtifact.Utf8
            );
        }
        catch (Exception unwritten) when (unwritten is IOException or UnauthorizedAccessException)
        {
            // A full disk is one of the reasons a run fails.
        }
    }

    /// <summary>
    /// Writes the manifest, verifies the package as any reader would, and only then gives it its name.
    /// </summary>
    /// <returns>The directory of the finished package.</returns>
    public async Task<string> CompleteAsync(PerfTrackedIndexRunDecision? decision)
    {
        List<PerfTrackedIndexFile> files = [];
        foreach (string file in FilesOf(_plan, _configuration))
        {
            files.Add(await DescribeAsync(WorkingDirectory, file));
        }

        PerfTrackedIndexManifest manifest = new(
            Format,
            Version,
            RunId,
            _configuration,
            _plan.Scale,
            DateTimeOffset.UtcNow,
            decision,
            files
        );
        await WriteAsync(ManifestFile, JsonSerializer.Serialize(manifest, PerfShapeArtifact.IndentedJson));
        await VerifyAsync(WorkingDirectory);
        Directory.Move(WorkingDirectory, _finalDirectory);
        return _finalDirectory;
    }

    /// <summary>
    /// Reads the manifest of a finished package and holds the setup, the set of files and their hashes to it.
    /// It opens no shape and decides nothing again. <see cref="PerfShapeArtifact"/> does that for one shape,
    /// given its statement.
    /// </summary>
    public static async Task<PerfTrackedIndexManifest> ReadAsync(string directory)
    {
        PerfTrackedIndexManifest manifest = await VerifyAsync(directory);
        return Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)) == manifest.RunId
            ? manifest
            : throw Refused(directory, $"it is not named '{manifest.RunId}', as a finished one is");
    }

    /// <summary>
    /// Identifies a package, because its manifest has the hash of every other file.
    /// </summary>
    public static async Task<string> HashManifestAsync(string directory) =>
        (await DescribeAsync(directory, ManifestFile)).Sha256;

    /// <summary>
    /// The setup of a package that <see cref="ReadAsync"/> accepted.
    /// </summary>
    public static async Task<PerfTrackedIndexSetup> ReadSetupAsync(string directory) =>
        PerfTrackedIndexSetup.Parse(await File.ReadAllTextAsync(Path.Combine(directory, SetupFile)));

    /// <summary>
    /// How the inserts into one table were prepared, from a package that <see cref="ReadAsync"/> accepted.
    /// </summary>
    public static async Task<PerfTrackedChangeWriteSetup> ReadWriteSetupAsync(
        string directory,
        PerfReadConfiguration configuration,
        string resourceName
    )
    {
        string file = WriteSetupFile(configuration, resourceName);
        try
        {
            return JsonSerializer.Deserialize<PerfTrackedChangeWriteSetup>(
                await File.ReadAllTextAsync(Path.Combine(directory, file)),
                PerfShapeArtifact.IndentedJson
            ) ?? throw Refused(directory, $"'{file}' is empty");
        }
        catch (JsonException damage)
        {
            throw Refused(directory, $"'{file}' cannot be read: {damage.Message}");
        }
    }

    private static async Task<PerfTrackedIndexManifest> VerifyAsync(string directory)
    {
        PerfTrackedIndexManifest manifest = await ReadManifestAsync(directory);
        if (
            PerfTrackedIndexPlan.Find(manifest.Scale) is not { } plan
            || !PerfReadConfiguration.All.Contains(manifest.Configuration)
        )
        {
            throw Refused(directory, $"nothing is measured as {manifest.Scale} in {manifest.Configuration}");
        }

        if (plan.IsFull != manifest.Decision is not null)
        {
            throw Refused(directory, "a full run has a decision and a smoke run has none");
        }

        IReadOnlyList<string> expected = FilesOf(plan, manifest.Configuration);
        if (!manifest.Files.Select(file => file.Path).SequenceEqual(expected))
        {
            throw Refused(directory, $"its manifest does not list the files of a {plan.Scale} run");
        }

        string[] unexpected =
        [
            .. Directory
                .EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(directory, path).Replace('\\', '/'))
                .Except(expected)
                .Where(path => path != ManifestFile)
                .Order(StringComparer.Ordinal),
        ];
        if (unexpected.Length > 0)
        {
            throw Refused(directory, $"it also holds {string.Join(", ", unexpected)}");
        }

        foreach (PerfTrackedIndexFile file in manifest.Files)
        {
            if (await DescribeAsync(directory, file.Path) != file)
            {
                throw Refused(directory, $"'{file.Path}' is not the file its manifest describes");
            }
        }

        RequireSetup(await ReadSetupAsync(directory), manifest.RunId, manifest.Configuration, plan);
        return manifest;
    }

    private static async Task<PerfTrackedIndexManifest> ReadManifestAsync(string directory)
    {
        string path = Path.Combine(directory, ManifestFile);
        if (!File.Exists(path))
        {
            throw Refused(directory, "it has no manifest");
        }

        string json = await File.ReadAllTextAsync(path);
        PerfTrackedIndexManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<PerfTrackedIndexManifest>(
                json,
                PerfShapeArtifact.IndentedJson
            );
        }
        catch (JsonException damage)
        {
            throw Refused(directory, $"its manifest cannot be read: {damage.Message}");
        }

        // Written again it must be the same text, which also covers the values that are computed.
        return
            manifest is { Format: Format, Version: Version }
            && JsonSerializer.Serialize(manifest, PerfShapeArtifact.IndentedJson) == json
            ? manifest
            : throw Refused(directory, $"its manifest is not one of version {Version}");
    }

    private static void RequireSetup(
        PerfTrackedIndexSetup setup,
        string runId,
        PerfReadConfiguration configuration,
        PerfTrackedIndexPlan plan
    )
    {
        if (setup.RunId != runId || setup.Configuration != configuration || setup.Data.Scale != plan.Scale)
        {
            throw new PerfObservationException(
                $"The setup is of {setup.RunId}, {setup.Configuration} and {setup.Data.Scale} data, not of "
                    + $"{runId}, {configuration} and {plan.Scale} data."
            );
        }

        if (!plan.IsFull)
        {
            return;
        }

        setup.Code.RequireCommitted();
        if (setup.Data.FloorFailures.Count > 0)
        {
            throw new PerfObservationException(
                $"The data cannot decide an index: {string.Join(" ", setup.Data.FloorFailures)}"
            );
        }
    }

    /// <summary>
    /// Every file of a finished run but the manifest: the setup, then the shapes in the order they run.
    /// </summary>
    private static IReadOnlyList<string> FilesOf(
        PerfTrackedIndexPlan plan,
        PerfReadConfiguration configuration
    ) =>
        [
            SetupFile,
            .. plan
                .Writes.Select(shape => shape.ResourceName)
                .Distinct()
                .Select(resourceName => WriteSetupFile(configuration, resourceName)),
            .. plan
                .Writes.Select(shape => shape.Id)
                .Concat(plan.Reads)
                .Select(shapeId => PerfShapeArtifact.FileOf(configuration, shapeId)),
        ];

    private static string WriteSetupFile(PerfReadConfiguration configuration, string resourceName) =>
        $"{configuration.ArtifactName()}/write-setup-{resourceName}.json";

    private async Task WriteAsync(string file, string text)
    {
        string path = Path.Combine(WorkingDirectory, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write);
        await stream.WriteAsync(PerfShapeArtifact.Utf8.GetBytes(text));
        stream.Flush(flushToDisk: true);
    }

    private static async Task<PerfTrackedIndexFile> DescribeAsync(string directory, string file)
    {
        string path = Path.Combine(directory, file);
        if (!File.Exists(path))
        {
            throw Refused(directory, $"'{file}' is missing");
        }

        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read);
        return new PerfTrackedIndexFile(
            file,
            stream.Length,
            Convert.ToHexStringLower(await SHA256.HashDataAsync(stream))
        );
    }

    private static PerfObservationException Refused(string directory, string reason) =>
        new($"'{directory}' is not a finished run: {reason}.");
}
