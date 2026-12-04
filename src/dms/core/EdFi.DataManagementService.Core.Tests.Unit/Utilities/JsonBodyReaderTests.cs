// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Buffers;
using System.Text;
using EdFi.DataManagementService.Core.Utilities;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Utilities;

[TestFixture]
public class Given_A_Utf8_Json_Body_Reader
{
    private static async Task<JsonBodyReadResult> ReadBody(
        string? json,
        StringComparison comparison = StringComparison.Ordinal
    )
    {
        using var stream = json is null ? null : new MemoryStream(Encoding.UTF8.GetBytes(json));
        var pool = new TrackingPool();
        var result = await JsonBodyReader.ReadAsync(
            stream,
            StringComparer.FromComparison(comparison),
            CancellationToken.None,
            pool
        );
        pool.Outstanding.Should().BeEmpty();
        stream?.CanRead.Should().BeTrue();
        return result;
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(" \r\n\t\v\f ")]
    [TestCase(" \u00A0\u2003")]
    [TestCase("\uFEFF")]
    [TestCase("\uFEFF\u2003")]
    [TestCase("null")]
    [TestCase("\uFEFF \nnull\t")]
    public async Task It_returns_an_empty_result(string? json)
    {
        var result = await ReadBody(json);

        result.ParsedBody.Should().BeNull();
        result.DuplicatePropertyPath.Should().BeNull();
        result.ParseErrorMessage.Should().BeNull();
    }

    [TestCase("""{"items":[{},{"x":1,"x":2}]}""", StringComparison.Ordinal, "$.items[1].x")]
    [TestCase("""[{"City":1},{"City":2,"city":3}]""", StringComparison.OrdinalIgnoreCase, "$[1].city")]
    [TestCase("""[{"City":1},{"City":2,"city":3}]""", StringComparison.Ordinal, null)]
    public async Task It_returns_the_tree_and_first_matching_duplicate_path(
        string json,
        StringComparison comparison,
        string? expectedPath
    )
    {
        var result = await ReadBody(json, comparison);

        result.ParseErrorMessage.Should().BeNull();
        result.DuplicatePropertyPath.Should().Be(expectedPath);
        result.ParsedBody!.ToJsonString().Should().Be(json);
    }

    [Test]
    public async Task It_reports_a_duplicate_before_materializing_a_malformed_string_value()
    {
        var result = await ReadBody("""{"x":"\uD800","x":2}""");

        result.DuplicatePropertyPath.Should().Be("$.x");
        result.ParseErrorMessage.Should().BeNull();
        result.ParsedBody.Should().NotBeNull();
    }

    [TestCase("""{"a":1 "b":2}""")]
    [TestCase("""{"a":1,"a":2,}""")]
    [TestCase("""{"a":1,"a":2} false""")]
    [TestCase("\u00A0{}")]
    public async Task It_reports_malformed_syntax_even_after_a_duplicate(string json)
    {
        var result = await ReadBody(json);

        result.ParseErrorMessage.Should().NotBeNullOrEmpty();
        result.DuplicatePropertyPath.Should().BeNull();
        result.ParsedBody.Should().BeNull();
    }

    [TestCase("""{"name":"\uD800"}""", "$.name")]
    [TestCase("""[{},{"ref":{"name":"\uDC00"}}]""", "$[1].ref.name")]
    [TestCase("""{"\uD800":1}""", "$")]
    [TestCase("""{"items":[{},{"\uD800":1}]}""", "$.items[1]")]
    public async Task It_preserves_the_path_on_a_malformed_value_or_name(string json, string path)
    {
        var result = await ReadBody(json);

        result.ParseErrorMessage.Should().EndWith($" Path: {path}");
        result.DuplicatePropertyPath.Should().BeNull();
        result.ParsedBody.Should().BeNull();
    }

    [TestCase(4096, 4096)]
    [TestCase(8192, 8192)]
    [TestCase(8193, 16384)]
    public async Task It_only_rents_a_larger_buffer_when_another_byte_arrives(
        int bodyLength,
        int expectedLargestRental
    )
    {
        string json = "{\"value\":1".PadRight(bodyLength - 1) + "}";
        using var source = new MemoryStream(Encoding.UTF8.GetBytes(json));
        using var stream = new AsyncReadStream(source.ReadAsync);
        var pool = new TrackingPool();

        var result = await JsonBodyReader.ReadAsync(
            stream,
            StringComparer.Ordinal,
            CancellationToken.None,
            pool
        );

        result.ParseErrorMessage.Should().BeNull();
        result.ParsedBody!["value"]!.GetValue<int>().Should().Be(1);
        pool.LargestRental.Should().Be(expectedLargestRental);
        pool.Outstanding.Should().BeEmpty();
    }

