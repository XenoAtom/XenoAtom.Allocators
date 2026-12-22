// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Allocators.Tests;

[TestClass]
public class TlsfAllocatorTests
{
    private const uint Alignment = 64;

    [TestMethod]
    [DataRow(1u)]
    [DataRow(16u)]
    [DataRow(63u)]
    public void ChunkNotAligned(uint misalignment)
    {
        var chunkAllocator = new TestChunkAllocator(65536, misalignment);
        var tlsf = new TlsfAllocator(chunkAllocator, Alignment);

        var small = tlsf.Allocate(100);
        Assert.AreEqual(0ul, small.Address % Alignment);
        TlsfAllocatorChecker.Check(tlsf, Alignment);

        // The chunk of 65536 bytes is too small once it is aligned
        var large = tlsf.Allocate(65536);
        Assert.AreEqual(65536u, large.Size.Value);
        CheckInsideChunk(chunkAllocator, large);
        TlsfAllocatorChecker.Check(tlsf, Alignment);

        // The chunk that was too small has been given back
        Assert.AreEqual(tlsf.Chunks.Length, chunkAllocator.Live.Count);
        CollectionAssert.AreEqual(new[] { 128u, 65536u, 65536u + 63 }, chunkAllocator.Requests);

        tlsf.Reset();
        Assert.IsEmpty(chunkAllocator.Live);
    }

    [TestMethod]
    [DataRow(16u, 64u, DisplayName = "Smaller than the offset of the alignment")]
    [DataRow(0u, 64u, DisplayName = "Aligned")]
    [DataRow(16u, 1u, DisplayName = "One byte")]
    public void ChunkTooSmall(uint misalignment, uint chunkSize)
    {
        var chunkAllocator = new TestChunkAllocator(0, misalignment) { GetSize = _ => chunkSize };
        var tlsf = new TlsfAllocator(chunkAllocator, 256);

        Assert.IsFalse(tlsf.TryAllocate(1024, out var allocation));
        Assert.IsFalse(allocation.Token.IsValid);
        Assert.ThrowsExactly<OutOfMemoryException>(() => tlsf.Allocate(1024));
        Assert.AreEqual(0, tlsf.Chunks.Length);
        Assert.IsEmpty(chunkAllocator.Live);
    }

    [TestMethod]
    public void ChunkSizeNotMultipleOfTheAlignment()
    {
        var chunkAllocator = new TestChunkAllocator(1000);
        var tlsf = new TlsfAllocator(chunkAllocator, Alignment);

        // 1000 is 15 times 64 and 40 bytes that cannot be used
        for (int i = 0; i < 15; i++)
        {
            CheckInsideChunk(chunkAllocator, tlsf.Allocate(64));
        }
        Assert.HasCount(1, chunkAllocator.Requests);
        Assert.AreEqual(0u, tlsf.Chunks[0].FreeBlockCount);
        TlsfAllocatorChecker.Check(tlsf, Alignment);

        tlsf.Allocate(1);
        Assert.HasCount(2, chunkAllocator.Requests);
        TlsfAllocatorChecker.Check(tlsf, Alignment);
    }

    [TestMethod]
    [DataRow(uint.MaxValue, 64u)]
    [DataRow(uint.MaxValue - 62, 64u)]
    [DataRow(0x8000_0001u, 0x8000_0000u)]
    public void SizeAboveTheMaximum(uint size, uint alignment)
    {
        var chunkAllocator = new TestChunkAllocator(65536);
        var tlsf = new TlsfAllocator(chunkAllocator, alignment);

        Assert.IsFalse(tlsf.TryAllocate(size, out _));
        Assert.ThrowsExactly<OutOfMemoryException>(() => tlsf.Allocate(size));
        Assert.IsEmpty(chunkAllocator.Requests);
    }

    [TestMethod]
    public void MaximumSize()
    {
        const uint MaxSize = uint.MaxValue - 63;
        var chunkAllocator = new TestChunkAllocator(MaxSize);
        var tlsf = new TlsfAllocator(chunkAllocator, Alignment);

        tlsf.Free(tlsf.Allocate(64));
        TlsfAllocatorChecker.Check(tlsf, Alignment);
        var allocation = tlsf.Allocate(MaxSize);
        Assert.AreEqual(MaxSize, allocation.Size.Value);
        Assert.HasCount(1, chunkAllocator.Requests);
        TlsfAllocatorChecker.Check(tlsf, Alignment);
        tlsf.Free(allocation);
        TlsfAllocatorChecker.Check(tlsf, Alignment);
    }

