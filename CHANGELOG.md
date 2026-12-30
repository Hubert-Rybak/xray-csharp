# Xray for C# release notes

## Unreleased

The provider now follows calls across .NET projects and uses dependency injection registrations to identify possible implementations. Optional test instrumentation adds evidence for calls that source analysis alone can miss.

### Highlights

- **Project-aware analysis.** Roslyn builds a separate compilation for each discovered project and follows literal `ProjectReference` paths. Loose C# files still work without a project.
- **Service resolution.** Interface and virtual calls can lead to multiple candidates. The provider uses constructor injection, service keys, collections, and common registration patterns to narrow the list.
- **Registration diffs.** Xray compares service keys, lifetimes, and target bindings at the call site.
- **Test observations.** The new `instrument` and `observe` commands connect calls and branch counts to entry points and named runs. In the [Checkout sample](README.md#compare-three-test-cases), this reveals the receipt callback behind an `Action<Order>` delegate.

### An unchanged method with a new binding

The [Checkout example](examples/Checkout/Infrastructure/Adapters.cs) changes the lifetime of the card payment service from scoped to transient. The consumer, `CheckoutService.PlaceAsync`, still calls the same method. The **Changes** view shows the new lifetime beside the original registration so reviewers can spot the difference.

![The card payment service changes from scoped to transient while the checkout method stays the same](docs/checkout-wiring.png)

### Updating an existing scan

1. Rebuild the provider with the .NET 10 SDK. To install it into a sibling Core checkout, run `./build.sh ../xray-core/build/providers`.
2. Scan the shared root of the application and its referenced projects. References outside that root can leave calls unresolved.
3. Regenerate both snapshots with the same provider revision before reviewing a diff. Project boundaries and service bindings can change symbol identities or fingerprints, even on unchanged source.

### Compatibility and safe use

The provider still emits [snapshot v1](https://github.com/Hubert-Rybak/xray-core/blob/master/PROTOCOL.md). Ordinary scans remain source-only. The provider reads project files without invoking MSBuild or restoring application dependencies.

Instrumentation is opt-in and runs in a separate, trusted build. Recreate the plan when source or build settings change. Probes record counts and optional case labels. They omit argument and return values. Reports still include source excerpts.

[Build from source](README.md#quick-start) · [Runtime guide](docs/runtime.md) · [Analysis limits](docs/analysis.md) · [Core release notes](https://github.com/Hubert-Rybak/xray-core/blob/master/CHANGELOG.md)
