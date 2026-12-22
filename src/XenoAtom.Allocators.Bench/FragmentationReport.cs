// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Reflection;

namespace XenoAtom.Allocators.Bench;

/// <summary>
/// Prints the memory that the allocator takes from the chunk allocator for a few patterns, compared with the memory that was requested.
/// </summary>
internal static class FragmentationReport
{
    public static void Run()
    {
        Console.WriteLine(typeof(TlsfAllocator).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);
        Console.WriteLine();
        Console.WriteLine("| Pattern | Peak of requested memory | Chunks | Memory of the chunks | Used at the peak |");
        Console.WriteLine("|---------|-------------------------:|-------:|---------------------:|-----------------:|");

        int[] benchSizes = [64, 96, 150, 200, 400, 1024, 4096];
        Measure("Small sizes (64 B to 4 KB), 64 KB chunks", 65536, 64, 8192, false, random => (uint)benchSizes[random.Next(benchSizes.Length)]);
        Measure("16 B to 2 KB, 64 KB chunks", 65536, 64, 8192, false, random => (uint)random.Next(16, 2048));
        Measure("16 B to 32 KB, 1 MB chunks", 1 << 20, 64, 8192, false, random => BenchOperations.NextLogUniform(random, 16, 32768));
        Measure("16 B to 32 KB, live count up and down", 1 << 20, 64, 8192, true, random => BenchOperations.NextLogUniform(random, 16, 32768));
        Measure("GPU resources (256 B to 16 MB), 64 MB chunks", 64 << 20, 256, 2048, false, random => BenchOperations.NextLogUniform(random, 256, 16 << 20));
    }

    private static void Measure(string name, uint chunkSize, uint alignment, int liveCount, bool wave, Func<Random, uint> nextSize)
    {
        const int OperationCount = 500_000;
        var random = new Random(42);
        var chunkAllocator = new FakeChunkAllocator(chunkSize);
        var allocator = new TlsfAllocator(chunkAllocator, alignment);
        var live = new List<(TlsfAllocationToken Token, uint Size)>();
        ulong requested = 0;
        ulong peak = 0;

        for (int i = 0; i < OperationCount; i++)
        {
            // With waves, the target goes 5 times from a quarter of the count to the count
            var target = wave ? (int)(liveCount * (0.625 - 0.375 * Math.Cos(i * (10 * Math.PI / OperationCount)))) : liveCount;
            while (live.Count >= target)
            {
                var index = random.Next(live.Count);
                allocator.Free(live[index].Token);
                requested -= live[index].Size;
                live[index] = live[^1];
                live.RemoveAt(live.Count - 1);
            }

            var size = nextSize(random);
            live.Add((allocator.Allocate(size), size));
            requested += size;
            peak = Math.Max(peak, requested);
        }

        Console.WriteLine($"| {name} | {peak / 1048576.0:F1} MB | {allocator.Chunks.Length} | {chunkAllocator.TotalSize / 1048576.0:F1} MB | {100.0 * peak / chunkAllocator.TotalSize:F1}% |");
    }
}
