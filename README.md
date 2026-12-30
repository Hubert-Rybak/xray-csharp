# Xray for C#

[![View C# provider test runs](https://img.shields.io/badge/CI-test%20runs-1f6feb.svg?logo=githubactions&logoColor=white)](https://github.com/Hubert-Rybak/xray-csharp/actions/workflows/test.yml)
[![.NET 10](https://img.shields.io/badge/.NET-10-512bd4)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![Snapshot v1](https://img.shields.io/badge/snapshot-v1-285add)](https://github.com/Hubert-Rybak/xray-core/blob/master/PROTOCOL.md)

**Trace a C# feature from its entry point to the code that runs.** This provider builds a [map for Xray Core](https://github.com/Hubert-Rybak/xray-core) from Roslyn symbols, project references and dependency injection registrations. A normal scan reads source without restoring, building or running your application. For trusted test builds, optional probes show actual calls, callbacks and decision counts.

[Quick start](#quick-start) · [Runtime guide](docs/runtime.md) · [Analysis coverage](docs/analysis.md) · [GitHub Actions](https://github.com/Hubert-Rybak/xray-core/blob/master/docs/ci.md) · [Contributing](CONTRIBUTING.md)

![Xray following POST /api/orders through CheckoutService to two discount rules, a card payment, storage and a receipt callback](docs/checkout-runtime.png)

Three checkout requests reached the same service. Two reached payment. One wrote an order and called the receipt handler through a delegate. Select an individual run to see where it stopped.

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

### Follow a layered application

The [checkout example](examples/Checkout) has a host, application layer, contracts and infrastructure. This command builds and runs the example in a temporary directory. It uses the SDK and the ASP.NET Core shared framework.

```bash
./examples/trace-checkout.sh
../xray-core/build/xray render reports/checkout.json reports/checkout.html reports/checkout-base.json
```

Open `reports/checkout.html` and try these questions.

| Question | Where to look |
| --- | --- |
| How can the application call an adapter without referencing its project? | **Overview → Projects** shows references, source links and observed calls separately. Select **Infrastructure** next to **Application**. |
| Which implementation handled payment? | **Overview → Registrations** lists the card and bank keys. In **Code map**, inspect the authorization call and its registration site. |
| Why was no receipt created? | In **Runtime**, select `declined` or `empty` and compare the tree with `approved`. Select **CheckoutService.PlaceAsync** to inspect the decisions. |
| What changed in the example PR? | **Changes** shows the payment lifetime change at the unchanged consumer. Select **Receipts.Record** for the changed condition and the observed caller. |

The [runtime guide](docs/runtime.md) includes a working xUnit example, instrumentation commands for your own tests, trace privacy and coverage limits.

### Compare revisions

```bash
../xray-core/build/xray map --provider csharp /path/to/head diff.html /path/to/base
```

The current directory tree comes first. For a working example with two generated snapshots, run `../xray-core/examples/demo.sh` and open `../xray-core/reports/storefront.html`.

## What gets mapped?

| C# construct | What appears in Xray |
| --- | --- |
| ASP.NET controller actions, minimal APIs and simple route groups | HTTP verbs, routes, parameters and handlers |
| Startup code, hosted workers, event handlers and commands | Entry points grouped by functionality |
| Methods, constructors, local functions and custom accessors | Symbols, source locations and internal calls |
| Conditions, returns, throws and simple switch expressions | Decisions, exits and structured expressions for scenarios |
| SDK projects and literal project references | Project boundaries and cross-project call relationships |
| Interfaces, virtual members, injected collections and keyed services | Candidate implementations, registration lifetimes, keys, conditions and declaring methods |
| Common test attributes | Test entry points and, when traced, their observed calls |
| Opt-in test observations | Entry-specific links, branch outcomes and calls missing from the source graph |

Source analysis approximates build settings and container configuration. A candidate is a possible binding. A recorded count describes only the selected runs. See [coverage and limitations](docs/analysis.md) before relying on impact results.

## Provider contract

The provider ID is `csharp`. Its executable implements the same [snapshot v1 protocol](https://github.com/Hubert-Rybak/xray-core/blob/master/PROTOCOL.md) as other Xray providers. To add it to an existing installation, run `./build.sh /path/to/xray/build/providers` and keep the launcher with its `csharp/` payload. Runtime use needs .NET 10.

Snapshots and HTML reports contain source excerpts and file paths. Limit access to the same audience as the code. Files ignored by Git can still be scanned.

## Contributing

See the [contributor guide](CONTRIBUTING.md) to run tests or add a new C# construct. For a missing edge or incorrect route, [open an issue](https://github.com/Hubert-Rybak/xray-csharp/issues) with a small, sanitized example and the relationship you expected.
