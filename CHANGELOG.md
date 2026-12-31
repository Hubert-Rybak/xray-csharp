# Xray for C# release notes

## [0.1.1](https://www.nuget.org/packages/HubertRybak.Xray/0.1.1) · 2026-12-31

The provider is now available under the [MIT License](LICENSE). The SDK build and the self-contained Linux package both include `Xray.CSharp.LICENSE.txt`. The .NET runtime keeps its own notices.

## [0.1.0](https://www.nuget.org/packages/HubertRybak.Xray/0.1.0) · 2026-12-31

Review a service operation from its public name to a stored procedure. Xray now follows invoked callbacks through shared wrappers, shows which factory branches construct each implementation, and includes SQL changes in the same report.

### Highlights

- **Install from NuGet.** Run `dotnet tool install -g HubertRybak.Xray` with the .NET 10 SDK on Linux x86-64. The package includes Core, the C# provider, Roslyn and the reference assemblies for ASP.NET Core.
- **Service operations.** CoreWCF and WCF contracts retain operation aliases, addresses, actions, and inherited bindings. Multiple endpoints can share one implementation and one probe.
- **Grouped routes.** Minimal API paths include nested groups, fluent version metadata, and resolvable local or interpolated prefixes. Changing a prefix moves the affected routes in the diff.
- **Callbacks and factories.** Follow invoked lambdas, anonymous methods, and method groups. Inspect constructor arguments passed through a locator, or explore a factory choice with a JSON input.
- **SQL dependencies.** The scanner includes `.sql` files, resolves common command patterns, and keeps alternative definitions from migrations visible. It never connects to a database.
- **Test isolation.** Test hosts and benchmarks no longer supply registrations or implementations to application projects. Use `IsTestProject` to override automatic classification in custom layouts.
- **Probe generation.** Expression-bodied properties preserve trailing directives. The provider reparses overlays of syntactically valid files before producing build targets.
- **Project-aware analysis.** Roslyn builds a separate compilation for each discovered project and follows literal `ProjectReference` paths. Loose C# files still work without a project.
- **Service resolution.** Interface and virtual calls can lead to multiple candidates. The provider uses constructor injection, service keys, collections, and common registration patterns to narrow the list.
- **Registration diffs.** Xray compares service keys, lifetimes, and target bindings at the call site.
- **Test observations.** The new `instrument` and `observe` commands connect calls and branch counts to entry points and named runs. In the [Checkout sample](README.md#compare-three-test-cases), this reveals the receipt callback behind an `Action<Order>` delegate.

### An unchanged method with a new binding

The [Checkout example](examples/Checkout/Infrastructure/Adapters.cs) changes the lifetime of the card payment service from scoped to transient. The consumer, `CheckoutService.PlaceAsync`, still calls the same method. The **Changes** view shows the new lifetime beside the original registration so reviewers can spot the difference.

![The card payment service changes from scoped to transient while the checkout method stays the same](docs/checkout-wiring.png)

### Updating an existing scan

1. Rebuild the provider with the .NET 10 SDK. To install it into a sibling Core checkout, run `./build.sh ../xray-core/build/providers`.
2. Scan the shared root of the application, its referenced projects, and relevant SQL scripts. Review who can download the report before including database sources.
3. Regenerate both snapshots with the same provider revision before reviewing a diff. Project boundaries and service bindings can change symbol identities or fingerprints, even on unchanged source.

### Compatibility and safe use

The provider still emits [snapshot v1](https://github.com/Hubert-Rybak/xray-core/blob/master/PROTOCOL.md). Ordinary scans remain source-only. The provider reads project files without invoking MSBuild or restoring application dependencies.

Instrumentation is opt-in and runs in a separate, trusted build. Recreate the plan when source or build settings change. Probes record counts and optional case labels. They omit argument and return values. Reports still include source excerpts.

[Build from source](README.md#build-from-source) · [Runtime guide](docs/runtime.md) · [Analysis limits](docs/analysis.md) · [Core release notes](https://github.com/Hubert-Rybak/xray-core/blob/master/CHANGELOG.md)
