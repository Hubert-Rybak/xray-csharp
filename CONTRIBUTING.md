# Contributing to the C# provider

This repository owns C# discovery, symbol binding and translation to the [Xray snapshot protocol](https://github.com/Hubert-Rybak/xray-core/blob/master/PROTOCOL.md). The [core](https://github.com/Hubert-Rybak/xray-core) owns report rendering and impact analysis.

## Run the tests

Use Bash, the .NET 10 SDK and Python 3.10+.

```bash
dotnet build src -c Release
python3 tests/test_plugin.py
python3 tests/test_dispatch.py
python3 tests/test_factories.py
python3 tests/test_callbacks.py
python3 tests/test_services.py
python3 tests/test_sql.py
python3 tests/test_runtime.py
python3 tests/test_endpoints.py
python3 tests/test_vstest.py
```

The source-only tests check routing, overloads, project boundaries, DI registrations, virtual and generic dispatch, stable fingerprints and malformed syntax. Runtime tests build and run the trusted checkout and concurrent ASP.NET fixtures in temporary directories. The VSTest check also restores the xUnit example packages from NuGet and verifies that repeated checkpoints produce one trace per process.

On Linux x86-64, build and test the self-contained provider with `./scripts/package.sh && python3 tests/test_package.py`. Packaging restores the .NET runtime pack. The test scans Checkout without `dotnet` on PATH and compares the full result with the SDK build. The [Core installer](https://github.com/Hubert-Rybak/xray-core/blob/master/docs/install.md) consumes the archive and checksum in `dist/`.

## Add a C# construct

1. Add a minimal example in [tests/App](tests/App). The fixtures are source-only and can use unresolved framework types.
2. Update [Analyzer.cs](src/Analyzer.cs) for entry points and identities or [Flow.cs](src/Flow.cs) for calls and structured steps. [Model.cs](src/Model.cs) describes the output records.
3. Assert the resulting graph in [test_plugin.py](tests/test_plugin.py). Include an ambiguous case when resolution can fail. Document remaining limits in [analysis coverage](docs/analysis.md).
4. For a protocol change, verify a snapshot against a sibling core checkout.

```bash
./build.sh
build/providers/xray-provider-csharp tests/App demo.json Demo
python3 -m pip install jsonschema
python3 ../xray-core/scripts/check_snapshot.py demo.json
```

For dispatch changes, see [Dispatch.cs](src/Dispatch.cs), [Factories.cs](src/Factories.cs), and [Construction.cs](src/Construction.cs). Tests for [service contracts](tests/test_services.py), [callbacks](tests/test_callbacks.py), and [SQL](tests/test_sql.py) build isolated examples. Cover an unrelated caller or unmatched name to catch false positives. For probes, test both a normal console exit and a test host. Keep the [runtime guide](docs/runtime.md) in sync with any new data collected.

Preserve deterministic output and a source-only default. Only execute trusted fixtures in runtime tests. Never include a private application snapshot in an issue or pull request.
