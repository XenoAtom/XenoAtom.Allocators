// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Allocators.Tests;

/// <summary>
/// Compares the allocator with a simple model: the list of the live allocations.
/// </summary>
[TestClass]
public class RandomizedTests
{
    [TestMethod]
    [DataRow(1, 64u, 4096u, 0u, 8192u)]
    [DataRow(2, 64u, 65536u, 0u, 2048u)]
    [DataRow(3, 64u, 1_000_003u, 0u, 65536u)]
    [DataRow(4, 256u, 65536u, 16u, 65536u)]
    [DataRow(5, 1024u, 65536u, 1000u, 100_000u)]
    [DataRow(6, 65536u, 1u << 24, 4096u, 1u << 24)]
    [DataRow(7, 64u, 1u << 31, 0u, uint.MaxValue)]
    [DataRow(8, 1u, 65536u, 7u, 65536u)]
    public void CompareWithModel(int seed, uint requestedAlignment, uint chunkSize, uint misalignment, uint maxSize)
    {
        var random = new Random(seed);
        var alignment = Math.Max(64, requestedAlignment);
        var chunkAllocator = new TestChunkAllocator(chunkSize, misalignment);
        var tlsf = new TlsfAllocator(chunkAllocator, requestedAlignment);
        var live = new List<TlsfAllocation>();
        var mode = 0; // 0 is normal, 1 when the chunk allocator fails, 2 when it throws
        chunkAllocator.GetSize = minSize => mode switch
        {
            0 => Math.Max(chunkSize, minSize),
            1 => 0,
            _ => throw new IOException()
        };

        const int OperationCount = 30_000;
        for (int i = 0; i < OperationCount; i++)
        {
            // The number of allocations goes up and down
            var allocateProbability = (i / 1500) % 2 == 0 ? 0.7 : 0.3;
            if (live.Count == 0 || random.NextDouble() < allocateProbability)
            {
                var size = random.Next(4) == 0 ? (uint)random.NextInt64(maxSize + 1L) : (uint)Math.Pow(maxSize, random.NextDouble());
                mode = random.Next(20) switch { 0 => 1, 1 => 2, _ => 0 };
                Allocate(size);
            }
            else
            {
                var index = random.Next(live.Count);
                tlsf.Free(live[index]);
                live[index] = live[^1];
                live.RemoveAt(live.Count - 1);
            }

            if (i % 500 == 499)
            {
                var emptyCount = tlsf.Chunks.ToArray().Count(x => x.UsedBlockCount == 0);
                Assert.AreEqual(emptyCount, tlsf.ReleaseEmptyChunks());
                Assert.AreEqual(live.Select(x => x.ChunkId).Distinct().Count(), tlsf.Chunks.Length);
                Check();
            }

            if (i % 97 == 0) Check();
            if (i % 9000 == 8999)
            {
                tlsf.Reset();
                live.Clear();
                Assert.IsEmpty(chunkAllocator.Live);
                Assert.AreEqual(0, tlsf.Chunks.Length);
            }
        }

        Check();
        foreach (var allocation in live)
        {
            tlsf.Free(allocation);
        }
        live.Clear();
        Check();

        void Allocate(uint size)
        {
            var expectedSize = (Math.Max(size, 1L) + alignment - 1) / alignment * alignment;
            var requestCount = chunkAllocator.Requests.Count;
            var previousChunks = chunkAllocator.Live.Keys.ToArray();
            var isAllocated = false;
            var isThrown = false;
            var allocation = default(TlsfAllocation);
            try
            {
                isAllocated = tlsf.TryAllocate(size, out allocation);
            }
            catch (IOException)
            {
                Assert.AreEqual(2, mode);
                isThrown = true;
            }

            if (chunkAllocator.Requests.Count > requestCount)
            {
                Assert.IsLessThan(expectedSize, GetLargestFreeSize(previousChunks), "A new chunk was requested although a free block fits");
            }

            if (!isAllocated)
            {
                Assert.AreEqual(mode == 2 && chunkAllocator.Requests.Count > requestCount, isThrown, "The exception of the chunk allocator is lost");
                Assert.IsTrue(mode != 0 || expectedSize > uint.MaxValue, "The allocation should not fail");
                return;
            }

            Assert.AreEqual(expectedSize, allocation.Size.Value);
            Assert.AreEqual(0ul, allocation.Address % alignment);
            TlsfAllocatorTests.CheckInsideChunk(chunkAllocator, allocation);
            live.Add(allocation);
        }

        // From the chunks that existed before the last request and the live allocations
        long GetLargestFreeSize(ulong[] chunkIds)
        {
            var largest = 0L;
            var ends = chunkIds.ToDictionary(x => x, GetAlignedBase);
            foreach (var allocation in live.OrderBy(x => x.Address.Value))
            {
                largest = Math.Max(largest, (long)(allocation.Address - ends[allocation.ChunkId]));
                ends[allocation.ChunkId] = allocation.Address + allocation.Size;
            }
            foreach (var (chunkId, end) in ends)
            {
                var chunk = chunkAllocator.Live[chunkId];
                largest = Math.Max(largest, (long)(chunk.BaseAddress + chunk.Size - end) / alignment * alignment);
            }
            return largest;
        }

        ulong GetAlignedBase(ulong chunkId) => ((ulong)chunkAllocator.Live[chunkId].BaseAddress + alignment - 1) / alignment * alignment;

        void Check()
        {
            var previousEnd = 0ul;
            foreach (var allocation in live.OrderBy(x => x.Address.Value))
            {
                Assert.IsGreaterThanOrEqualTo(previousEnd, allocation.Address.Value, "Two allocations overlap");
                previousEnd = allocation.Address + allocation.Size;
            }
            Assert.AreEqual(live.Count, live.Select(x => x.Token).Distinct().Count());
            Assert.AreEqual(chunkAllocator.Live.Count, tlsf.Chunks.Length);
            Assert.AreEqual(live.Count, tlsf.Chunks.ToArray().Sum(x => x.UsedBlockCount));
            Assert.AreEqual(live.Sum(x => x.Size.Value), tlsf.Chunks.ToArray().Sum(x => x.TotalAllocated.Value));
            TlsfAllocatorChecker.Check(tlsf, alignment);
        }
    }
}
