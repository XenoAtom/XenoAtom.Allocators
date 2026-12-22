// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Collections;

namespace XenoAtom.Allocators;

/// <summary>
/// This is a TLSF (Two-Level Segregated Fit) allocator following the paper http://www.gii.upv.es/tlsf/files/papers/ecrts04_tlsf.pdf
/// 
/// But with the following modifications:
/// - We are relying on a backend allocator for the chunks.
/// - We are not storing the block headers in the allocated memory but in separate array as the memory allocated from chunks might not be accessible from CPU (e.g GPU).
/// 
/// With its backend allocator, this allocator is dynamic and its size can grow as needed. This allocator doesn't allocate memory by itself,
/// but use a backend allocator to allocate chunks of memory. It is agnostic of the backend allocator (that can allocate memory from RAM or GPU memory...etc.).
/// </summary>
/// <remarks>
/// The minimum alignment is 64 bytes. The memory overhead is 32 bytes per block (an allocation or a free range of memory), in managed memory and not in the chunks.
/// Note that this class is not thread safe and should be guarded by a lock if used in a multi-threaded environment.
/// The rationale is that this allocator can be used with Thread Local Storage (TLS) buffers that are not shared between threads and don't need locking.
/// </remarks>
public sealed unsafe class TlsfAllocator
{
    private readonly IMemoryChunkAllocator _context;
    private readonly uint _alignment;
    private Block[] _blocks; // Grows by doubling its size: get the room first (ReserveBlocks), then the references to the blocks
    private int _blockCount;
    private int _indexToFirstAvailableBlock;
    private UnsafeList<Chunk> _chunks;
    private BinsDirectory _bins;

    // Constants
    private const int BaseBin0Log2 = 10; // The first level bin 0 is for the sizes below 1024 bytes, then there is one first level bin per power of two
    private const int BinCount = 32 - BaseBin0Log2 + 1;
    private const int SubBinsLog2 = 4; // It means that we have 16 sub-bins
    private const int SubBinCount = 1 << SubBinsLog2;
    private const int TotalBinCount = BinCount * SubBinCount;
    private const int MinAlignment = 1 << (BaseBin0Log2 - SubBinsLog2); // Minimum alignment is 64 bytes

    /// <summary>
    /// Creates a new instance of <see cref="TlsfAllocator"/>.
    /// </summary>
    /// <param name="context">The allocator context.</param>
    /// <param name="alignment">The requested alignment, a power of 2. The minimum is 64 bytes.</param>
    /// <exception cref="ArgumentNullException">If <paramref name="context"/> is null.</exception>
    /// <exception cref="InvalidOperationException">If the alignment is not a power of 2.</exception>
    public TlsfAllocator(IMemoryChunkAllocator context, uint alignment) : this(context, new TlsfAllocatorConfig() { Alignment = alignment })
    {
    }

    /// <summary>
    /// Creates a new instance of <see cref="TlsfAllocator"/>.
    /// </summary>
    /// <param name="context">The allocator context.</param>
    /// <param name="config">The configuration of this allocator.</param>
    /// <exception cref="ArgumentNullException">If <paramref name="context"/> is null.</exception>
    /// <exception cref="InvalidOperationException">If the alignment is not a power of 2.</exception>
    public TlsfAllocator(IMemoryChunkAllocator context, in TlsfAllocatorConfig config)
    {
        Debug.Assert(sizeof(Block) == 32);
        ArgumentNullException.ThrowIfNull(context);

        var alignment = config.Alignment;
        if (!BitOperations.IsPow2(alignment))
        {
            throw new InvalidOperationException($"Alignment must be a power of 2. Alignment value `{alignment}` is invalid.");
        }
        _context = context;
        _alignment = Math.Max(MinAlignment, alignment);
        _chunks = new UnsafeList<Chunk>((int)config.PreAllocatedChunkCount);
        _blocks = config.PreAllocatedAvailableBlockCount == 0 ? [] : new Block[config.PreAllocatedAvailableBlockCount];
        _indexToFirstAvailableBlock = -1;
        _bins.Initialize();
    }

    /// <summary>
    /// Gets the associated chunk allocator.
    /// </summary>
    public IMemoryChunkAllocator ChunkAllocator => _context;

    /// <summary>
    /// Gets a read-only span of the chunks allocated by this allocator.
    /// </summary>
    public ReadOnlySpan<TlsfChunk> Chunks => MemoryMarshal.Cast<Chunk, TlsfChunk>(_chunks.AsSpan());

    /// <summary>
    /// Allocate a block of memory of the specified size.
    /// </summary>
    /// <param name="size">The requested size</param>
    /// <returns>An allocation with the requested size rounded up to the alignment of this allocator. A size of 0 is rounded up to the alignment too.</returns>
    /// <exception cref="OutOfMemoryException">If the allocation failed.</exception>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public TlsfAllocation Allocate(uint size)
    {
        if (!TryAllocateCore(size, out var allocation))
        {
            ThrowOutOfMemory(size);
        }
        return allocation;
    }

    /// <summary>
    /// Tries to allocate a block of memory of the specified size.
    /// </summary>
    /// <param name="size">The requested size</param>
    /// <param name="allocation">An allocation with the requested size rounded up to the alignment of this allocator if the result of this function is <c>true</c>. A size of 0 is rounded up to the alignment too.</param>
    /// <returns><c>true</c> if the allocation was successful; otherwise <c>false</c>.</returns>
    /// <remarks>
    /// The allocation fails if the size rounded up to the alignment is not below 4 GB, or if no free block is large enough and the chunk allocator does not provide a chunk that can contain it.
    /// It takes a constant time, except when the array of blocks grows, and before asking for a new chunk: the free blocks whose size is close to the requested size are then checked one by one.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool TryAllocate(MemorySize size, out TlsfAllocation allocation) => TryAllocateCore(size.Value, out allocation);

