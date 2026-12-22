// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Allocators.Tests;

/// <summary>
/// A chunk allocator without memory, which checks how it is used and can return unusual chunks, fail or throw.
/// </summary>
internal sealed class TestChunkAllocator(uint chunkSize, uint misalignment = 0) : IMemoryChunkAllocator
{
    private ulong _nextId;
    private ulong _nextAddress = 1UL << 40;

    /// <summary>The chunks that are not freed.</summary>
    public Dictionary<ulong, MemoryChunk> Live { get; } = new();

    /// <summary>The sizes requested, also when the request failed.</summary>
    public List<uint> Requests { get; } = new();

    /// <summary>Changes the result of a request: receives the requested size and returns the size of the chunk, or 0 to fail.</summary>
    public Func<uint, uint>? GetSize { get; set; }

    /// <summary>Called before a chunk is freed.</summary>
    public Action<MemoryChunkId>? Freeing { get; set; }

    public bool TryAllocateChunk(MemorySize minSize, out MemoryChunk chunk)
    {
        Requests.Add(minSize);
        var size = GetSize?.Invoke(minSize) ?? Math.Max(chunkSize, minSize.Value);
        if (size == 0)
        {
            chunk = default;
            return false;
        }

        chunk = new MemoryChunk(_nextId++, _nextAddress + misalignment, size);
        _nextAddress += 1UL << 33;
        Live.Add(chunk.Id, chunk);
        return true;
    }

    public void FreeChunk(MemoryChunkId chunkId)
    {
        Freeing?.Invoke(chunkId);
        Assert.IsTrue(Live.Remove(chunkId), $"The chunk {chunkId} is not allocated");
    }
}
