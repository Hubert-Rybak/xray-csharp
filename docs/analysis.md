# C# analysis coverage

Use the default scan for a repeatable map of source dependencies. Add [runtime observations](runtime.md) when a test can exercise a decision or extension point.

## What appears in the map

- Attribute-routed controller methods with common HTTP verb attributes, controller prefixes and controller/action tokens. The first HTTP verb wins when a method has multiple verbs.
- Minimal API `MapGet`, `MapPost`, `MapPut`, `MapDelete`, `MapPatch` and `MapHead` calls with lambda or method-group handlers and simple literal `MapGroup` prefixes.
- Static `Main`, top-level startup statements, event-handler conventions, `RelayCommand` and `Command` attributes, and `ICommand.Execute`. XAML and resources are outside the scan.
- Hosted workers implementing `IHostedService.StartAsync` or overriding `BackgroundService.ExecuteAsync`. The provider maps `AddHostedService<T>` as a conditional singleton registration.
- Methods marked with common `Fact`, `Theory`, `Test`, `TestCase`, `TestMethod` and `DataTestMethod` attributes. Xray groups them as tests. Attribute-name matching is a heuristic.
- Methods, constructors, local functions and custom property accessors. Auto-properties without a body have no separate node.
- If/else, return, throw, simple assignments, return-position ternaries and small constant-pattern switch expressions. Other control blocks such as loops and try/catch retain source and possible calls for review.

## How a solution is read

The provider parses files concurrently and creates a Roslyn compilation per discovered project. It follows literal `ProjectReference` paths under the scan root, including transitive references. A file belongs to the nearest directory containing a `.csproj`. If several projects share that directory, Xray chooses the first in path order and warns. Files outside projects share a loose-file compilation. The project diagram shows declared dependencies alongside cross-project method calls.

Only metadata from the installed .NET SDK reference packs or shared frameworks is loaded. The provider supplies common implicit usings and additional ASP.NET Core usings for Web SDK projects. It reads XML with external entities disabled. A source scan never invokes MSBuild, restores NuGet packages, runs generators or loads application DLLs.

This approximates a build. Arbitrary imports, conditions, custom file lists, aliases, build symbols, linked files, multi-targeting and package-specific types may be missing or ambiguous. A missing, cyclic or dynamic project reference can limit resolution. Scan the shared root of all related projects.

## How dispatch is inferred

1. **Direct calls** use Roslyn symbols for overloads, constructors, extension methods and accessors. A single method-group candidate may be marked as inferred.
2. **Interface and virtual calls** use the declaring slot and compatible receiver types. Xray follows explicit and inherited implementations, default interface bodies, virtual overrides and common generic substitutions. A direct `base` call keeps its original target.
3. **Registration evidence** comes from Microsoft DI `AddScoped`, `AddSingleton`, `AddTransient`, keyed variants and corresponding `TryAdd` forms. The provider recognizes generic registrations, common `typeof` pairs, open generics and simple factories returning a concrete type. It also recognizes common `ServiceDescriptor` factory calls passed to `Add`, `TryAdd`, `TryAddEnumerable` or `Replace`. It records the service, implementation if known, lifetime, key, declaring method and location. Enclosing `if` guards and source order for repeated declarations in a method are hints about configuration.
4. **Receiver evidence** includes primary and ordinary constructor parameters, simple assignments to fields or properties, service attributes, direct service lookups and simple aliases or `foreach` over injected collections. Registrations can narrow candidates for these calls. Ordinary method arguments retain compatible alternatives. The provider considers an adapter and caller together when a project can reference both. Separate composition roots can still share candidates through common code.
5. **Uncertainty** stays visible. Multiple candidates remain in the graph for impact analysis, and scenarios stop at unresolved dispatch. A missing key with only other registrations present produces a warning. A single possible implementation can still be wrong. The source scan cannot prove which registration ran or resolve arbitrary factories, decorators, scanning libraries, reflection or dynamic configuration.

For example, the [checkout service](../examples/Checkout/Application/CheckoutService.cs) consumes a keyed payment interface, two discount rules, an open generic store and a receipt delegate. Its [adapters](../examples/Checkout/Infrastructure/Adapters.cs) live in another project. The static graph shows possible targets and their registration sites. The trusted example run reveals a delegate call to `Receipts.Record` and shows which adapter actually executed.

## Reading a change

Stable IDs generally use compiler documentation signatures. Minimal routes use verb and route. Duplicate identities use a path suffix and raise a warning. Fingerprints include source token text without comments and ordinary formatting, the label and call bindings. Changes to a candidate, service lifetime, key, registration order or guard can affect the consumer even when its method source is unchanged. The static diff compares these bindings and follows all candidate targets. Capture both revisions with the same provider version and toolchain. Renames, project moves, signature changes and duplicate declarations can change IDs.

Runtime counts and test labels stay outside fingerprints. Switching test cases or adding observations cannot make a method appear edited. An observed call can reveal an additional relationship at a changed symbol. An unobserved implementation can still run in other workloads.

## Scan boundaries

Set `XRAY_TIMINGS=1` for parse, discovery, analysis and serialization timings. Dot-prefixed paths, symlinks, `bin`, `obj`, `packages`, `node_modules` and files ending in `.g.cs` are skipped. A directory without matching C# files fails the scan. Use a fresh checkout in CI. Git ignore rules are not applied.

The scanner reports syntax errors and selected ambiguities. A zero warning count cannot guarantee complete binding. Conditional access, short-circuit operands, higher-order calls, compound assignments, property side effects and nested expressions are approximate. Anonymous callbacks outside supported route handlers are not analyzed as independent flows. A call shown in a condition might never run for a given input. Check application tests when correctness depends on runtime behavior.
