// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Cdc.Tests.Integration;

[TestFixture]
public sealed class Given_CdcSqlServerStartupLogEvidence
{
    [TestCase("0xc0070102", "0xc0070102", true)]
    [TestCase("0xc0000001", "0xc0000001", false)]
    [TestCase("0xc0070102", "0xc0000001", false)]
    public void It_uses_loader_statuses_to_classify_the_lsa_timeout_signature(
        string loadStatus,
        string exitStatus,
        bool isLsaTimeout
    )
    {
        string log = Given_CdcSqlServerFixtureStartup
            .LsaFailureLog.Replace("load LSA: 0xc0070102", $"load LSA: {loadStatus}")
            .Replace("status=0xc0070102", $"status={exitStatus}");
        var evidence = CdcSqlServerStartupLogClassifier.Parse(new(0, log, string.Empty));
        evidence.LsaLoadStatusCodes.Should().Equal(loadStatus.ToUpperInvariant());
        evidence.AppLoaderExitStatusCodes.Should().Equal(exitStatus.ToUpperInvariant());
        var state = new CdcSqlServerContainerState("exited", 1, false) { Logs = evidence };
        state.RecoverySignature.Should().Be(isLsaTimeout ? "LsaInitializationTimeout" : "None");
    }

    [Test]
    public void It_bounds_loader_codes_and_excludes_arbitrary_text_from_serialized_evidence()
    {
        string log = string.Concat(
            Enumerable
                .Range(1, 20)
                .Select(n =>
                    $"** ERROR: [AppLoader] Failed to load LSA: 0x{n:x8} private-secret\n"
                    + $"AppLoader: Exiting with status=0x{n:x8} private-host\n"
                    + $"AppLoader: Exiting with status=0x{n:x8}\n"
                )
        );
        log +=
            "** ERROR: [AppLoader] Failed to load LSA: 0x123456789\n"
            + "AppLoader: Exiting with status=private-secret\n";
        var evidence = CdcSqlServerStartupLogClassifier.Parse(new(0, log, string.Empty));
        string[] expected = Enumerable.Range(1, 8).Select(n => $"0X{n:X8}").ToArray();
        evidence.LsaLoadStatusCodes.Should().Equal(expected);
        evidence.AppLoaderExitStatusCodes.Should().Equal(expected);
        evidence.LsaInitializationTimeout.Should().BeFalse();
        JsonSerializer.Serialize(evidence).Should().NotContain("private").And.NotContain("123456789");
    }

    [TestCase("0x123456789")]
    [TestCase("0x123")]
    [TestCase("private-secret")]
    public void It_rejects_malformed_loader_codes(string code)
    {
        string log =
            $"** ERROR: [AppLoader] Failed to load LSA: {code}\n"
            + $"AppLoader: Exiting with status={code}\n";
        var evidence = CdcSqlServerStartupLogClassifier.Parse(new(0, log, string.Empty));
        evidence.LsaLoadStatusCodes.Should().BeEmpty();
        evidence.AppLoaderExitStatusCodes.Should().BeEmpty();
        JsonSerializer.Serialize(evidence).Should().NotContain("private");
    }

    [Test]
    public void It_preserves_crash_identity_without_publishing_arbitrary_messages_or_paths()
    {
        const string log = """
            Status: 0xc0000017
            [0] 0xffffffffc0000017
            [1] 0x123456789abcdef01
            Message: private-secret on private-host
            file://package6/windows/system32/sqlpal.dll+0x0000a123
            file:///Windows/System32/lsasrv.dll+0x1234
            file:///private-secret.dll+0x1234
            Build stamp: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa
            CDC_SQL_STARTUP_INJECTED_FAILURE
            """;
        var evidence = CdcSqlServerStartupLogClassifier.Parse(new(0, log, ""));
        evidence.StatusCodes.Should().Equal("0XC0000017");
        evidence.Parameters.Should().Equal("0XFFFFFFFFC0000017");
        evidence.StackFrames.Should().Equal("sqlpal.dll+0X0000A123", "lsasrv.dll+0X1234");
        evidence.MessageKind.Should().Be("Other");
        evidence.MessageSha256.Should().HaveLength(64);
        evidence.BuildStamp.Should().Be(new string('a', 64));
        evidence.InjectedFailure.Should().BeTrue();
        JsonSerializer.Serialize(evidence).Should().NotContain("private").And.NotContain("file://");
    }

