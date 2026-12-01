// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace EdFi.DataManagementService.Backend.Cdc.Tests.Integration;

// These fields describe markers found while scanning the Docker logs, not an inferred cause of the exit.
internal sealed record CdcSqlServerStartupLogEvidence(
    string State,
    bool Truncated,
    bool FatalMessage,
    bool MemoryMessage,
    bool MappingMessage,
    IReadOnlyList<int> SqlErrorNumbers,
    IReadOnlyList<uint> FatalReasonCodes,
    IReadOnlyList<int> LastErrnos,
    IReadOnlyList<string> Signals
)
{
    public bool LsaInitializationTimeout { get; init; }
    public bool InjectedFailure { get; init; }
    public IReadOnlyList<string> StatusCodes { get; init; } = [];
    public IReadOnlyList<string> LsaLoadStatusCodes { get; init; } = [];
    public IReadOnlyList<string> AppLoaderExitStatusCodes { get; init; } = [];
    public IReadOnlyList<string> Parameters { get; init; } = [];
    public IReadOnlyList<string> StackFrames { get; init; } = [];
    public string MessageKind { get; init; } = "NotObserved";
    public string MessageSha256 { get; init; } = string.Empty;
    public string BuildStamp { get; init; } = string.Empty;

    internal static CdcSqlServerStartupLogEvidence Empty(string state) =>
        new(state, false, false, false, false, [], [], [], []);
}

internal static partial class CdcSqlServerStartupLogClassifier
{
    internal static CdcSqlServerStartupLogEvidence Parse(DockerCommandResult result) =>
        result.ExitCode == 0
            ? ScanAsync(
                    new StringReader(result.StandardOutput),
                    new StringReader(result.StandardError),
                    default
                )
                .GetAwaiter()
                .GetResult()
            : CdcSqlServerStartupLogEvidence.Empty("Unavailable");

    internal static async Task<CdcSqlServerStartupLogEvidence> ScanAsync(
        TextReader stdout,
        TextReader stderr,
        CancellationToken token
    )
    {
        // Drain both pipes concurrently. Merge stdout first to keep the order of bounded fields stable.
        var streams = await Task.WhenAll(ReadAsync(stdout, token), ReadAsync(stderr, token));
        var first = streams[0];
        var second = streams[1];
        return new CdcSqlServerStartupLogEvidence(
            first.Complete && second.Complete ? "Observed" : "Incomplete",
            !first.Complete || !second.Complete,
            first.Fatal || second.Fatal,
            first.Memory || second.Memory,
            first.Mapping || second.Mapping,
            Combine(first.Errors, second.Errors),
            Combine(first.Reasons, second.Reasons),
            Combine(first.Errnos, second.Errnos),
            Combine(first.Signals, second.Signals)
        )
        {
            StatusCodes = Combine(first.Statuses, second.Statuses),
            LsaLoadStatusCodes = Combine(first.LoadStatuses, second.LoadStatuses),
            AppLoaderExitStatusCodes = Combine(first.ExitStatuses, second.ExitStatuses),
            Parameters = first.Parameters.Concat(second.Parameters).Take(8).ToArray(),
            StackFrames = first.Frames.Concat(second.Frames).Take(16).ToArray(),
            BuildStamp = first.BuildStamp ?? second.BuildStamp ?? string.Empty,
            MessageKind = first.MessageKind ?? second.MessageKind ?? "NotObserved",
            MessageSha256 = first.MessageDigest ?? second.MessageDigest ?? string.Empty,
            InjectedFailure = first.Injected || second.Injected,
            LsaInitializationTimeout = first
                .LoaderMarkers.Zip(second.LoaderMarkers)
                .All(pair => pair.First + pair.Second == 1),
        };
    }

    private static T[] Combine<T>(List<T> first, List<T> second) =>
        first.Concat(second).Distinct().Take(8).ToArray();

