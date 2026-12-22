// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Allocators.Tests;

[TestClass]
public class FreeBlockTests
{
    private const uint Alignment = 64;

    [TestMethod]
    public void ManyChunks()
    {
        const int Count = 10_000;
        var chunkAllocator = new TestChunkAllocator(65536);
        var tlsf = new TlsfAllocator(chunkAllocator, Alignment);
        var tokens = new TlsfAllocationToken[Count];
        for (int i = 0; i < Count; i++)
        {
            tokens[i] = tlsf.Allocate(65536);
        }

        Assert.AreEqual(Count, tlsf.Chunks.Length);
        foreach (ref readonly var chunk in tlsf.Chunks)
        {
            Assert.AreEqual(1u, chunk.UsedBlockCount);
            Assert.AreEqual(0u, chunk.FreeBlockCount);
        }

        foreach (var token in tokens)
        {
            tlsf.Free(token);
        }
        TlsfAllocatorChecker.Check(tlsf, Alignment);
        tlsf.Reset();
        Assert.IsEmpty(chunkAllocator.Live);
    }

    /// <summary>
    /// Creates a chunk where only the blocks of the specified sizes are free. The last one is the first of its free list.
    /// </summary>
    private static TlsfAllocator CreateWithFreeBlocks(TestChunkAllocator chunkAllocator, params uint[] sizes)
    {
        var tlsf = new TlsfAllocator(chunkAllocator, Alignment);
        var tokens = new List<TlsfAllocationToken>();
        foreach (var size in sizes)
        {
            tokens.Add(tlsf.Allocate(size));
            tlsf.Allocate(Alignment); // So that the free blocks are not merged
        }

        var chunk = tlsf.Chunks[0];
        if (chunk.TotalAllocated < chunk.Info.Size)
        {
            tlsf.Allocate(chunk.Info.Size - chunk.TotalAllocated);
        }
        tokens.ForEach(tlsf.Free);
        Assert.HasCount(1, chunkAllocator.Requests);
        return tlsf;
    }

    [TestMethod]
    [DataRow(2112u, new[] { 2112u, 2048u }, DisplayName = "Second block of the bin")]
    [DataRow(2112u, new[] { 2112u, 2048u, 2048u, 2048u }, DisplayName = "Last block of the bin")]
    [DataRow(2112u, new[] { 3072u, 2048u }, DisplayName = "Larger second level bin")]
    [DataRow(2112u, new[] { 5120u, 2048u }, DisplayName = "Larger first level bin")]
    [DataRow(128u, new[] { 128u, 64u }, DisplayName = "Small sizes")]
    [DataRow(128u, new[] { 512u, 64u }, DisplayName = "Larger small size")]
    [DataRow(16384u - 64, new[] { 16384u - 64, 16384u - 128 }, DisplayName = "End of a first level bin")]
    public void ReusesAFreeBlockThatFits(uint size, uint[] freeSizes)
    {
        var chunkAllocator = new TestChunkAllocator(65536);
        var tlsf = CreateWithFreeBlocks(chunkAllocator, freeSizes);

        var allocation = tlsf.Allocate(size);

        Assert.AreEqual(size, allocation.Size.Value);
        Assert.HasCount(1, chunkAllocator.Requests, "A new chunk was allocated although a free block fits");
        TlsfAllocatorChecker.Check(tlsf, Alignment);
    }

    [TestMethod]
    public void DoesNotUseALargeBlockForASmallSize()
    {
        var chunkAllocator = new TestChunkAllocator(65536);
        var tlsf = CreateWithFreeBlocks(chunkAllocator, 128, 1024);

        // The free block of 128 bytes is an exact fit
        tlsf.Allocate(128);
        Assert.AreEqual(1024u, tlsf.Allocate(1024).Size.Value);
        Assert.HasCount(1, chunkAllocator.Requests);
        TlsfAllocatorChecker.Check(tlsf, Alignment);
    }

    [TestMethod]
    public void MappingGivesTheBinOfASize()
    {
        // From 64 bytes to 1023, a bin per 64 bytes. Then 16 bins per power of two.
        (uint Size, int FirstLevel, int SecondLevel)[] expected =
        [
            (0, 0, 0), (63, 0, 0), (64, 0, 1), (127, 0, 1), (128, 0, 2), (1023, 0, 15),
            (1024, 1, 0), (1087, 1, 0), (1088, 1, 1), (2047, 1, 15),
            (2048, 2, 0), (2175, 2, 0), (2176, 2, 1), (65536, 7, 0), (65536 + 4096, 7, 1),
            (0x7FFF_FFFF, 21, 15), (0x8000_0000, 22, 0), (uint.MaxValue, 22, 15)
        ];
        foreach (var (size, firstLevel, secondLevel) in expected)
        {
            Assert.AreEqual(firstLevel, TlsfAllocator.Mapping(size, out var actualSecondLevel), $"First level of {size}");
            Assert.AreEqual(secondLevel, actualSecondLevel, $"Second level of {size}");
        }
    }
}
