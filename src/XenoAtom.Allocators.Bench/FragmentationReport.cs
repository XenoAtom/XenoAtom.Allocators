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

#if HAS_ALIGNMENT_PER_ALLOCATION
        Console.WriteLine();
        Console.WriteLine("Alignments of 256 B, 4 KB and 64 KB in 64 MB chunks: one allocator for each alignment, or a single one with an alignment per allocation");
        Console.WriteLine();
        Console.WriteLine("| Pattern | Peak of requested memory | 3 allocators | 1 allocator |");
        Console.WriteLine("|---------|-------------------------:|-------------:|------------:|");
        MeasureAlignments("32 live resources", 32, false);
        MeasureAlignments("256 live resources", 256, false);
        MeasureAlignments("2048 live resources", 2048, false);
        MeasureAlignments("8192 live resources", 8192, false);
        MeasureAlignments("2048 live resources, whose alignments change over time", 2048, true);
#endif
    }

#if HAS_ALIGNMENT_PER_ALLOCATION
    private static void MeasureAlignments(string name, int liveCount, bool changes)
    {
        // The average of several runs, as a chunk more or less matters when there are only a few
        const int RunCount = 16;
        var separate = new (ulong Peak, ulong Size)[RunCount];
        var single = new (ulong Peak, ulong Size)[RunCount];
        Parallel.For(0, RunCount, seed =>
        {
            separate[seed] = MeasureAlignments(seed, liveCount, changes, isSingle: false);
            single[seed] = MeasureAlignments(seed, liveCount, changes, isSingle: true);
        });
        Console.WriteLine($"| {name} | {separate.Average(x => x.Peak / 1048576.0):F1} MB | {Format(separate)} | {Format(single)} |");

        static string Format((ulong Peak, ulong Size)[] runs) => $"{runs.Average(x => x.Size / (double)(64 << 20)):F1} chunks ({100.0 * runs.Sum(x => (double)x.Peak) / runs.Sum(x => (double)x.Size):F1}%)";
    }

    private static (ulong Peak, ulong Size) MeasureAlignments(int seed, int liveCount, bool changes, bool isSingle)
    {
        const int OperationCount = 200_000;
        var random = new Random(seed);
        var chunkAllocator = new FakeChunkAllocator(64 << 20);
        uint[] alignments = [256, 4096, 65536];
        var allocators = new TlsfAllocator[3];
        for (int i = 0; i < 3; i++)
        {
            allocators[i] = isSingle && i > 0 ? allocators[0] : new TlsfAllocator(chunkAllocator, alignments[i]);
        }

        var live = new List<(TlsfAllocator Allocator, TlsfAllocationToken Token, uint Size)>();
        ulong requested = 0;
        ulong peak = 0;
        for (int i = 0; i < OperationCount; i++)
        {
            if (live.Count >= liveCount)
            {
                var index = random.Next(live.Count);
                live[index].Allocator.Free(live[index].Token);
                requested -= live[index].Size;
                live[index] = live[^1];
                live.RemoveAt(live.Count - 1);
            }

            // Half of the resources are buffers, a quarter small images and a quarter large images. With changes, one of the three is 80% of them in turn.
            var next = random.NextDouble();
            var kind = next < 0.5 ? 0 : next < 0.75 ? 1 : 2;
            if (changes)
            {
                kind = random.NextDouble() < 0.7 ? i * 6 / OperationCount % 3 : random.Next(3);
            }
            var size = kind switch
            {
                0 => BenchOperations.NextLogUniform(random, 256, 4 << 20),
                1 => BenchOperations.NextLogUniform(random, 4096, 65536),
                _ => BenchOperations.NextLogUniform(random, 65536, 16 << 20)
            };

            // The size of an image is a multiple of its alignment
            var alignment = alignments[kind];
            size = (size + alignment - 1) & ~(alignment - 1);
            var allocator = allocators[kind];
            live.Add((allocator, isSingle ? allocator.Allocate(size, alignment) : allocator.Allocate(size), size));
            requested += size;
            peak = Math.Max(peak, requested);
        }
        return (peak, chunkAllocator.TotalSize);
    }
#endif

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