    private static async Task<Findings> ReadAsync(TextReader reader, CancellationToken token)
    {
        using var scanner = new StreamScanner();
        var buffer = new char[4096];
        try
        {
            while (true)
            {
                int count;
                try
                {
                    token.ThrowIfCancellationRequested();
                    count = await reader.ReadAsync(buffer.AsMemory(), token);
                }
                catch (Exception ex)
                    when (ex is OperationCanceledException or IOException or DecoderFallbackException)
                {
                    scanner.ScanText();
                    scanner.ScanCodes(atEndOfStream: false);
                    break;
                }
                if (count == 0)
                {
                    scanner.Finish();
                    scanner.Result.Complete = true;
                    break;
                }
                scanner.Append(buffer.AsSpan(0, count));
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Keep only findings already classified. Partial scans never qualify for recovery.
        }
        return scanner.Result;
    }

    private sealed class Findings
    {
        public bool Complete;
        public bool Fatal;
        public bool Memory;
        public bool Mapping;
        public bool Injected;
        public string? BuildStamp;
        public string? MessageKind;
        public string? MessageDigest;
        public readonly List<int> Errors = [];
        public readonly List<int> Errnos = [];
        public readonly List<uint> Reasons = [];
        public readonly List<string> Signals = [];
        public readonly List<string> Statuses = [];
        public readonly List<string> LoadStatuses = [];
        public readonly List<string> ExitStatuses = [];
        public readonly List<string> Parameters = [];
        public readonly List<string> Frames = [];

        // Zero = missing, one = exact and unique, two = duplicate or contradictory.
        public readonly int[] LoaderMarkers = new int[3];
    }

    private sealed class StreamScanner : IDisposable
    {
        private const int Window = 4096;
        private const int Overlap = 256;
        private readonly StringBuilder _window = new();
        private readonly StringBuilder _prefix = new();
        private bool _insideWhitespace;
        private bool _longLine;
        private readonly StringBuilder _fieldPrefix = new();
        private readonly StringBuilder _codes = new();
        private bool _continuedCodes;
        private static readonly string[] LoaderPrefixes =
        [
            "** ERROR: [AppLoader] Failed to load LSA:",
            "AppLoader: Exiting with status=",
            "Message: Termination of ",
        ];
        private static readonly string[] LoaderLines =
        [
            "** ERROR: [AppLoader] Failed to load LSA: 0xc0070102",
            "AppLoader: Exiting with status=0xc0070102",
            @"Message: Termination of \SystemRoot\system32\AppLoader.exe was due to fatal error 0xC0000001",
        ];

        private SHA256? _hash;
        private CryptoStream? _hashStream;
        private StreamWriter? _message;
        private bool _messageLabel;
        private bool _hasMessageText;
        private int _messageLength;
        private bool _assertion;
        private bool _termination;
        private bool _kernel;
        private bool _resource;
        public Findings Result { get; } = new();

        public void Append(ReadOnlySpan<char> chars)
        {
            foreach (char ch in chars)
            {
                AppendCodeCharacter(ch);
                if (ch is '\r' or '\n')
                {
                    FinishLine();
                    continue;
                }
                if (_prefix.Length == 0 && char.IsWhiteSpace(ch))
                {
                    continue;
                }

                _window.Append(ch);
                if (_window.Length == Window)
                {
                    ScanText();
                    _window.Remove(0, Window - Overlap);
                }
                if (
                    _fieldPrefix.Length <= Overlap
                    && (ch is not (' ' or '\t') || _fieldPrefix.Length == 0 || _fieldPrefix[^1] != ' ')
                )
                {
                    _fieldPrefix.Append(ch == '\t' ? ' ' : ch);
                }
                if (_prefix.Length < Overlap)
                {
                    _prefix.Append(ch);
                }
                else if (!char.IsWhiteSpace(ch))
                {
                    _longLine = true;
                }

                if (
                    _messageLabel
                    && Result.MessageDigest is null
                    && (_hasMessageText || ch is not (' ' or '\t'))
                )
                {
                    if (!_hasMessageText)
                    {
                        _hash = SHA256.Create();
                        _hashStream = new CryptoStream(Stream.Null, _hash, CryptoStreamMode.Write);
                        _message = new StreamWriter(_hashStream, new UTF8Encoding(false), leaveOpen: true);
                        _hasMessageText = true;
                    }
                    _message!.Write(ch);
                    if (_messageLength < "Termination of ".Length)
                    {
                        _messageLength++;
                        if (_messageLength == "Termination of ".Length)
                        {
                            _termination = _window
                                .ToString()
                                .EndsWith("Termination of ", StringComparison.OrdinalIgnoreCase);
                        }
                    }
                }
                if (_prefix.Length == "Message:".Length)
                {
                    _messageLabel = _prefix.ToString().Equals("Message:", StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        private void AppendCodeCharacter(char ch)
        {
            // Numeric marker syntax permits arbitrarily long whitespace runs. Fold them so
            // every allowed pattern fits in the overlap, including its word boundaries.
            if (!char.IsWhiteSpace(ch) || !_insideWhitespace)
            {
                _codes.Append(char.IsWhiteSpace(ch) ? ' ' : ch);
                if (_codes.Length == Window)
                {
                    ScanCodes(atEndOfStream: false);
                    _codes.Remove(0, Window - Overlap);
                    _continuedCodes = true;
                }
            }
            _insideWhitespace = char.IsWhiteSpace(ch);
        }

        public void Finish()
        {
            FinishLine();
            ScanCodes(atEndOfStream: true);
        }

        private void FinishLine()
        {
            if (_prefix.Length == 0)
            {
                return;
            }
            ScanText();
            var line = _prefix.ToString().TrimEnd();
            for (int i = 0; i < LoaderLines.Length; i++)
            {
                if (line.StartsWith(LoaderPrefixes[i], StringComparison.OrdinalIgnoreCase))
                {
                    Result.LoaderMarkers[i] =
                        !_longLine && line.Equals(LoaderLines[i], StringComparison.OrdinalIgnoreCase)
                            ? Math.Min(2, Result.LoaderMarkers[i] + 1)
                            : 2;
                }
            }
            Result.Injected |= !_longLine && line == "CDC_SQL_STARTUP_INJECTED_FAILURE";
            line = _fieldPrefix.ToString();
            if (line.StartsWith("Status:", StringComparison.OrdinalIgnoreCase))
            {
                AddString(StatusesPattern(), Result.Statuses);
            }
            else if (line.StartsWith("** ERROR:", StringComparison.OrdinalIgnoreCase))
            {
                AddString(LsaLoadStatusesPattern(), Result.LoadStatuses);
            }
            else if (line.StartsWith("AppLoader:", StringComparison.OrdinalIgnoreCase))
            {
                AddString(AppLoaderExitStatusesPattern(), Result.ExitStatuses);
            }
            else if (
                line[0] == '['
                && Result.Parameters.Count < 8
                && ParameterValues().Match(line) is { Success: true } parameter
            )
            {
                Result.Parameters.Add(parameter.Groups[1].Value.ToUpperInvariant());
            }
            else if (
                line.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                && Result.Frames.Count < 16
                && FramesPattern().Match(line) is { Success: true } frame
            )
            {
                Result.Frames.Add(
                    frame.Groups[1].Value.ToLowerInvariant() + "+" + frame.Groups[2].Value.ToUpperInvariant()
                );
            }
            else if (
                Result.BuildStamp is null
                && line.StartsWith("Build stamp:", StringComparison.OrdinalIgnoreCase)
                && BuildStamps().Match(line) is { Success: true } stamp
            )
            {
                Result.BuildStamp = stamp.Groups[1].Value.ToLowerInvariant();
            }
            if (_hasMessageText)
            {
                _message!.Dispose();
                _hashStream!.FlushFinalBlock();
                Result.MessageDigest = Convert.ToHexStringLower(_hash!.Hash!);
                Result.MessageKind = (_assertion, _termination, _kernel, _resource) switch
                {
                    (true, _, _, _) => "Assertion",
                    (_, true, _, _) => "Termination",
                    (_, _, true, _) => "KernelBugCheck",
                    (_, _, _, true) => "ResourceTemporarilyUnavailable",
                    _ => "Other",
                };
                Dispose();
                _message = null;
                _hashStream = null;
                _hash = null;
            }
            _prefix.Clear();
            _window.Clear();
            _fieldPrefix.Clear();
            _longLine = false;
            _messageLabel = false;
            _hasMessageText = false;

            void AddString(Regex regex, List<string> values)
            {
                if (regex.Match(line) is { Success: true } match)
                {
                    Add(values, match.Groups[1].Value.ToUpperInvariant());
                }
            }
        }

        public void ScanText()
        {
            string text = _window.ToString();
            Result.Fatal |= Has("This program has encountered a fatal error");
            Result.Memory |=
                Has("out of memory")
                || Has("unable to allocate")
                || Has("cannot allocate memory")
                || Has("insufficient memory")
                || Has("requires a minimum of 2000 megabytes");
            Result.Mapping |=
                Has("invalid mapping of address")
                || Has("failed to reserve")
                || Has("mmap_rnd_bits")
                || Has("legacy_va_layout");
            if (_messageLabel)
            {
                _assertion |= Has("ASSERT:");
                _kernel |= Has("Kernel bug check");
                _resource |= Has("Resource temporarily unavailable");
            }
            bool Has(string marker) => text.Contains(marker, StringComparison.OrdinalIgnoreCase);
        }

        public void ScanCodes(bool atEndOfStream)
        {
            var text = _codes.ToString();
            Capture(
                SqlErrors(),
                m => Add(Result.Errors, int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            );
            Capture(
                ReasonsPattern(),
                m =>
                    Add(
                        Result.Reasons,
                        uint.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                    )
            );
            Capture(
                ErrnosPattern(),
                m => Add(Result.Errnos, int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            );
            Capture(
                SignalsPattern(),
                m => Add(Result.Signals, m.Groups[1].Success ? m.Groups[1].Value.ToUpperInvariant() : "Other")
            );
            void Capture(Regex regex, Action<Match> save)
            {
                foreach (Match match in regex.Matches(text))
                {
                    // An overlap may begin mid-word. Near the trailing edge, keep only a captured
                    // value followed by a delimiter. A bare signal label can still acquire a name.
                    bool complete =
                        atEndOfStream
                        || match.Index < text.Length - Overlap / 2
                        || (match.Groups[1].Success && match.Index + match.Length < text.Length);
                    if ((!_continuedCodes || match.Index > 0) && complete)
                    {
                        save(match);
                    }
                }
            }
        }

        private static void Add<T>(List<T> values, T value)
        {
            if (values.Count < 8 && !values.Contains(value))
            {
                values.Add(value);
            }
        }

        public void Dispose()
        {
            _message?.Dispose();
            _hashStream?.Dispose();
            _hash?.Dispose();
        }
    }

    [GeneratedRegex(
        @"^\s*Status:[ \t]*(0x[0-9a-f]{8})\b",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        100
    )]
    private static partial Regex StatusesPattern();

    // Keep the two startup statuses separate: the generic AppLoader termination message
    // alone does not establish an LSA timeout. These observations never authorize recovery.
    [GeneratedRegex(
        @"^[ \t]*\*\* ERROR: \[AppLoader\] Failed to load LSA:[ \t]*(0x[0-9a-f]{8})\b",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        100
    )]
    private static partial Regex LsaLoadStatusesPattern();

    [GeneratedRegex(
        @"^[ \t]*AppLoader: Exiting with status=(0x[0-9a-f]{8})\b",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        100
    )]
    private static partial Regex AppLoaderExitStatusesPattern();

    [GeneratedRegex(
        @"^\s*\[[0-7]\][ \t]+(0x[0-9a-f]{1,16})\b",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        100
    )]
    private static partial Regex ParameterValues();

    [GeneratedRegex(
        @"^\s*file:///?(?:package[0-9]+/)?(?:windows/)?(?:system32/)?(?:binn/)?(sqlpal\.dll|sqlservr|sqllang\.dll|sqldk\.dll|ntdll\.dll|kernel32\.dll|lsasrv\.dll|samsrv\.dll|lsass\.exe|apploader\.exe)\+(0x[0-9a-f]{1,16})\b",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        100
    )]
    private static partial Regex FramesPattern();

    [GeneratedRegex(
        @"^\s*Build stamp:[ \t]*([0-9a-f]{64})\b",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        100
    )]
    private static partial Regex BuildStamps();

    [GeneratedRegex(
        @"\bError:\s*([0-9]{1,6}),\s*Severity:\s*[0-9]{1,2}\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        100
    )]
    private static partial Regex SqlErrors();

    [GeneratedRegex(
        @"\bReason:\s*0x([0-9a-f]{8})\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        100
    )]
    private static partial Regex ReasonsPattern();

    [GeneratedRegex(
        @"\bLast errno:\s*([0-9]{1,4})\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        100
    )]
    private static partial Regex ErrnosPattern();

    [GeneratedRegex(
        @"\bSignal:\s*(?:(SIGABRT|SIGSEGV|SIGBUS|SIGILL|SIGFPE|SIGKILL)\b)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        100
    )]
    private static partial Regex SignalsPattern();
}
