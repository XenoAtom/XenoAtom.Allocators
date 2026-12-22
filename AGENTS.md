# XenoAtom.Allocators

A fast, lightweight and low-level TLSF memory allocator for .NET, which sub-allocates the chunks of a pluggable backend (native, managed, GPU memory...).

Paths/commands below are relative to this directory.

## Orientation

- Library: `src/XenoAtom.Allocators/`
- Tests: `src/XenoAtom.Allocators.Tests/` (MSTest). The `Verified/*.verified.txt` files are the expected dumps of the allocator (Verify): review their diff before accepting a new one.
- Benchmarks: `src/XenoAtom.Allocators.Bench/` (BenchmarkDotNet)
- Docs to keep in sync with behavior: `readme.md` and the docs under `doc/` (e.g., `doc/**/*.md`)

## Build & Test

```sh
# from the project root (this folder)
cd src
dotnet build -c Release
dotnet test -c Release
```

All tests must pass and docs must be updated before submitting.

## Contribution Rules (Do/Don't)

- Keep diffs focused; avoid drive-by refactors/formatting and unnecessary dependencies.
- Follow existing patterns and naming; prefer clarity over cleverness.
- New/changed behavior requires tests; bug fix = regression test first, then fix.
- All public APIs require XML docs (avoid CS1591) and should document thrown exceptions.

## C# Conventions (Project Defaults)

- Naming: `PascalCase` public/types/namespaces, `camelCase` locals/params, `_camelCase` private fields, `I*` interfaces.
- Style: file-scoped namespaces; `using` outside namespace (`System` first); `var` when the type is obvious.
- Nullability: enabled — respect annotations; use `ArgumentNullException.ThrowIfNull()`; prefer `is null`/`is not null`; don't suppress warnings without a justification comment.
- Exceptions: validate inputs early; throw specific exceptions (e.g., `ArgumentException`/`ArgumentNullException`) with meaningful messages. On hot paths, throw from a method that is not inlined.

## Unsafe Code

- The allocator never reads or writes the memory of the chunks: it can be memory that the CPU cannot access.
- A `ref` to a block or a chunk is lost when their array grows: get what can grow first, then take the references.
- The chunk allocator is code of the user: it can fail, throw or return a chunk that is too small or not aligned. Call it when the state of the allocator is consistent.
- Internal invariants are checked with `Debug.Assert` and by the randomized tests, which compare the allocator with a simple model. Run the tests in `Debug` too.

## Performance / AOT / Trimming

- Performance is the purpose of this library: back a change of a hot path (`TryAllocate`, `Free`) with a benchmark before and after, and check the machine code (`DOTNET_JitDisasm` or the disassembly diagnoser of BenchmarkDotNet).
- Look also at the fragmentation: the number of chunks for the same requests matters as much as the time of a call.
- An operation that needs no new chunk and no new block must not allocate.
- Keep the fast path small and move the new chunks, the growth and the exceptions out of line (`[MethodImpl(MethodImplOptions.NoInlining)]`).
- Keep code AOT/trimmer-friendly: avoid reflection.

## API Design

- Follow .NET guidelines; keep APIs small and hard to misuse.
- The package is stable and used by other `XenoAtom` libraries: keep source and binary compatibility within a major version.
- Prefer overloads over optional parameters (binary compatibility); consider `Try*` methods alongside throwing versions.
- Mark APIs `[Obsolete("message", error: false)]` before removal.

## Git / Pre-Submit

- Commits: commit after each self-contained logical step; imperative subject, < 72 chars; one logical change per commit; reference issues when relevant; don't delete unrelated local files.
- Commit subjects must start with a dotnet-releaser autolabel prefix: `Breaking Change`, `Add`, `Fix`/`Bugfix`, `Enhance`/`Refactor`, `Improve Perf`, `Add`/`Improve`/`Fix`/`Update` followed by `ci`/`doc`/`test`/`example`/`translation`/`accessibility`, or `Update Depend...`/`Bump <dependency>` for dependencies. Put any GitHub issue reference at the end in parentheses, e.g. `Fix parser error (#18)`.
- Checklist: each self-contained step is committed; build+tests pass; docs updated if behavior changed; public APIs have XML docs; changes covered by unit tests.

## Local References

- Other `XenoAtom` libraries can be available locally at `..` for code inspection. `../XenoAtom.Collections/` provides the `UnsafeList<T>` used here, and `../XenoAtom.Graphics/` is a user of this library (GPU memory).
