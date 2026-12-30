# C# analysis coverage

Use the default scan for a repeatable map of source dependencies. Add [runtime observations](runtime.md) when a test can exercise a decision or extension point.

## What appears in the map

- Attribute-routed controller methods with common HTTP verb attributes, controller prefixes and controller/action tokens. The first HTTP verb wins when a method has multiple verbs.
- Minimal API `MapGet`, `MapPost`, `MapPut`, `MapDelete`, `MapPatch` and `MapHead` calls with lambda or method-group handlers. Nested `MapGroup` calls, fluent metadata, constants, simple local aliases, and resolvable string interpolation contribute to the route. An unresolved group segment is labeled `{group}`. Gateway prefixes and runtime route conventions are outside this model.
- WCF and CoreWCF operations marked with `OperationContract`. Xray maps declared names and actions to concrete methods, including inherited contracts, overrides, and explicit implementations. See [Service bindings](#service-bindings).
- Static `Main`, top-level startup statements, event-handler conventions, `RelayCommand` and `Command` attributes, and `ICommand.Execute`. XAML and resources are outside the scan.
- Hosted workers implementing `IHostedService.StartAsync` or overriding `BackgroundService.ExecuteAsync` and named handlers subscribed to timer `Elapsed` or `Tick` events. The provider maps `AddHostedService<T>` as a conditional singleton registration.
- Methods marked with common `Fact`, `Theory`, `Test`, `TestCase`, `TestMethod` and `DataTestMethod` attributes. Xray groups them as tests. Attribute-name matching is a heuristic.
- Methods, constructors, local functions and custom property accessors. Auto-properties without a body have no separate node.
- If/else, return, throw, simple assignments, return-position ternaries and small constant-pattern switch expressions. Other control blocks such as loops and try/catch retain source and possible calls for review.

## How a solution is read

The provider parses files concurrently and creates a Roslyn compilation per discovered project. It follows literal `ProjectReference` paths under the scan root, including transitive references. A file belongs to the nearest directory containing a `.csproj`. If several projects share that directory, Xray chooses the first in path order and warns. Files outside projects share a loose-file compilation. The project diagram shows declared dependencies alongside cross-project method calls.

Only metadata from the installed .NET SDK reference packs or shared frameworks is loaded. The provider supplies common implicit usings and additional ASP.NET Core usings for Web SDK projects. It reads XML with external entities disabled. A source scan never invokes MSBuild, restores NuGet packages, runs generators or loads application DLLs.

Test and benchmark projects can call application code. Xray excludes their registrations and implementations when resolving calls from application projects. It reads `IsTestProject` first. If that setting is absent, Xray looks for `Microsoft.NET.Test.Sdk`, `BenchmarkDotNet`, test methods, or a `test` or `tests` directory under the scan root. This includes standalone test hosts without test methods. Set `IsTestProject` to `false` in a project file to override these heuristics.

Xray groups test entry points under **Tests**, including local HTTP hosts. A route created inside a test method includes that method in its identity so two tests can reuse a URL. Mixed or custom project layouts may still need a narrower scan.

This approximates a build. Arbitrary imports, conditions, custom file lists, aliases, build symbols, linked files, multi-targeting and package-specific types may be missing or ambiguous. A missing, cyclic or dynamic project reference can limit resolution. Scan the shared root of all related projects.

## Service bindings

**Overview → Entry points** lists one row per public binding. Searching by operation alias, contract, address, or implementation opens the source method. The inspector links to the operation declaration and, when available, the host registration.

For example, `AddServiceEndpoint<PublicDirectory, ILookup>(binding, "/directory")` can expose `Find(int id)` under the name `FindById`. A second host can reuse the same implementation through an inherited contract. Both bindings appear in the list. The code map, probe counts, and impacted symbol totals count the implementation once. A probe cannot distinguish two addresses sharing the same method.

Xray reads registrations with explicit service and contract types. If the registration is outside the scan, it can infer candidates from declared operations. Those rows are marked as inferred. Recognized `ClientBase<T>` and `DuplexClientBase<T>` proxies are excluded from this fallback. XML configuration, endpoint behaviors, custom proxies, and dynamic host setup may change what is actually exposed.

## How dispatch is inferred

1. **Direct calls** use Roslyn symbols for overloads, constructors, extension methods and accessors. A single method-group candidate may be marked as inferred.
2. **Interface and virtual calls** use the declaring slot and compatible receiver types. Xray follows explicit and inherited implementations, default interface bodies, virtual overrides and common generic substitutions. A direct `base` call keeps its original target.
3. **Registration evidence** comes from Microsoft DI `AddScoped`, `AddSingleton`, `AddTransient`, keyed variants and corresponding `TryAdd` forms. The provider recognizes generic registrations, common `typeof` pairs, open generics and simple factories returning a concrete type. It also recognizes common `ServiceDescriptor` factory calls passed to `Add`, `TryAdd`, `TryAddEnumerable` or `Replace`. It records the service, implementation if known, lifetime, key, declaring method and location. Enclosing `if` guards and source order for repeated declarations in a method are hints about configuration.
4. **Receiver evidence** includes primary and ordinary constructor parameters, simple assignments to fields or properties, service attributes, direct service lookups and simple aliases or `foreach` over injected collections. Registrations can narrow candidates for these calls. Ordinary method arguments retain compatible alternatives. The provider considers an adapter and caller together when a project can reference both. Separate composition roots can still share candidates through common code.
5. **Container conventions** include `RegisterType`, `RegisterInstance`, `RegisterSingleton`, and `RegisterFactory` on recognized container or resolver types. Lookups such as `Resolve<T>` and `GetObject<T>` can expose candidate constructor calls. An argument passed through a field to another constructor can suggest an implementation several layers away.
6. **Factory returns** can narrow the list when one source method accounts for all recognized return values. The scanner follows direct construction, simple assignments, conditional returns, and some task wrappers. Incomplete evidence leaves alternatives open. Review the displayed guards and nested construction sites before relying on a choice.
7. **Uncertainty** stays visible. Multiple candidates remain in the graph for impact analysis. A missing key with only other registrations present produces a warning. The source scan cannot prove which registration ran or resolve arbitrary factories, decorators, assembly scanning, reflection, or dynamic configuration.

For example, the [checkout service](../examples/Checkout/Application/CheckoutService.cs) consumes a keyed payment interface, two discount rules, an open generic store and a receipt delegate. Its [adapters](../examples/Checkout/Infrastructure/Adapters.cs) live in another project. The static graph shows possible targets and their registration sites. The trusted example run reveals a delegate call to `Receipts.Record` and shows which adapter actually executed.

## Callbacks and scenarios

Consider a service that times a call and chooses a handler from its input.

```csharp
static T Measure<T>(Func<T> body) => body();
static IHandler Pick(bool rush) => rush ? new Express() : new Standard();
static int Quote(bool urgent) => Measure(() => Pick(urgent).Run());
```

Xray links `Quote` to the wrapper and to this specific lambda. Another caller of `Measure` keeps its own callback. The provider checks for a direct delegate invocation or `Invoke` in the wrapper body. It can follow inline lambdas, anonymous methods, method groups, and simple local delegates. A stored delegate, deferred event, third-party wrapper, or callback passed through another wrapper can require runtime evidence.

In **Run scenario**, enter `{"urgent":true}`. The scenario can use the supported factory predicate to follow `Express.Run`. For an external feature switch, **Implementation choices** offers the available targets. A single controller class can have several construction sites. Choose a site to explore which argument may reach the next extension point. The viewer labels assumptions, and the static diff continues to include all candidates. Loops, complex guards, mutable state, and external services need separate verification.

## SQL dependencies

Include the directory containing `.sql` files in the scan. The provider reads SQL text locally and also accepts a directory containing only SQL. **Overview → Dependencies** groups routines, objects, and other script sections. A batch or script can contribute multiple nodes. Select a node to inspect its source and possible callers.

The scanner recognizes common SQL Server declarations, `GO` batches, table alterations, nested procedure calls, and common read, write, and type references. It matches constant command names and simple inline queries in Dapper-style `Query` and `Execute` calls, SQL command constructors, `CommandText` assignments, and selected raw SQL APIs. It keeps matching migration and schema definitions visible. An explicit stored procedure call without a match is marked unresolved.

These are source name matches. Xray never opens a database or runs a migration. Dynamic command text, connection-specific schemas, synonyms, aliases, conditional deployment, and other SQL dialects can produce missing or extra links. A file can still appear in a diff even when no C# caller matched it.

## Reading a change

Stable IDs generally use compiler documentation signatures. Minimal routes use verb and route. Duplicate identities use a path suffix and raise a warning. Fingerprints include source token text without comments and ordinary formatting, the label and call bindings. Changes to a candidate, service lifetime, key, registration order or guard can affect the consumer even when its method source is unchanged. The static diff compares these bindings and follows all candidate targets. Capture both revisions with the same provider version and toolchain. Renames, project moves, signature changes and duplicate declarations can change IDs.

Changing an operation alias, action, or service address can flag an unchanged method. A Minimal API group rename appears as removed and added routes. SQL fingerprints include the script text, so a comment or formatting edit can trigger review.

Runtime counts and test labels stay outside fingerprints. **Observed callers** lists additional callers reached through recorded links to edits in either revision. An unobserved implementation can still run in other workloads.

## Scan boundaries

Set `XRAY_TIMINGS=1` for parse, discovery, analysis and serialization timings. Dot-prefixed paths, symlinks, `bin`, `obj`, `packages`, `node_modules` and files ending in `.g.cs` are skipped. A scan needs at least one C# or SQL file. Instrumentation requires C#. Use a fresh checkout in CI. Git ignore rules are not applied.

The scanner reports syntax errors and selected ambiguities. A zero warning count cannot guarantee complete binding. Conditional access, short-circuit operands, higher-order calls, compound assignments, property side effects and nested expressions are approximate. A call shown in a condition might never run for a given input. Check application tests when correctness depends on runtime behavior.
