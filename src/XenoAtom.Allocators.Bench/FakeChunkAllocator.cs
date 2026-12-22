// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Allocators.Bench;

/// <summary>
/// Gives chunks of addresses without any memory behind them, to measure only the TLSF allocator.
/// </summary>
internal sealed class FakeChunkAllocator(uint chunkSize) : IMemoryChunkAllocator
{
    private ulong _nextId;
    private ulong _nextAddress = 1UL << 32;

    public ulong TotalSize { get; private set; }

    public bool TryAllocateChunk(MemorySize minSize, out MemoryChunk chunk)
    {
        var size = Math.Max(chunkSize, minSize.Value);
        chunk = new MemoryChunk(_nextId++, _nextAddress, size);
        _nextAddress += 1UL << 32;
        TotalSize += size;
        return true;
    }

    public void FreeChunk(MemoryChunkId chunkId)
    {
    }
}