    [Test]
    public void It_retains_only_numeric_resource_fields_and_known_limit_names()
    {
        Dictionary<string, object> evidence = [];
        CdcSqlServerStartupResourceParser.AddHostMemory(
            evidence,
            "MemTotal: 12345 kB\nMemAvailable: 456 kB\nprivate-secret: 999 kB\n"
        );
        CdcSqlServerStartupResourceParser.AddContainerLimits(
            evidence,
            """
            {"Memory":2147483648,"PidsLimit":null,"NanoCpus":0,"Binds":["private-secret"],
             "Ulimits":[{"Name":"nproc","Soft":4096,"Hard":8192},{"Name":"private-secret","Soft":1,"Hard":1}]}
            """
        );
        evidence["HostMemTotalKiB"].Should().Be(12345L);
        evidence["HostMemAvailableKiB"].Should().Be(456L);
        evidence["ContainerMemory"].Should().Be(2147483648L);
        evidence["ContainernprocSoft"].Should().Be(4096L);
        evidence.Should().NotContainKey("ContainerPidsLimit");
        JsonSerializer.Serialize(evidence).Should().NotContain("private");
    }

    [Test]
    public void It_retains_only_fixed_markers_and_numeric_error_codes_from_both_streams()
    {
        var evidence = CdcSqlServerStartupLogClassifier.Parse(
            new(
                0,
                "private-host: Error: 701, Severity: 17, State: 1.\n"
                    + "This program has encountered a fatal error\nReason: 0x00000001\n"
                    + "Signal: SIGABRT - private-details\nLast errno: 12\n",
                "password=private-secret; unable to allocate memory; /private/path"
            )
        );
        evidence.State.Should().Be("Observed");
        evidence.FatalMessage.Should().BeTrue();
        evidence.MemoryMessage.Should().BeTrue();
        evidence.MappingMessage.Should().BeFalse();
        evidence.SqlErrorNumbers.Should().Equal(701);
        evidence.FatalReasonCodes.Should().Equal(1U);
        evidence.LastErrnos.Should().Equal(12);
        evidence.Signals.Should().Equal("SIGABRT");
        JsonSerializer.Serialize(evidence).Should().NotContain("private").And.NotContain("password");
    }

    [TestCase("requires a minimum of 2000 megabytes", true, false)]
    [TestCase("Invalid mapping of address private-address", false, true)]
    [TestCase("private-unrecognized-startup-failure", false, false)]
    public void It_reports_marker_presence_without_assigning_an_exit_cause(
        string text,
        bool memory,
        bool mapping
    )
    {
        var evidence = CdcSqlServerStartupLogClassifier.Parse(new(0, text, string.Empty));
        evidence.MemoryMessage.Should().Be(memory);
        evidence.MappingMessage.Should().Be(mapping);
        evidence.SqlErrorNumbers.Should().BeEmpty();
        JsonSerializer.Serialize(evidence).Should().NotContain("private");
    }

    [Test]
    public void It_deduplicates_and_bounds_numeric_codes()
    {
        string text = string.Concat(
            Enumerable
                .Range(1, 20)
                .Select(n => $"Error: {n}, Severity: 16, State: 1.\nError: {n}, Severity: 16, State: 1.\n")
        );
        var evidence = CdcSqlServerStartupLogClassifier.Parse(new(0, text, string.Empty));
        evidence.SqlErrorNumbers.Should().Equal(Enumerable.Range(1, 8));
        evidence.Truncated.Should().BeFalse();
    }

    [Test]
    public void It_classifies_markers_split_across_reads_after_long_lines_and_the_former_tail_limit()
    {
        var evidence = CdcSqlServerStartupLogClassifier.Parse(
            new(
                0,
                new string('\n', 420)
                    + new string('x', 65536 - 430)
                    + "This program has encountered a fatal error private-secret",
                "Error: 17113, Severity: 16, State: 1.\n"
            )
        );
        evidence.Truncated.Should().BeFalse();
        evidence.FatalMessage.Should().BeTrue();
        evidence.SqlErrorNumbers.Should().Equal(17113);
        JsonSerializer.Serialize(evidence).Should().NotContain("private");
    }

