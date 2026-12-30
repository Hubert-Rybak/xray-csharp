# Xray for C#

[![C# provider tests](https://github.com/Hubert-Rybak/xray-csharp/actions/workflows/test.yml/badge.svg?branch=master)](https://github.com/Hubert-Rybak/xray-csharp/actions/workflows/test.yml)
[![.NET 10](https://img.shields.io/badge/.NET-10-512bd4)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![Snapshot v1](https://img.shields.io/badge/snapshot-v1-285add)](https://github.com/Hubert-Rybak/xray-core/blob/master/PROTOCOL.md)

**The C# language provider for [Xray Core](https://github.com/Hubert-Rybak/xray-core).** The provider uses Roslyn to find entry points, decisions and calls in C# source. It produces a JSON snapshot without restoring, building or running the application. Xray Core turns the snapshot into an interactive map or a pull request diff.

[Quick start](#quick-start) · [Analysis coverage](docs/analysis.md) · [GitHub Actions](https://github.com/Hubert-Rybak/xray-core/blob/master/docs/ci.md) · [Contributing](CONTRIBUTING.md)

![Xray comparing the old and new member discount thresholds and listing the three affected entry points](docs/discount-diff.png)

A change to one discount threshold reaches two API routes and a desktop checkout handler. The provider records the source relationships. The core follows them back to callers in both revisions.

## Quick start

### Create a snapshot

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). The provider uses the compiler assemblies bundled with the SDK. The commands below use Bash on Linux.

```bash
git clone https://github.com/Hubert-Rybak/xray-csharp.git
cd xray-csharp
./build.sh
build/providers/xray-provider-csharp tests/App demo.json Demo
```

Open `demo.json` to inspect the result. The arguments are the source directory, the output file and an optional display name. Replace `tests/App` with a project or solution directory. A project file is optional.

### Open an interactive report

From the `xray-csharp` checkout, install the [core build prerequisites](https://github.com/Hubert-Rybak/xray-core#quick-start) and run the following.

```bash
git clone https://github.com/Hubert-Rybak/xray-core.git ../xray-core
../xray-core/build.sh --with-provider .
../xray-core/build/xray render demo.json demo.html
../xray-core/build/xray map --provider csharp tests/App map.html
```

Open `map.html` and select **GET /api/v1/orders/{id}**. Follow the call into **Service.Find**, then **Rules.Accept**. The provider marks the interface binding as a possible implementation.

### Compare revisions

```bash
../xray-core/build/xray map --provider csharp /path/to/head diff.html /path/to/base
```

The current directory tree comes first. For a working example with two generated snapshots, run `../xray-core/examples/demo.sh` and open `../xray-core/reports/storefront.html`.

## What gets mapped?

| C# construct | What appears in Xray |
| --- | --- |
| ASP.NET controller actions, minimal APIs and simple route groups | HTTP verbs, routes, parameters and handlers |
| Startup code, event handlers and commands | Entry points grouped by functionality |
| Methods, constructors, local functions and custom accessors | Symbols, source locations and internal calls |
| Conditions, returns, throws and simple switch expressions | Decisions, exits and structured expressions for scenarios |

The provider binds source files in a single compilation. Runtime dependency injection, generated code and missing references can leave calls unresolved. Read [coverage and limitations](docs/analysis.md) before relying on impact results.

## Provider contract

The provider ID is `csharp`. Its executable implements the same [snapshot v1 protocol](https://github.com/Hubert-Rybak/xray-core/blob/master/PROTOCOL.md) as other Xray providers. To add it to an existing installation, run `./build.sh /path/to/xray/build/providers` and keep the launcher with its `csharp/` payload. Runtime use needs .NET 10.

Snapshots and HTML reports contain source excerpts and file paths. Limit access to the same audience as the code. Files ignored by Git can still be scanned.

## Contributing

See the [contributor guide](CONTRIBUTING.md) to run tests or add a new C# construct. For a missing edge or incorrect route, [open an issue](https://github.com/Hubert-Rybak/xray-csharp/issues) with a small, sanitized example and the relationship you expected.
