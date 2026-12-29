// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

/// <summary>
/// What an open connection shows of the server at its other end.
/// </summary>
/// <param name="Host">The host the client connected to.</param>
/// <param name="Port">The port the client connected to.</param>
/// <param name="ServerPort">The port the server listens on in its container.</param>
/// <param name="HostName">The name of the machine the server says it runs on.</param>
/// <param name="DataDirectories">
/// Every directory in which the server says it keeps data or logs, of all databases.
/// </param>
internal sealed record PerfMeasuredEndpoint(
    string Host,
    int Port,
    int ServerPort,
    string HostName,
    IReadOnlyList<string> DataDirectories
)
{
    public static async Task<PerfMeasuredEndpoint> ReadAsync(DbConnection connection)
    {
        await using DbCommand command = connection.CreateCommand();
        // Every directory ends with a slash, and a file has its name behind it.
        command.CommandText =
            connection is NpgsqlConnection
                ? """
                    SELECT btrim(pg_read_file('/etc/hostname'), E'\n'), current_setting('data_directory') || '/'
                    UNION ALL
                    SELECT '', pg_tablespace_location(oid) || '/'
                    FROM pg_tablespace WHERE pg_tablespace_location(oid) <> '';
                    """
                : """
                    SELECT CAST(SERVERPROPERTY('MachineName') AS nvarchar(128)),
                        CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(260))
                    UNION ALL
                    SELECT '', CAST(SERVERPROPERTY('InstanceDefaultLogPath') AS nvarchar(260))
                    UNION ALL
                    SELECT '', physical_name FROM sys.master_files;
                    """;
        string hostName = "";
        SortedSet<string> directories = new(StringComparer.Ordinal);
        await using DbDataReader reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            // Only one row has the name, and it can be any.
            hostName += reader.GetString(0);
            string path = reader.GetString(1);
            directories.Add(path[..path.LastIndexOf('/')]);
        }

        if (connection is NpgsqlConnection npgsql)
        {
            return new(npgsql.Host ?? "", npgsql.Port, 5432, hostName, [.. directories]);
        }

        string[] source = ((SqlConnection)connection).DataSource.Split(',');
        int port = source.Length == 2 ? int.Parse(source[1], CultureInfo.InvariantCulture) : 1433;
        return new(source[0], port, 1433, hostName, [.. directories]);
    }
}

