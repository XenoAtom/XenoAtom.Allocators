// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using BenchmarkDotNet.Attributes;

namespace XenoAtom.Allocators.Bench;

/// <summary>
/// The operations of the allocator without the cost of the memory itself. The sizes and the order are computed before.
/// </summary>
public class BenchOperations
{
    private const int Count = 2048;
    private const int LiveCount = 8192;

    private static readonly int[] AllocSizes = [64, 96, 150, 200, 400, 1024, 4096];

    private readonly TlsfAllocator _allocator = new(new FakeChunkAllocator(65536), 64);
    private readonly TlsfAllocator _churnAllocator = new(new FakeChunkAllocator(1024 * 1024), 64);
    private readonly TlsfAllocationToken[] _tokens = new TlsfAllocationToken[Count];
    private readonly TlsfAllocationToken[] _liveTokens = new TlsfAllocationToken[LiveCount];
    private readonly uint[] _sizes = new uint[Count];
    private readonly uint[] _churnSizes = new uint[Count];
    private readonly int[] _churnSlots = new int[Count];
    private readonly int[] _shuffled = new int[Count];

    [GlobalSetup]
    public void Setup()
    {
        var random = new Random(42);
        for (int i = 0; i < Count; i++)
        {
            _sizes[i] = (uint)AllocSizes[random.Next(AllocSizes.Length)];
            _churnSizes[i] = NextLogUniform(random, 16, 32768);
            _churnSlots[i] = random.Next(LiveCount);
            _shuffled[i] = i;
        }
        random.Shuffle(_shuffled);

        for (int i = 0; i < LiveCount; i++)
        {
            _liveTokens[i] = _churnAllocator.Allocate(NextLogUniform(random, 16, 32768));
        }

        // Reaches the steady state, so that Churn does not depend on the number of times it is called
        for (int i = 0; i < 200; i++)
        {
            Churn();
        }
    }

    internal static uint NextLogUniform(Random random, double min, double max) => (uint)(min * Math.Pow(max / min, random.NextDouble()));

    /// <summary>An allocation freed at once.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public void AllocateFree()
    {
        var allocator = _allocator;
        foreach (var size in _sizes)
        {
            allocator.Free(allocator.Allocate(size));
        }
    }

#if HAS_ALIGNMENT_PER_ALLOCATION
    private readonly TlsfAllocator _alignedAllocator = new(new FakeChunkAllocator(65536), 64);
    private readonly TlsfAllocator _alignedChurnAllocator = new(new FakeChunkAllocator(1024 * 1024), 64);
    private readonly TlsfAllocationToken[] _alignedLiveTokens = new TlsfAllocationToken[LiveCount];

    [GlobalSetup(Targets = [nameof(AllocateFreeAligned), nameof(ChurnAligned)])]
    public void SetupAligned()
    {
        Setup();

        // The next allocations need a padding after this one
        _alignedAllocator.Allocate(64);

        var random = new Random(42);
        for (int i = 0; i < LiveCount; i++)
        {
            _alignedLiveTokens[i] = _alignedChurnAllocator.Allocate(NextLogUniform(random, 16, 32768), 256);
        }
        for (int i = 0; i < 200; i++)
        {
            ChurnAligned();
        }
    }

    /// <summary>Like <see cref="AllocateFree"/> with an alignment of 4 KB: the padding and the rest of the chunk are free blocks.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public void AllocateFreeAligned()
    {
        var allocator = _alignedAllocator;
        foreach (var size in _sizes)
        {
            allocator.Free(allocator.Allocate(size, 4096));
        }
    }

    /// <summary>Like <see cref="Churn"/>, with an alignment of 256 bytes for all the allocations.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public void ChurnAligned()
    {
        var allocator = _alignedChurnAllocator;
        var tokens = _alignedLiveTokens;
        var slots = _churnSlots;
        var sizes = _churnSizes;
        for (int i = 0; i < slots.Length; i++)
        {
            ref var token = ref tokens[slots[i]];
            allocator.Free(token);
            token = allocator.Allocate(sizes[i], 256);
        }
    }
#endif

    [Benchmark(OperationsPerInvoke = Count)]
    public void FreeInOrder()
    {
        AllocateAll();
        var allocator = _allocator;
        foreach (var token in _tokens)
        {
            allocator.Free(token);
        }
    }

    [Benchmark(OperationsPerInvoke = Count)]
    public void FreeInReverseOrder()
    {
        AllocateAll();
        var allocator = _allocator;
        var tokens = _tokens;
        for (int i = tokens.Length - 1; i >= 0; i--)
        {
            allocator.Free(tokens[i]);
        }
    }

    [Benchmark(OperationsPerInvoke = Count)]
    public void FreeInRandomOrder()
    {
        AllocateAll();
        var allocator = _allocator;
        var tokens = _tokens;
        foreach (var index in _shuffled)
        {
            allocator.Free(tokens[index]);
        }
    }

    /// <summary>Replaces allocations at random among 8192 live ones, from 16 bytes to 32 KB.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public void Churn()
    {
        var allocator = _churnAllocator;
        var tokens = _liveTokens;
        var slots = _churnSlots;
        var sizes = _churnSizes;
        for (int i = 0; i < slots.Length; i++)
        {
            ref var token = ref tokens[slots[i]];
            allocator.Free(token);
            token = allocator.Allocate(sizes[i]);
        }
    }

    private void AllocateAll()
    {
        var allocator = _allocator;
        var tokens = _tokens;
        var sizes = _sizes;
        for (int i = 0; i < tokens.Length; i++)
        {
            tokens[i] = allocator.Allocate(sizes[i]);
        }
    }
}
