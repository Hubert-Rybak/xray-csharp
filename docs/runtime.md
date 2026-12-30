# Observe a trusted .NET test run

A source scan can list possible implementations. A test run answers a different question. Which of those methods did this workload actually reach?

Xray instruments a **separate build** of the application. The probes count calls and decisions, including calls through delegates and dynamically selected services. The same [offline viewer](https://github.com/Hubert-Rybak/xray-core) shows both kinds of evidence. A plain scan never builds or runs your application.

> [!IMPORTANT]
> Use a trusted checkout and isolated test configuration. A build or test can execute MSBuild tasks, generators and application code with the runner's permissions. Keep untrusted PRs on the source-only path. Do not deploy the instrumented build or give it production credentials.

## See the checkout example

Follow [Build from source](../README.md#build-from-source) for the two checkouts used below. Run these commands in the provider checkout.

```bash
./build.sh
./examples/trace-checkout.sh
../xray-core/build/xray render reports/checkout.json reports/checkout.html reports/checkout-base.json
```

Open `reports/checkout.html`, choose **Runtime** and select **POST /api/orders**. Use **All runs** to switch between the three processes.

| Case | Input | Observed behavior |
| --- | --- | --- |
| `approved` | Member, total 120 | Both discount rules run. Card authorization succeeds, the store saves the order and a delegate creates the receipt. |
| `declined` | Nonmember, total 600 | Authorization fails after both rules. The store and receipt handler have no hits. |
| `empty` | Member, total 0 | The first guard rejects the order before discounts and payment. |

The [host](../examples/Checkout/Host/Program.cs) calls the controller through a real Microsoft DI container without opening a network listener. The [example script](../examples/trace-checkout.sh) also makes a source-only baseline in a temporary directory. In **Changes**, inspect `CheckoutService.PlaceAsync`. Its source is unchanged, but the keyed payment lifetime changed from scoped to transient. Select `Receipts.Record` to see an observed caller missing from the source graph.

![The lifetime changed at the payment registration even though the consumer source is identical](checkout-wiring.png)

## Run xUnit through dotnet test

The [xUnit example](../examples/Checkout.Tests) calls the application service directly. Unlike the checkout console example it restores test packages from NuGet. Use Bash with the .NET 10 SDK. Start in the provider checkout.

```bash
set -eu
provider="$PWD/build/providers/xray-provider-csharp"
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT

"$provider" instrument examples "$work/plan" "Checkout tests"
dotnet test examples/Checkout.Tests -c Release --artifacts-path "$work/build" \
  "-p:CustomAfterMicrosoftCommonTargets=$work/plan/Xray.targets" \
  -e "XRAY_TRACE_DIR=$work/traces" -e "XRAY_TRACE_CASE=order-tests"

mkdir -p reports
"$provider" observe "$work/plan" "$work/traces" reports/tests.json
../xray-core/build/xray render reports/tests.json reports/tests.html
```

Select the **TEST** entry for `OrderTests.Order_is_valid`. One process runs three theory rows. The test reaches the service three times and the receipt handler once. Test inputs stay in the application and test framework.

For your own application, replace `examples` with the directory containing the application and test sources, and replace `examples/Checkout.Tests` with your test project. The example uses VSTest. Other runners may require different environment options. Keep the plan and all build artifacts outside the source root. If your build already sets `CustomAfterMicrosoftCommonTargets`, import the generated targets alongside your existing customization in an isolated test build.

## Run a console app or a test host directly

Prepare a new plan and build the intended entry project. This version uses the same checkout fixture and saves only the approved case.

```bash
set -eu
provider="$PWD/build/providers/xray-provider-csharp"
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT

"$provider" instrument examples/Checkout "$work/plan" Checkout
dotnet build examples/Checkout/Host -c Release --artifacts-path "$work/build" \
  "-p:CustomAfterMicrosoftCommonTargets=$work/plan/Xray.targets"

XRAY_TRACE_DIR="$work/traces" XRAY_TRACE_CASE=approved \
  dotnet "$work/build/bin/Host/release/Host.dll" approved

mkdir -p reports
"$provider" observe "$work/plan" "$work/traces" reports/approved.json
../xray-core/build/xray render reports/approved.json reports/approved.html
```

Use the application's ordinary inputs, test filters or integration harness to drive different cases. Run the same instrumented build multiple times with different labels and a shared trace directory, then call `observe` once. For a PR comparison, add a source snapshot of the base revision as the final argument to `xray render`. Both snapshots can include observations. The source diff stays independent of test coverage. **Observed callers** lists additional callers connected to an edit by recorded links in either revision. Each path stays within one revision and, when available, one case and entry context. An aggregate can cover multiple invocations.

## What the probes measure

- `instrument SOURCE NEW_PLAN_DIR [DISPLAY_NAME]` creates a static snapshot, rewritten copies of eligible sources, a small helper and `Xray.targets`. The original files stay untouched. Xray checks the generated syntax of files that parsed cleanly and stops before writing build targets if a rewrite introduces a syntax error. A real build still needs to verify type checking and project-specific compilation. The generated target replaces matching `Compile` items only for builds that explicitly import it. It checks the original file hashes before substitution. Regenerate the plan after any source, reference or build configuration change.
- `XRAY_TRACE_DIR` enables collection. Use a fresh, absolute, private directory for one plan. Without the variable the probes skip data collection. `XRAY_TRACE_CASE` is an optional process label of up to 64 characters. Use a short nonsensitive name. Repeated labels are combined. Unlabeled runs appear in the overall totals.
- An async-local frame follows the closest instrumented caller across ordinary `await` continuations. Each call and decision also retains its nearest active entry point. Entering another endpoint, action or recognized test starts a new context. Select a symbol on its own to see totals across entry points.
- Reports count method entries and outcomes of mapped `if` statements and simple return-position ternaries. **Runtime only** means a link was seen between instrumented methods without a corresponding static edge. Uninstrumented code can sit between the two methods. A count is aggregated across call sites for that pair.
- The recorder writes one file per process and plan. It checkpoints when a recognized test method finishes and flushes at normal process exit. For a runner that terminates abruptly or whose tests are outside the scan, set `XRAY_TRACE_FLUSH_ROOTS=1` to checkpoint after each outermost instrumented call. Checkpointing writes the accumulated counts and adds I/O. Prefer focused test runs.
- `observe PLAN_DIR TRACE_DIR OUTPUT.json` validates the snapshot digest, slot IDs, branch IDs and counts before it replaces the destination. Use a separate output outside the plan. A `.xray.json` suffix denotes raw traces. A digest detects mismatches and cannot authenticate the trace writer. Only import trusted results.

## Limits and privacy

The overlay targets modern SDK-style C# builds and is tested with .NET 10 on Linux. It handles block bodies, ordinary expression-bodied methods and accessors, top-level startup, common Minimal API lambdas, and [invoked callbacks](analysis.md#callbacks-and-scenarios). Several service bindings can share one method probe. SQL definitions are source dependencies and have no C# probe. Iterators, ref-return expressions, generated code and method-group route wrappers can lack probes. Select **Runtime → No probe** to see a reason for each symbol skipped during instrumentation. A method-group target can still have its own probe. The build can also exclude files for which a probe was prepared. Conditional compilation, source generators, custom build steps and language versions can affect coverage or compilation. Run the original tests too. Probes can change timing, allocations, paths seen by tooling and compiler-generated line information.

Counts describe observed links and decisions. They cannot establish exact wall-clock order, individual request histories, concrete container lifetimes or behavior on untested inputs. A process kill can lose events since the last checkpoint. Suppressing execution-context flow, background work, remote services or native boundaries can break caller attribution. Static impact remains independent of test coverage.

Raw traces contain a plan digest, numeric slots, counters, branch outcomes and the optional case label. Probes do not serialize argument values, return values, HTTP payloads or exception messages. The plan contains source copies and absolute paths. Snapshots and HTML contain C# and SQL source excerpts, which can include test literals and secrets already present in the repository. Restrict access to all artifacts and delete temporary files after use.