    [TestMethod]
    [DataRow(0u, new[] { 0x8000_0000u })]
    [DataRow(64u, new[] { 0x8000_0000u, uint.MaxValue })]
    public void MaximumAlignment(uint misalignment, uint[] expectedRequests)
    {
        const uint MaxAlignment = 0x8000_0000;
        var chunkAllocator = new TestChunkAllocator(0, misalignment);
        var tlsf = new TlsfAllocator(chunkAllocator, MaxAlignment);

        for (int i = 0; i < 2; i++)
        {
            var allocation = tlsf.Allocate(1);
            Assert.AreEqual(MaxAlignment, allocation.Size.Value);
            Assert.AreEqual(0ul, allocation.Address % MaxAlignment);
            CheckInsideChunk(chunkAllocator, allocation);
            TlsfAllocatorChecker.Check(tlsf, MaxAlignment);
            tlsf.Free(allocation);
            TlsfAllocatorChecker.Check(tlsf, MaxAlignment);
        }
        CollectionAssert.AreEqual(expectedRequests, chunkAllocator.Requests);
    }

    [TestMethod]
    public void SizeZero()
    {
        var tlsf = new TlsfAllocator(new TestChunkAllocator(65536), Alignment);

        var allocation1 = tlsf.Allocate(0);
        var allocation2 = tlsf.Allocate(0);

        Assert.AreEqual(Alignment, allocation1.Size.Value);
        Assert.AreNotEqual(allocation1.Address, allocation2.Address);
        TlsfAllocatorChecker.Check(tlsf, Alignment);
        tlsf.Free(allocation1);
        tlsf.Free(allocation2);
        TlsfAllocatorChecker.Check(tlsf, Alignment);
    }

    [TestMethod]
    public void InvalidTokens()
    {
        var tlsf = new TlsfAllocator(new TestChunkAllocator(65536), Alignment);
        Assert.ThrowsExactly<ArgumentException>(() => tlsf.Free(default));

        var allocation1 = tlsf.Allocate(64);
        var allocation2 = tlsf.Allocate(64);
        var allocation3 = tlsf.Allocate(64);
        Assert.ThrowsExactly<ArgumentException>(() => tlsf.Free(default));
        Assert.ThrowsExactly<ArgumentException>(() => tlsf.Free(new TlsfAllocationToken(1000)));

        // The second one is merged with both of its neighbors
        foreach (var allocation in new[] { allocation1, allocation3, allocation2 })
        {
            tlsf.Free(allocation);
            Assert.ThrowsExactly<ArgumentException>(() => tlsf.Free(allocation));
            TlsfAllocatorChecker.Check(tlsf, Alignment);
        }

        var last = tlsf.Allocate(64);
        tlsf.Reset();
        Assert.ThrowsExactly<ArgumentException>(() => tlsf.Free(last));
    }

