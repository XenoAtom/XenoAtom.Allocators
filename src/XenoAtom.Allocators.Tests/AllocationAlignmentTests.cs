// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Allocators.Tests;

/// <summary>
/// Tests the allocations that have an alignment of their own.
/// </summary>
[TestClass]
public class AllocationAlignmentTests
{
    private const uint Alignment = 64;

    [TestMethod]
    public void PaddingIsUsedByOthersAndMergedBack()
    {
        var chunkAllocator = new TestChunkAllocator(65536);
        var tlsf = new TlsfAllocator(chunkAllocator, Alignment);

        // | first | padding of 4032 bytes | aligned | rest |
        var first = tlsf.Allocate(64);
        var aligned = tlsf.Allocate(100, 4096);
        Assert.AreEqual(first.Address.Value + 4096, aligned.Address.Value);
        Assert.AreEqual(128u, aligned.Size.Value, "The size is rounded up to the alignment of the allocator only");
        Assert.AreEqual(2u, tlsf.Chunks[0].FreeBlockCount);
        Assert.AreEqual(192u, tlsf.Chunks[0].TotalAllocated.Value);
        TlsfAllocatorChecker.Check(tlsf, Alignment);

        var inPadding = tlsf.Allocate(4032);
        Assert.AreEqual(first.Address.Value + 64, inPadding.Address.Value);
        TlsfAllocatorChecker.Check(tlsf, Alignment);

        foreach (var allocation in new[] { inPadding, aligned, first })
        {
            tlsf.Free(allocation);
            TlsfAllocatorChecker.Check(tlsf, Alignment);
        }
        Assert.AreEqual(1u, tlsf.Chunks[0].FreeBlockCount);
        Assert.AreEqual(65536u, tlsf.Allocate(65536, 65536).Size.Value);
        Assert.HasCount(1, chunkAllocator.Requests);
    }

    [TestMethod]
    [DataRow(1u)]
    [DataRow(32u)]
    [DataRow(256u)]
    public void SameAsWithoutAlignmentUpToTheOneOfTheAllocator(uint alignment)
    {
        var tlsf = new TlsfAllocator(new TestChunkAllocator(65536), 256);
        var expected = new TlsfAllocator(new TestChunkAllocator(65536), 256);

        foreach (var size in new[] { 0u, 1u, 256u, 1000u, 100_000u })
        {
            Assert.AreEqual(expected.Allocate(size), tlsf.Allocate(size, alignment));
            Assert.IsTrue(expected.TryAllocate(size, out var expectedAllocation));
            Assert.IsTrue(tlsf.TryAllocate(size, alignment, out var allocation));
            Assert.AreEqual(expectedAllocation, allocation);
        }
    }

    [TestMethod]
    [DataRow(0u)]
    [DataRow(3u)]
    [DataRow(96u)]
    [DataRow(4097u)]
    [DataRow(uint.MaxValue)]
    public void InvalidAlignment(uint alignment)
    {
        var chunkAllocator = new TestChunkAllocator(65536);
        var tlsf = new TlsfAllocator(chunkAllocator, Alignment);

        Assert.AreEqual("alignment", Assert.ThrowsExactly<ArgumentException>(() => tlsf.Allocate(64, alignment)).ParamName);
        Assert.AreEqual("alignment", Assert.ThrowsExactly<ArgumentException>(() => tlsf.TryAllocate(64, alignment, out _)).ParamName);
        Assert.IsEmpty(chunkAllocator.Requests);
    }

    [TestMethod]
    public void SizeZero()
    {
        var tlsf = new TlsfAllocator(new TestChunkAllocator(65536, 64), Alignment);

        var allocation = tlsf.Allocate(0, 1024);

        Assert.AreEqual(Alignment, allocation.Size.Value);
        Assert.AreEqual(0ul, allocation.Address % 1024);
        TlsfAllocatorChecker.Check(tlsf, Alignment);
    }