    [Test]
    public void It_caps_growth_at_the_maximum_array_length()
    {
        JsonBodyReader.GetNextBufferSize(1 << 30).Should().Be(Array.MaxLength);
    }

    [Test]
    public void It_fails_when_the_buffer_cannot_grow()
    {
        Action grow = () => JsonBodyReader.GetNextBufferSize(Array.MaxLength);

        grow.Should().Throw<OverflowException>();
    }

    [Test]
    public async Task It_reads_a_split_bom_and_keeps_the_tree_after_buffer_growth_and_reuse()
    {
        string value = new string('é', 5000) + "😀";
        var bytes = Encoding.UTF8.GetBytes($"\uFEFF{{\"items\":[{{\"name\":\"{value}\"}}]}}");
        int offset = 0;
        using var stream = new AsyncReadStream(
            (destination, _) =>
            {
                int chunkSize = offset < Encoding.UTF8.Preamble.Length ? 1 : 127;
                int count = Math.Min(Math.Min(destination.Length, chunkSize), bytes.Length - offset);
                bytes.AsMemory(offset, count).CopyTo(destination);
                offset += count;
                return ValueTask.FromResult(count);
            }
        );
        var pool = new TrackingPool();

        var result = await JsonBodyReader.ReadAsync(
            stream,
            StringComparer.Ordinal,
            CancellationToken.None,
            pool
        );

        pool.ReturnCount.Should().BeGreaterThan(1);
        pool.Outstanding.Should().BeEmpty();
        stream.CanRead.Should().BeTrue();
        result.ParseErrorMessage.Should().BeNull();
        result.DuplicatePropertyPath.Should().BeNull();
        result.ParsedBody!["items"]![0]!["name"]!.GetValue<string>().Should().Be(value);
    }

    [Test]
    public async Task It_returns_the_buffer_and_propagates_a_failed_read()
    {
        var failure = new IOException("Body read failed");
        using var stream = new AsyncReadStream(
            (destination, _) =>
            {
                destination.Span[0] = 42;
                throw failure;
            }
        );
        var pool = new TrackingPool();

        Func<Task> read = () =>
            JsonBodyReader.ReadAsync(stream, StringComparer.Ordinal, CancellationToken.None, pool).AsTask();

        (await read.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(failure);
        pool.ReturnCount.Should().Be(1);
        pool.Outstanding.Should().BeEmpty();
        stream.CanRead.Should().BeTrue();
    }

    [TestCase(false, 4096)]
    [TestCase(true, 1)]
    public async Task It_honors_cancellation_during_a_read_and_returns_the_buffer(
        bool fillBufferFirst,
        int expectedPendingReadSize
    )
    {
        using var cancellation = new CancellationTokenSource();
        var readStarted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stream = new AsyncReadStream(
            async (destination, token) =>
            {
                if (fillBufferFirst)
                {
                    fillBufferFirst = false;
                    destination.Span.Fill(42);
                    return destination.Length;
                }
                destination.Span[0] = 42;
                readStarted.SetResult(destination.Length);
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return 0;
            }
        );
        var pool = new TrackingPool();

        var reading = JsonBodyReader
            .ReadAsync(stream, StringComparer.Ordinal, cancellation.Token, pool)
            .AsTask();
        int pendingReadSize = await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();

        Func<Task> finish = () => reading.WaitAsync(TimeSpan.FromSeconds(5));
        (await finish.Should().ThrowAsync<OperationCanceledException>())
            .Which.CancellationToken.Should()
            .Be(cancellation.Token);
        pendingReadSize.Should().Be(expectedPendingReadSize);
        pool.ReturnCount.Should().Be(1);
        pool.Outstanding.Should().BeEmpty();
        stream.CanRead.Should().BeTrue();
    }

    private sealed class TrackingPool : ArrayPool<byte>
    {
        public HashSet<byte[]> Outstanding { get; } = [];
        public int ReturnCount { get; private set; }
        public int LargestRental { get; private set; }

        public override byte[] Rent(int minimumLength)
        {
            byte[] buffer = new byte[minimumLength];
            LargestRental = Math.Max(LargestRental, buffer.Length);
            Outstanding.Add(buffer);
            return buffer;
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            Outstanding.Remove(array).Should().BeTrue();
            array
                .AsSpan()
                .ContainsAnyExcept((byte)0)
                .Should()
                .BeFalse("request bytes must be cleared before return");
            // Simulate immediate reuse by another request.
            array.AsSpan().Fill(0xFF);
            ReturnCount++;
        }
    }

    private sealed class AsyncReadStream(Func<Memory<byte>, CancellationToken, ValueTask<int>> read) : Stream
    {
        private bool _disposed;
        public override bool CanRead => !_disposed;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        ) => read(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            base.Dispose(disposing);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void Flush() => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
