<div align="center">

<img src="docs/xray.png" alt="Xray logo" width="80" height="80">

# Xray for C#

**Trace a request from its public endpoint through C# services to the SQL it uses.**

[![View C# provider test runs][tests-badge]][tests] [![.NET 10][dotnet-badge]][dotnet] [![Snapshot v1][snapshot-badge]][snapshot]

[Quick start](#quick-start) · [Analysis coverage](docs/analysis.md) · [Runtime](docs/runtime.md) · [Release notes](CHANGELOG.md)

</div>

Xray for C# is the Roslyn provider for [Xray Core](https://github.com/Hubert-Rybak/xray-core). It maps a .NET application from source without restoring, building, or running it. Add observations from a trusted test build to see which implementations ran, which branches they took, and where a callback led.

![Three calls to the checkout service, two card authorizations, one save, and one receipt callback in the Xray runtime view](docs/checkout-runtime.png)

*Three orders enter the same controller. Two reach payment. Only one reaches `Receipts.Record`, a delegate call visible in the test run.*

## Quick start

Install **Xray Core and the C# provider together** on Linux x86-64, including Ubuntu on WSL2. Use [GitHub CLI](https://cli.github.com/) signed in with read access to both private repositories (`gh auth login`).

```bash
gh api repos/Hubert-Rybak/xray-core/contents/install.sh -H Accept:application/vnd.github.raw | bash
```

Run this in the directory containing your solution or projects.

```bash
xray map
```

Open `xray.html` in your browser. Select an entry point in **Overview** and follow a call in **Code map**. The report works offline. The installer uses `~/.local/bin` and prints a PATH command if needed. The provider includes Roslyn and .NET 10 for scanning.

### Install as a .NET tool

Prefer to manage Xray with the .NET 10 SDK? Use this **instead** of the direct install.

```bash
gh api repos/Hubert-Rybak/xray-core/contents/install.sh -H Accept:application/vnd.github.raw | bash -s -- --dotnet
```

This registers `xray` as a global tool. Rerun the same command to update it. See [installation options](https://github.com/Hubert-Rybak/xray-core/blob/master/docs/install.md) for a local NuGet feed, offline installs and removal.

## Build from source

### Scan a solution

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). The provider uses the Roslyn assemblies included with the SDK. Run these commands in Bash on Linux.

```bash
git clone https://github.com/Hubert-Rybak/xray-csharp.git
cd xray-csharp
./build.sh
build/providers/xray-provider-csharp examples/Checkout demo.json Checkout
```

The [Checkout sample](examples/Checkout) produces a [snapshot](https://github.com/Hubert-Rybak/xray-core/blob/master/PROTOCOL.md) with **4 projects, 11 symbols, and 2 entry points**. Replace `examples/Checkout` with the directory containing your projects. The final argument is an optional display name.

### Explore the map

Install the [Core build prerequisites](https://github.com/Hubert-Rybak/xray-core#build-from-source). From `xray-csharp`, build the viewer and render the snapshot.

```bash
git clone https://github.com/Hubert-Rybak/xray-core.git ../xray-core
../xray-core/build.sh
../xray-core/build/xray render demo.json demo.html
```

Open `demo.html` and follow `POST /api/orders` into [`CheckoutService.PlaceAsync`](examples/Checkout/Application/CheckoutService.cs). The service requests `IPayment` with the key `card`. In **Overview → Registrations**, find the [registration](examples/Checkout/Infrastructure/Adapters.cs) that selects `CardPayment`. The bank adapter uses the same interface with a different key.

### Compare three test cases

The sample below runs a separate, instrumented build of the checkout host. It exercises the real Microsoft DI container and creates a source-only baseline for comparison. Use instrumentation only on trusted code.

```bash
./examples/trace-checkout.sh
../xray-core/build/xray render reports/checkout.json reports/checkout.html \
  reports/checkout-base.json
```

Open `reports/checkout.html` and select **Runtime → POST /api/orders**. Switch between cases using **All runs**.

| Case | What the test reached |
| --- | --- |
| `empty` | The first guard rejected the order before either discount rule ran. |
| `declined` | Both rules ran. Card authorization failed before the service could save the order. |
| `approved` | Authorization succeeded, the store saved the order, and a delegate created the receipt. |

In **Changes**, select `CheckoutService.PlaceAsync`. The method body is identical in both revisions. The [registration diff](CHANGELOG.md#an-unchanged-method-with-a-new-binding) shows why Xray flags it for review.

## Explore a layered application

Scan the common parent of your hosts, application, adapters, and database scripts. If the checkout also contains tests, **Overview → Entry points** opens on the application. Choose **Include tests** to browse the test hosts and methods. The [project discovery guide](docs/analysis.md) explains how Xray keeps test doubles out of application calls.

| Question | Where to look |
| --- | --- |
| Which public operations use this method? | **Overview → Entry points** lists ASP.NET Core routes, CoreWCF and WCF service bindings, startup, jobs, desktop actions, and tests. Search by contract, operation name, or address. |
| Where does the wrapper call my code? | **Code map** links a delegated call to its callback and the wrapper's invocation site. Callers sharing a wrapper keep their own callbacks. |
| Which implementation handles this request? | Select the call to inspect DI registrations, factory guards, and constructor arguments. **Run scenario** can follow simple conditions or let you explore an explicit assumption. |
| Who depends on a stored procedure? | **Overview → Dependencies** links SQL definitions to matching calls. **Changes** follows those links back to potential callers in either revision. |
| What ran in a test? | **Runtime** shows recorded calls and branch counts. **Changes → Observed callers** adds paths to edits that the static graph missed. |

Static results describe possible behavior. Dynamic SQL, external hosts, and feature flags may need a targeted test. See [analysis limits](docs/analysis.md) and [instrumenting xUnit or a console app](docs/runtime.md).

## Use with Xray Core

Install the provider in an existing Core build to generate reports directly from source. Replace `./app` with the current checkout and `./base` with its merge base.

```bash
./build.sh ../xray-core/build/providers
../xray-core/build/xray map --provider csharp ./app map.html
../xray-core/build/xray map --provider csharp ./app diff.html ./base
```

Keep the launcher and its `csharp/` directory together. The provider needs the .NET 10 runtime. See the [GitHub Actions guide](https://github.com/Hubert-Rybak/xray-core/blob/master/docs/ci.md) for a source-only PR workflow.

> [!IMPORTANT]
> Scans can include files ignored by Git. Snapshots and reports contain C# source, SQL text, and file paths. Share them only with people who have access to the code.

## Contributing

If Xray misses a route or resolves the wrong implementation, [open an issue](https://github.com/Hubert-Rybak/xray-csharp/issues) with a small, sanitized example and the call you expected. The [contributor guide](CONTRIBUTING.md) explains how to add a C# construct and run the test suite.

[tests-badge]: https://img.shields.io/badge/CI-test%20runs-1f6feb.svg?logo=githubactions&logoColor=white
[tests]: https://github.com/Hubert-Rybak/xray-csharp/actions/workflows/test.yml
[dotnet-badge]: https://img.shields.io/badge/.NET-10-512bd4
[dotnet]: https://dotnet.microsoft.com/download/dotnet/10.0
[snapshot-badge]: https://img.shields.io/badge/snapshot-v1-285add
[snapshot]: https://github.com/Hubert-Rybak/xray-core/blob/master/PROTOCOL.md
