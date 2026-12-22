// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace XenoAtom.Allocators.Tests;

/// <summary>
/// Checks the internal state of an allocator (blocks, physical links, free lists, bins and statistics) from its dump.
/// </summary>
internal static partial class TlsfAllocatorChecker
{
    private record struct Block(int Chunk, uint Offset, uint Size, bool IsUsed, int PreviousFree, int NextFree, int PreviousPhysical, int NextPhysical);

    [GeneratedRegex(@"^ *\[(\d+)\] +(\d+) +(\d+) +(\d+) +(Used|Free) +(-?\d+) <-> +(-?\d+) +(-?\d+) <-> +(-?\d+)$", RegexOptions.Multiline)]
    private static partial Regex BlockRegex();

    [GeneratedRegex(@"^ *\[(\d+)(?:-(\d+))?\] +Avail", RegexOptions.Multiline)]
    private static partial Regex AvailableRegex();

    [GeneratedRegex(@"FirstBlockInPhysicalOrder: (-?\d+)")]
    private static partial Regex FirstBlockRegex();

    [GeneratedRegex(@"^  Bin L2 \(\d+\): \[0x([0-9a-f]+), 0x([0-9a-f]+)\[ -> FirstFreeBlock: (-?\d+)", RegexOptions.Multiline)]
    private static partial Regex BinRegex();

    [GeneratedRegex(@"^Blocks: +(\d+)", RegexOptions.Multiline)]
    private static partial Regex BlockCountRegex();

    public static void Check(TlsfAllocator allocator, uint alignment)
    {
        var builder = new StringBuilder();
        allocator.Dump(builder);
        var dump = builder.ToString().ReplaceLineEndings("\n");

        var blocks = new Dictionary<int, Block>();
        foreach (Match match in BlockRegex().Matches(dump))
        {
            int Get(int group) => int.Parse(match.Groups[group].ValueSpan, CultureInfo.InvariantCulture);
            uint GetSize(int group) => uint.Parse(match.Groups[group].ValueSpan, CultureInfo.InvariantCulture);
            blocks.Add(Get(1), new Block(Get(2), GetSize(3), GetSize(4), match.Groups[5].Value == "Used", Get(6), Get(7), Get(8), Get(9)));
        }

        var availableCount = 0;
        foreach (Match match in AvailableRegex().Matches(dump))
        {
            var first = int.Parse(match.Groups[1].ValueSpan);
            availableCount += match.Groups[2].Success ? int.Parse(match.Groups[2].ValueSpan) - first + 1 : 1;
        }
        var blockCount = BlockCountRegex().Match(dump);
        Assert.AreEqual(blockCount.Success ? int.Parse(blockCount.Groups[1].ValueSpan) : 0, blocks.Count + availableCount, "Blocks neither in a chunk nor available");

        // Physical order of each chunk
        var firstBlocks = FirstBlockRegex().Matches(dump);
        var chunks = allocator.Chunks;
        Assert.AreEqual(chunks.Length, firstBlocks.Count);
        var visited = 0;
        for (int i = 0; i < chunks.Length; i++)
        {
            ref readonly var chunk = ref chunks[i];
            var baseAddress = (ulong)chunk.Info.BaseAddress;
            uint usedCount = 0, freeCount = 0, totalAllocated = 0;
            ulong offset = (alignment - baseAddress % alignment) % alignment;
            var previous = -1;
            for (var index = int.Parse(firstBlocks[i].Groups[1].ValueSpan); index >= 0; index = blocks[index].NextPhysical)
            {
                var block = blocks[index];
                visited++;
                Assert.AreEqual(i, block.Chunk);
                Assert.AreEqual(previous, block.PreviousPhysical);
                Assert.AreEqual(offset, block.Offset);
                Assert.IsGreaterThan(0u, block.Size);
                Assert.AreEqual(0u, block.Size % alignment);
                if (block.IsUsed)
                {
                    usedCount++;
                    totalAllocated += block.Size;
                }
                else
                {
                    freeCount++;
                    Assert.IsTrue(previous < 0 || blocks[previous].IsUsed, "Two free blocks are not merged");
                }
                offset += block.Size;
                previous = index;
            }
            Assert.IsLessThanOrEqualTo((ulong)chunk.Info.Size, offset);
            Assert.IsLessThan((ulong)alignment, chunk.Info.Size - offset, "The end of the chunk is lost");
            Assert.AreEqual(usedCount, chunk.UsedBlockCount);
            Assert.AreEqual(freeCount, chunk.FreeBlockCount);
            Assert.AreEqual(totalAllocated, chunk.TotalAllocated.Value);
        }
        Assert.AreEqual(blocks.Count, visited);

        // Free lists
        var freeVisited = 0;
        foreach (Match match in BinRegex().Matches(dump))
        {
            var start = uint.Parse(match.Groups[1].ValueSpan, NumberStyles.HexNumber);
            var end = uint.Parse(match.Groups[2].ValueSpan, NumberStyles.HexNumber);
            var previous = -1;
            for (var index = int.Parse(match.Groups[3].ValueSpan); index >= 0; index = blocks[index].NextFree)
            {
                var block = blocks[index];
                freeVisited++;
                Assert.IsFalse(block.IsUsed);
                Assert.AreEqual(previous, block.PreviousFree);
                Assert.IsTrue(block.Size >= start && block.Size <= end, $"The size {block.Size} is not in the bin [{start}, {end}]");
                previous = index;
            }
            Assert.IsGreaterThanOrEqualTo(0, previous, "The bitmap reports an empty bin");
        }
        Assert.AreEqual(blocks.Values.Count(x => !x.IsUsed), freeVisited);
    }
}
