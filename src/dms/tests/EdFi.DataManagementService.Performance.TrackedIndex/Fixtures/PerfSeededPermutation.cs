// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;

/// <summary>
/// A seeded, invertible shuffle of 0 through size - 1 that holds no table: a four-round Feistel network
/// over the enclosing power of four, re-applied until the value lands in range.
/// </summary>
public sealed class PerfSeededPermutation
{
    private const int Rounds = 4;

    private readonly int _size;
    private readonly ulong _seed;
    private readonly int _halfBits;
    private readonly ulong _halfMask;

    public PerfSeededPermutation(int size, ulong seed)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        _size = size;
        _seed = seed;
        _halfBits = 1;
        while (1L << (2 * _halfBits) < size)
        {
            _halfBits++;
        }

        _halfMask = (1UL << _halfBits) - 1;
    }

    public long Apply(long value)
    {
        ulong current = Checked(value);
        do
        {
            ulong left = current >> _halfBits;
            ulong right = current & _halfMask;
            for (int round = 0; round < Rounds; round++)
            {
                (left, right) = (right, left ^ RoundValue(right, round));
            }

            current = (left << _halfBits) | right;
        } while (current >= (ulong)_size);

        return (long)current;
    }

    public long Invert(long value)
    {
        ulong current = Checked(value);
        do
        {
            ulong left = current >> _halfBits;
            ulong right = current & _halfMask;
            for (int round = Rounds - 1; round >= 0; round--)
            {
                (left, right) = (right ^ RoundValue(left, round), left);
            }

            current = (left << _halfBits) | right;
        } while (current >= (ulong)_size);

        return (long)current;
    }

    /// <summary>
    /// The SplitMix64 finalizer, spelled out so the data never depends on a runtime's generator.
    /// </summary>
    public static ulong Mix(ulong value)
    {
        unchecked
        {
            value += 0x9E3779B97F4A7C15UL;
            value = (value ^ (value >> 30)) * 0xBF58476D1CE4E5B9UL;
            value = (value ^ (value >> 27)) * 0x94D049BB133111EBUL;
            return value ^ (value >> 31);
        }
    }

    private ulong RoundValue(ulong half, int round) =>
        Mix(half ^ Mix(_seed ^ ((ulong)(round + 1) << 56))) & _halfMask;

    private ulong Checked(long value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(value, _size);
        return (ulong)value;
    }
}
