// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Allocators;

/// <summary>
/// Base interface for a memory allocator of chunks.
/// </summary>
/// <remarks>
/// The methods must not use the <see cref="TlsfAllocator"/> that calls them.
/// </remarks>
public interface IMemoryChunkAllocator
{
    /// <summary>
    /// Allocates a new chunk of memory.
    /// </summary>
    /// <remarks>
    /// The address of the chunk should be a multiple of the alignment of the <see cref="TlsfAllocator"/>. Otherwise the beginning of the chunk is not used.
    /// If the chunk cannot contain the allocation because its address does not have the necessary alignment (of the allocator, or of the allocation if it is larger),
    /// the chunk is freed. This method is then called again, at most once, with a size that has room for the alignment, unless this size is above the maximum of 4 GB.
    /// </remarks>
    /// <param name="minSize">The minimum size. Usually the size returned by an allocator can be much bigger.</param>
    /// <param name="chunk">The allocated memory chunk. Its identifier must be different from the ones of the other chunks that are not freed.</param>
    /// <returns><c>true</c> if the allocation was successful; otherwise <c>false</c>.</returns>
    bool TryAllocateChunk(MemorySize minSize, out MemoryChunk chunk);

    /// <summary>
    /// Frees a chunk of memory.
    /// </summary>
    /// <param name="chunk">The identifier of the chunk, from <see cref="MemoryChunk.Id"/>.</param>
    void FreeChunk(MemoryChunkId chunk);
}