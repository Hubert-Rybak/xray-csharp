# Contributing to the C# provider

This repository owns C# discovery, symbol binding and translation to the [Xray snapshot protocol](https://github.com/Hubert-Rybak/xray-core/blob/master/PROTOCOL.md). The [core](https://github.com/Hubert-Rybak/xray-core) owns report rendering and impact analysis.

## Run the tests

Use Bash, the .NET 10 SDK and Python 3.10+.

```bash
dotnet build src -c Release
python3 tests/test_plugin.py
```

The test builds and invokes the packaged provider in a temporary directory. It checks route discovery, overloaded calls, recursion, interface ambiguity, switch and property relationships, deterministic output, comment-insensitive fingerprints, file exclusions and partial syntax errors.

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

Preserve deterministic output and source-only operation. Avoid adding any build step that executes code from the repository under analysis. Never include a private application snapshot in an issue or pull request.