    /// <summary>
    /// Allocate a block of memory of the specified size, with an address that is a multiple of the specified alignment.
    /// </summary>
    /// <param name="size">The requested size</param>
    /// <param name="alignment">The alignment of the address, a power of 2. Below the alignment of this allocator, it is the same as <see cref="Allocate(uint)"/>.</param>
    /// <returns>An allocation with the requested size rounded up to the alignment of this allocator, and not to <paramref name="alignment"/>. A size of 0 is rounded up to the alignment of this allocator too.</returns>
    /// <exception cref="ArgumentException">If <paramref name="alignment"/> is not a power of 2.</exception>
    /// <exception cref="OutOfMemoryException">If the allocation failed.</exception>
    public TlsfAllocation Allocate(uint size, uint alignment)
    {
        if (!TryAllocate(size, alignment, out var allocation))
        {
            ThrowOutOfMemory(size, alignment);
        }
        return allocation;
    }

    /// <summary>
    /// Tries to allocate a block of memory of the specified size, with an address that is a multiple of the specified alignment.
    /// </summary>
    /// <param name="size">The requested size</param>
    /// <param name="alignment">The alignment of the address, a power of 2. Below the alignment of this allocator, it is the same as <see cref="TryAllocate(MemorySize, out TlsfAllocation)"/>.</param>
    /// <param name="allocation">An allocation with the requested size rounded up to the alignment of this allocator, and not to <paramref name="alignment"/>, if the result of this function is <c>true</c>. A size of 0 is rounded up to the alignment of this allocator too.</param>
    /// <returns><c>true</c> if the allocation was successful; otherwise <c>false</c>.</returns>
    /// <exception cref="ArgumentException">If <paramref name="alignment"/> is not a power of 2.</exception>
    /// <remarks>
    /// The memory skipped to align the address stays free for other allocations.
    /// The allocation fails if the size rounded up to the alignment of this allocator is not below 4 GB, or if no free block can contain it at an aligned address and the chunk allocator does not provide a chunk that can.
    /// It takes a constant time, except when the array of blocks grows, and before asking for a new chunk: the free blocks that are large enough for the size, but maybe not for the alignment, are then checked one by one.
    /// </remarks>
    public bool TryAllocate(MemorySize size, uint alignment, out TlsfAllocation allocation)
    {
        if (!BitOperations.IsPow2(alignment))
        {
            ThrowInvalidAlignment(alignment);
        }
        // Any block has the alignment of this allocator
        return alignment <= _alignment ? TryAllocate(size, out allocation) : TryAllocateAligned(size.Value, alignment, out allocation);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryAllocateAligned(uint size, uint alignment, out TlsfAllocation allocation)
    {
        // The size is 0 only if its rounding is above the maximum
        var blockSize = (Math.Max(size, 1) + _alignment - 1) & (0 - _alignment);
        var freeBlockIndex = blockSize == 0 ? -1 : FindAlignedBlockOrAllocateChunk(blockSize, alignment);
        if (freeBlockIndex < 0)
        {
            allocation = default;
            return false;
        }

        // Get the new blocks before any change and before the references, as the array of blocks might grow: one for the padding, one for the rest
        var padding = GetPadding(GetBlockAt(freeBlockIndex), alignment);
        ReserveAvailableBlocks((padding != 0 ? 1 : 0) + (GetBlockAt(freeBlockIndex).Size - padding != blockSize ? 1 : 0));
        var paddingBlockIndex = padding != 0 ? GetNextAvailableBlockIndex() : -1;

        ref var blocks = ref MemoryMarshal.GetArrayDataReference(_blocks);
        ref var freeBlock = ref GetBlockAt(ref blocks, freeBlockIndex);
        RemoveBlockFromFreeList(ref blocks, ref freeBlock, GetBin(freeBlock.Size));
        if (padding != 0)
        {
            // The padding becomes a free block. The block before it is always used, so there is nothing to merge until this allocation is freed.
            ref var chunk = ref _chunks.UnsafeGetRefAt((nint)freeBlock.ChunkIndex);
            var previousBlockIndex = freeBlock.PhysicalLink.Previous;
            ref var paddingBlock = ref GetBlockAt(ref blocks, paddingBlockIndex);
            paddingBlock.ChunkIndex = freeBlock.ChunkIndex;
            paddingBlock.OffsetIntoChunk = freeBlock.OffsetIntoChunk;
            paddingBlock.Size = padding;
            paddingBlock.IsUsed = false;
            paddingBlock.PhysicalLink.Previous = previousBlockIndex;
            paddingBlock.PhysicalLink.Next = freeBlockIndex;
            if (previousBlockIndex < 0)
            {
                chunk.FirstBlockInPhysicalOrder = paddingBlockIndex;
            }
            else
            {
                GetBlockAt(ref blocks, previousBlockIndex).PhysicalLink.Next = paddingBlockIndex;
            }
            chunk.FreeBlockCount++;
            InsertBlockIntoFreeList(ref blocks, ref paddingBlock, paddingBlockIndex, GetBin(padding));

            freeBlock.OffsetIntoChunk += padding;
            freeBlock.Size -= padding;
            freeBlock.PhysicalLink.Previous = paddingBlockIndex;
        }

        // The free block starts at an aligned address: insert it last, as it must be the first of its bin
        var bin = GetBin(freeBlock.Size);
        InsertBlockIntoFreeList(ref blocks, ref freeBlock, freeBlockIndex, bin);
        allocation = AllocateFromFirstFreeBlock(ref blocks, freeBlockIndex, bin, blockSize);
        return true;
    }

    // Inlined in the two public methods, which are not inlined in their callers: Allocate would otherwise read back the whole allocation just after its fields are written, which is slow
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryAllocateCore(uint size, out TlsfAllocation allocation)
    {
        // We align the size to the alignment (so free blocks are always aligned)
        var alignment = _alignment;
        var blockSize = (size + alignment - 1) & (0 - alignment);
        if (blockSize == 0)
        {
            // Either the size is 0, or its rounding is above the maximum
            if (size != 0) goto Failed;
            blockSize = alignment;
        }

        // The blocks of the bin of this size can be smaller than the size, as a bin is for a range of sizes. Only the first one is checked here.
        ref var blocks = ref MemoryMarshal.GetArrayDataReference(_blocks);
        var bin = GetBin(blockSize);
        var freeBlockIndex = _bins.GetFirstFreeBlockIndexRefAt(bin);
        if (freeBlockIndex < 0 || GetBlockAt(ref blocks, freeBlockIndex).Size < blockSize)
        {
            // Any block of the next bins is large enough
            var nextBin = _bins.GetNextBin(bin + 1);
            if (nextBin >= 0)
            {
                bin = nextBin;
                freeBlockIndex = _bins.GetFirstFreeBlockIndexRefAt(bin);
            }
            else
            {
                freeBlockIndex = FindInBinOrAllocateChunk(blockSize, freeBlockIndex);
                if (freeBlockIndex < 0) goto Failed;
                blocks = ref MemoryMarshal.GetArrayDataReference(_blocks);
                bin = GetBin(GetBlockAt(ref blocks, freeBlockIndex).Size);
            }
        }

        allocation = AllocateFromFirstFreeBlock(ref blocks, freeBlockIndex, bin, blockSize);
        return true;

    Failed:
        allocation = default;
        return false;
    }

    /// <summary>
    /// Allocates the beginning of a free block, which must be the first one of its bin and large enough.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private TlsfAllocation AllocateFromFirstFreeBlock(ref Block blocks, int freeBlockIndex, int bin, uint blockSize)
    {
        var usedBlockIndex = freeBlockIndex;
        if (GetBlockAt(ref blocks, freeBlockIndex).Size != blockSize)
        {
            // Get the new block before the references, as the array of blocks might grow
            usedBlockIndex = _indexToFirstAvailableBlock;
            if (usedBlockIndex >= 0)
            {
                _indexToFirstAvailableBlock = GetBlockAt(ref blocks, usedBlockIndex).FreeLink.Next;
            }
            else
            {
                usedBlockIndex = AddBlock();
                blocks = ref MemoryMarshal.GetArrayDataReference(_blocks);
            }
        }

        ref var freeBlock = ref GetBlockAt(ref blocks, freeBlockIndex);
        ref var chunk = ref _chunks.UnsafeGetRefAt((nint)freeBlock.ChunkIndex);
        var offsetIntoChunk = freeBlock.OffsetIntoChunk;
        chunk.TotalAllocated += blockSize;
        chunk.UsedBlockCount++;

        if (usedBlockIndex != freeBlockIndex)
        {
            // The free block keeps the end of its memory, and a new used block takes the beginning
            var newFreeBlockSize = freeBlock.Size - blockSize;
            var previousBlockIndex = freeBlock.PhysicalLink.Previous;
            freeBlock.OffsetIntoChunk = offsetIntoChunk + blockSize;
            freeBlock.Size = newFreeBlockSize;
            freeBlock.PhysicalLink.Previous = usedBlockIndex;

            ref var usedBlock = ref GetBlockAt(ref blocks, usedBlockIndex);
            usedBlock.ChunkIndex = freeBlock.ChunkIndex;
            usedBlock.OffsetIntoChunk = offsetIntoChunk;
            usedBlock.Size = blockSize;
            usedBlock.IsUsed = true;
            usedBlock.FreeLink = BlockLinks.Undefined;
            usedBlock.PhysicalLink.Previous = previousBlockIndex;
            usedBlock.PhysicalLink.Next = freeBlockIndex;

            if (previousBlockIndex < 0)
            {
                chunk.FirstBlockInPhysicalOrder = usedBlockIndex;
            }
            else
            {
                GetBlockAt(ref blocks, previousBlockIndex).PhysicalLink.Next = usedBlockIndex;
            }

            // Move the free block to its new bin if necessary
            var newBin = GetBin(newFreeBlockSize);
            if (newBin != bin)
            {
                RemoveFirstBlockFromFreeList(ref blocks, ref freeBlock, freeBlockIndex, bin);
                InsertBlockIntoFreeList(ref blocks, ref freeBlock, freeBlockIndex, newBin);
            }
        }
        else
        {
            // The block is occupied entirely
            RemoveFirstBlockFromFreeList(ref blocks, ref freeBlock, freeBlockIndex, bin);
            freeBlock.IsUsed = true;
            chunk.FreeBlockCount--;
            Debug.Assert(chunk.FreeBlockCount >= 0);
        }

        return new TlsfAllocation(new(usedBlockIndex), chunk.Info.Id, chunk.Info.BaseAddress + offsetIntoChunk, blockSize);
    }

    /// <summary>
    /// Frees an allocation.
    /// </summary>
    /// <param name="allocationToken">The allocation token to free.</param>
    /// <exception cref="ArgumentException">If the token is not the one of a current allocation.</exception>
    /// <remarks>
    /// The tokens are reused and do not identify their allocator. A token that is already freed, or that comes from another allocator, is not detected if it is also the token of a current allocation of this allocator:
    /// this allocation would be freed instead.
    /// </remarks>
    public void Free(TlsfAllocationToken allocationToken)
    {
        int blockIndex = allocationToken.BlockIndex;
        if ((uint)blockIndex >= (uint)_blockCount)
        {
            ThrowInvalidToken(blockIndex);
        }

        ref var blocks = ref MemoryMarshal.GetArrayDataReference(_blocks);
        ref var block = ref GetBlockAt(ref blocks, blockIndex);
        if (!block.IsUsed)
        {
            ThrowAlreadyFree(blockIndex);
        }

        // Update statistics for the chunk
        ref var chunk = ref _chunks.UnsafeGetRefAt((nint)block.ChunkIndex);
        var size = block.Size;
        chunk.TotalAllocated -= size;
        chunk.UsedBlockCount--;
        Debug.Assert(chunk.UsedBlockCount >= 0);

        var previousBlockIndex = block.PhysicalLink.Previous;
        var nextBlockIndex = block.PhysicalLink.Next;

        if (nextBlockIndex >= 0)
        {
            ref var nextBlock = ref GetBlockAt(ref blocks, nextBlockIndex);
            if (!nextBlock.IsUsed)
            {
                if (previousBlockIndex >= 0 && !GetBlockAt(ref blocks, previousBlockIndex).IsUsed)
                {
                    // Both neighbors are free: the next block is removed, and the previous one gets everything below
                    size += nextBlock.Size;
                    nextBlockIndex = nextBlock.PhysicalLink.Next;
                    RemoveBlockFromFreeList(ref blocks, ref nextBlock, GetBin(nextBlock.Size));
                    MarkBlockAsAvailable(ref nextBlock, block.PhysicalLink.Next);
                    chunk.FreeBlockCount--;
                }
                else
                {
                    // The next block grows at its beginning
                    nextBlock.OffsetIntoChunk = block.OffsetIntoChunk;
                    nextBlock.PhysicalLink.Previous = previousBlockIndex;
                    if (previousBlockIndex < 0)
                    {
                        chunk.FirstBlockInPhysicalOrder = nextBlockIndex;
                    }
                    else
                    {
                        GetBlockAt(ref blocks, previousBlockIndex).PhysicalLink.Next = nextBlockIndex;
                    }
                    MarkBlockAsAvailable(ref block, blockIndex);
                    GrowFreeBlock(ref blocks, ref nextBlock, nextBlockIndex, size);
                    return;
                }
            }
        }

        if (previousBlockIndex >= 0)
        {
            ref var previousBlock = ref GetBlockAt(ref blocks, previousBlockIndex);
            if (!previousBlock.IsUsed)
            {
                // The previous block grows at its end
                previousBlock.PhysicalLink.Next = nextBlockIndex;
                if (nextBlockIndex >= 0)
                {
                    GetBlockAt(ref blocks, nextBlockIndex).PhysicalLink.Previous = previousBlockIndex;
                }
                MarkBlockAsAvailable(ref block, blockIndex);
                GrowFreeBlock(ref blocks, ref previousBlock, previousBlockIndex, size);
                return;
            }
        }

        block.IsUsed = false;
        chunk.FreeBlockCount++;
        InsertBlockIntoFreeList(ref blocks, ref block, blockIndex, GetBin(size));
    }

    /// <summary>
    /// Frees the chunks that have no allocation, by calling <see cref="IMemoryChunkAllocator.FreeChunk"/> for each of them.
    /// </summary>
    /// <returns>The number of chunks freed.</returns>
    /// <remarks>
    /// The allocator never frees a chunk that it has used by itself, except with <see cref="Reset"/>: call this method when the memory should be given back, for example after a peak.
    /// The allocations and their tokens stay valid, but the order of <see cref="Chunks"/> can change.
    /// If <see cref="IMemoryChunkAllocator.FreeChunk"/> throws an exception, its chunk is no longer part of this allocator, and the next empty chunks are not freed.
    /// </remarks>
    public int ReleaseEmptyChunks()
    {
        var count = 0;
        for (int i = _chunks.Count - 1; i >= 0; i--)
        {
            ref var chunk = ref _chunks.UnsafeGetRefAt(i);
            if (chunk.UsedBlockCount != 0)
            {
                continue;
            }

            // The free blocks are always merged, so an empty chunk is a single free block
            var chunkId = chunk.Info.Id;
            var blockIndex = chunk.FirstBlockInPhysicalOrder;
            ref var blocks = ref MemoryMarshal.GetArrayDataReference(_blocks);
            ref var block = ref GetBlockAt(ref blocks, blockIndex);
            Debug.Assert(!block.IsUsed && block.PhysicalLink.Next < 0);
            RemoveBlockFromFreeList(ref blocks, ref block, GetBin(block.Size));
            MarkBlockAsAvailable(ref block, blockIndex);

            // The last chunk, which is not empty, takes the place of this one
            var lastChunk = _chunks.RemoveLast();
            if (i < _chunks.Count)
            {
                _chunks.UnsafeGetRefAt(i) = lastChunk;
                for (var index = lastChunk.FirstBlockInPhysicalOrder; index >= 0; index = GetBlockAt(ref blocks, index).PhysicalLink.Next)
                {
                    GetBlockAt(ref blocks, index).ChunkIndex = (uint)i;
                }
            }

            _context.FreeChunk(chunkId);
            count++;
        }
        return count;
    }

    /// <summary>
    /// Free all the chunks allocated by this allocator and reset all the internal state.
    /// </summary>
    /// <remarks>
    /// If <see cref="IMemoryChunkAllocator.FreeChunk"/> throws an exception, the other chunks are still freed, then the first exception is thrown.
    /// </remarks>
    public void Reset()
    {
        ExceptionDispatchInfo? exception = null;
        for (int i = 0; i < _chunks.Count; i++)
        {
            try
            {
                _context.FreeChunk(_chunks[i].Info.Id);
            }
            catch (Exception ex)
            {
                exception ??= ExceptionDispatchInfo.Capture(ex);
            }
        }
        _chunks.Clear();
        _blockCount = 0;
        _indexToFirstAvailableBlock = -1;
        _bins = default;
        _bins.Initialize();
        exception?.Throw();
    }

    /// <summary>
    /// Dumps the internal state of this allocator to a string.
    /// </summary>
    /// <param name="buffer">The buffer to receive the dump.</param>
    public void Dump(StringBuilder buffer)
    {
        buffer.AppendLine("TLSF Allocator");
        buffer.AppendLine("==============");
        buffer.AppendLine();
        buffer.AppendLine($"Alignment: {_alignment}");
        buffer.AppendLine();
        if (_chunks.Count == 0)
        {
            buffer.AppendLine("No chunks allocated");
            buffer.AppendLine();
        }
        else
        {
            buffer.AppendLine($"Chunks: {_chunks.Count,2}");
            buffer.AppendLine("----------");
            for (int i = 0; i < _chunks.Count; i++)
            {
                ref var chunk = ref _chunks[i];
                buffer.AppendLine($"Chunk {chunk.Info.Id}:");
                buffer.AppendLine($"  BaseAddress: {chunk.Info.BaseAddress}");
                buffer.AppendLine($"  Size: {chunk.Info.Size}");
                buffer.AppendLine($"  TotalAllocated: {chunk.TotalAllocated}");
                buffer.AppendLine($"  UsedBlockCount: {chunk.UsedBlockCount}");
                buffer.AppendLine($"  FreeBlockCount: {chunk.FreeBlockCount}");
                buffer.AppendLine($"  FirstBlockInPhysicalOrder: {chunk.FirstBlockInPhysicalOrder}");
                buffer.AppendLine();
            }
        }


        bool hasBins = false;
        for (int i = 0; i < BinCount; i++)
        {
            var firstLevelBinSizeStart = i == 0 ? 0 : 1UL << (i + BaseBin0Log2 - 1);
            var firstLevelBinSizeEnd = 1UL << (i + BaseBin0Log2);
            var sizeOfSecondLevelBin = (firstLevelBinSizeEnd - firstLevelBinSizeStart) >> SubBinsLog2;

            var mask2 = _bins.GetSecondLevelBitmap(i);
            if (mask2 != 0)
            {
                if (!hasBins)
                {
                    buffer.AppendLine($"Bins: 0b{ToBin(_bins.GetFirstLevelBitmap())}");
                    buffer.AppendLine($"--------{new('-', 32)}");
                }

                buffer.AppendLine($"Bin L1 ({i}): [0x{firstLevelBinSizeStart:x}, 0x{firstLevelBinSizeEnd - 1:x}[ -> Mask: 0b{ToBin(mask2)}");
                for (int j = 0; j < SubBinCount; j++)
                {
                    if ((mask2 & (1 << j)) != 0)
                    {
                        var secondLevelBinSizeStart = firstLevelBinSizeStart + (uint)j * sizeOfSecondLevelBin;
                        var secondLevelBinSizeEnd = secondLevelBinSizeStart + sizeOfSecondLevelBin;

                        buffer.AppendLine($"  Bin L2 ({j}): [0x{secondLevelBinSizeStart:x}, 0x{secondLevelBinSizeEnd - 1:x}[ -> FirstFreeBlock: {_bins.GetFirstFreeBlockIndexRefAt(i * SubBinCount + j)}");
                    }
                }

                hasBins = true;
            }
        }

        if (!hasBins)
        {
            buffer.AppendLine("No bins allocated");
        }
        buffer.AppendLine();

        if (_blockCount == 0)
        {
            buffer.AppendLine("No blocks allocated");
            buffer.AppendLine();
        }
        else
        {

            buffer.AppendLine($"Blocks: {_blockCount,3}");
            buffer.AppendLine("-----------");
            var availableBlocks = new HashSet<int>();
            var nextAvailableIndex = _indexToFirstAvailableBlock;
            while (nextAvailableIndex >= 0)
            {
                availableBlocks.Add(nextAvailableIndex);
                nextAvailableIndex = GetBlockAt(nextAvailableIndex).FreeLink.Next;
            }

            const int C1 = 6;
            const int C2 = 5;
            const int C3 = 6;
            const int C4 = 6;
            const int C5 = 6;
            const int C6 = 14;
            const int C7 = 14;

            buffer.AppendLine($"{"Block",C1} {"Chunk",C2} {"Offset",C3} {"Size",C4} {"Status",C5} {"Free Links",C6} {"Phys Links",C7}");

            int firstBlockAvailableIndex = -1;
            for (int i = 0; i < _blockCount; i++)
            {
                if (availableBlocks.Contains(i))
                {
                    if (firstBlockAvailableIndex < 0)
                    {
                        firstBlockAvailableIndex = i;
                    }
                }
                else
                {
                    if (firstBlockAvailableIndex >= 0)
                    {
                        var length = i - firstBlockAvailableIndex;
                        buffer.AppendLine($"{$"[{(length == 1 ? firstBlockAvailableIndex : $"{firstBlockAvailableIndex}-{i - 1}")}]",C1} {$"",C2} {"",C3} {"",C4} {"Avail",C5} {"",C6} {"",C7}");
                        firstBlockAvailableIndex = -1;
                    }

                    ref var block = ref GetBlockAt(i);
                    buffer.AppendLine(
                        $"{$"[{i}]",C1} {$"{block.ChunkIndex}",C2} {block.OffsetIntoChunk,C3} {block.Size,C4} {(block.IsUsed ? "Used" : "Free"),C5} {$"{block.FreeLink.Previous,3} <-> {block.FreeLink.Next,3}",C6} {$"{block.PhysicalLink.Previous,3} <-> {block.PhysicalLink.Next,3}",C7}");
                }
            }

            if (firstBlockAvailableIndex >= 0)
            {
                var length = _blockCount - firstBlockAvailableIndex;
                buffer.AppendLine($"{$"[{(length == 1 ? firstBlockAvailableIndex : $"{firstBlockAvailableIndex}-{_blockCount - 1}")}]",C1} {$"",C2} {"",C3} {"",C4} {"Avail",C5} {"",C6} {"",C7}");
            }
        }
        
        static string ToBin<T>(T number) where T : unmanaged, IBinaryInteger<T>
        {
            var builder = new StringBuilder();
            var size = sizeof(T) * 8;
            for (int i = size - 1; i >= 0; i--)
            {
                builder.Append((number & (T.One << i)) != T.Zero ? '1' : '0');
                if (i > 0 && i % 4 == 0)
                {
                    builder.Append('_');
                }
            }
            return builder.ToString();
        }
    }

    [DoesNotReturn]
    private static void ThrowOutOfMemory(uint size) => throw new OutOfMemoryException($"Failed to allocate a block of size {size}");

    [DoesNotReturn]
    private static void ThrowOutOfMemory(uint size, uint alignment) => throw new OutOfMemoryException($"Failed to allocate a block of size {size} with an alignment of {alignment}");

    [DoesNotReturn]
    private static void ThrowInvalidAlignment(uint alignment) => throw new ArgumentException($"The alignment must be a power of 2. The value {alignment} is invalid.", nameof(alignment));

    [DoesNotReturn]
    private static void ThrowInvalidToken(int blockIndex) => throw new ArgumentException($"The block index {blockIndex} is out of range", "allocationToken");

    [DoesNotReturn]
    private static void ThrowAlreadyFree(int blockIndex) => throw new ArgumentException($"The block at index {blockIndex} is already free", "allocationToken");

    private int GetNextAvailableBlockIndex()
    {
        var index = _indexToFirstAvailableBlock;
        if (index < 0)
        {
            return AddBlock();
        }
        _indexToFirstAvailableBlock = GetBlockAt(index).FreeLink.Next;
        return index;
    }

    /// <summary>
    /// Adds a block at the end of the array. The references to the blocks are no longer valid after this call.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int AddBlock()
    {
        ReserveBlocks(1);
        return _blockCount++;
    }

    /// <summary>
    /// Makes sure that the next blocks can be taken without growing the array. The references to the blocks are no longer valid after this call.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ReserveAvailableBlocks(int count)
    {
        for (var index = _indexToFirstAvailableBlock; count > 0 && index >= 0; index = GetBlockAt(index).FreeLink.Next)
        {
            count--;
        }
        ReserveBlocks(count);
    }

    /// <summary>
    /// Makes sure that the array can contain more blocks. The references to the blocks are no longer valid after this call.
    /// </summary>
    private void ReserveBlocks(int count)
    {
        var length = (uint)_blocks.Length;
        var minLength = (uint)(_blockCount + count);
        if (minLength > length)
        {
            Array.Resize(ref _blocks, (int)Math.Max(minLength, Math.Min(Math.Max(length * 2, 16), (uint)Array.MaxLength)));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void MarkBlockAsAvailable(ref Block block, int blockIndex)
    {
        block.IsAvailable = true;
        block.FreeLink.Next = _indexToFirstAvailableBlock;
        _indexToFirstAvailableBlock = blockIndex;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref Block GetBlockAt(int index)
    {
        Debug.Assert(index >= 0 && index < _blockCount);
        return ref GetBlockAt(ref MemoryMarshal.GetArrayDataReference(_blocks), index);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref Block GetBlockAt(ref Block blocks, int index) => ref Unsafe.Add(ref blocks, (nint)(uint)index);

    /// <summary>
    /// Adds the size of a freed neighbor to a free block, and moves it to its new bin if necessary.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void GrowFreeBlock(ref Block blocks, ref Block block, int blockIndex, uint size)
    {
        var bin = GetBin(block.Size);
        size += block.Size;
        block.Size = size;
        var newBin = GetBin(size);
        if (newBin != bin)
        {
            RemoveBlockFromFreeList(ref blocks, ref block, bin);
            InsertBlockIntoFreeList(ref blocks, ref block, blockIndex, newBin);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RemoveFirstBlockFromFreeList(ref Block blocks, ref Block block, int blockIndex, int bin)
    {
        Debug.Assert(_bins.GetFirstFreeBlockIndexRefAt(bin) == blockIndex);
        var nextBlockIndex = block.FreeLink.Next;
        _bins.GetFirstFreeBlockIndexRefAt(bin) = nextBlockIndex;
        if (nextBlockIndex >= 0)
        {
            GetBlockAt(ref blocks, nextBlockIndex).FreeLink.Previous = -1;
        }
        else
        {
            _bins.ClearBit(bin);
        }
    }

    private void RemoveBlockFromFreeList(ref Block blocks, ref Block block, int bin)
    {
        var previousBlockIndex = block.FreeLink.Previous;
        var nextBlockIndex = block.FreeLink.Next;

        if (nextBlockIndex >= 0)
        {
            GetBlockAt(ref blocks, nextBlockIndex).FreeLink.Previous = previousBlockIndex;
        }

        if (previousBlockIndex >= 0)
        {
            GetBlockAt(ref blocks, previousBlockIndex).FreeLink.Next = nextBlockIndex;
        }
        else
        {
            // This block is the first of its free list
            _bins.GetFirstFreeBlockIndexRefAt(bin) = nextBlockIndex;
            if (nextBlockIndex < 0)
            {
                _bins.ClearBit(bin);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void InsertBlockIntoFreeList(ref Block blocks, ref Block block, int blockIndex, int bin)
    {
        ref var firstFreeBlockIndex = ref _bins.GetFirstFreeBlockIndexRefAt(bin);
        var nextBlockIndex = firstFreeBlockIndex;
        firstFreeBlockIndex = blockIndex;
        block.FreeLink.Previous = -1;
        block.FreeLink.Next = nextBlockIndex;
        if (nextBlockIndex >= 0)
        {
            GetBlockAt(ref blocks, nextBlockIndex).FreeLink.Previous = blockIndex;
        }
        else
        {
            _bins.SetBit(bin);
        }
    }

    /// <summary>
    /// Finds a free block when the bins above the bin of the size are empty.
    /// </summary>
    /// <param name="size">The size of the block, aligned.</param>
    /// <param name="blockIndex">The first free block of the bin of this size, or -1.</param>
    /// <returns>The index of a free block, which is the first of its bin, or -1 if there is no memory.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int FindInBinOrAllocateChunk(uint size, int blockIndex)
    {
        // Before asking for a new chunk, check the other blocks of the bin of this size
        ref var blocks = ref MemoryMarshal.GetArrayDataReference(_blocks);
        while (blockIndex >= 0)
        {
            ref var block = ref GetBlockAt(ref blocks, blockIndex);
            if (block.Size >= size)
            {
                var bin = GetBin(size);
                RemoveBlockFromFreeList(ref blocks, ref block, bin);
                InsertBlockIntoFreeList(ref blocks, ref block, blockIndex, bin);
                return blockIndex;
            }
            blockIndex = block.FreeLink.Next;
        }

        return AllocateChunk(size, _alignment);
    }

    /// <summary>
    /// Finds a free block that can contain a size at an aligned address, wherever it is in its bin.
    /// </summary>
    /// <param name="size">The size of the block, aligned to the alignment of this allocator.</param>
    /// <param name="alignment">The alignment of the address, above the alignment of this allocator.</param>
    /// <returns>The index of a free block, or -1 if there is no memory.</returns>
    private int FindAlignedBlockOrAllocateChunk(uint size, uint alignment)
    {
        // The first block of each bin. This always succeeds with a bin whose blocks have room for the largest padding.
        ref var blocks = ref MemoryMarshal.GetArrayDataReference(_blocks);
        var firstBin = _bins.GetNextBin(GetBin(size));
        for (var bin = firstBin; bin >= 0; bin = _bins.GetNextBin(bin + 1))
        {
            var blockIndex = _bins.GetFirstFreeBlockIndexRefAt(bin);
            if (CanContain(GetBlockAt(ref blocks, blockIndex), size, alignment))
            {
                return blockIndex;
            }
        }

        // Before asking for a new chunk, check the other blocks of these bins
        for (var bin = firstBin; bin >= 0; bin = _bins.GetNextBin(bin + 1))
        {
            for (var blockIndex = _bins.GetFirstFreeBlockIndexRefAt(bin); blockIndex >= 0; blockIndex = GetBlockAt(ref blocks, blockIndex).FreeLink.Next)
            {
                if (CanContain(GetBlockAt(ref blocks, blockIndex), size, alignment))
                {
                    return blockIndex;
                }
            }
        }

        return AllocateChunk(size, alignment);
    }

    private bool CanContain(in Block block, uint size, uint alignment) => block.Size >= size && block.Size - size >= GetPadding(block, alignment);

    /// <summary>
    /// Gets the size to skip at the beginning of a block to have an aligned address.
    /// </summary>
    private uint GetPadding(in Block block, uint alignment)
        => AlignHelper.AlignUpOffset(_chunks.UnsafeGetRefAt((nint)block.ChunkIndex).Info.BaseAddress + block.OffsetIntoChunk, alignment);

    /// <summary>
    /// Adds a chunk with a free block that can contain a size at an aligned address.
    /// </summary>
    /// <param name="size">The size of the block, aligned to the alignment of this allocator.</param>
    /// <param name="alignment">The alignment of the address, at least the alignment of this allocator.</param>
    /// <returns>The index of the free block, which is the first of its bin, or -1 if there is no memory.</returns>
    private int AllocateChunk(uint size, uint alignment)
    {
        // Get the room for the chunk and its blocks first, so that nothing can fail once the chunk is allocated:
        // the caller splits the chunk in an allocation, the rest, and the padding if the alignment is above the one of this allocator
        _chunks.Capacity = _chunks.Count + 1;
        ReserveAvailableBlocks(alignment > _alignment ? 3 : 2);

        var minSize = size;
        MemoryChunk chunk;
        uint offset;
        uint freeSize;
        while (true)
        {
            if (!_context.TryAllocateChunk(minSize, out chunk))
            {
                return -1;
            }

            // We align the start and the size of the block to the alignment (so free blocks are always aligned)
            offset = AlignHelper.AlignUpOffset(chunk.BaseAddress, _alignment);
            freeSize = chunk.Size > offset ? (chunk.Size - offset) & (0 - _alignment) : 0;
            var alignedOffset = AlignHelper.AlignUpOffset(chunk.BaseAddress, alignment);
            if ((ulong)alignedOffset + size <= (ulong)offset + freeSize)
            {
                break;
            }

            // The chunk can't contain the block. If this is because its address is not aligned, ask once for the room that the alignment needs.
            // Near 4 GB, this can be less than the worst case: it is enough if the next address needs the same padding.
            _context.FreeChunk(chunk.Id);
            if (alignedOffset == 0 || minSize != size || (ulong)size + alignedOffset > uint.MaxValue)
            {
                return -1;
            }
            minSize = (uint)Math.Min((ulong)size + (alignment - 1), uint.MaxValue);
        }

        var chunkIndex = _chunks.Count;
        var blockIndex = GetNextAvailableBlockIndex();
        ref var blocks = ref MemoryMarshal.GetArrayDataReference(_blocks);
        ref var block = ref GetBlockAt(ref blocks, blockIndex);
        block.ChunkIndex = (uint)chunkIndex;
        block.OffsetIntoChunk = offset;
        block.Size = freeSize;
        block.IsUsed = false;
        block.PhysicalLink = BlockLinks.Undefined;
        InsertBlockIntoFreeList(ref blocks, ref block, blockIndex, GetBin(freeSize));

        _chunks.Add(new Chunk { Info = chunk, FreeBlockCount = 1, FirstBlockInPhysicalOrder = blockIndex });
        return blockIndex;
    }

    /// <summary>
    /// Gets the bin that contains the free blocks of the specified size.
    /// </summary>
    /// <param name="size">The size of a block.</param>
    /// <param name="secondLevelIndex">The index of the second level: one of the 16 parts of equal size of the first level.</param>
    /// <returns>The index of the first level: 0 for the sizes below 1024 bytes, then one per power of two (1 for 1024 to 2047, 2 for 2048 to 4095...).</returns>
    public static int Mapping(uint size, out int secondLevelIndex)
    {
        var bin = GetBin(size);
        secondLevelIndex = bin & (SubBinCount - 1);
        return bin >> SubBinsLog2;
    }

    /// <summary>
    /// Gets the index of the bin of a size, all levels together (first level * 16 + second level).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetBin(uint size)
    {
        // The first two levels have the same size (1024 bytes), so the size of their second level bins is the same
        var log2 = BitOperations.Log2(size | (1U << BaseBin0Log2));
        return ((log2 - BaseBin0Log2) << SubBinsLog2) + (int)(size >> (log2 - SubBinsLog2));
    }

    /// <summary>
    /// The first free block of each bin, and a bitmap of the bins that are not empty. A word of the bitmap covers 4 first level bins.
    /// </summary>
    private struct BinsDirectory
    {
        private const int WordCount = (TotalBinCount + 63) / 64;

        private uint _wordBitmap; // The words of the bitmap that are not 0
        private fixed ulong _bitmap[WordCount];
        private fixed int _firstFreeBlockIndices[TotalBinCount];

        /// <summary>
        /// Gets the bitmap of the first level bins that are not empty.
        /// </summary>
        public uint GetFirstLevelBitmap()
        {
            uint bitmap = 0;
            for (int i = 0; i < BinCount; i++)
            {
                if (GetSecondLevelBitmap(i) != 0) bitmap |= 1U << i;
            }
            return bitmap;
        }

        /// <summary>
        /// Gets the bitmap of the second level bins that are not empty.
        /// </summary>
        public ushort GetSecondLevelBitmap(int firstLevelIndex) => (ushort)(_bitmap[firstLevelIndex >> 2] >> ((firstLevelIndex & 3) * SubBinCount));

        public void Initialize() => MemoryMarshal.CreateSpan(ref _firstFreeBlockIndices[0], TotalBinCount).Fill(-1);

        /// <summary>
        /// Gets the first bin that is not empty from the specified bin, or -1.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int GetNextBin(int bin)
        {
            Debug.Assert(bin >= 0 && bin <= TotalBinCount);
            var wordIndex = bin >>> 6;
            var word = _bitmap[wordIndex] & (ulong.MaxValue << bin);
            if (word == 0)
            {
                var words = _wordBitmap & (uint.MaxValue << 1 << wordIndex);
                if (words == 0)
                {
                    return -1;
                }
                wordIndex = BitOperations.TrailingZeroCount(words);
                word = _bitmap[wordIndex];
            }
            return (wordIndex << 6) + BitOperations.TrailingZeroCount(word);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetBit(int bin)
        {
            _bitmap[bin >>> 6] |= 1UL << bin;
            _wordBitmap |= 1U << (bin >>> 6);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ClearBit(int bin)
        {
            var word = _bitmap[bin >>> 6] & ~(1UL << bin);
            _bitmap[bin >>> 6] = word;
            if (word == 0)
            {
                _wordBitmap &= ~(1U << (bin >>> 6));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref int GetFirstFreeBlockIndexRefAt(int bin)
        {
            Debug.Assert(bin >= 0 && bin < TotalBinCount);
            return ref Unsafe.Add(ref _firstFreeBlockIndices[0], (nint)(uint)bin);
        }
    }

    /// <summary>
    /// This defines a block in the TLSF allocator that is either used or free.
    /// </summary>
    /// <remarks>
    /// This structure is 32 bytes (8 x sizeof(uint))
    /// </remarks>
    [DebuggerDisplay("{ToDebuggerDisplay(),nq}")]
    private struct Block
    {
        /// <summary>
        /// Gets or sets the index of the associated chunk this block belongs to.
        /// </summary>
        public uint ChunkIndex;

        /// <summary>
        /// Gets or sets the offset into the chunk (relative to the base address).
        /// </summary>
        public uint OffsetIntoChunk;

        /// <summary>
        /// Gets or sets the size of this block.
        /// </summary>
        public uint Size;

        private uint _flags; // we could combine it into size, but it is more readable and we want to keep this structure 32 bytes.

        /// <summary>
        /// Previous and next link for the free list per second level bins.
        /// </summary>
        public BlockLinks FreeLink;

        /// <summary>
        /// Previous and next link for the physical order of the blocks in the chunk, the first block being referenced by <see cref="Chunk.FirstBlockInPhysicalOrder"/>.
        /// </summary>
        public BlockLinks PhysicalLink;

        [ExcludeFromCodeCoverage]
        private string ToDebuggerDisplay()
        {
            return $"Offset: {OffsetIntoChunk}, Size: {Size}, End: {OffsetIntoChunk + Size}, Status: {(IsUsed ? "Used":IsAvailable?"Avail":"Free")}, FreeLink: {FreeLink.Previous}<->{FreeLink.Next},  PhysicalLink: {PhysicalLink.Previous} <-> {PhysicalLink.Next}";
        }
        
        public bool IsUsed
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (_flags & 1) != 0;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => _flags = value ? 1U : 0;
        }

        public bool IsAvailable
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (_flags & 2) != 0;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => _flags = value ? 2U : 0;
        }
    }

    private struct BlockLinks
    {
        public static BlockLinks Undefined => Unsafe.BitCast<long, BlockLinks>(-1);

        public int Previous;
        public int Next;
    }

    /// <summary>
    /// The structure is internal because it is exposed via <see cref="TlsfChunk"/>.
    /// </summary>
    internal struct Chunk
    {
        /// <summary>
        /// Gets the associated chunk.
        /// </summary>
        public MemoryChunk Info;

        public MemorySize TotalAllocated;

        public int UsedBlockCount;

        public int FreeBlockCount;

        internal int FirstBlockInPhysicalOrder;
    }
}