    [TestMethod]
    public void InvalidArguments()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => new TlsfAllocator(null!, 64));
        Assert.ThrowsExactly<InvalidOperationException>(() => new TlsfAllocator(new TestChunkAllocator(65536), 0));
        Assert.ThrowsExactly<InvalidOperationException>(() => new TlsfAllocator(new TestChunkAllocator(65536), 96));
    }

    [TestMethod]
    public void ChunkAllocatorFailsOrThrows()
    {
        var chunkAllocator = new TestChunkAllocator(1024);
        var tlsf = new TlsfAllocator(chunkAllocator, Alignment);
        var allocation = tlsf.Allocate(512);

        chunkAllocator.GetSize = _ => 0;
        Assert.IsFalse(tlsf.TryAllocate(1024, out _));
        TlsfAllocatorChecker.Check(tlsf, Alignment);

        chunkAllocator.GetSize = _ => throw new IOException();
        Assert.ThrowsExactly<IOException>(() => tlsf.Allocate(1024));
        TlsfAllocatorChecker.Check(tlsf, Alignment);

        // The rest of the first chunk is still usable
        tlsf.Allocate(512);
        tlsf.Free(allocation);
        TlsfAllocatorChecker.Check(tlsf, Alignment);
    }

    [TestMethod]
    public void ResetWhenTheChunkAllocatorThrows()
    {
        var chunkAllocator = new TestChunkAllocator(1024);
        var tlsf = new TlsfAllocator(chunkAllocator, Alignment);
        for (int i = 0; i < 4; i++)
        {
            tlsf.Allocate(1024);
        }

        chunkAllocator.Freeing = id =>
        {
            if (id.Value is 1 or 2) throw new IOException($"{id.Value}");
        };
        Assert.AreEqual("1", Assert.ThrowsExactly<IOException>(tlsf.Reset).Message);

        // The other chunks are freed, and no chunk is freed twice
        CollectionAssert.AreEqual(new ulong[] { 1, 2 }, chunkAllocator.Live.Keys.Order().ToArray());
        Assert.AreEqual(0, tlsf.Chunks.Length);
        tlsf.Reset();

        chunkAllocator.Freeing = null;
        tlsf.Allocate(64);
        TlsfAllocatorChecker.Check(tlsf, Alignment);
    }

    [TestMethod]
    public void ReleaseEmptyChunks()
    {
        var chunkAllocator = new TestChunkAllocator(1024);
        var tlsf = new TlsfAllocator(chunkAllocator, Alignment);
        Assert.AreEqual(0, tlsf.ReleaseEmptyChunks());

        // Chunks 0 to 5, with two allocations each
        var allocations = Enumerable.Range(0, 12).Select(_ => tlsf.Allocate(512)).ToArray();
        Assert.AreEqual(0, tlsf.ReleaseEmptyChunks());

        // Empty chunks: 0, 3 and 5. The chunk 1 is half used.
        foreach (var index in new[] { 0, 1, 6, 7, 10, 11, 2 })
        {
            tlsf.Free(allocations[index]);
        }
        Assert.AreEqual(3, tlsf.ReleaseEmptyChunks());
        CollectionAssert.AreEquivalent(new ulong[] { 1, 2, 4 }, chunkAllocator.Live.Keys);
        CollectionAssert.AreEquivalent(new ulong[] { 1, 2, 4 }, tlsf.Chunks.ToArray().Select(x => x.Info.Id.Value).ToArray());
        TlsfAllocatorChecker.Check(tlsf, Alignment);
        Assert.AreEqual(0, tlsf.ReleaseEmptyChunks());

        // The other allocations are still valid
        foreach (var index in new[] { 3, 4, 5, 8, 9 })
        {
            tlsf.Free(allocations[index]);
            TlsfAllocatorChecker.Check(tlsf, Alignment);
        }
        Assert.AreEqual(3, tlsf.ReleaseEmptyChunks());
        Assert.IsEmpty(chunkAllocator.Live);
        Assert.AreEqual(0, tlsf.Chunks.Length);

        Assert.AreEqual(1024u, tlsf.Allocate(1024).Size.Value);
        TlsfAllocatorChecker.Check(tlsf, Alignment);
    }

    [TestMethod]
    public void ReleaseEmptyChunksWhenTheChunkAllocatorThrows()
    {
        var chunkAllocator = new TestChunkAllocator(1024);
        var tlsf = new TlsfAllocator(chunkAllocator, Alignment);
        var allocations = Enumerable.Range(0, 3).Select(_ => tlsf.Allocate(1024)).ToArray();
        tlsf.Free(allocations[0]);
        tlsf.Free(allocations[1]);

        chunkAllocator.Freeing = _ => throw new IOException();
        Assert.ThrowsExactly<IOException>(() => tlsf.ReleaseEmptyChunks());
        Assert.AreEqual(2, tlsf.Chunks.Length);
        TlsfAllocatorChecker.Check(tlsf, Alignment);

        chunkAllocator.Freeing = null;
        Assert.AreEqual(1, tlsf.ReleaseEmptyChunks());
        TlsfAllocatorChecker.Check(tlsf, Alignment);
        tlsf.Free(allocations[2]);
        TlsfAllocatorChecker.Check(tlsf, Alignment);
    }

    [TestMethod]
    public void DoesNotAllocateManagedMemoryWithinTheCapacity()
    {
        const int BlockCount = 1024;
        var tlsf = new TlsfAllocator(new NoAllocationChunkAllocator(), new TlsfAllocatorConfig { PreAllocatedChunkCount = 1, PreAllocatedAvailableBlockCount = BlockCount });
        var tokens = new TlsfAllocationToken[BlockCount];
        Run(); // JIT

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10; i++)
        {
            Run();
        }
        Assert.AreEqual(0, GC.GetAllocatedBytesForCurrentThread() - before);

        // Uses all the blocks, then takes a new chunk while all of them are available
        void Run()
        {
            for (int i = 0; i < tokens.Length; i++)
            {
                tokens[i] = tlsf.Allocate(64);
            }
            foreach (var token in tokens)
            {
                tlsf.Free(token);
            }
            tlsf.ReleaseEmptyChunks();
        }
    }

    /// <summary>
    /// Once it has a new chunk, the allocator must not need managed memory: an <see cref="OutOfMemoryException"/> would leave this chunk without the allocation.
    /// </summary>
    [TestMethod]
    [DataRow(8192u, 64u, DisplayName = "The whole chunk")]
    [DataRow(4160u, 64u, DisplayName = "The chunk is split in 2 blocks")]
    [DataRow(4096u, 4096u, DisplayName = "The chunk is split in 3 blocks, with the padding")]
    public void DoesNotAllocateManagedMemoryAfterANewChunk(uint size, uint alignment)
    {
        Run(0); // JIT
        for (uint preAllocatedBlockCount = 0; preAllocatedBlockCount < 8; preAllocatedBlockCount++)
        {
            Run(preAllocatedBlockCount);
        }

        // Each allocation needs a new chunk, while the array of blocks grows several times
        void Run(uint preAllocatedBlockCount)
        {
            const int Count = 100;
            var chunkAllocator = new MeasuringChunkAllocator();
            var tlsf = new TlsfAllocator(chunkAllocator, new TlsfAllocatorConfig { Alignment = Alignment, PreAllocatedAvailableBlockCount = preAllocatedBlockCount });
            var allocated = 0L;
            for (int i = 0; i < Count; i++)
            {
                tlsf.Allocate(size, alignment);
                allocated += GC.GetAllocatedBytesForCurrentThread() - chunkAllocator.AllocatedBytes;
            }
            Assert.AreEqual(Count, tlsf.Chunks.Length);
            Assert.AreEqual(0, allocated, $"With {preAllocatedBlockCount} blocks allocated before");
            TlsfAllocatorChecker.Check(tlsf, Alignment);
        }
    }

    /// <summary>
    /// Chunks of 8192 bytes, aligned to 64 bytes only.
    /// </summary>
    private sealed class MeasuringChunkAllocator : IMemoryChunkAllocator
    {
        private ulong _nextId;

        /// <summary>The managed memory allocated by the thread when the last chunk was returned.</summary>
        public long AllocatedBytes { get; private set; }

        public bool TryAllocateChunk(MemorySize minSize, out MemoryChunk chunk)
        {
            chunk = new MemoryChunk(_nextId, (_nextId << 16) + 64, 8192);
            _nextId++;
            AllocatedBytes = GC.GetAllocatedBytesForCurrentThread();
            return true;
        }

        public void FreeChunk(MemoryChunkId chunk) => Assert.Fail("The chunk is large enough");
    }

    private sealed class NoAllocationChunkAllocator : IMemoryChunkAllocator
    {
        public bool TryAllocateChunk(MemorySize minSize, out MemoryChunk chunk)
        {
            chunk = new MemoryChunk(0, 65536, 65536);
            return true;
        }

        public void FreeChunk(MemoryChunkId chunk)
        {
        }
    }

    internal static void CheckInsideChunk(TestChunkAllocator chunkAllocator, in TlsfAllocation allocation)
    {
        var chunk = chunkAllocator.Live[allocation.ChunkId];
        Assert.IsTrue(allocation.Address >= chunk.BaseAddress && (ulong)allocation.Address + allocation.Size <= (ulong)chunk.BaseAddress + chunk.Size,
            $"{allocation} is not inside its chunk");
    }
}
