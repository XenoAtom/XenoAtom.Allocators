// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using BenchmarkDotNet.Attributes;

namespace XenoAtom.Allocators.Bench;

/// <summary>
/// A new allocator where each allocation needs a new chunk: the cost and the managed memory of the first allocations.
/// </summary>
[MemoryDiagnoser]
public class BenchNewChunks
{
    [Params(1, 16, 1000)]
    public int ChunkCount;

    [Benchmark]
    public ulong NewChunks()
    {
        var allocator = new TlsfAllocator(new FakeChunkAllocator(65536), 64);
        ulong sum = 0;
        for (int i = 0; i < ChunkCount; i++)
        {
            sum += allocator.Allocate(65536).Address;
        }
        return sum;
    }
}