    [Test]
    public void It_hashes_a_long_message_and_collects_markers_through_eof()
    {
        string message = new string('x', 80000) + "ASSERT: private";
        var evidence = CdcSqlServerStartupLogClassifier.Parse(
            new(
                0,
                "Message: " + message + "\nStatus:" + new string(' ', 4000) + "0xc0070102",
                "Error:" + new string(' ', 70000) + "701,\nSeverity: 17"
            )
        );
        evidence.MessageKind.Should().Be("Assertion");
        evidence
            .MessageSha256.Should()
            .Be(
                Convert.ToHexStringLower(
                    System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(message))
                )
            );
        evidence.SqlErrorNumbers.Should().Equal(701);
        evidence.StatusCodes.Should().Equal("0XC0070102");
    }

    [Test]
    public async Task It_retains_only_delimited_codes_when_the_next_read_is_canceled()
    {
        using var reader = new InterruptedReader("Reason: 0x00000004\nLast errno: 2\nLast errno: 1");
        var evidence = await CdcSqlServerStartupLogClassifier.ScanAsync(reader, TextReader.Null, default);

        evidence.State.Should().Be("Incomplete");
        evidence.Truncated.Should().BeTrue();
        evidence.FatalReasonCodes.Should().Equal(4U);
        evidence.LastErrnos.Should().Equal(2);
    }

    [Test]
    public async Task It_retains_memory_evidence_without_finalizing_an_interrupted_message()
    {
        using var reader = new InterruptedReader("Message: out of memory");
        var evidence = await CdcSqlServerStartupLogClassifier.ScanAsync(reader, TextReader.Null, default);

        evidence.State.Should().Be("Incomplete");
        evidence.Truncated.Should().BeTrue();
        evidence.MemoryMessage.Should().BeTrue();
        evidence.MessageKind.Should().Be("NotObserved");
        evidence.MessageSha256.Should().BeEmpty();
    }

    private sealed class InterruptedReader(string text) : StringReader(text)
    {
        public override ValueTask<int> ReadAsync(
            Memory<char> buffer,
            CancellationToken cancellationToken = default
        ) =>
            Peek() < 0
                ? throw new OperationCanceledException(cancellationToken)
                : base.ReadAsync(buffer, cancellationToken);
    }

    [Test]
    public void It_does_not_classify_output_from_a_failed_log_command()
    {
        var evidence = CdcSqlServerStartupLogClassifier.Parse(
            new(1, "out of memory", "private-daemon-error")
        );
        evidence.Should().BeEquivalentTo(CdcSqlServerStartupLogEvidence.Empty("Unavailable"));
    }

    [Test]
    public void It_redacts_unknown_signal_names_and_discards_addresses_and_oversized_codes()
    {
        const string text =
            "Reason: 0x123456789abcdef0\nLast errno: 123456\n"
            + "Signal: SIGPRIVATE\nError: 1234567, Severity: 16, State: 1.\n"
            + "private-password private-path private-host";
        var evidence = CdcSqlServerStartupLogClassifier.Parse(new(0, text, string.Empty));
        evidence.FatalReasonCodes.Should().BeEmpty();
        evidence.LastErrnos.Should().BeEmpty();
        evidence.Signals.Should().Equal("Other");
        evidence.SqlErrorNumbers.Should().BeEmpty();
        JsonSerializer.Serialize(evidence).Should().NotContain("private");
    }

    [Test]
    public async Task It_collects_resource_groups_without_allowing_a_diagnostic_failure_to_escape()
    {
        var docker = new ResourceDockerCli(failInfo: true);
        Dictionary<string, object> evidence =
            await CdcConnectorTemplatePinnedImageFixture.ReadSqlServerStartupResourcesAsync(
                docker,
                "mcr.microsoft.com/mssql/server:2025-latest",
                "sql-server",
                CancellationToken.None
            );

        evidence["ContainerLimitsState"].Should().Be("Observed");
        evidence["ImageState"].Should().Be("Observed");
        evidence["DiskState"].Should().Be("Unavailable");
        docker.Commands.Should().ContainInOrder("inspect", "info", "image");
    }

    private sealed class ResourceDockerCli(bool failInfo) : IDockerCli
    {
        public bool IsOffline => false;
        public List<string> Commands { get; } = [];

        public Task RequireDockerAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<DockerCommandResult> RunAsync(
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken
        ) => RunAllowingFailureAsync(arguments, cancellationToken);

        public Task<DockerCommandResult> RunAllowingFailureAsync(
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken
        )
        {
            Commands.Add(arguments[0]);
            if (arguments[0] == "info" && failInfo)
            {
                return Task.FromException<DockerCommandResult>(
                    new InvalidOperationException("diagnostic unavailable")
                );
            }

            string output = arguments[0] switch
            {
                "inspect" => "{\"Memory\":2147483648,\"NanoCpus\":0,\"Ulimits\":[]}",
                "image" => "17.0.4075.5",
                _ => "/",
            };
            return Task.FromResult(new DockerCommandResult(0, output, string.Empty));
        }
    }
}