/// <summary>
/// The container that was measured, as Docker describes it and the server confirms.
/// </summary>
/// <param name="Image">The image reference it was started from, which includes the digest.</param>
/// <param name="Architecture">The platform of the image, where Docker tells it.</param>
/// <param name="DataVolume">Where the plain local volume with all data and logs is mounted.</param>
/// <param name="StorageDriver">Docker's storage driver.</param>
/// <param name="MemoryLimitBytes">Its memory limit, zero for none.</param>
/// <param name="NanoCpuLimit">Its CPU limit in billionths, zero for none.</param>
/// <param name="ShmSizeBytes">The size of its shared memory.</param>
/// <param name="DockerMemoryBytes">The memory of the machine Docker runs on, which can be virtual.</param>
/// <param name="DockerCpus">The CPUs of that machine.</param>
/// <param name="DockerVersion">The version of the Docker engine.</param>
internal sealed partial record PerfMeasuredContainer(
    string Image,
    string? Architecture,
    string DataVolume,
    string StorageDriver,
    long MemoryLimitBytes,
    long NanoCpuLimit,
    long ShmSizeBytes,
    long DockerMemoryBytes,
    int DockerCpus,
    string DockerVersion
)
{
    [JsonIgnore]
    public string ImageTag => Image[..Image.IndexOf('@', StringComparison.Ordinal)];

    [JsonIgnore]
    public string ImageDigest => Image[(Image.IndexOf('@', StringComparison.Ordinal) + 1)..];

    /// <summary>
    /// Holds the server at the other end of a connection to be the named container.
    /// </summary>
    public static async Task<PerfMeasuredContainer> InspectAsync(string name, DbConnection connection)
    {
        if (!DockerName().IsMatch(name))
        {
            throw new PerfObservationException($"'{name}' is not the name of a container.");
        }

        return Read(
            PerfProcess.Run("docker", $"container inspect {name}", AppContext.BaseDirectory),
            PerfProcess.Run("docker", "info --format \"{{json .}}\"", AppContext.BaseDirectory),
            // The number of options tells whether it is a plain volume. They can hold credentials themselves.
            volume =>
                PerfProcess
                    .Run(
                        "docker",
                        $"volume inspect --format \"{{{{.Driver}}}} {{{{len .Options}}}}\" {volume}",
                        AppContext.BaseDirectory
                    )
                    .Trim(),
            await PerfMeasuredEndpoint.ReadAsync(connection)
        );
    }

    /// <param name="inspectJson">
    /// Docker's description. It holds the container's environment and so its password, which nothing may
    /// repeat.
    /// </param>
    /// <param name="infoJson">Docker's description of itself.</param>
    /// <param name="describeVolume">Returns the driver of a volume and its number of options.</param>
    /// <param name="endpoint">What the connection shows.</param>
    internal static PerfMeasuredContainer Read(
        string inspectJson,
        string infoJson,
        Func<string, string> describeVolume,
        PerfMeasuredEndpoint endpoint
    )
    {
        using JsonDocument inspected = JsonDocument.Parse(inspectJson);
        using JsonDocument docker = JsonDocument.Parse(infoJson);
        JsonElement container = inspected.RootElement[0];
        JsonElement host = container.GetProperty("HostConfig");

        string image = Text(container, "Config", "Image");
        if (!PinnedImage().IsMatch(image))
        {
            throw Refused($"it was started from '{image}', which is not an image with a digest");
        }

        if (endpoint.HostName != Text(container, "Config", "Hostname"))
        {
            throw Refused($"the server at the connection runs on '{endpoint.HostName}'");
        }

        if (
            endpoint.Host != "localhost"
            && !(IPAddress.TryParse(endpoint.Host, out IPAddress? address) && IPAddress.IsLoopback(address))
        )
        {
            throw Refused($"the connection goes to '{endpoint.Host}', not to a loopback address");
        }

        JsonElement ports = container.GetProperty("NetworkSettings").GetProperty("Ports");
        string expectedPort = endpoint.Port.ToString(CultureInfo.InvariantCulture);
        if (
            !ports.TryGetProperty($"{endpoint.ServerPort}/tcp", out JsonElement bindings)
            || bindings.ValueKind != JsonValueKind.Array
            || !bindings.EnumerateArray().Any()
            || bindings
                .EnumerateArray()
                .Any(binding =>
                    Text(binding, "HostIp") != "127.0.0.1" || Text(binding, "HostPort") != expectedPort
                )
        )
        {
            throw Refused($"its database port is not published on 127.0.0.1:{expectedPort} alone");
        }

        return new PerfMeasuredContainer(
            image,
            container.TryGetProperty("ImageManifestDescriptor", out JsonElement manifest)
            && manifest.ValueKind == JsonValueKind.Object
            && manifest.TryGetProperty("platform", out JsonElement platform)
                ? Text(platform, "architecture")
                : null,
            DataVolumeOf(container, endpoint.DataDirectories, describeVolume),
            Text(container, "Driver"),
            host.GetProperty("Memory").GetInt64(),
            host.GetProperty("NanoCpus").GetInt64(),
            host.GetProperty("ShmSize").GetInt64(),
            docker.RootElement.GetProperty("MemTotal").GetInt64(),
            docker.RootElement.GetProperty("NCPU").GetInt32(),
            Text(docker.RootElement, "ServerVersion")
        );
    }

    /// <summary>
    /// The one volume that holds all of the directories completely. Docker lists a tmpfs given as
    /// <c>--tmpfs</c> in the host configuration only.
    /// </summary>
    private static string DataVolumeOf(
        JsonElement container,
        IReadOnlyList<string> directories,
        Func<string, string> describeVolume
    )
    {
        List<(string Type, string Path, string Volume)> mounts =
        [
            .. container
                .GetProperty("Mounts")
                .EnumerateArray()
                .Select(mount =>
                {
                    string type = Text(mount, "Type");
                    return (
                        type,
                        Text(mount, "Destination").TrimEnd('/'),
                        type == "volume" ? Text(mount, "Name") : ""
                    );
                }),
        ];
        if (
            container.GetProperty("HostConfig").TryGetProperty("Tmpfs", out JsonElement tmpfs)
            && tmpfs.ValueKind == JsonValueKind.Object
        )
        {
            mounts.AddRange(tmpfs.EnumerateObject().Select(mount => ("tmpfs", mount.Name.TrimEnd('/'), "")));
        }

        HashSet<(string Type, string Path, string Volume)> holders = [];
        foreach (string directory in directories)
        {
            // Any other mount above, at or below the directory can take a part of it away from the volume.
            holders.UnionWith(
                mounts.Where(mount => IsWithin(directory, mount.Path) || IsWithin(mount.Path, directory))
            );
            if (!mounts.Exists(mount => IsWithin(directory, mount.Path)))
            {
                throw Refused($"'{directory}' is on no volume");
            }
        }

        if (holders.Count != 1 || holders.Single() is not { Type: "volume" } holder)
        {
            string found = string.Join(
                ", ",
                holders.Select(mount => $"{mount.Type} at '{mount.Path}'").Order(StringComparer.Ordinal)
            );
            throw Refused($"its data and logs are not on one volume alone, but on {found}");
        }

        if (!DockerName().IsMatch(holder.Volume) || describeVolume(holder.Volume) != "local 0")
        {
            throw Refused($"the volume at '{holder.Path}' is not a local one without driver options");
        }

        return holder.Path;
    }

    private static bool IsWithin(string path, string directory) =>
        path == directory || path.StartsWith($"{directory}/", StringComparison.Ordinal);

    private static string Text(JsonElement element, params string[] path) =>
        path.Aggregate(element, (parent, name) => parent.GetProperty(name)).GetString() ?? "";

    private static PerfObservationException Refused(string reason) =>
        new($"The container is not the measured server or not fit for evidence: {reason}.");

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]*$")]
    private static partial Regex DockerName();

    [GeneratedRegex("^[^@]+@sha256:[0-9a-f]{64}$")]
    private static partial Regex PinnedImage();
}
