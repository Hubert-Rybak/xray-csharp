# xray-csharp

A source-only C# analyzer for [xray-core](https://github.com/Hubert-Rybak/xray-core). It uses the Roslyn assemblies that ship with the .NET 10 SDK. It emits a deterministic [v1 snapshot](https://github.com/Hubert-Rybak/xray-core/blob/master/PROTOCOL.md) with logical entry points, symbol identities, calls, branch steps, source locations and code excerpts.

## Use

```bash
dotnet build src -c Release
dotnet src/bin/Release/net10.0/xray-csharp.dll tests/App snapshot.json Demo
python3 tests/test_plugin.py
```

The arguments are the source root, output JSON path and optional repository label. Set `XRAY_TIMINGS=1` for stage timings. To produce an interactive report, place the two repositories side by side and run the following from the core checkout.

```bash
./build.sh
build/xray map ../xray-csharp/tests/App demo.html
build/xray map /path/to/pr/head changes.html /path/to/merge/base
```

No restore or build of the inspected project takes place. Scan only directories you intend to include. Symbol bodies are embedded in the snapshot and final report. Ignored files in Git may still be read. Dot-prefixed paths, symlinks, bin, obj, packages, node_modules and files ending in .g.cs are skipped. A directory without any matching C# files fails the scan. Use a fresh checkout in CI.

## What appears in the map

- Attribute-routed controller methods with common HTTP verb attributes, controller prefixes and controller/action tokens. The first HTTP verb is used if multiple verbs are declared.
- Minimal API MapGet, MapPost, MapPut, MapDelete, MapPatch and MapHead calls with lambda or method-group handlers. Simple literal MapGroup prefixes are followed.
- Static Main, top-level startup statements, event-handler conventions, RelayCommand and Command attributes, and ICommand.Execute.
- Methods, constructors, local functions and custom property accessors. Auto-properties without a body are not separate nodes.
- Resolved method calls including overloads, simple constructors and accessors. A single source implementation of an interface is marked as a possible target. Ambiguous interface dispatch is left unresolved with a warning. A single Roslyn candidate is marked as inferred.
- If/else, return, throw, simple assignments, return-position ternaries and small constant-pattern switch expressions. Other control blocks such as loops and try/catch retain source and possible calls for review.

## How to interpret results

Files are parsed concurrently and then bound as **one** compilation with common SDK implicit usings and a small set of framework references. Body analysis is parallel with stable output ordering. No project files, analyzers, generated build outputs, NuGet dependencies or runtime configuration are loaded. This favors fast scans of unbuilt source. Multiple projects with conflicting names, custom compilation symbols, partial types, source generators, advanced route conventions, reflection, DI containers and event wiring can limit coverage. UI actions are inferred from source conventions. XAML and resources are not parsed. Anonymous callbacks outside supported route handlers are not analyzed as independent flows.

The scanner reports syntax errors and selected ambiguities. A zero warning count is not proof of complete binding. Conditional access, short-circuit operands, higher-order calls, compound assignments, property side effects and nested expressions are approximate. A call shown in a condition might never run for a particular input. Scenario simulation is a review aid and cannot prove runtime behavior.

Stable IDs generally use compiler documentation signatures. Minimal routes use verb and route. Duplicate identities use a path suffix and raise a warning. Fingerprints include source token text without comments and ordinary formatting, the label and call bindings. A changed class route can therefore affect the endpoint even if its method body is unchanged. Renames, project moves, signature changes and duplicate declarations can change IDs.

The fixtures under `tests/App` are deliberately source-only. The Python test checks route discovery, overloaded calls, recursion, interface ambiguity, switch and property relationships, deterministic output, comment-insensitive fingerprints, file exclusions and partial syntax errors.
