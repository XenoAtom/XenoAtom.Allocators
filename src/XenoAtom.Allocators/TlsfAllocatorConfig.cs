// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Allocators;

/// <summary>
/// Default configuration for <see cref="TlsfAllocator"/>.
/// </summary>
public readonly record struct TlsfAllocatorConfig()
{
    /// <summary>
    /// Gets or sets the minimum size/alignment of an allocation. An allocation can request a larger alignment.
    /// </summary>
    public uint Alignment { get; init; } = 64;

    /// <summary>
    /// Gets or sets the number of chunks that can be allocated before the internal array of chunks has to grow.
    /// </summary>
    public uint PreAllocatedChunkCount { get; init; } = 4;

    /// <summary>
    /// Gets or sets the number of blocks that can be used before the internal array of blocks has to grow.
    /// </summary>
    /// <remarks>
    /// There is one block per allocation and per free range of memory, and a block takes 32 bytes of managed memory. The array doubles its size when it is full:
    /// set this value to the expected maximum to avoid the copy.
    /// </remarks>
    public uint PreAllocatedAvailableBlockCount { get; init; } = 16;
}