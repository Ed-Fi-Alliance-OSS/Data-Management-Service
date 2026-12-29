// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;
using FluentAssertions;

namespace EdFi.DataManagementService.Performance.Harness.Tests.Unit.Measurement;

internal static class ContainerSamples
{
    public const string Password = "not-to-be-repeated";

    public static readonly string Image = $"postgres:18@sha256:{new string('a', 64)}";

    public static readonly PerfMeasuredEndpoint Endpoint = new(
        "127.0.0.1",
        54357,
        5432,
        "0123456789ab",
        ["/var/lib/postgresql/18/docker"]
    );

    public const string Info = """{"MemTotal": 16000000000, "NCPU": 18, "ServerVersion": "29.8.0"}""";

    /// <summary>
    /// The parts of <c>docker container inspect</c> that matter here, and its environment.
    /// </summary>
    public static JsonNode Inspected() =>
        JsonNode.Parse(
            $$$"""
            [{
              "Config": {
                "Hostname": "0123456789ab", "Image": "{{{Image}}}", "Env": ["POSTGRES_PASSWORD={{{Password}}}"]
              },
              "Driver": "overlayfs",
              "ImageManifestDescriptor": {"platform": {"architecture": "arm64", "os": "linux"}},
              "HostConfig": {"Memory": 8000, "NanoCpus": 0, "ShmSize": 1000, "Tmpfs": null},
              "Mounts": [{"Type": "volume", "Name": "data", "Destination": "/var/lib/postgresql"}],
              "NetworkSettings": {"Ports": {"5432/tcp": [{"HostIp": "127.0.0.1", "HostPort": "54357"}]}}
            }]
            """
        )!;

    public static PerfMeasuredContainer Read(
        JsonNode inspected,
        PerfMeasuredEndpoint? endpoint = null,
        string volume = "local 0"
    ) =>
        PerfMeasuredContainer.Read(
            inspected.ToJsonString(),
            Info,
            name => name == "data" ? volume : "",
            endpoint ?? Endpoint
        );
}

[TestFixture]
public class Given_The_Container_Of_A_Measured_Server
{
    [Test]
    public void It_is_described_by_docker_and_confirmed_by_the_server()
    {
        PerfMeasuredContainer container = ContainerSamples.Read(ContainerSamples.Inspected());

        container
            .Should()
            .Be(
                new PerfMeasuredContainer(
                    ContainerSamples.Image,
                    "arm64",
                    "/var/lib/postgresql",
                    "overlayfs",
                    8_000,
                    0,
                    1_000,
                    16_000_000_000,
                    18,
                    "29.8.0"
                )
            );
        container.ImageTag.Should().Be("postgres:18");
        container.ImageDigest.Should().Be($"sha256:{new string('a', 64)}");
    }

    [Test]
    public void It_needs_no_platform_and_accepts_every_loopback_name()
    {
        JsonNode inspected = ContainerSamples.Inspected();
        inspected[0]!.AsObject().Remove("ImageManifestDescriptor");

        ContainerSamples
            .Read(inspected, ContainerSamples.Endpoint with { Host = "localhost" })
            .Architecture.Should()
            .BeNull();
    }

    [TestCase("tag only", "not an image with a digest")]
    [TestCase("another host name", "runs on '0123456789ab'")]
    [TestCase("another published port", "127.0.0.1:54357")]
    [TestCase("published everywhere", "127.0.0.1:54357")]
    [TestCase("published twice", "127.0.0.1:54357")]
    [TestCase("not published", "127.0.0.1:54357")]
    [TestCase("no port", "127.0.0.1:54357")]
    [TestCase("no mount", "is on no volume")]
    [TestCase("bind mount", "on bind at")]
    [TestCase("mounted tmpfs", "on tmpfs at")]
    [TestCase("volume beside the data", "is on no volume")]
    public void It_is_refused(string difference, string reason)
    {
        JsonNode inspected = ContainerSamples.Inspected();
        JsonNode container = inspected[0]!;
        JsonNode ports = container["NetworkSettings"]!["Ports"]!;
        JsonNode mount = container["Mounts"]![0]!;
        switch (difference)
        {
            case "tag only":
                container["Config"]!["Image"] = "postgres:18";
                break;
            case "another host name":
                container["Config"]!["Hostname"] = "ba9876543210";
                break;
            case "another published port":
                ports["5432/tcp"]![0]!["HostPort"] = "5432";
                break;
            case "published everywhere":
                ports["5432/tcp"]![0]!["HostIp"] = "0.0.0.0";
                break;
            case "published twice":
                ports["5432/tcp"]!.AsArray().Add(JsonNode.Parse("""{"HostIp": "::", "HostPort": "54357"}"""));
                break;
            case "not published":
                ports["5432/tcp"] = null;
                break;
            case "no port":
                ports.AsObject().Remove("5432/tcp");
                break;
            case "no mount":
                container["Mounts"] = new JsonArray();
                break;
            case "bind mount":
                mount["Type"] = "bind";
                break;
            case "mounted tmpfs":
                mount["Type"] = "tmpfs";
                break;
            case "volume beside the data":
                mount["Destination"] = "/var/lib/postgres";
                break;
        }

        FluentActions
            .Invoking(() => ContainerSamples.Read(inspected))
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage($"*{reason}*")
            .Which.Message.Should()
            .NotContain(ContainerSamples.Password);
    }

