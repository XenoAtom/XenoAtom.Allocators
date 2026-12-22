# XenoAtom.Allocators User Guide

- [Overview](#overview)
  - [Creating a TLSF allocator](#creating-a-tlsf-allocator)
  - [Allocating memory](#allocating-memory)
  - [Freeing memory](#freeing-memory)
- [Advanced usage](#advanced-usage)
  - [Customizing the alignment](#customizing-the-alignment)
  - [Alignment of an allocation](#alignment-of-an-allocation)
  - [Custom memory chunk allocator](#custom-memory-chunk-allocator)
  - [Releasing the empty chunks](#releasing-the-empty-chunks)
  - [Resetting the allocator](#resetting-the-allocator)
  - [How a free block is chosen](#how-a-free-block-is-chosen)
  - [Managed memory](#managed-memory)
  - [Threads](#threads)

## Overview

The main entry point of the library is the `TlsfAllocator` class. This class provides a TLSF (Two-Level Segregated Fit) allocator implementation. The TLSF allocator is a low-level memory allocator that provides a good balance between speed, fragmentation, and memory overhead. It is particularly well suited for real-time systems.


### Creating a TLSF allocator

In order to use the TLSF allocator, you need to provide a Chunk allocator. The chunk allocator is responsible for allocating and deallocating memory chunks. The TLSF allocator will then use these chunks to allocate and deallocate memory blocks within these chunks.

You simply need to implement the interface `IMemoryChunkAllocator` that will provide the basic blocks for allocation / deallocation.

For example:

```csharp
/// <summary>
/// Implementation of a chunk allocator for the TLSF allocator using native memory.
/// </summary>
public unsafe class BasicChunkAllocator : IMemoryChunkAllocator
{
    private readonly Dictionary<ulong, MemoryChunk> _chunks = new();
    private ulong _nextId;
    private const uint ChunkSize = 65536;

    public bool TryAllocateChunk(MemorySize minSize, out MemoryChunk chunk)
    {
        var size = Math.Max(ChunkSize, minSize.Value);
        // Use the alignment of the TLSF allocator
        var address = NativeMemory.AlignedAlloc(size, 64);
        chunk = new MemoryChunk(_nextId++, (ulong)address, size);
        _chunks.Add(chunk.Id, chunk);
        return true;
    }

    public void FreeChunk(MemoryChunkId chunkId)
    {
        if (_chunks.Remove(chunkId, out var chunk))
        {
            NativeMemory.AlignedFree((void*)(ulong)chunk.BaseAddress);
        }
    }
}
```
Then you can create a TLSF allocator with this chunk allocator:

```csharp
var chunkAllocator = new BasicChunkAllocator();
// Create an allocator with a minimum alignment of 64 bytes
var allocator = new TlsfAllocator(chunkAllocator, 64);
```

[:top:](#xenoatomallocators-user-guide)
### Allocating memory

You can allocate memory using the `Allocate` method:

```csharp
var allocation = allocator.Allocate(128);
```

The size is rounded up to the alignment of the allocator (64 bytes by default), and a size of 0 gives a block of the size of the alignment. `Allocate` throws an `OutOfMemoryException` when there is no memory. `TryAllocate` returns `false` instead:

```csharp
if (allocator.TryAllocate(128, out var allocation))
{
    // ...
}
```

Both methods return a `TlsfAllocation` structure that represents the allocated memory.

A `TlsfAllocation` has the following fields, with `Address` and `Size` representing the address and size of the allocated block:

```csharp
public readonly record struct TlsfAllocation
{
    /// <summary>
    /// Gets the index of the block allocated (used internally by the allocator).
    /// </summary>
    public readonly TlsfAllocationToken Token;

    /// <summary>
    /// Gets the chunk id of this allocated block belongs to.
    /// </summary>
    public readonly MemoryChunkId ChunkId;

    /// <summary>
    /// Gets the address of the allocated block.
    /// </summary>
    public readonly MemoryAddress Address;

    /// <summary>
    /// Gets the size of the allocated block.
    /// </summary>
    public readonly MemorySize Size;
}
```

[:top:](#xenoatomallocators-user-guide)
### Freeing memory

You can free memory using the `Free` method by passing a `TlsfAllocationToken` stored in the `TlsfAllocation` structure via the `Token` property:

```csharp
allocator.Free(allocation.Token);
// Or you can use the implicit cast operator:
// allocator.Free(allocation);
```

`Free` throws an `ArgumentException` when the token is not the one of a current allocation.

> [!WARNING]
> The tokens are reused and do not identify their allocator. Freeing a token twice, or a token of another allocator, can free another allocation instead of throwing.

[:top:](#xenoatomallocators-user-guide)
## Advanced usage

### Customizing the alignment

You can customize the alignment of the allocator by providing a different alignment value when creating the allocator:

```csharp
var allocator = new TlsfAllocator(chunkAllocator, 128);
```

The alignment is a power of 2 and applies to all the allocations: their address and their size are multiples of it. The minimum is 64 bytes. When only some allocations need a larger alignment, give it to these allocations instead.

[:top:](#xenoatomallocators-user-guide)
### Alignment of an allocation

`Allocate` and `TryAllocate` have an overload with an alignment, for example for the resources of a GPU:

```csharp
var allocator = new TlsfAllocator(chunkAllocator, 256);

var buffer = allocator.Allocate(1000);            // Aligned to 256 bytes, the alignment of the allocator
var texture = allocator.Allocate(100_000, 65536); // Aligned to 64 KB

if (allocator.TryAllocate(5000, 4096, out var smallTexture))
{
    // ...
}
```

- The alignment is any power of 2, otherwise an `ArgumentException` is thrown. Up to the alignment of the allocator, the result is the same as without it.
- Only the address is a multiple of this alignment. The size is rounded up to the alignment of the allocator (100,096 bytes for the texture above), so the next allocation can start just after it.
- The memory skipped to align the address is a free block that other allocations use. `Free` merges it back.
- It applies to the address, not to the offset in the chunk: the address of a chunk only needs the alignment of the allocator.

A single allocator usually needs less memory than one allocator for each alignment: see the [benchmarks](https://github.com/XenoAtom/XenoAtom.Allocators#-benchmarks).

[:top:](#xenoatomallocators-user-guide)
### Custom memory chunk allocator

The chunk allocator can be customized to use different memory sources (e.g., native memory, managed memory, custom memory like GPU, etc.). 

It can also be faked with no allocations (as done in the tests) to simulate the behavior of the allocator without actually allocating memory.

What the allocator expects from `IMemoryChunkAllocator`:

- `TryAllocateChunk` returns a chunk of at least `minSize` bytes, with an identifier that no other live chunk has. Its size does not have to be a power of 2.
- The address of the chunk should be a multiple of the alignment of the allocator. Otherwise, the beginning of the chunk is not used.
- If the chunk cannot contain the allocation because its address does not have the necessary alignment (of the allocator, or of the allocation if it is larger), the chunk is freed. `TryAllocateChunk` is then called again, at most once, with a size that has room for the alignment, unless this size is above the maximum of 4 GB.
- It returns `false` when there is no memory: `TryAllocate` then returns `false`, and `Allocate` throws an `OutOfMemoryException`. It can also throw its own exception, which goes to the caller. The allocator can still be used in both cases.
- It does not use the allocator that calls it.

[:top:](#xenoatomallocators-user-guide)
### Releasing the empty chunks

The allocator keeps the chunks that have no more allocation, to use them again. Call `ReleaseEmptyChunks` to give them back, for example after a peak:

```csharp
int count = allocator.ReleaseEmptyChunks();
```

It calls `IMemoryChunkAllocator.FreeChunk` for each empty chunk and returns their number. The other allocations stay valid. The property `Chunks` gives the state of each chunk (`UsedBlockCount`, `TotalAllocated`...), to decide when to call it.

[:top:](#xenoatomallocators-user-guide)
### Resetting the allocator

You can reset the allocator to its initial state by calling the `Reset` method:

```csharp
allocator.Reset();
```

It will free all the memory chunks by calling `IMemoryChunkAllocator.FreeChunk` for each allocated chunk and reset the allocator to its initial state. The allocations made before are no longer valid.

[:top:](#xenoatomallocators-user-guide)
### How a free block is chosen

The free blocks are in lists, one per range of sizes (a bin): a bin per 64 bytes for the sizes below 1 KB, then 16 bins per power of 2. To allocate a size, the allocator uses:

1. the first block of the bin of this size, if it is large enough,
2. otherwise the first block of the next bin that is not empty, where all the blocks are large enough,
3. otherwise any block of the bin of this size that is large enough,
4. otherwise a new chunk.

The steps 1 and 2 and `Free` take a constant time, except when the [array of blocks](#managed-memory) grows. The step 3 goes through the free blocks of one bin, only when the allocator would otherwise need a new chunk. A free block is always merged with its free neighbors.

With an [alignment of its own](#alignment-of-an-allocation), an allocation uses the first block of a bin, from the bin of its size, that can contain it at an aligned address. Before a new chunk, the step 3 goes through all the free blocks that are at least as large as the size.

The benchmark project measures the memory that this takes for a few patterns: `dotnet run -c Release -- fragmentation` in `src/XenoAtom.Allocators.Bench`.

[:top:](#xenoatomallocators-user-guide)
### Managed memory

The allocator never reads or writes the memory of the chunks. It keeps 32 bytes of managed memory per block (an allocation or a free range of memory) in an array that doubles its size when it is full. To avoid this growth, give the expected numbers of chunks and blocks:

```csharp
var allocator = new TlsfAllocator(chunkAllocator, new TlsfAllocatorConfig()
{
    Alignment = 64,
    PreAllocatedChunkCount = 16,
    PreAllocatedAvailableBlockCount = 4096
});
```

[:top:](#xenoatomallocators-user-guide)
### Threads

The allocator is not thread safe: use one allocator per thread, or a lock.

[:top:](#xenoatomallocators-user-guide)
