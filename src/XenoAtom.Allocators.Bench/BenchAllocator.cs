// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using BenchmarkDotNet.Attributes;
using XenoAtom.Collections;

namespace XenoAtom.Allocators.Bench;

public class BenchAllocator
{
    private static readonly BasicChunkAllocator _instance = new BasicChunkAllocator();

    private TlsfAllocator? _tlsfAllocator;
    private UnsafeList<TlsfAllocationToken> _tlsfLocalList = new();
    private UnsafeList<nint> _libcLocalList = new();
    private readonly uint[] _sizes = new uint[AllocationCount];

    private static int[] AllocSizes = [64, 96, 150, 200, 400, 1024, 4096];
    
    private const int AllocationCount = 2048;

    [GlobalSetup]
    public void Setup()
    {
        // Computed before, as the random generator takes as much time as the allocator
        var random = new Random(42);
        for (int i = 0; i < _sizes.Length; i++)
        {
            _sizes[i] = (uint)AllocSizes[random.Next(AllocSizes.Length)];
        }
        _tlsfAllocator = new TlsfAllocator(_instance, 64);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _tlsfAllocator!.Reset();
    }

    [Benchmark]
    public void Tlsf()
    {
        ref var localList = ref _tlsfLocalList;
        localList.Clear();

        for (int i = 0; i < AllocationCount; i++)
        {
            var allocate = _tlsfAllocator!.Allocate(_sizes[i]);
            localList.Add(allocate);
        }

        for(int i = 0; i < localList.Count; i++)
        {
            _tlsfAllocator!.Free(localList[i]);
        }
    }

    [Benchmark(Baseline = true)]
    public unsafe void Libc()
    {
        ref var localList = ref _libcLocalList;
        localList.Clear();

        for (int i = 0; i < AllocationCount; i++)
        {
            var allocate = NativeMemory.AlignedAlloc(_sizes[i], 64);
            localList.Add((nint)allocate);
        }

        for (int i = 0; i < AllocationCount; i++)
        {
            NativeMemory.AlignedFree((void*)localList[i]);
        }
    }

    private unsafe class BasicChunkAllocator : IMemoryChunkAllocator
    {
        private readonly Dictionary<ulong, MemoryChunk> _chunks = new();
        private ulong _nextId;
        private const uint ChunkSize = 65536;

        public bool TryAllocateChunk(MemorySize minSize, out MemoryChunk chunk)
        {
            var size = Math.Max(ChunkSize, minSize.Value);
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
}