    [TestCase("/var/lib/postgresql")]
    [TestCase("/var/lib/postgresql/18")]
    [TestCase("/var/lib/postgresql/18/docker")]
    [TestCase("/var/lib/postgresql/18/docker/")]
    [TestCase("/var/lib/postgresql/18/docker/base")]
    [TestCase("/var/lib/postgresql/18/docker/pg_wal")]
    [TestCase("/")]
    public void It_is_refused_with_another_mount_that_can_hold_data(string path)
    {
        JsonNode optional = ContainerSamples.Inspected();
        optional[0]!["HostConfig"]!["Tmpfs"] = new JsonObject { [path] = "size=4g" };
        JsonNode mounted = ContainerSamples.Inspected();
        mounted[0]!["Mounts"]!
            .AsArray()
            .Add(
                new JsonObject
                {
                    ["Type"] = "volume",
                    ["Name"] = "other",
                    ["Destination"] = path,
                }
            );

        foreach (JsonNode inspected in new[] { optional, mounted })
        {
            FluentActions
                .Invoking(() => ContainerSamples.Read(inspected))
                .Should()
                .Throw<PerfObservationException>()
                .WithMessage("*not on one volume alone*");
        }
    }

    [TestCase("/var/lib/postgresql/18/docker", "/var/lib/postgresql/18/docker")]
    [TestCase("/var/lib/postgresql/18/docker/", "/var/lib/postgresql/18/docker")]
    [TestCase("/var/lib/postgresql/", "/var/lib/postgresql")]
    public void It_accepts_a_volume_at_or_above_the_data_directory(string destination, string recorded)
    {
        JsonNode inspected = ContainerSamples.Inspected();
        inspected[0]!["Mounts"]![0]!["Destination"] = destination;
        // Neither holds data: one is elsewhere, the other only begins with the same name.
        inspected[0]!["HostConfig"]!["Tmpfs"] = JsonNode.Parse(
            """{"/run": "", "/var/lib/postgresql/18/docker-old": ""}"""
        );

        ContainerSamples.Read(inspected).DataVolume.Should().Be(recorded);
    }

    [Test]
    public void It_needs_data_and_logs_on_the_same_volume()
    {
        PerfMeasuredEndpoint endpoint = ContainerSamples.Endpoint with
        {
            DataDirectories = ["/var/lib/postgresql/data", "/var/lib/postgresql/log"],
        };
        JsonNode inspected = ContainerSamples.Inspected();
        ContainerSamples.Read(inspected, endpoint).DataVolume.Should().Be("/var/lib/postgresql");

        inspected[0]!["HostConfig"]!["Tmpfs"] = JsonNode.Parse("""{"/var/lib/postgresql/log": ""}""");
        FluentActions
            .Invoking(() => ContainerSamples.Read(inspected, endpoint))
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage("*not on one volume alone*");
        FluentActions
            .Invoking(() =>
                ContainerSamples.Read(
                    ContainerSamples.Inspected(),
                    endpoint with
                    {
                        DataDirectories = ["/var/lib/postgresql/data", "/srv/log"],
                    }
                )
            )
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage("*'/srv/log' is on no volume*");
    }

    [TestCase("local 3")]
    [TestCase("nfs 0")]
    [TestCase("")]
    public void It_is_refused_on_a_volume_that_is_not_a_plain_local_one(string volume) =>
        FluentActions
            .Invoking(() => ContainerSamples.Read(ContainerSamples.Inspected(), volume: volume))
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage("*not a local one without driver options*");

    [TestCase("192.168.0.7")]
    [TestCase("database.example.org")]
    public void It_is_refused_behind_an_address_that_is_not_loopback(string host) =>
        FluentActions
            .Invoking(() =>
                ContainerSamples.Read(
                    ContainerSamples.Inspected(),
                    ContainerSamples.Endpoint with
                    {
                        Host = host,
                    }
                )
            )
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage("*not to a loopback address*");
}

[TestFixture]
public class Given_The_Identity_Of_The_Measuring_Code
{
    private static readonly string _commit = new('1', 40);

    [Test]
    public void It_reads_the_commit_the_harness_was_built_at()
    {
        PerfCodeIdentity.CommitOf($"8.0.0+{_commit}").Should().Be(_commit);
        PerfCodeIdentity.Read().BuiltFrom.Should().MatchRegex("^[0-9a-f]{40}$");

        foreach (string? version in new[] { null, "", "8.0.0", "8.0.0+local" })
        {
            FluentActions
                .Invoking(() => PerfCodeIdentity.CommitOf(version))
                .Should()
                .Throw<PerfObservationException>();
        }
    }

    [Test]
    public void It_accepts_only_a_clean_worktree_at_the_built_commit()
    {
        new PerfCodeIdentity(_commit, _commit, []).RequireCommitted();

        FluentActions
            .Invoking(() => new PerfCodeIdentity(_commit, _commit, ["README.md"]).RequireCommitted())
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage("*uncommitted changes: README.md*");
        FluentActions
            .Invoking(() => new PerfCodeIdentity(_commit, new string('2', 40), []).RequireCommitted())
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage("*Build it again*");
    }
}