    [TestMethod]
    [DataRow(0u, 65536u, new[] { 65536u }, DisplayName = "The chunk is aligned: its whole size can be used")]
    [DataRow(64u, 61440u, new[] { 61440u }, DisplayName = "The chunk has enough room for the padding")]
    [DataRow(64u, 65536u, new[] { 65536u, 65536u + 4095 }, DisplayName = "The chunk is requested again with the room for the alignment")]
    [DataRow(16u, 65536u, new[] { 65536u, 65536u + 4095 }, DisplayName = "The chunk does not have the alignment of the allocator")]
    public void NewChunk(uint misalignment, uint size, uint[] expectedRequests)
    {
        var chunkAllocator = new TestChunkAllocator(65536, misalignment);
        var tlsf = new TlsfAllocator(chunkAllocator, Alignment);

        var allocation = tlsf.Allocate(size, 4096);

        Assert.AreEqual(size, allocation.Size.Value);
        Assert.AreEqual(0ul, allocation.Address % 4096);
        TlsfAllocatorTests.CheckInsideChunk(chunkAllocator, allocation);
        CollectionAssert.AreEqual(expectedRequests, chunkAllocator.Requests);
        Assert.HasCount(1, chunkAllocator.Live);
        TlsfAllocatorChecker.Check(tlsf, Alignment);
    }

    [TestMethod]
    public void AlignmentAboveTheSizeOfTheChunks()
    {
        const uint LargeAlignment = 1 << 20;
        var chunkAllocator = new TestChunkAllocator(65536, 64);
        var tlsf = new TlsfAllocator(chunkAllocator, Alignment);

        var allocation = tlsf.Allocate(64, LargeAlignment);
        Assert.AreEqual(0ul, allocation.Address % LargeAlignment);
        TlsfAllocatorTests.CheckInsideChunk(chunkAllocator, allocation);
        TlsfAllocatorChecker.Check(tlsf, Alignment);

        // The padding is used by the next allocations
        tlsf.Allocate(LargeAlignment / 2);
        Assert.HasCount(1, chunkAllocator.Live);
        TlsfAllocatorChecker.Check(tlsf, Alignment);
    }

    [TestMethod]
    public void ChunkAllocatorFailsOrThrows()
    {
        var chunkAllocator = new TestChunkAllocator(65536, 64);
        var tlsf = new TlsfAllocator(chunkAllocator, Alignment);
        var first = tlsf.Allocate(61440, 4096);

        // The aligned address of the chunk is 64 bytes before its end
        chunkAllocator.GetSize = _ => 0;
        Assert.IsFalse(tlsf.TryAllocate(128, 65536, out var allocation));
        Assert.IsFalse(allocation.Token.IsValid);
        Assert.ThrowsExactly<OutOfMemoryException>(() => tlsf.Allocate(128, 65536));
        Assert.HasCount(1, chunkAllocator.Live);

        // The size that has room for the alignment is refused
        chunkAllocator.GetSize = size => size <= 65536 ? size : 0;
        Assert.IsFalse(tlsf.TryAllocate(65536, 4096, out _));
        Assert.AreEqual(65536u + 4095, chunkAllocator.Requests[^1]);
        Assert.HasCount(1, chunkAllocator.Live);

        // Always too small: it is requested twice, not more
        chunkAllocator.GetSize = _ => 65536;
        var requestCount = chunkAllocator.Requests.Count;
        Assert.IsFalse(tlsf.TryAllocate(65536, 4096, out _));
        Assert.HasCount(requestCount + 2, chunkAllocator.Requests);
        Assert.HasCount(1, chunkAllocator.Live);

        chunkAllocator.GetSize = _ => throw new IOException();
        Assert.ThrowsExactly<IOException>(() => tlsf.Allocate(65536, 4096));
        TlsfAllocatorChecker.Check(tlsf, Alignment);

        tlsf.Free(first);
        TlsfAllocatorChecker.Check(tlsf, Alignment);
    }

    [TestMethod]
    [DataRow(uint.MaxValue, 4096u, new uint[0], DisplayName = "The size cannot be rounded up")]
    [DataRow(uint.MaxValue - 63, 4096u, new[] { uint.MaxValue - 63 }, DisplayName = "No room for the alignment")]
    [DataRow(0x8000_0040u, 0x8000_0000u, new[] { 0x8000_0040u }, DisplayName = "No room for the largest alignment")]
    public void SizeAboveTheMaximum(uint size, uint alignment, uint[] expectedRequests)
    {
        var chunkAllocator = new TestChunkAllocator(0, 64);
        var tlsf = new TlsfAllocator(chunkAllocator, Alignment);

        Assert.IsFalse(tlsf.TryAllocate(size, alignment, out _));
        CollectionAssert.AreEqual(expectedRequests, chunkAllocator.Requests);
        Assert.ThrowsExactly<OutOfMemoryException>(() => tlsf.Allocate(size, alignment));
        Assert.IsEmpty(chunkAllocator.Live);
        Assert.AreEqual(0, tlsf.Chunks.Length);
    }

