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
    [DataRow(1, 64u, 4096u, 0u, 8192u, 0)]
    [DataRow(2, 64u, 65536u, 0u, 2048u, 0)]
    [DataRow(3, 64u, 1_000_003u, 0u, 65536u, 0)]
    [DataRow(4, 256u, 65536u, 16u, 65536u, 0)]
    [DataRow(5, 1024u, 65536u, 1000u, 100_000u, 0)]
    [DataRow(6, 65536u, 1u << 24, 4096u, 1u << 24, 0)]
    [DataRow(7, 64u, 1u << 31, 0u, uint.MaxValue, 0)]
    [DataRow(8, 1u, 65536u, 7u, 65536u, 0)]
    [DataRow(9, 64u, 65536u, 0u, 8192u, 17, DisplayName = "Alignments up to 64 KB, aligned chunks")]
    [DataRow(10, 64u, 65536u, 64u, 8192u, 17, DisplayName = "Alignments up to 64 KB, chunks aligned to 64 bytes")]
    [DataRow(11, 64u, 1_000_003u, 40_000u, 65536u, 21, DisplayName = "Alignments up to 1 MB, above the size of a chunk")]
    [DataRow(12, 256u, 1u << 26, 0u, 1u << 25, 17, DisplayName = "Alignments up to 64 KB, like the resources of a GPU")]
    [DataRow(13, 256u, 65536u, 100u, 65536u, 14, DisplayName = "Alignments up to 8 KB, chunks not aligned")]
    [DataRow(14, 64u, 1u << 31, 0u, uint.MaxValue, 32, DisplayName = "All the alignments and sizes, aligned chunks")]
    [DataRow(15, 64u, 1u << 31, 4160u, uint.MaxValue, 32, DisplayName = "All the alignments and sizes, chunks aligned to 64 bytes")]
    public void CompareWithModel(int seed, uint requestedAlignment, uint chunkSize, uint misalignment, uint maxSize, int alignmentCount)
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
                // An allocation in four has no alignment of its own
                Allocate(size, alignmentCount == 0 || random.Next(4) == 0 ? null : 1u << random.Next(alignmentCount));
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

        void Allocate(uint size, uint? ownAlignment)
        {
            var addressAlignment = Math.Max(alignment, ownAlignment ?? 0);
            var expectedSize = (Math.Max(size, 1L) + alignment - 1) / alignment * alignment;
            var requestCount = chunkAllocator.Requests.Count;
            var previousChunks = chunkAllocator.Live.Keys.ToArray();
            var isAllocated = false;
            var isThrown = false;
            var allocation = default(TlsfAllocation);
            try
            {
                isAllocated = ownAlignment is null ? tlsf.TryAllocate(size, out allocation) : tlsf.TryAllocate(size, ownAlignment.Value, out allocation);
            }
            catch (IOException)
            {
                Assert.AreEqual(2, mode);
                isThrown = true;
            }

            if (chunkAllocator.Requests.Count > requestCount)
            {
                Assert.IsFalse(HasRoom(previousChunks, expectedSize, addressAlignment), "A new chunk was requested although a free block fits");
            }

            if (!isAllocated)
            {
                Assert.IsFalse(HasRoom(previousChunks, expectedSize, addressAlignment), "The allocation failed although a free block fits");
                Assert.AreEqual(mode == 2 && chunkAllocator.Requests.Count > requestCount, isThrown, "The exception of the chunk allocator is lost");
                // All the chunks need the same padding
                var padding = (addressAlignment - misalignment % addressAlignment) % addressAlignment;
                Assert.IsTrue(mode != 0 || expectedSize + padding > uint.MaxValue, "The allocation should not fail");
                return;
            }

            Assert.AreEqual(expectedSize, allocation.Size.Value);
            Assert.AreEqual(0ul, allocation.Address % addressAlignment);
            TlsfAllocatorTests.CheckInsideChunk(chunkAllocator, allocation);
            live.Add(allocation);
        }

        // From the chunks that existed before the last request and the live allocations
        bool HasRoom(ulong[] chunkIds, long size, uint addressAlignment)
        {
            var ends = chunkIds.ToDictionary(x => x, x => (ulong)chunkAllocator.Live[x].BaseAddress);
            foreach (var allocation in live.OrderBy(x => x.Address.Value))
            {
                if (IsInside(ends[allocation.ChunkId], allocation.Address)) return true;
                ends[allocation.ChunkId] = allocation.Address + allocation.Size;
            }
            return ends.Any(x => IsInside(x.Value, chunkAllocator.Live[x.Key].BaseAddress + chunkAllocator.Live[x.Key].Size));

            bool IsInside(ulong start, ulong end) => (start + addressAlignment - 1) / addressAlignment * addressAlignment + (ulong)size <= end;
        }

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
