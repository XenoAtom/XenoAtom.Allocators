# XenoAtom.Allocators [![ci](https://github.com/XenoAtom/XenoAtom.Allocators/actions/workflows/ci.yml/badge.svg)](https://github.com/XenoAtom/XenoAtom.Allocators/actions/workflows/ci.yml) [![NuGet](https://img.shields.io/nuget/v/XenoAtom.Allocators.svg)](https://www.nuget.org/packages/XenoAtom.Allocators/)

<img align="right" width="160px" height="160px" src="https://raw.githubusercontent.com/XenoAtom/XenoAtom.Allocators/main/img/XenoAtom.Allocators.png">

XenoAtom.Allocators is a fast, lightweight and low-level memory allocator for .NET.

## ✨ Features

- Implementation of a [TLSF (Two-Level Segregated Fit) allocator](http://www.gii.upv.es/tlsf/) with the following features
  - Implementation of the paper [TLSF: a New Dynamic Memory Allocator for Real-Time Systems](http://www.gii.upv.es/tlsf/files/papers/ecrts04_tlsf.pdf)
  - Provides an agnostic backend chunk allocator architecture (native memory, managed memory, custom e.g GPU memory...)
  - 4GB of addressable maximum allocation size.
  - Minimum allocation size/alignment of 64 bytes (32 bytes of managed memory per allocation or free range of memory, nothing in the chunks)
  - Configurable power-of-two alignment per allocator instance, and per allocation. The memory skipped to align an allocation stays free for the others.
  - The empty chunks can be given back at any time with `ReleaseEmptyChunks`.
- NativeAOT compatible.
- Support for `net8.0`+

## 📖 User Guide

For more details on how to use XenoAtom.Allocators, please visit the [user guide](https://github.com/XenoAtom/XenoAtom.Allocators/blob/main/doc/readme.md).

## 📊 Benchmarks

The benchmarks are available in [XenoAtom.Allocators.Bench](https://github.com/XenoAtom/XenoAtom.Allocators/tree/main/src/XenoAtom.Allocators.Bench).

```
BenchmarkDotNet v0.16.0-preview.2, Windows 11 (10.0.26300.10251)
AMD Ryzen 9 9950X 4.29GHz, 1 CPU, 32 logical and 16 physical cores
.NET SDK 11.0.101
  [Host] : .NET 11.0.1, X64 RyuJIT x86-64-v4
```

### Compared with `malloc`/`free`

2048 allocations of `64, 96, 150, 200, 400, 1024, 4096` bytes, at random, then 2048 frees:

| Method | Mean     | StdDev  | Ratio |
|------- |---------:|--------:|------:|
| Tlsf   |  26.6 us |  2.7 us |  0.25 |
| Libc   | 111.0 us | 18.9 us |  1.00 |

The **TLSF allocator is about 4 times faster** than the aligned `malloc`/`free` of the C runtime library (MSVC C Runtime on Windows).

### Compared with the version 3.2.1

An allocation and its free, without the cost of the memory of the chunks:

| Pattern                                             | 3.2.1            | 3.3.0            |
|---------------------------------------------------- |-----------------:|-----------------:|
| Freed at once                                       |          22.3 ns |          13.3 ns |
| 2048 allocations, freed in the same order           |          22.0 ns |          13.2 ns |
| 2048 allocations, freed in reverse order            |          20.5 ns |          12.3 ns |
| 2048 allocations, freed in random order             |          22.8 ns |          13.7 ns |
| Random replacement among 8192, 16 bytes to 32 KB    |          25.4 ns |          14.3 ns |
| New allocator, first allocation                     | 538 ns / 33.8 KB |   65 ns / 2.3 KB |

Memory taken from the chunk allocator for the same requests, after 500,000 random replacements (`dotnet run -c Release -- fragmentation`). The percentage is the peak of the requested memory compared with the memory of the chunks:

| Pattern                                             | 3.2.1            | 3.3.0            |
|---------------------------------------------------- |-----------------:|-----------------:|
| 8192 allocations, 64 bytes to 4 KB, 64 KB chunks    | 162 chunks (70%) | 120 chunks (95%) |
| 8192 allocations, 16 bytes to 2 KB, 64 KB chunks    | 187 chunks (70%) | 139 chunks (94%) |
| 8192 allocations, 16 bytes to 32 KB, 1 MB chunks    |  48 chunks (74%) |  39 chunks (91%) |
| 2048 allocations, 256 bytes to 16 MB, 64 MB chunks  |  76 chunks (70%) |  64 chunks (84%) |

### One allocator for several alignments

Memory for resources of a GPU with alignments of 256 bytes, 4 KB and 64 KB, in chunks of 64 MB: with an allocator for each alignment, or a single one with an alignment per allocation (average of 16 runs of 200,000 random replacements, `dotnet run -c Release -- fragmentation`):

| Live resources                                      | 3 allocators       | 1 allocator       |
|---------------------------------------------------- |-------------------:|------------------:|
| 32                                                  |   4.1 chunks (41%) |  2.3 chunks (72%) |
| 256                                                 |   9.8 chunks (64%) |  8.2 chunks (76%) |
| 2048                                                |  43.1 chunks (82%) | 41.8 chunks (84%) |
| 8192                                                | 143.8 chunks (89%) | 145.6 chunks (88%) |
| 2048, whose most frequent alignment changes         | 105.1 chunks (79%) | 92.2 chunks (90%) |

An allocation with a larger alignment than the allocator and its free take 26 to 41 ns, instead of 12 to 15 ns without it.

## 🪪 License

This software is released under the [BSD-2-Clause license](https://opensource.org/licenses/BSD-2-Clause). 

## 🤗 Author

Alexandre Mutel aka [XenoAtom](https://xoofx.github.io).