    [TestMethod]
    [DataRow(4032u, uint.MaxValue - 127, 4096u, DisplayName = "The padding fits, but not the largest one of this alignment")]
    [DataRow(0u, uint.MaxValue - 63, 0x8000_0000u, DisplayName = "The largest size in an aligned chunk")]
    [DataRow(64u, 0x8000_0000u, 0x8000_0000u, DisplayName = "The largest size that has room for the largest alignment")]
    public void MaximumSize(uint misalignment, uint size, uint alignment)
    {
        var chunkAllocator = new TestChunkAllocator(0, misalignment);
        var tlsf = new TlsfAllocator(chunkAllocator, Alignment);

        for (int i = 0; i < 2; i++)
        {
            var allocation = tlsf.Allocate(size, alignment);
            Assert.AreEqual(size, allocation.Size.Value);
            Assert.AreEqual(0ul, allocation.Address % alignment);
            TlsfAllocatorTests.CheckInsideChunk(chunkAllocator, allocation);
            TlsfAllocatorChecker.Check(tlsf, Alignment);
            tlsf.Free(allocation);
            TlsfAllocatorChecker.Check(tlsf, Alignment);
        }
        Assert.HasCount(1, chunkAllocator.Live);
    }

    [TestMethod]
    public void ChecksAllTheFreeBlocksBeforeANewChunk()
    {
        // 16 blocks of 4096 bytes separated by allocations: only the first one, at the beginning of the chunk, is aligned to 4096 bytes
        var chunkAllocator = new TestChunkAllocator(16 * 4160);
        var tlsf = new TlsfAllocator(chunkAllocator, Alignment);
        var large = new TlsfAllocation[16];
        for (int i = 0; i < large.Length; i++)
        {
            large[i] = tlsf.Allocate(4096);
            tlsf.Allocate(64);
        }

        // The aligned one is freed first, so it is the last of its free list
        foreach (var allocation in large)
        {
            tlsf.Free(allocation);
        }
        var aligned = tlsf.Allocate(4096, 4096);
        Assert.AreEqual(large[0].Address, aligned.Address);
        Assert.HasCount(1, chunkAllocator.Requests);
        TlsfAllocatorChecker.Check(tlsf, Alignment);

        tlsf.Allocate(4096, 4096);
        Assert.HasCount(2, chunkAllocator.Requests);
        TlsfAllocatorChecker.Check(tlsf, Alignment);
    }

    [TestMethod]
    public void ReleaseEmptyChunksAndReset()
    {
        var chunkAllocator = new TestChunkAllocator(65536, 64);
        var tlsf = new TlsfAllocator(chunkAllocator, Alignment);
        var allocations = Enumerable.Range(0, 4).Select(_ => tlsf.Allocate(32768, 16384)).ToArray();
        Assert.HasCount(4, chunkAllocator.Live);

        // The last chunk, with its padding, takes the place of a released one
        tlsf.Free(allocations[0]);
        tlsf.Free(allocations[2]);
        Assert.AreEqual(2, tlsf.ReleaseEmptyChunks());
        TlsfAllocatorChecker.Check(tlsf, Alignment);

        tlsf.Free(allocations[3]);
        TlsfAllocatorChecker.Check(tlsf, Alignment);
        Assert.AreEqual(1, tlsf.ReleaseEmptyChunks());

        tlsf.Reset();
        Assert.IsEmpty(chunkAllocator.Live);
        Assert.AreEqual(0ul, tlsf.Allocate(64, 16384).Address % 16384);
        TlsfAllocatorChecker.Check(tlsf, Alignment);
    }

    [TestMethod]
    public void DoesNotAllocateManagedMemoryWithinTheCapacity()
    {
        // A block for each allocation, and one for each padding
        const int Count = 16;
        var chunkAllocator = new TestChunkAllocator(Count * 1024);
        var tlsf = new TlsfAllocator(chunkAllocator, new TlsfAllocatorConfig { PreAllocatedChunkCount = 1, PreAllocatedAvailableBlockCount = Count * 2 });
        var tokens = new TlsfAllocationToken[Count];
        Run(); // JIT, and the chunk

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10; i++)
        {
            Run();
        }
        Assert.AreEqual(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.HasCount(1, chunkAllocator.Requests);

        void Run()
        {
            tokens[0] = tlsf.Allocate(64);
            for (int i = 1; i < tokens.Length; i++)
            {
                tokens[i] = tlsf.Allocate(64, 1024);
            }
            foreach (var token in tokens)
            {
                tlsf.Free(token);
            }
        }
    }
}
