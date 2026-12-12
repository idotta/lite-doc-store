# Architecture

The full architecture guide. `CLAUDE.md` is the short digest of the rules stated here; this file
holds the detail behind each of them.

**Companion:** `docs/DESIGN-RATIONALE.md` holds the measured evidence behind the rules here — the
before/after numbers, the exact failures, the rejected alternatives and what a regression looks like.
This file states the rule and links to it as `→ rationale#<anchor>`. **Read the linked section before
changing or relaxing a rule**; most of them look arbitrary until you see what they cost.

## What this is

LiteDocumentStore is a .NET library (published to NuGet as `LiteDocumentStore`) that turns a single
SQLite `.db` file into a hybrid document + relational store. C# objects are serialized to JSON and
stored in SQLite's **JSONB** binary format (SQLite 3.45+; the store requires 3.54.1, see the version
guard below); the same tables stay fully
accessible to raw SQL, joins, and indexes. The design goal is explicitly *not* an opaque document DB —
users mix document-style CRUD and relational queries freely, dropping to raw SQL through
`ExecuteRawAsync` (the old `Connection` property is gone).

Solution is `LiteDocumentStore.slnx` at the repository root. Target is `net10.0`, `LangVersion=latest`
(C# 14), nullable + implicit usings on. Data access is raw ADO.NET over `Microsoft.Data.Sqlite` (no
Dapper — parameters bound explicitly, results read by ordinal); serialization is `System.Text.Json`.
The library is Native-AOT / trim compatible (`<IsAotCompatible>true</IsAotCompatible>`).

## Build, run, test

Everything runs from the repository root — the solution is there, so no command needs a `cd`.

```powershell
# Build (Release is what CI uses)
dotnet build --configuration Release

# Test — unit (fast, isolated) and integration (real in-memory SQLite) are separate projects
dotnet test --project tests/LiteDocumentStore.UnitTests/LiteDocumentStore.UnitTests.csproj
dotnet test --project tests/LiteDocumentStore.IntegrationTests/LiteDocumentStore.IntegrationTests.csproj

# Single test / filter. xunit v3 on Microsoft.Testing.Platform, so xunit filter switches, not
# VSTest --filter. Tests carry [Trait("Category", ...)] and are named Method_Scenario_Expected.
dotnet test --project tests/LiteDocumentStore.UnitTests --filter-trait "Category=Unit"
dotnet test --project tests/LiteDocumentStore.IntegrationTests --filter-method "*UpsertAsync_InsertsNewRecord*"

# Examples (every sample, or one by name)
dotnet run --project examples/Examples -- all

# Benchmarks (BenchmarkDotNet)
dotnet run -c Release --project benchmarks/LiteDocumentStore.Benchmarks
```

## Project layout

```
LiteDocumentStore.slnx                       Solution (repository root)
Directory.Build.props                        Deterministic + ContinuousIntegrationBuild (CI only)
docs/DESIGN-RATIONALE.md                     Why the rules here are what they are (measured evidence)
src/
  LiteDocumentStore/                         The library
    Core/            DocumentStore, DocumentOperations (shared op impls), SqliteConnectionPool
                     + PooledConnection, DocumentStoreTransaction + TransactionMode,
                     IDocumentStore / IDocumentOperations / IDocumentTransaction, SqlGenerator,
                     SqliteCommandExtensions (raw ADO helpers), DocumentStoreOptions(+Builder),
                     VersionedDocument, SqliteSessionState (the pool's dirty-connection probes),
                     QuietLog (logging that cannot throw, for the release paths),
                     Crc32C (the index-name digest and migration checksum hash),
                     and the three guards the options and pool run:
                     SqliteConnectionStringGuard, SqlitePageSizeGuard, SqliteVersionGuard
    Blobs/           BlobMetadata, BlobWriteOptions, BlobLimits, BlobIdPrefix (the prefix key
                     range), BlobReadStream (incremental blob I/O), BlobStreamSlot
    Conventions/     ITableNamingConvention — maps type -> table name
    Query/           DocumentQuery, DocumentPatch + the predicate/ordering/patch records (internal)
    Indexing/        IndexOptions, IndexFilter (+ IndexFilterTerm, internal) — index DDL options
    Factories/       IDocumentStoreFactory, IConnectionFactory (+ Default impls)
    Extensions/      ServiceCollectionExtensions (AddLiteDocumentStore, keyed variant)
    Migrations/      MigrationRunner (internal), IMigration/SqlMigration, MigrationOptions,
                     MigrationHistoryRecord, SchemaIntrospector
    Serialization/   JsonHelper (STJ, via JsonTypeInfo<T>), JsonPathResolver (expression -> serialized path),
                     ValueBinder (query/patch values bound in the serializer's shape for their path)
    Exceptions/      LiteDocumentStoreException + Concurrency/CorruptData/DocumentSerialization/
                     TableNotFound/UnsupportedSqliteVersion/IncompatiblePageSize
tests/
  LiteDocumentStore.UnitTests/               xUnit, mocked/isolated
  LiteDocumentStore.IntegrationTests/        xUnit, real SQLite (mostly :memory:)
benchmarks/
  LiteDocumentStore.Benchmarks/              BenchmarkDotNet
examples/
  Examples/                                  Every sample, dispatched by name from Program.cs
  AotVerification/                           Native AOT gate, published + run by CI
```

**Which exception means what.** `ConcurrencyException` (+ `ConcurrencyConflictKind`) comes from the
`WithVersion` writes and deletes on CAS conflicts. `CorruptDataException` comes from a row whose payload
cannot be read, document or blob. `DocumentSerializationException` is a JSON serialization failure or a
JSON type-metadata failure, nothing else. `UnsupportedSqliteVersionException` and
`IncompatiblePageSizeException` both come from guards on connection open.
`MigrationOutOfOrder`/`MigrationChecksumMismatch` come from `MigrateAsync`.

**Accessibility.** `DocumentStore`, `DocumentOperations`, `SqlGenerator`, `MigrationRunner` and the pool
are `internal sealed`; the test/benchmark projects see them via `InternalsVisibleTo` in the csproj,
declared in an `ItemGroup` conditioned on `ExposeInternalsToTests`. **Three backstops keep that
attribute out of the shipped DLL, and only the first prevents it being compiled in at all:** the csproj
flips `ExposeInternalsToTests` to false whenever `_IsPacking` or `GeneratePackageOnBuild` is set, which
covers `dotnet pack` and pack-on-build; the `RefuseToPackWithInternalsExposed` target
(`BeforeTargets="Pack;GenerateNuspec"`) fails the build with `LDS0001` on every other path — `msbuild
-t:Pack`, Visual Studio's Pack command, an explicit `-p:ExposeInternalsToTests=true` — because the
assembly is already compiled by then and refusing is the only honest answer; and CI's Pack job extracts
`lib/net10.0/LiteDocumentStore.dll` from the `.nupkg` it just produced and greps that assembly for
each of the three friend names. `GenerateNuspec` is named alongside `Pack`
deliberately: `Pack` runs *after* the targets that write the `.nupkg`, so hooking it alone would fail the
build and still leave a leaky package on disk. **The gap:** the first two key on
`ExposeInternalsToTests`, so an `InternalsVisibleTo` added *outside* that conditioned `ItemGroup` is
invisible to both, and CI's grep only knows the three names it lists.

The public surface consumers touch is `IDocumentStore` / `IDocumentOperations` / `IDocumentTransaction`,
`DocumentStoreOptions(+Builder)` and `SynchronousMode`, the factories and the DI extension, plus the
value types those signatures take and return: `DocumentQuery<T>` and `QueryOperator`,
`DocumentPatch<T>`, `IndexOptions`/`IndexFilter`,
`TransactionMode`, `VersionedDocument<T>`, `BlobMetadata`/`BlobWriteOptions`/`BlobLimits`,
`IMigration`/`SqlMigration`/`MigrationOptions`/`MigrationHistoryRecord`, `SchemaIntrospector` and the
four result types it returns (`TableInfo`, `ColumnInfo`, `IndexInfo`, `DatabaseStatistics`),
`ITableNamingConvention` and `DefaultTableNamingConvention` (public so a custom convention can delegate
to it), `DefaultConnectionFactory` (public for the same reason, and `sealed` for the same reason: a
custom `IConnectionFactory` decorates it by holding one and forwarding, not by deriving from it), the
exceptions, and `ConcurrencyConflictKind` — an enum rather than an exception, but the type a consumer
has to name to read `ConcurrencyException.Kind`. `TableNameCollisionGuard`, the wrapper every store puts
around the configured convention, stays `internal`.

**Two bare-name collisions with other document stores are known and deliberately not renamed.**
`IDocumentStore` collides with `Marten.IDocumentStore` and
`Raven.Client.Documents.IDocumentStore`, and `DatabaseStatistics` with
`Raven.Client.Documents.Operations.DatabaseStatistics`. This is the **highest audience overlap of any
pair considered** — a document store over a relational engine is exactly the shelf Marten and RavenDB
sit on — and it is still the right call: `IDocumentStore` is the product's identity, and a consumer who
imports both namespaces has `using Lite = LiteDocumentStore;` as the remedy. Unlike the two renames that
*were* made (`BlobInfo` → `BlobMetadata`, `Migration` → `SqlMigration`, each confirmed by a real
`CS0104`), this pair was **reasoned about rather than compile-verified**. It is recorded here so the
rename principle stays consistent instead of applying only to the names someone happened to list.

**"Generically named" is not by itself risk, and four candidates were refuted on that basis.**
`TableInfo`, `ColumnInfo`, `IndexInfo` and `SynchronousMode` have no public same-name type anywhere in
the scanned set (the .NET 10 reference assemblies plus Azure.Storage.Blobs, EF Core, FluentMigrator,
Lucene.NET and Dapper). `CS0104` arises only between two *using-imported* namespaces, so a consumer's
own `MyApp.TableInfo` wins over an import and never ambiguates.

> Note: the `tests/` projects were updated for the Dapper removal (tests that only covered the dropped
> `QueryAsync(predicate)` / `SelectAsync` APIs were removed; the rest use the raw-ADO helpers in
> `Core/SqliteCommandExtensions.cs`). The `benchmarks/` project intentionally keeps a `Dapper` package
> reference as a *comparison baseline* only — it is not a library dependency.

## Documentation

`README.md` and `.github/WORKFLOWS.md` were re-checked against the source and the workflows; the
`.github/instructions/*.md` Copilot rules were deleted rather than repaired (they had no `applyTo:`
frontmatter, so Copilot never applied them, and they taught `json_set`/`json_remove` against the `data`
column — see patching for why that corrupts it). this file is the architecture guide
(digested in `CLAUDE.md`) and `docs/DESIGN-RATIONALE.md` its evidence; where any doc still conflicts with the source, the source wins.

`examples/` is two real projects in the `.slnx`, so samples cannot rot silently: `examples/Examples` is
one console app holding every sample (`dotnet run --project examples/Examples -- all`, or a single name
— CI runs `all` on every push), and `examples/AotVerification` is the Native AOT gate that CI publishes
with `-warnaserror` and then runs.

## Architecture

### SQL generation

**All SQL is centralized in `SqlGenerator`** (static, one method per statement shape). Nothing else
hand-writes SQL against document tables. Table schema is uniform:
`id TEXT PRIMARY KEY, data BLOB NOT NULL, version INTEGER NOT NULL DEFAULT 1`.

The JSONB contract, enforced there, is load-bearing:

- **Write:** `jsonb(@Data)` — `@Data` is UTF-8 JSON *bytes* from `JsonHelper.SerializeToUtf8Bytes`, not
  a string.
- **Read:** `SELECT json(data)` — converts JSONB binary back to JSON text for deserialization. JSONB is
  binary; a raw `SELECT data` is not deserializable.
- All *values* are parameterized. Identifiers and JSON paths **cannot** be, so they are interpolated —
  and **`SqlGenerator` owns the rule that screens every one of them, which is not the same as being the
  only place a check runs**: `ValidateIdentifier` restricts table/index/column names to
  `[A-Za-z_][A-Za-z0-9_]*` (bracket quoting alone is not enough — a `]` closes it early),
  `ValidateJsonPath` enforces `$(.member|[index])*`, and `ValidateColumnType` whitelists the five SQLite
  storage classes. Table names come from `ITableNamingConvention`, which is pluggable, so they are
  validated like anything else. Callers outside the generator run those same predicates rather than
  reimplementing them — `TableNameCollisionGuard` and `RequireDerivableName` both go through
  `SqlGenerator.IsValidIdentifier`, and `DocumentOperations` hoists `ValidateIdentifier` /
  `ValidateColumnType` ahead of a short-circuit that would otherwise skip the generator. **The path
  *member* rule has its own owner inside the generator, `SqlGenerator.MemberFault`
  (`Core/SqlGenerator.cs:1741`), with the member's *rendering* owned beside it by
  `MemberNeedsQuoting`/`AppendCanonicalMember` (`:1796`, `:1804`), and two callers that word the
  refusal differently on purpose:** `ValidateJsonPath` tokenizes each member out of a whole path and
  blames the path parameter, while `JsonPathResolver.ValidPathMember`
  (`Serialization/JsonPathResolver.cs:176`) is handed one already-resolved serialized name and blames
  the member that produced it. Only the *reporting* split is duplicated — the rule itself is stated
  once, which is why the predicate returns a `PathMemberFault` rather than a bool, and both callers
  render through `AppendCanonicalMember` so one key has one spelling. **One site does not route through the generator, and that is
  deliberate:** `SchemaIntrospector.GetColumnsAsync`
  (`Migrations/SchemaIntrospector.cs:95`) interpolates the table name into `PRAGMA table_xinfo(...)` with
  its own double-quoting, since a `PRAGMA` argument is not a statement `SqlGenerator` emits. A new
  interpolation site is a regression unless it calls one of the four predicates or is listed here.
- **The JSON path is interpolated on purpose, not bound.** SQLite only matches a query against an
  expression index when the indexed expression appears literally, so binding the path would silently
  disable every index `CreateIndexAsync` creates. `SqlInjectionIntegrationTests` pins both halves.
  → rationale#sql-paths
- **Never reintroduce a generator that accepts a caller-supplied SQL fragment.** The three that did
  (`GenerateQueryWithWhereSql` / `GenerateSelectFieldsSql` / `GenerateSelectFieldsWithWhereSql`) were
  deleted; `ExecuteRawAsync` is the escape hatch for that. → rationale#querying

### The JSON path grammar

A path is `$` followed by `.member`, `."member"` and `[index]` segments. **A member may hold any
characters at all except an apostrophe and `U+0000` — and, when it has no unquoted spelling, a `"`
as well.** Which of them can be written *unquoted* is a
second question: the unquoted form mirrors SQLite's own unquoted path label, which terminates only at
`.` or `[`, so a newline, a tab, an emoji, a leading digit, a `]` and a `"` that is not first are all
**accepted bare** — measured, each reads back its own key — and a positive control pins that.
→ rationale#sql-paths

**Tier 2 (quoted segments) ships.** Three shapes have no unquoted spelling and are written
`$."quoted"`: a key containing `.`, a key containing `[`, and the empty key (`$.""`). A fourth would
need the quotes for a different reason — a member *starting* with `"`, since SQLite reads a `"`
straight after the `.` as opening a quoted label and answers `$."lead` with `bad JSON path` — but
that shape is **refused outright**, because needing the quotes while carrying a `"` is exactly the
version refusal below. The dotted key is
why this was worth implementing rather than documenting: measured, `json_extract` returns NULL for it
while `jsonb_set` and `jsonb_remove` **silently no-op**, so a patch reports success and bumps the
version having written nothing.

**Accepting the quotes reinterprets one pre-1.0 spelling, and only half of that is loud.** A `"` used
to be an ordinary member character everywhere, so a path whose member *begins* with one already
validated and was interpolated verbatim. It is now either reinterpreted — `$."Name"` is the quoted
member `Name` and comes back canonically as `$.Name`, the same key but not the same SQL text, so an
expression index created through the old spelling **silently stops being matched** — or refused, when
the quotes do not close (`$."lead`) or something follows the closing one (`$."a""b"`, which SQLite
resolved as the wrong key anyway).

**The rule has two halves and one owner for each, side by side in `SqlGenerator`.**
`MemberFault` judges a single isolated member (taken as a `ReadOnlySpan<char>`, so slicing a path
allocates nothing) and returns *which* rule was broken as a `PathMemberFault` — `None`,
`Apostrophe`, `Nul` and `QuoteInQuotedMember`; `Dot`, `Bracket` and `Empty` stopped being faults and
became quoting conditions. `MemberNeedsQuoting`/`AppendCanonicalMember` own that second half, and
`MemberFault` **consults `MemberNeedsQuoting`** for its fourth arm rather than restating the quoting
condition — that arm is the one fault that depends on how the member will be written. Its two
callers keep
their own messages: `ValidateJsonPath` quotes the whole path and blames the path parameter,
`JsonPathResolver.ValidPathMember` names the member that produced the serialized name and varies its
recovery sentence by reason (`U+0000` → no path can address it at all; apostrophe and
`QuoteInQuotedMember` → `ExecuteRawAsync`).
That reporting split is deliberate; consolidating the messages is a regression, and
`JsonPathMemberRuleTests` pins both wordings byte for byte alongside a shared member table driven
through both entry points. **The old "unreachable `Dot`/`Bracket` arm" claim is gone with the enum
members it described** — nothing in the source or in this file should say `ValidateJsonPath` cannot
observe them.

**`ValidateJsonPath` returns the canonical rendering, and that return value is what must be
interpolated.** A member that can be written unquoted is, so a Tier 1 path comes back as *the same
string instance* and a default-configured store sees byte-identical SQL — `$.Name` stays `$.Name`,
never `$."Name"`, and `$."Name"` handed in comes back as `$.Name`. Every generator in
`SqlGenerator` now assigns the result back **over its own path parameter**, so the raw argument does
not survive to be interpolated by mistake; three sites (`GenerateCreateJsonIndexSql`,
`GenerateQueryByJsonPathSql`, `GenerateAddVirtualColumnSql`) called the validator for its side effect
and interpolated the caller's string, which with a canonical rendering would make index creation and
query emit different text for one key — and SQLite matches an expression index only when the indexed
expression appears **literally**, so the index would silently stop being used. `JsonPathResolver`
renders through the same `AppendCanonicalMember`, so a `[JsonPropertyName("a.b")]` and the string
`$."a.b"` are one path by construction. The rendering is **idempotent**, which it has to be: the
builders validate at build time and the generators again at generation time.

Five exclusions, each for a different reason:

- **The apostrophe is the injection boundary.** The path is interpolated into a single-quoted SQL
  literal, so it is the only character that can escape one. It is deliberately **not** supported by
  doubling: rewriting the emitted text would stop it matching the expression index. Quoting does not
  rescue it either — the quotes sit *inside* that literal.
- **`U+0000` is rejected permanently**, in one place — `SqlGenerator.MemberFault`, the member rule's
  owner, which both `ValidateJsonPath` and `JsonPathResolver.ValidPathMember` call.
  `sqlite3_prepare` reads a NUL-terminated string, so a NUL truncates the statement; bound as a
  parameter (which this library never does) it silently reads the wrong key. It is **not** a Tier 2
  shape — measured, interpolated `$."a\0b"` fails `unrecognized token` and bound `$."a\0b"` fails
  `bad JSON path`. The quoted arm refuses it with the same permanent message.
- **SQL doubling is not a spelling.** Inside the quotes, `"` and `\` are escaped JSON-style as `\"`
  and `\\`. `$."a""b"` is refused by the tokenizer rather than emitted, because measured it
  silently resolves the **wrong key**.
- **An unknown escape is refused, not guessed at.** Only `\"` and `\\` are accepted on input, the two
  the renderer knows. SQLite unescapes a quoted label JSON-style, so reading `\b` as a backslash and a
  `b` would address a different key than SQLite does, silently.
- **A `"` inside a member that *needs* the quotes is refused, on every engine.** This is the version
  refusal and the only exclusion that is not about the character itself — see below.

**A bare `$.` is still an error**, and the empty key must be written `$.""`: reading a truncated path
as the empty key would turn a typo into a working statement. The `allowRoot` split is untouched and
the tokenizer preserves it exactly — the bare `$` is refused by the patch targets and the projecting
DDL, while `$[0]` and `$.""` are keys *below* the root and stay legal wherever a key is.

**A `"` inside a member that needs the quotes is refused — a version refusal, and the evidence is
the measurement that used to be written here as a caveat.** SQLite 3.45.1, a build of 3.45
(the line `jsonb()` shipped in; 3.45.0 was the guard's floor until 3.54.1), does not unescape a quoted path label at all. Measured
on the key `a.b"c` — one that genuinely needs the quotes *and* carries a `"`, so `$."a.b\"c"` is a
spelling this library really emits — 3.45.1 answers `json_extract` with **NULL** and `jsonb_set` with
**`bad JSON path`**, while 3.53.3, the build `Microsoft.Data.Sqlite` 10.x bundled, resolves both. On
3.45.x an index over such a key would therefore be a **valid index
over a path no row has** — vacuous and silent, the exact defect class `JsonPathResolver` was fixed to
kill. So the library refuses the key on **every** engine rather than letting it work on some and
silently miss on others, and points the caller at `ExecuteRawAsync`, which is truthful: on 3.53.3 a
*bound* path reaches the key. The guard's floor is now 3.54.1, so the store's own connections never
run 3.45.x; the refusal stays because the file outlives the process and any JSONB-capable engine can
open it and evaluate the index. Relaxing it is a separate decision.

The refusal is narrow in both directions, and each half is measured rather than judged. A `"` in a
member that needs **no** quotes is untouched — it renders unquoted, where the character is ordinary
and both builds resolve `$.a"b`. And a `\` inside a quoted member is untouched: `$."a.b\\c"` reads
and writes its own key on 3.45.1 as well as on 3.53.3, through `json_extract` and `jsonb_set` alike,
because the raw label 3.45.1 compares happens to coincide with the JSON-escaped form. **The rule is
therefore on the `"`, not on escapes as a class.** One consequence inside the renderer: the `\"` arm
of `AppendCanonicalMember` is now defensive rather than reachable, since the member rule refuses such
a member before it can be rendered. It stays — a renderer that dropped the escape would be wrong on
its own terms — and `ReadQuotedMember` keeps accepting `\"` on input for the same reason, so a caller
who writes the spelling out gets the version refusal rather than "unsupported escape".
→ rationale#sql-paths

**A Tier 2 path has no derivable index name and needs an explicit one.** That is the shipped answer,
stated in the XML docs on the four string-path DDL overloads and pinned by
`JsonPathMemberRuleIntegrationTests.ATier2Path_HasNoDerivableIndexName`. It is the same answer a
widened member (`$.full-name`) already gets and for the same reason. `RequireDerivableName` gained one
check for it, ahead of the indexer check, testing for the two-character sequence `."` — an exact test,
since an unquoted member holds no `.` and a member starting with `"` is always quoted — so `$."a[b"`
is refused as a quoted member rather than mis-blamed on an array indexer. The digest every derived
name now carries does not rescue the shape (Index DDL): it separates names, it does not make the
readable half an identifier. Requiring an explicit name here is the shipped decision, not a residue.

**Derived index names must be screened, at four sites.** `GenerateIndexName` is
`idx_{table}_{fold}_{digest}` — the path's separators flattened and everything else kept, then the
digest described under Index DDL — so a widened member (`$.full-name` → `idx_T_full-name_…`) or an
array index (`$.Tags[0]` → `idx_T_Tags[0]_…`) produces a name `ValidateIdentifier` rejects — against
an `indexName` no caller passed. A Tier 2 path carries a `"`
into the name and is refused ahead of both. `RequireDerivableName` screens
**the whole derived name**, digest included, through **`SqlGenerator.IsValidIdentifier`**, the
non-throwing form of the identifier
rule, so that rule keeps one owner. The four sites are `CreateIndexAsync`, `CreateCompositeIndexAsync`,
the composite loop, and `DropIndexAsync<T>(Expression)` (which reports against `expression`, its only
parameter). An explicit index name works in every case. Only the readable half can ever fail that
screen, because the digest is always six hex characters. → rationale#sql-paths

### Table naming

`DefaultTableNamingConvention` (`Conventions/TableNamingConventions.cs`, **public** so a custom
convention can delegate to it) folds the type's namespace-qualified name: namespace parts, then the
declaring-type chain, then the simple name, joined with `_`; a constructed generic appends its arity and
then each argument by the same rule.

`MyApp.Sales.Order` → `MyApp_Sales_Order`, `MyApp.Outer+Inner` → `MyApp_Outer_Inner`,
`MyApp.Box<int>` → `MyApp_Box_1_System_Int32`, and a global-namespace type keeps its bare name. It is
exposed as a stateless `Instance`, used by `DocumentStore`, `DocumentStoreFactory` and the DI
registration alike so no path allocates a second one.

**The fold is collision-resistant, not injective, and that is deliberate.** Two families are knowingly
accepted (a segment's underscore is indistinguishable from a separator; a generic argument's extent is
not recoverable). Closing either needs a self-delimiting encoding that is not a name anyone types into a
SQL client, and readable tables are the point of a store that stays open to raw SQL. The arity is kept
even though it does not delimit, because it separates two same-named generics of different arity.
→ rationale#table-naming

**`TableNameCollisionGuard` makes the residual loud, and screens the name.** It is `internal`, wraps
**whatever convention is configured**, is applied in `DocumentStore`'s constructor, keeps a
`ConcurrentDictionary<string, Type>` of claims **keyed `OrdinalIgnoreCase`**, and throws
`InvalidOperationException` naming both types when a second type claims a name. The comparer is load-bearing: SQLite folds ASCII case in identifiers, so
`[Order]` and `[order]` are one table, and C# names are case-sensitive. The guard is per store instance
and in process. Cost is one dictionary hit per operation, on a path whose cheapest operation is ~4.5 µs.

**It also runs the identifier rule over the name, at the one point every operation passes**, through
`SqlGenerator.IsValidIdentifier` — the same non-throwing form `RequireDerivableName` uses, so the rule
keeps one owner — and throws `InvalidOperationException` naming the configured convention's **type** and
the name it returned. That exception type is the decision, not an oversight: a convention-produced name
has no caller parameter behind it (the caller passed a type), so an `ArgumentException` would have to
invent one, which is the mis-attribution class this rule exists to end. Only a custom convention can
reach it — the default fold throws `NotSupportedException` instead of producing such a name. Closing it
here makes two downstream blames correct rather than patching them: `RequireDerivableName` can honestly
blame the caller's path, since `idx_` joined to two identifiers and a hex digest is an identifier, and no generator's
`tableName` check is reachable through the typed surface any more. The break reaches
`GetTableName<T>()` too, which handed such a name back silently and now throws, so a consumer who was
bracket-quoting it themselves inside `ExecuteRawAsync` loses that. → rationale#table-naming

**Types the fold cannot name throw `NotSupportedException`** naming the type (and, when reached through
a generic argument, the requested type as well) rather than producing a name the identifier validator
blames on `tableName`: open generic definitions, generic parameters, arrays, pointers, by-ref types,
types nested inside a **generic** type, and any namespace or name segment that is not an ASCII SQL
identifier — C# admits Unicode identifiers, `ValidateIdentifier` does not.

**Breaking**, pre-1.0 and deliberate: every table name changes for any type outside the global
namespace, so an existing database needs its tables renamed or a five-line `type.Name` convention
plugged in (documented in README). Auto-derived index names change with it, as does raw SQL inside a
consumer's own `IMigration`. Generic document types start working where they used to throw. Tests
resolve names through `store.GetTableName<T>()` (or `DefaultTableNamingConvention.Instance`); three of
the four benchmark files keep hardcoded literals on purpose. → rationale#table-naming

### Connection model

A `DocumentStore` owns a `SqliteConnectionPool` (`Core/SqliteConnectionPool.cs`) and **rents a
connection per operation**, so the store is thread-safe and safe to share across requests. Connections
are opened + PRAGMA-configured **once** by `DefaultConnectionFactory` from `DocumentStoreOptions`, then
reused; a returned connection goes back to an idle bag unless it comes back broken or dirty.

`MaxPoolSize` caps the **leasable** ones (default: processor count clamped to [2, 16]) — not the
connections the store holds: blob read streams are a second budget of the same size, and a shared-cache
in-memory store keeps one more, so the store holds up to `2 × MaxPoolSize + 1`. That is steady state,
not a hard ceiling on *handles* — a leaked transaction's slot comes back through `AbandonLease` before
its connection does, so a replacement is opened while the abandoned handle waits on its finalizer.

The store deliberately opts **out** of Microsoft.Data.Sqlite's own pool (`Pooling=False`, forced in
`SqliteConnectionPool.Normalize`): that pool gives no "this handle is new" hook, so every rent would
re-apply the session PRAGMAs — measured at **+68% on a 4.5 µs read**. → rationale#connection-model

**Re-run `ConnectionModelBenchmark` and `StorePathBenchmark` before changing this design.** The model
costs +2.1% on a file-DB read, +8.6% on a shared-cache in-memory read, +10% allocations, and is **3x
faster** than a `SemaphoreSlim(1)`-gated single connection at 64 concurrent reads. → rationale#connection-model

**A private in-memory database is rejected.** `Data Source=:memory:` (or `Mode=Memory` without
`Cache=Shared`) throws `ArgumentException`, since each pooled connection would get its own empty
database. `DocumentStoreOptions.ForInMemory()` therefore returns a *uniquely named shared-cache* memory
DB. Caveat: shared-cache in-memory DBs use table-level locks, so overlapping **write transactions** on
one in-memory database fail with `SQLITE_LOCKED`, which `busy_timeout` does not retry — concurrency
tests need a real file DB.

**The reserved keeper.** A shared-cache in-memory database is destroyed when its **last** connection
closes, so for those stores — and only those — `Initialize` keeps the connection it opens as a *keeper*:
never leased, never discarded, never counted in `ConnectionCount`, closed last at disposal. One
permanent extra handle per in-memory store, one extra open per store lifetime, and **no steady-state
rent, return or discard overhead**. A file database gets no keeper. `InMemoryKeeperIntegrationTests`
pins every path that closes an established connection. → rationale#connection-model

**The `DefaultConnectionFactory` seam.** It is public and `sealed`, so a custom `IConnectionFactory`
decorates it by delegation. Because `SqliteConnection` is unsealed and `CreateCommand()` is virtual, a
factory can hand the store a connection subclass that observes every statement a path issues while
keeping correct PRAGMA behaviour — which is how `BlobSavepointCancellationIntegrationTests` and
`IndexCreationRaceIntegrationTests` turn microsecond-wide races into deterministic tests.

**The interface declares only `CreateConnection` and `CreateConnectionAsync`**, and that is the seam's
other half. `ConfigureConnection`/`ConfigureConnectionAsync` are public on the sealed class — that is
what a decorator calls on its inner instance — but they are **not** on `IConnectionFactory`, because the
pool only ever calls `CreateConnection(Async)`: an implementer who read a `Configure*` declaration off
the interface, put their PRAGMA work there and returned a bare open connection got **silently
unconfigured connections**. Do not re-add either declaration; `DefaultConnectionFactoryTests` fails if
one comes back, and the two members carry a scoped `CA1822` suppression saying why they stay instance
members. → rationale#pragmas

### Dirty-session guard

A connection goes back into the idle bag **only if it comes back clean**, because a connection carrying
a stranded transaction poisons whoever rents it next. The store's own paths cannot produce that (every
internal transaction is committed or rolled back by disposal); the paths that hand out the raw
connection no longer return it at all (see "Raw SQL escape hatch"), so what this guard covers is the
residue — a transaction left on a connection the store itself owned.

**One probe** (`Core/SqliteSessionState.cs`): `HasPendingTransaction` — SQLite's own answer via
`raw.sqlite3_get_autocommit` (hence the direct `SQLitePCLRaw.core` reference). **42 ns, no allocation**,
so `Return` runs it on every operation. The second probe, `HasManagedTransaction` (`CreateCommand()
.Transaction`, **223 ns and 192 B**), was removed when raw access began retiring the connection
unconditionally: it existed only for `ReturnAfterExternalAccess`, which now discards unconditionally and
has nothing left to decide.

A dirty connection is closed with a warning naming the shape, never handed back or thrown about: the
caller's operation already returned, or already failed with its own exception. A transaction's own
connection needs none of the probing — a raw `COMMIT` inside `IDocumentTransaction.ExecuteRawAsync`
makes disposal fail, which already sets `_connectionCompromised`, and raw access sets `_rawAccessed`
either way.

**This is only safe for a shared-cache in-memory database because of the reserved keeper** — that
qualification is not decoration, it is the defect this guard once had. → rationale#connection-model

**The whole return path is `try`/`finally`**, and three rules hold because nothing on it may throw while
the caller's exception may already be propagating: only the **probe** sits inside a `catch` (and a
throwing probe is answered as *dirty*, then disposed exactly once below); every cleanup log goes through
`QuietLog`; and `CloseQuietly` retries the close **once**, because that measured failure clears itself.
`RawSqlSessionStateIntegrationTests` pins all of it at `MaxPoolSize = 1`, asserting through a store
transaction rather than a plain write. → rationale#connection-model

### Release-path logging (`Core/QuietLog.cs`)

**A log must never be able to lose the resource around it** — neither the hand-back on a release path,
nor the connection just opened on a rent path. Every such path is guarded by a one-shot flag
(`_released`, `_disposed`, `_disposing`), so a throw does not merely lose the message: it skips the
release, and no retry can ever reach it again.

`QuietLog` is the shared `internal static` wrapper — `LogDebugQuietly`/`LogInformationQuietly`/
`LogWarningQuietly`, each forwarding its template and arguments verbatim under a scoped `CA2254`
suppression so structured logging survives. **Fourteen sites** use it: five in
`DocumentStoreTransaction`, six in `DocumentStore`'s two WAL-checkpoint copies, three in
`BlobReadStream`'s disposal helpers.

The wrapper is half of each guard; the other half is that the hand-back moved into a `finally`. Either
half alone fixes the shipped bug — deliberate, because the `finally` also covers whatever is added to
those methods later.

**`CommitAsync`, `RollbackAsync` and the pool's rent path stay loud**, because a caller is waiting there
and should learn that their logger is broken. Loud does not mean unguarded:
`SqliteConnectionPool.Announce` runs in a `try` whose `catch` routes the just-opened connection through
`DiscardBrokenConnection` before rethrowing, with the provider `await` *outside* that `try`.
`LoggerFaultLeaseIntegrationTests` pins it all at `MaxPoolSize = 1`. → rationale#quiet-log

### Pool lifetime and budgets

**The operation rent is bounded.** `DocumentStoreOptions.PoolWaitTimeoutMs` (default 30 s,
`Timeout.Infinite` for the old unbounded wait) bounds `RentAsync(CancellationToken)`; past it the rent
throws a `TimeoutException` naming the option, the value, `MaxPoolSize` and the disposal hint. The two
timeout overloads stay as they were — the WAL-checkpoint disposal keeps its own 5 s. Behavioural break:
a call that used to queue indefinitely now fails. **It must be copied in `Clone()`**, which is where the
pool reads it from.

**A leaked transaction is recovered and reported.** `~DocumentStoreTransaction` logs at Error and calls
`PooledConnection.Abandon()` → `AbandonLease()`, which uncounts and releases the slot **without touching
the connection** (a finalizer must not touch provider objects with finalizers of their own). The log
sits in a `try` whose `finally` does the release, inside a `catch`-all. `GC.SuppressFinalize` goes in
`Release()`, not `Dispose` — commit and rollback release without disposing, so `Release` is the one
choke point every completion path passes. Three `CA1816` suppressions carry that reasoning.

Two consequences: the abandoned connection keeps its lock until the provider finalizes it, so a *write*
right after a recovered leak can still fail `SQLITE_BUSY` (the pinning test probes with a read); and
`ConnectionCount` under-reports live handles for that window while live handles can transiently exceed
`MaxPoolSize`. → rationale#pool-budget

**The pool never disposes its `SemaphoreSlim`.** `Dispose()` on one with a parked waiter clears the
waiter list without completing it, so an operation queued while the store was disposed would hang
forever; a semaphore that never exposes `AvailableWaitHandle` holds no unmanaged resource anyway.
`Return`/`Discard` release the slot **even on the disposed path** — that is what wakes a parked waiter,
which then throws `ObjectDisposedException` from `ThrowIfDisposed` instead of hanging.

**Every site that banks a connection re-checks `_disposed` after the `_idle.Add`** (`DrainIfDisposed`).
Checking before is not enough: `Dispose` drains the bag exactly once, so a later add leaks the
connection — measured at **313 of 400** barrier-synchronized attempts. Three sites bank and all three
re-check: `ReturnCore`'s clean branch plus `Initialize`/`InitializeAsync`. `Discard` needs none of it.
→ rationale#connection-model

`_disposed` is an `int` flipped with `Interlocked.Exchange`, so double-dispose is atomic and every
operation guard (`ThrowIfDisposed`) sees it. The DI registration is **Singleton only** — the
`ServiceLifetime` parameter is gone, because a thread-safe store with its own pool has nothing for a
scoped registration to isolate.

**SQLite version guard.** The floor is **3.54.1**: `jsonb()` shipped in 3.45.0, and 3.54.0 fixes the
memory-safety and limit-bypass CVEs on https://www.sqlite.org/cves.html (FTS5/session heap overflows,
R-Tree/FTS3 use-after-free, `SQLITE_LIMIT_EXPR_DEPTH` bypasses), with 3.54.1 adding a 32-bit
heap-overflow fix. `SqliteConnectionPool` runs `SqliteVersionGuard.EnsureSupported(Async)` on **every
physical connection as it is opened** and throws `UnsupportedSqliteVersionException` (carrying
`ActualVersion` + `MinimumVersion`) instead of letting the first write fail with `no such function:
jsonb` or running on an engine with known CVEs; the message says which of the two applies. The engine
comes from the `SQLite` package (3.55.0), pulled in directly because `SQLitePCLRaw.bundle_e_sqlite3`
3.0.5 only asks for 3.53.4; `SQLitePCLRaw.lib.e_sqlite3` must stay out of the graph, since it ships a
same-named `e_sqlite3` and stops at 3.53.3 (CI's AOT job checks the publish folder holds exactly one). The async path reads the version through
`SchemaIntrospector.GetSqliteVersionAsync`, the sync path queries `SELECT sqlite_version()` directly —
the introspector is async-only. It lives in the pool, not in `DefaultConnectionFactory`, because
`IConnectionFactory` is public — a consumer-supplied factory would otherwise open unguarded
connections. Same reason for `SqlitePageSizeGuard`. The result is deliberately **not cached**.
`IsHealthyAsync` re-checks through the same guard and maps the exception to `false` at warning level.
Every failure answers `false` **except a cancelled caller token**, which rethrows
`OperationCanceledException`: cancellation is the caller's decision, not a verdict on the store.
**Breaking**, pre-1.0 — `CancellationTests` pinned the old `false`.

### Options validation and the snapshot

`DocumentStoreOptions.Validate()` is called from `DocumentStoreFactory.CreateStore`, so it covers the DI
path too — `AddLiteDocumentStore` hands the factory an options object nothing else has validated, and
options built by hand never pass through `DocumentStoreOptionsBuilder`. It rejects a non-power-of-2
`PageSize`, a negative `BusyTimeoutMs`, a `MaxPoolSize` below 1, a `PoolWaitTimeoutMs` of 0 or negative
other than `Timeout.Infinite`, a **null** `AdditionalPragmas` list and a blank entry in one, each naming
the offending option as `ParamName`; it opens with `SqliteConnectionStringGuard.EnsureUsable` and ends
in `ThrowIfSerializerOptionsUnusable`, both described below. `Build()` calls it too, so a builder cannot
produce options the factory then refuses.

**`MaxPoolSize` and `PoolWaitTimeoutMs` validate in their setter as well, and name the option there
too.** Both are `field` auto-properties, so an out-of-range value is refused before `Validate()` can
ever see it — which is also why those two `Validate()` branches and `Build()`'s `MaxPoolSize` check are
unreachable belt-and-braces. Each setter passes the option's own name as `ParamName`, not the setter's
implicit `value`: one condition reports one name wherever it fires, and `value` names nothing a caller
can go and fix. → rationale#options-snapshot

**Two serializer rejections live together in `ThrowIfSerializerOptionsUnusable`**, resolver-less first
then AOT-null, and **both must run at both boundaries**:

- A supplied `SerializerOptions` must carry a `TypeInfoResolver`. `JsonSerializer.Serialize(value,
  options)` populates a missing one; `GetTypeInfo(Type)` — which the AOT-safe path must use — does not.
- A **null** `SerializerOptions` is refused when `RuntimeFeature.IsDynamicCodeSupported` is false. ILC
  substitutes that property as a constant, so the branch is decided at publish time.

`ParamName` is `nameof(SerializerOptions)` at both, naming the option to fix rather than the `options`
bag, which costs a scoped `CA2208` suppression. Honouring half of the pair is the exact asymmetry the
pairing exists to prevent. → rationale#options-snapshot

**Options are snapshotted, not re-checked.** `CreateStore` clones the caller's options and validates the
*clone*, then reads nothing from the caller's object again — the naming convention and the store both
come from the snapshot. `DocumentStore`'s constructor clones and validates once more, so the guarantee
holds for the internal constructor the test projects use and for any path that skips the factory. **Every
read in that constructor must come from the snapshot**; re-reading `options` one line further down
reopens the window. `SqliteConnectionPool.Normalize` clones a third time, because the pool is
constructed directly in tests and should defend itself. `DocumentStoreOptionsBuilder.Build()` clones as
well, so what it hands back is already detached from the builder that goes on mutating its own instance.

The window was real: a caller-supplied `ILoggerFactory` runs as arbitrary code between `Validate()` and
construction, on the mutable object the caller still holds, and an ordinary concurrent setter reaches it
with no custom logger at all. → rationale#options-snapshot

**The DI registration snapshots too, and it is the only one of the five `Clone()`s whose *moment* is
part of the contract** — it runs at registration, before the three *construction* clones above. Both instance overloads
(`AddLiteDocumentStore(options)` / `AddKeyedLiteDocumentStore(key, options)`) call `options.Clone()` in
the method body and capture the clone, not the caller's instance. Capturing the instance deferred the
whole configuration to the factory's clone at *first resolution*, so what a store opened depended on
when DI happened to resolve it: registering one object under two keys with a mutation in between made
**both** keys open the second database, and on the unkeyed path the surviving `TryAddSingleton`
registration silently adopted the second registration's configuration. `Clone()` does not validate, so
registration still cannot throw beyond its `ThrowIfNull`s — an invalid value is still reported by the
first resolution. The two `Action<…>` overloads inherit it by forwarding, which also detaches an
options reference a delegate retained; the extra clone per registration is not a hot path.
→ rationale#options-snapshot

**What the snapshot cannot detach.** `SerializerOptions` stays the caller's instance *deliberately* (the
source-generated resolver and its metadata cache must be shared for AOT correctness).
`TableNamingConvention` stays the caller's instance *necessarily* — it is a behaviour object, and
`TableNameCollisionGuard` invokes it on every operation, so `ITableNamingConvention`'s docs **require**
an implementation to be deterministic: one type, one name, for a store's lifetime. That is a documented
requirement, not a runtime guard. `AdditionalPragmas` is genuinely detached.

**`Clone()` completeness is load-bearing for every store construction**: a settable property left out
silently reverts to its default on every store.
`OptionsSnapshotTests.Clone_CopiesEverySettablePublicProperty` reflects over the type and fails the run
rather than a consumer's store.

**Metadata failures are translated, but `GetTypeInfo`'s `InvalidOperationException` is caught around
that one statement only** — in `JsonHelper.ResolveTypeInfo<T>`, not around the whole operation. STJ
propagates an exception other than `JsonException`/`NotSupportedException` unchanged out of a custom
`JsonConverter`, so a wider clause relabels a converter's own failure as a metadata failure — an
unhelpful error becomes a confidently wrong one. The `JsonException` and `NotSupportedException` clauses
deliberately *do* wrap both statements, because both legitimately arrive from either side.
→ rationale#json-metadata

### PRAGMA correctness

Four settings used to be applied and silently ignored. These are deliberate breaking changes over
silence: a store that cannot honour an option now refuses to open rather than pretending.
→ rationale#pragmas

- **`PRAGMA page_size` must precede `journal_mode`.** SQLite refuses to change the page size of a
  database in WAL mode, so the old order made `PageSize` a no-op *even on a brand-new file*. On an
  *existing* database the PRAGMA is ignored regardless of order, so `SqlitePageSizeGuard` reads the
  value back on every physical connection and throws `IncompatiblePageSizeException` (carrying
  `RequestedPageSize`/`ActualPageSize`). **`PageSize = 0` is the escape hatch** — no statement, no
  check, keep whatever the database has. Converting an existing database needs a `VACUUM`, and that
  only works outside WAL mode.
- **`EnableForeignKeys = false` did nothing.** The provider opens connections with `foreign_keys`
  already ON, so both states are now stated: `PRAGMA foreign_keys = ON|OFF`.
- **WAL mode on an in-memory database is refused.** `PRAGMA journal_mode = WAL` answers `memory` there —
  not an error, not honoured — and it armed the dispose-time checkpoint against a database with no WAL.
- **`BusyTimeoutMs` was a floor, not a bound.** `PRAGMA busy_timeout` bounds SQLite's handler *within
  one attempt*; the provider then re-runs the whole attempt while its command timeout has not elapsed.
  `DefaultConnectionFactory` now also sets `connection.DefaultTimeout` from `BusyTimeoutMs` (seconds,
  rounded up, **floored at 1** — 0 means *retry forever* to the provider), unless the connection string
  states `Default Timeout`/`Command Timeout`, which wins. It is applied **before** the PRAGMA block,
  since those statements run under the command timeout too. This sits in the factory rather than the
  pool: it applies an option, it is not a correctness guard. **The derived `DefaultTimeout` is not a
  bound on the total either** — it decides only whether a *further* attempt may begin, so an attempt
  that starts just under it runs a full `BusyTimeoutMs` past it, and a contended call can overshoot by
  almost that much: measured at 3161 ms against a 2 s `DefaultTimeout`. → rationale#blobs

**Deliberately not given typed options:** `mmap_size`, `temp_store`, `journal_size_limit`,
`wal_autocheckpoint`, `auto_vacuum` — `AdditionalPragmas` already applies any of them to every physical
connection. `PRAGMA optimize` on close and a general `SQLITE_BUSY` retry policy stay rejected.

**What a custom `IConnectionFactory` owes.** A delegating decorator inherits everything above for free.
A factory that does **not** delegate owes every option it claims to honour — `EnableForeignKeys` and the
`DefaultTimeout` derivation fail **silently** if omitted, `PageSize` is **detected** by
`SqlitePageSizeGuard`, and only the in-memory/WAL combination costs a factory nothing (the connection
string guard rejects it during options validation). `ApplyCommandTimeout` stays `private` and
`SqliteConnectionStringGuard`/`SqliteCommandExtensions` stay `internal`: a delegating factory never
needs them, and a non-delegating one can re-derive both from public BCL surface. **And it owes all of it
*before returning the connection from* `CreateConnection(Async)`** — the two members the interface
declares are the only ones the store calls, so configuration left anywhere else never runs.
→ rationale#pragmas

**Disposal** runs `PRAGMA wal_checkpoint(TRUNCATE)` on a rented connection, then closes the pool. That
rent is **bounded** (`DocumentStore.WalCheckpointRentTimeout`, 5 s) and the checkpoint is skipped on
timeout — SQLite checkpoints the WAL itself when the last connection closes. It is gated on
`EnableWalMode` up front, so a non-WAL store pays no rent per dispose.

### Connection-string classification

`SqliteConnectionStringGuard` classifies the data source **structurally, not by spelling**, and runs
during options validation so it fails before any connection is opened. It discards any `#` fragment
(from the **raw** string, before decoding — a `%23` is data), splits a `file:` data source at its first
`?`, and parses the query the way SQLite does: `&`-separated, keys *and* values percent-decoded via
`Uri.UnescapeDataString` (**not** `WebUtility.UrlDecode`), and the **last** occurrence of a repeated
parameter winning. The `Mode=`/`Cache=` keywords fill in only what the query omits.

Classification is **case-sensitive, mirroring SQLite** rather than over-rejecting — `FILE::MEMORY:`,
`mode=MEMORY` and an uppercase `FILE:` prefix name no in-memory database, so the guard leaves them to
SQLite.

It rejects three things, in this order:

1. **A private in-memory database** — including `file::memory:`, an empty URI filename however shared
   the cache claims to be, a `cache=private` that wins by being last, a filename that decodes to
   nothing, and a `cache=shared` sitting behind a `#`. `Data Source=:memory:` stays private whatever
   `Cache=` says; `file::memory:?cache=shared` is genuinely shared and is accepted.
2. **WAL mode on an in-memory database.**
3. **An empty data source, independently of the in-memory classification** — `Data Source=`,
   `Data Source=file:`, `Data Source=file:?cache=shared`, or no `Data Source` keyword at all. SQLite
   opens a private temporary database for an empty filename, so the pool multiplies one configured
   database into one per connection. This check sits **after** the in-memory rejection so the in-memory
   spellings keep reporting the more specific diagnosis; the WAL rejection needed no equivalent split.

`ForSharedInMemory(cacheName)` validates its own argument rather than letting the guard blame a
`ConnectionString` the caller never typed: blank, or containing `;`, `?`, `&` or `#`. The `;` matters
most — it appended a second `Data Source` keyword and created an **on-disk file** with every guard
silent. `%` is deliberately *not* rejected. `DocumentStoreOptionsBuilder.UseSharedInMemory` delegates to
the preset, so one validation covers both entry points. → rationale#connection-string-guard

### Argument validation and cancellation

**Arguments are validated before the connection is rented, and before `ThrowIfDisposed`.** Each guard is
an `internal static Validate*` on `DocumentOperations`, called from **both** boundaries: `DocumentStore`
inline ahead of `RunAsync`, and the `DocumentOperations` method itself because `IDocumentTransaction`
holds its own connection and never rents. Hoisting a guard *out* of the operations would silently lose
it on the transaction path. The double call is free and keeps message and `ParamName` from drifting
(pinned by a store-vs-transaction parity assertion on type, `ParamName` **and** `Message`).

**Ordering is a rule for the whole surface: argument validation precedes `ThrowIfDisposed()`.** A bad
argument is a caller bug that is true whatever state the store is in.

Four deliberate limits: the `*Many` guards hoist only the `ThrowIfNull(items|ids)` (the per-element loop
would otherwise consume a one-shot enumerable twice); validation intrinsic to SQL generation stays in
`SqlGenerator`; the expression DDL overloads hoist only the `ThrowIfNull` on the expression; and the two
composite-index validators scan for a null or blank element **before** parsing any, so a two-fault array
reports the cheap structural fault first. Limit 4 is pinned by two `[Fact]`s in
`ArgumentValidationTests`, because nothing else fails if the interleaved order comes back.
→ rationale#argument-validation

**Cancellation.** Every async member takes `CancellationToken cancellationToken = default`. On the store
the token cancels the wait for a free pooled connection *and* reaches the ADO command; it cannot
interrupt a statement already running, so a cancelled token is observed *before* the command starts. On
a transaction there is no rent, so the command is the only cancellation point.

The helpers in `Core/SqliteCommandExtensions.cs` take the token **before** their trailing
`params (string, object?)[]` — `ExecuteAsync(sql, cancellationToken, ("Id", id))` — because C# allows
one params parameter and it must come last. The two synchronous helpers (`Execute`, `QueryFirstString`)
stay tokenless: every path that uses them is itself synchronous and has no caller token.

### Querying

Two APIs, both AOT-safe. The simple one is `QueryAsync<T, TValue>(jsonPath, value)` —
`WHERE json_extract(data, '$.Path') = @Value`. The composable one is `DocumentQuery<T>` (`Query/`), an
immutable builder consumed by `QueryAsync<T>`, `CountAsync<T>` and `ExistsAsync<T>` on
`IDocumentOperations`, so it works on the store and inside a transaction:

```csharp
var q = DocumentQuery<Customer>.Where("$.Age", QueryOperator.GreaterThanOrEqual, 30)
                               .AndIn("$.City", ["Boston", "Denver"])
                               .AndIsNotNull("$.Email")
                               .OrderBy("$.Age", descending: true)
                               .Skip(10).Take(20);
```

Operators: `Equal`, `NotEqual`, `GreaterThan(OrEqual)`, `LessThan(OrEqual)`, `Like`, `Glob`, `In`,
`IsNull`, `IsNotNull`, `ArrayContains` (`EXISTS (SELECT 1 FROM json_each(data, '$.Tags') WHERE value =
@p0)`). Predicates combine with **AND only** — no OR groups. `Skip` without `Take` emits
`LIMIT -1 OFFSET n`, which SQLite requires.

`CountAsync` and `ExistsAsync` apply the query's **predicates only** — ordering and paging are ignored,
so `ExistsAsync` on a query paged past the end of its match still reports `true`.
**`DeleteAsync<T>(DocumentQuery<T>)` is the exception: it honours paging**, because ignoring a
`.Take(1000)` on a delete would remove every match. `GenerateFilteredDeleteSql` emits a plain
`DELETE … WHERE` when unpaged (ordering dropped, still validated) and `WHERE id IN (SELECT id … ORDER
BY … LIMIT … OFFSET …)` when paged — the bundled SQLite is not built with
`SQLITE_ENABLE_UPDATE_DELETE_LIMIT`. Paging without an ordering deletes an unspecified page. Same
overload consequence as `ExistsAsync`: `DeleteAsync<T>(null!)` is ambiguous.

`GenerateFilteredExistsSql` wraps a `LIMIT 1` subquery in `SELECT EXISTS(...)` and reuses the same
`AppendWhere` pass as the count, which is what keeps the interpolated path matching an expression index
(pinned by an `EXPLAIN QUERY PLAN` assertion). One API-shape consequence: `ExistsAsync<T>` is overloaded
on `string id` and `DocumentQuery<T>`, so a bare `ExistsAsync<T>(null!)` no longer compiles.

**The builder never accepts a SQL fragment.** `GenerateQuerySql`/`GenerateFilteredCountSql`/
`GenerateFilteredExistsSql` take the structured `QueryPredicate`/`QueryOrdering` records and return a
`GeneratedQuery(Sql, ParameterValues)` — values bound `@p0..@pN` in one left-to-right pass, so SQL and
parameter order cannot drift. A query binding more than `SqlGenerator.MaxBoundParameters` (900) throws
rather than hitting `SQLITE_MAX_VARIABLE_NUMBER`. Arguments are validated at *build* time.

**Bound values are bound in the shape the store's serializer wrote at the path**
(`Serialization/ValueBinder.cs`). The builders keep the caller's value (`RawValue`/`RawValues` on
`QueryPredicate`, `RawValue` on `PatchOperation`) beside their normalization; at execution
`DocumentOperations.ResolvePredicates<T>` — and the patch and `QueryAsync<T, TValue>` paths — resolve
the path through `JsonPathResolver.ResolvePathLeaf` and serialize a value **of the leaf's own type**
through its metadata, so a converter on the property (placed into a cached *copy* of the options), on
the type or in the options decides the bound shape: a string enum binds its name, an epoch-millis
`DateTime` its number. The JSON is classified into what `json_extract` yields — text, `long`/`double`,
1/0 for a boolean; an object, array or null is refused. **The fallback is the old normalization**
(`DocumentQuery<T>.NormalizeBoundValue`) for an unresolvable path or a value of another type — except an
**enum, which is refused** there (`ArgumentException` against `query`/`value`/`patch`), since only the
metadata knows whether it is stored as a number or a name. A range over a name-stored enum is refused at
execution too. Resolution is cached per options instance (`ConditionalWeakTable`) and `(T, path,
element)`, failures included, and the writer is reused per thread. `ValidateValue` accepts enums and
still rejects a non-finite `float`/`double`; `QueryAsync<T, TValue>` gained the same finite check
(`ValidateQueryValue`, at both boundaries). Measured cost and the AOT reasoning → rationale#querying

**A range operator refuses a UTC/Local `DateTime` or any `DateTimeOffset`** (`CreatePredicate`,
`ArgumentException` on `value`, pointing at `Ticks`). Normalization makes the bound text *equal* to
what STJ wrote, but not *ordered*: STJ trims a zero fraction, so `…00Z` sorts after `…00.5Z`
(measured), and offsets compare as text. Rewriting the SQL comparison would stop it matching the
expression index, so the range is refused instead. Unspecified kind has no suffix and sorts correctly;
equality, `In` and `ArrayContains` are untouched. → rationale#querying

**`OrderBy` over a date-typed path is ordered chronologically, not refused.** The builder cannot see
the type, so `DocumentOperations.ResolveOrderings<T>` resolves each ordering path at execution through
`JsonPathResolver.ResolvePathType` (the serializer's `JsonTypeInfo`, serialized names, path split by
`SqlGenerator.SplitJsonPath` — the same tokenizer as `ValidateJsonPath`) and sets
`QueryOrdering.Chronological` for `DateTime`/`DateTimeOffset`, nullable included.
`AppendChronologicalKey` then orders by `unixepoch` over the text with its fraction cut out, then the
fraction as a REAL — exact to the tick, offsets applied (`unixepoch` alone keeps only milliseconds).
Costs: no expression index serves it; Unspecified is ordered as UTC; it assumes STJ's default format;
an unresolvable path (polymorphic-only key, no metadata) keeps plain order. **A path any custom
converter writes is unresolvable by design** — on the property, on a type along it, or in the
options for the leaf (or a nullable leaf's underlying) type: the converter decides the stored shape,
and a `DateTime` written as epoch millis would get a NULL key on every row, turning a paged delete of
the oldest rows into an arbitrary one. Built-in means the converter's assembly is STJ's own. Applies to `QueryAsync` and
a paged `DeleteAsync`. → rationale#querying

The LINQ-predicate `QueryAsync<T>(Expression<Func<T,bool>>)` and the `SelectAsync` projections stay
**removed** (runtime reflection / IL generation that AOT can't support). `CreateIndexAsync`,
`CreateCompositeIndexAsync`, `DropIndexAsync<T>` and `AddVirtualColumnAsync` still accept LINQ
expressions, but only walk **member names** to build the path — no compilation or closure evaluation.
For joins, aggregates and virtual-column seeks, drop to raw SQL via `ExecuteRawAsync`.

### Expression-to-path resolution

**The expression names the *serialized* key, not the CLR member.**
`Serialization/JsonPathResolver.cs` resolves every segment through
`SerializerOptions.GetTypeInfo(type).Properties`, matching the CLR member on
`JsonPropertyInfo.AttributeProvider` and emitting `JsonPropertyInfo.Name` — the same metadata
`JsonHelper` serializes through, so an index is by construction created over the path the documents
carry. A default-configured store sees byte-identical SQL. Reading `Member.Name` instead created valid
indexes over paths no row has, and SQLite counts each NULL in a unique index as distinct, so a declared
unique constraint accepted every duplicate, silently. → rationale#json-path-resolver

The derivation refuses rather than guessing — `ArgumentException` when `SerializerOptions` has no
metadata for a type along the path, when the member has no serialized counterpart, when it is
`[JsonIgnore]`d, when it is `[JsonExtensionData]` (tested as `JsonPropertyInfo.IsExtensionData`: its
entries serialize into the *containing* object, so the member's own name appears in no document), and
when the serialized name is not expressible as a JSON path — reported against the member that produced
it. The chain must bottom out at the **lambda's own parameter**; `Convert` nodes are unwrapped at every
hop, so `x => ((Base)x).Name` still resolves.

One consequence: on a store whose names diverge, the derived index name changes with the path, so an
existing database keeps its old vacuous index and `DropIndexAsync<T>` no longer names it.

### Optimistic concurrency

Every document row carries a `version` (starts at 1 on insert, incremented on every write, including
plain `UpsertAsync`/`UpsertManyAsync`). The DDL default is `1` too, so a row a consumer inserts with
their own SQL is CAS-able like any other. `GetWithVersionAsync<T>` returns `VersionedDocument<T>(Data,
Version)`.

`UpsertWithVersionAsync<T>(id, data, expectedVersion)` is the CAS write and
`DeleteWithVersionAsync<T>(id, expectedVersion)` the CAS delete (a plain `DeleteAsync` ignores the
version, so a read-modify-delete could silently drop a concurrent update). Non-zero means "only if the
stored version matches" on both. **`0` does not mean the same thing on both**: on the write it means
"insert, must not exist" — and when the id *is* taken, the write retries as a `version = 0`-guarded
update, lifting a legacy row to 1 instead of leaving it un-CAS-able forever — while on the delete it
carries no insert sense and simply matches a row still sitting at 0. Both write paths end in
`RETURNING version`, so the returned value is what SQLite stored.

A 0-row write or delete throws `ConcurrencyException` carrying `DocumentId`, `TableName`,
`ExpectedVersion`, `ActualVersion` and a `ConcurrencyConflictKind` (`AlreadyExists` / `VersionMismatch`
/ `DocumentNotFound`). `BuildConflictAsync` takes insert intent as an explicit `insertAttempt` flag
rather than inferring it from `expectedVersion == 0`, because inferring mislabelled the
delete-a-legacy-row-at-0 case.

**`ActualVersion` and `Kind` are a post-conflict observation, and their XML docs say so** — the
stored-version read is a separate statement, so outside a transaction the row can change in between.
Deliberately not fixed by wrapping every guarded write in a transaction. → rationale#concurrency

**A caller who needs only a stored version reads it off `ActualVersion`, and needs no member of its
own.** `BuildConflictAsync` fetches it with `SELECT version FROM [t] WHERE id = @Id`, a projection that
touches no payload, so a `DeleteWithVersionAsync` whose guess does not match reports the real version and
leaves the row alone. **On a corrupt row that is the only route on the typed surface** (`ExecuteRawAsync`
is the other, and reads the column directly): `GetWithVersionAsync<T>` runs the same
`EnsureDocumentPayload` guard as every other read before it returns, so it raises `CorruptDataException`
instead of handing the version back — while the unguarded `DeleteAsync`, which reads no payload, removes
such a row either way.

### Patching

`PatchAsync<T>(id, DocumentPatch<T>)` and `PatchWithVersionAsync<T>(id, patch, expectedVersion)` change
named fields in one statement. **The point is the concurrency window, not convenience:** a
read-modify-write reserializes the whole document, so it silently reverts a concurrent writer's edits to
fields the caller never touched.

`DocumentPatch<T>` (`Query/DocumentPatch.cs`) is immutable and mirrors `DocumentQuery<T>`:
`Set(path, value)` / `Remove(path)` start one, `AndSet` / `AndRemove` extend it. Several ops = one
statement, one round trip, **one** version bump. A path may be touched once — a `Set` plus a `Remove` of
the same path is rejected at build time. Within each function SQLite applies paths left to right, so
*related* paths compose in call order.

**`SqlGenerator.GeneratePatchSql` emits `jsonb_remove(jsonb_set(data, …), …)` — never
`json_set`/`json_remove`**, whose text return would silently de-binary the `data` column and break the
JSONB contract every read depends on. Sets are applied inside the removes.

**A patch path must reach below the document root.** `$` is grammatically valid and the *reading* paths
still accept it, but `DocumentPatch` and `GeneratePatchSql` both pass `allowRoot: false`:
`jsonb_set(data, '$', 5)` replaces the whole document with a scalar, **reports success and bumps the
version**; `jsonb_remove(data, '$')` yields SQL NULL and leaks a raw NOT NULL constraint error. The
guard is the *bare* `$` only — `$[0]` stays legal — and sits at **both** boundaries, builder and
generator, each mutation-tested separately. → rationale#patching

**The cap that matters is `SQLITE_MAX_FUNCTION_ARG` (1000), not `SQLITE_MAX_VARIABLE_NUMBER`:** a set
spends two function arguments while binding one parameter, and a remove binds none.
`MaxPatchSetOperations` (499) and `MaxPatchRemoveOperations` (999) are independent and throw at
generation; integration tests execute a patch at each cap against real SQLite.

**A rejection names the caller's own parameter.** Nothing in `DocumentPatch<T>` counts operations, so
`GeneratePatchSql` is the first *and only* validator of both caps and is reached straight from
`PatchAsync` — it therefore takes a `paramName` and is handed `nameof(patch)`, rather than reporting its
own `operations`. Same rule one level up: the duplicate-path check lives in the private
`WithOperation`, and is handed `nameof(jsonPath)` by `AndSet`/`AndRemove` rather than blaming its own
`operation`. Threading the name, not duplicating the check, is the pattern — the cap and the identifier
and path rules each keep one owner. → rationale#patching

Values are scalars, validated by `DocumentQuery<T>.ValidateValue`, and **bound through the same
`ValueBinder` as a query** (`BindPatchValue`), so a patched field is written the way the serializer
writes it and still matches a query over it — a string enum is patched as its name. The binder needs
only the metadata the context already has for the *document*, not a `JsonTypeInfo<TValue>` of its own.
A string or an integer that fits a `long` is bound as itself; anything else the serializer produced
travels as JSON *text* wrapped in `json(@pN)` (the `AsJson` flag on `PatchOperation`). On the fallback,
the builder's three carve-outs still apply: `bool`, `decimal`, and a `ulong` above `long.MaxValue`. `Set(path, null)` binds SQL NULL, which `jsonb_set` writes as JSON null — the
field stays present, unlike `Remove`. Nested objects stay an `ExecuteRawAsync` job.

A patch carries no full document, so it **cannot insert**: a missing id is a `ConcurrencyException` with
`DocumentNotFound`. `BuildConflictAsync` therefore takes `long? expectedVersion`, where null means an
unguarded operation and the stored-version read is skipped entirely.

### Corrupt rows

**Row presence decides not-found; the payload decides corrupt.** A genuinely absent id is still absent
(`GetAsync` returns `default`, `GetManyAsync` omits the key), but a row that reads back as nothing
throws `CorruptDataException` naming the id and table — never a skipped row, which would be undetectable
data loss. That is why `GenerateGetAllSql`, `GenerateQueryByJsonPathSql` and `GenerateQuerySql` select
`id, json(data)` and read through `QueryStringPairsAsync`.

**A row reads back as nothing in two shapes and both count:** `jsonb('null')` (the 4-character text
`null`) and a **SQL NULL `data` column**. `ExecuteScalar` maps both "no row" and "row whose column is
NULL" to null, which is why `GetAsync` reads through `QueryFirstStringRowAsync` rather than
`QueryFirstStringAsync`, and why both single-row reads check emptiness *before* deserializing.
`QueryFirstStringAsync` is unchanged and still used for schema and PRAGMA reads.

**Every document read funnels through `DocumentOperations.EnsureDocumentPayload` before deserializing**,
and that ordering is what makes the contract independent of `T` — without it, a value-type `T` got a
fabricated zero row from the collection readers, and the literal `null` surfaced as two different
exceptions depending on whether `T` was a class or a struct. Neither shape is reachable through a store
write. `DeserializeDocument`, the raw-SQL helper, deliberately keeps its own contract (`default` for a
null or empty string, `DocumentSerializationException` on malformed) — and deliberately keeps STJ's
own answer to the literal `null`, which is `default` for a reference type or `Nullable<T>` and
`DocumentSerializationException` for any other value type. It is the guard's absence that is the
contract here, so the `T`-dependence the read paths were fixed to remove survives on this one member by
design. → rationale#corrupt-rows

**`CorruptDataException` does not derive from `DocumentSerializationException`** — catching one must not
catch the other. A corrupt row carries `Id`, `TableName`, `TargetType` and `StoredTypeName`; well-formed
JSON merely incompatible with `T` is still a `DocumentSerializationException`. Neither covers a `data`
column holding bytes that are not JSONB at all: SQLite fails inside `json(data)` and the
`SqliteException` surfaces untranslated, since classifying provider error text is something this library
does not do. **The pair `ExceptionNameCollisionTests` pins is not this one** —
it names `DocumentSerializationException` beside `System.Runtime.Serialization.SerializationException`,
both bare in one file, so the `CS0104` that rename fixed fails the build if it comes back.

### Index DDL

`IndexOptions` (`Indexing/IndexOptions.cs`) carries `Unique`, `Collation`, `Descending` and `Filter`,
and arrives through an **overload** of `CreateIndexAsync<T>`/`CreateCompositeIndexAsync<T>` — not an
inserted parameter, which would break every caller passing the trailing `CancellationToken`
positionally. Adding the overloads made `<see cref="CreateIndexAsync{T}"/>` ambiguous (CS0419), so those
doc references carry full signatures.

`IndexFilter` (`Indexing/IndexFilter.cs`) is the partial-index `WHERE`, and is **value-free on
purpose**: `IsNull(path)` / `IsNotNull(path)` plus `AndIsNull`/`AndIsNotNull`. SQLite forbids bound
parameters in a partial index, so a value-comparing filter would have to inline a SQL literal — a new
injection surface. Richer filters stay an `ExecuteRawAsync` job.

`SqlGenerator.BuildCreateIndexSql` is the one place the DDL is assembled, and it validates the two
interpolated pieces — the collation name (`ValidateIdentifier`, so custom collations work but `]` and
quotes do not) and the filter paths (`ValidateJsonPath`, re-checked even though `IndexFilter` validates
at build time). Default options emit exactly the statement the generators emitted before options
existed: no `UNIQUE`, no `COLLATE`, no direction (ascending is SQLite's own default, so no `ASC` is
written) and no `WHERE`. On a composite index the collation and direction apply to **every** column;
mixed per-column direction stays raw SQL.

**The `sqlite_master` name pre-check compares definitions rather than skipping blindly.** Identical
text — the ordinary idempotent re-create — is a Debug-logged skip; a difference is an
`InvalidOperationException` naming the index and **both** definitions. This is
`TableNameCollisionGuard`'s precedent applied to index names, and it arrived because the derivation
was then a bare fold: the worst collision silently downgraded an expression index to a permanent
table scan. **The digest below has not retired it.** It still guards an explicitly passed
`indexName`, a name a consumer's `IMigration` or raw SQL created, and the residual digest collision —
pinned by `IndexNameCollisionIntegrationTests.CreateIndexAsync_WhenAnExplicitNameHoldsADifferentDefinition_Throws`
and its `CreateCompositeIndexAsync` sibling.

The comparison is exact because **one generator produces both sides** — the three index generators take
an `ifNotExists` flag and the comparison form is generated with it false, since SQLite reconstructs the
header canonically and drops `IF NOT EXISTS`. No string surgery on the executed text.

**The comparison is made twice**, because the executed statement keeps `IF NOT EXISTS`: right for two
callers racing to create the *same* index, wrong for a conflicting one. So the stored definition is
re-read *after* the create and compared again. Both races are pinned deterministically in
`IndexCreationRaceIntegrationTests`. The statement is still generated **before** the pre-check runs, so
a bad collation or path throws whether or not the index exists. → rationale#index-ddl

**`AddVirtualColumnAsync` checks the index definition before its `ALTER`**, and ahead of the
column-exists check rather than between it and the `ALTER`, so "refuse before any work" holds by
construction. The post-create check still runs.

**An existing column is compared, not trusted by name.** It is found ignoring ASCII case (SQLite's
identifier rule), then the table's stored `CREATE TABLE` text must contain
`SqlGenerator.GenerateVirtualColumnDefinition` — rendered under the column's *stored* spelling — as a
whole column, ended by `,` or `)`. `ADD COLUMN` appends that text verbatim, and the same generator
builds the `ALTER`, so one generator produces both sides as with indexes. A different path, type, a
plain column, or a migration's differently-spelled equivalent throws `InvalidOperationException` naming
the column, the requested definition and the stored table, **before** the `ALTER` and the index.
**Breaking**, pre-1.0: the name-only skip reported success while keeping whatever column was there.
`SchemaIntrospector`'s `TableExistsAsync`/`IndexExistsAsync`/`GetIndexesAsync(tableName)` compare
`COLLATE NOCASE` for the same identifier rule; they compared BINARY and reported existing objects absent.

**Deliberate break:** re-creating an index under a name that already exists with *different*
`IndexOptions` used to no-op, and `IndexOptionsIntegrationTests` pinned that no-op; it now throws, and
that test asserts the throw instead. `DropIndexAsync` first is still how an index's options are
changed.

**An auto-derived index name carries a digest: `idx_{table}_{fold}_{digest}`.** The readable fold
collides — `$.A.B` and `$.A_B` flatten alike, a composite of `["$.A","$.B"]` onto the same spelling
as `["$.A.B"]`, a generated column's index onto the expression index for the same member — and
`DropIndexAsync<T>(x => x.A.B)` is handed a path, derives a name and drops whatever holds it, so no
check at a creation site can close that half. Distinct names can.
`DocumentOperations.IndexNameDigest` is the single owner, called by all three derivations
(`GenerateIndexName`, `GenerateCompositeIndexName`, `GenerateColumnIndexName`) and by no inline site:
the low 24 bits of CRC-32C over `kind \0 table \0 path[ \0 path…]` in UTF-8, rendered as six
lowercase hex characters. **Not SHA-256, deliberately** — see "No OpenSSL" below. `U+0000` is the delimiter because it is the one character neither a
validated path nor an identifier can carry, so no input can forge a field boundary; `kind` is
belt-and-braces rather than load-bearing, and the source remark says so — measured, folding all three
kind literals to one leaves both suites green, because a validated path always carries `$.` and an
identifier can carry no `$`. Hex is always identifier-safe, so the suffix can never be what fails
`RequireDerivableName`'s screen. It is **collision-resistant, not injective** — 24 bits is not a
proof, the same wording the table fold earns — which is why the definition pre-check above stays.
`IndexNameDerivationTests` pins the shape, the determinism, each digest field and the golden names.

**Breaking**, pre-1.0 and deliberate: every auto-derived index name changes, so on an existing
database `DropIndexAsync<T>(x => x.Email)` names nothing and — both overloads being `IF EXISTS` —
succeeds without dropping anything, while `CreateIndexAsync<T>(x => x.Email)` adds a *second* index
over the path the old-named one already covers, because the pre-check compares per name. README
carries the upgrade note and the `sqlite_master` query that lists the old names. → rationale#index-ddl

**String-path DDL overloads** (`CreateIndexAsync<T>(string jsonPath, …)`,
`CreateCompositeIndexAsync<T>(string[] jsonPaths, …)`, `AddVirtualColumnAsync<T>(string jsonPath, …)`,
each with and without `IndexOptions`) take the path verbatim, for a key written by something other than
`T`'s serializer, or an array element no property access can name. The path is validated **before** the
index name is derived from it. There is deliberately no string `DropIndexAsync<T>` — it would sit beside
`DropIndexAsync(string indexName)` and invite passing the wrong kind of string.

**The projecting DDL rejects the document root.** The split is by what the caller does with the
extracted value, not by API: the *reading* paths keep `$` (a predicate, an ordering, an `IndexFilter`
term each only compare or order by the whole serialized document), while `CreateIndexAsync`,
`CreateCompositeIndexAsync` and `AddVirtualColumnAsync` pass `allowRoot: false`. Both boundaries carry
the guard — three `DocumentOperations` call sites and three generators — and each is killed by exactly
one test; the `AddVirtualColumnAsync` call site is not redundant, because an existing column
short-circuits past the generator. The expression overloads need nothing, since `JsonPathResolver`
always appends at least one member. → rationale#index-ddl

**The generator's checks over the caller's own arguments are hoisted beside that root check**, for the
same reason: an existing column short-circuits past `GenerateAddVirtualColumnSql` entirely, so
`columnName`, the path root and `columnType` would otherwise be accepted or rejected by *database
state*. Measured, the identical call threw `ArgumentException` on a fresh database and was a silent
no-op on the second run — no injection surface (the bad value never reaches SQL on that branch), but a
non-idempotent contract.
`columnName` reaches it because the existing-column lookup compares against the table's *real*
columns, so one added by raw SQL under a name `ValidateIdentifier` rejects is reported present.
`SqlGenerator.ValidateColumnType` and `ValidateIdentifier` are `internal` for this; the rule keeps one
owner, and the generator's own checks stay. The hoist lives in `DocumentOperations` only — it is
validation intrinsic to SQL generation, not a plain argument guard, and the transaction boundary needs
it there.

**The generator's fourth check, `tableName`, is not hoisted — and no longer needs to be.** It is a
*derived* name (the caller passes a type, not a string), so hoisting it would raise an
`ArgumentException` against a parameter no caller passed. It is refused where it is produced instead:
`TableNameCollisionGuard` screens every convention-produced name through the identifier rule, so a
non-identifier table name never reaches this method on either branch, and the short-circuit can no
longer decide by database state what an argument decides. The generator's own check stays as the
generator's own contract. It was never an injection surface either: `SchemaIntrospector.GetColumnsAsync`
double-quotes the table name and doubles any embedded `"` itself before interpolating it into
`PRAGMA table_xinfo(...)`. The same screening is why `AddVirtualColumnAsync`'s derived
`idx_{tableName}_{columnName}_{digest}` cannot be a non-identifier: both readable halves are validated
before the name is built, and the digest is hex. → rationale#index-ddl

### Blobs

Raw binary payloads live in a reserved store-owned table (`SqlGenerator.BlobTableName`,
`__store_blobs`), created via `CreateBlobTableAsync()`. `PutBlobAsync`/`GetBlobAsync`/`DeleteBlobAsync`/
`BlobExistsAsync`/`BlobLengthAsync` — no JSONB conversion, bytes stored verbatim. Blob operations exist
on `IDocumentOperations`, so calling them on an `IDocumentTransaction` commits a document and its blob
atomically. `BlobLimits.MaxBlobLength` (1,000,000,000, derived from SQLite's default
`SQLITE_MAX_LENGTH`) bounds every write with an `ArgumentOutOfRangeException`.

**The table is `(id, content_type, created_at, updated_at, version, data)` — payload last, and that is
load-bearing.** SQLite reads a row front to back, so metadata behind a multi-megabyte payload can only
be reached by walking overflow pages: **232 ms vs under 1 ms** per listing pass over twenty 20 MB rows.
There is deliberately **no length column** — `length(data)` is answered from the record header.

`GetBlobMetadataAsync(id)` returns `BlobMetadata(Id, Length, ContentType, CreatedAt, UpdatedAt, Version)`
without reading the payload, and `ListBlobsAsync(idPrefix, skip, take)` returns them in id order. **The
prefix is a half-open key range** (`id >= @Prefix AND id < @PrefixEnd`, upper bound from
`Blobs/BlobIdPrefix.cs`), not a pattern: only the range *searches* the primary-key index, and `LIKE` is
ASCII-case-insensitive so it matched the wrong ids. **The upper half is emitted only when a bound
exists** — `TryGetUpperBound` returns false for an empty prefix and for one made only of the maximum
code point, where every id at or after the prefix is in range and `id >= @Prefix` alone is exact.
→ rationale#blobs

Content type arrives through a `BlobWriteOptions` **overload** of both write paths, same
source-compatibility rule as `IndexOptions`. A bare `default` in `PutBlobAsync(id, data, default)` is
**not** ambiguous: C# prefers the candidate that needs no default-argument substitution, so it binds to
the token overload and writes no content type. An overwrite replaces the content type and leaves `created_at` naming the
first write; both timestamps are stamped by SQLite itself
(`CAST(unixepoch('subsec') * 1000 AS INTEGER)`), so every writer against one file uses one clock.

Blobs are inside the concurrency model: `PutBlobWithVersionAsync` (bytes or stream, with or without
options) and `DeleteBlobWithVersionAsync` reuse `BuildConflictAsync` — which gained an `entity` noun so
a blob conflict does not report itself as a document. On the streamed path the guard is the **reserve**
statement, so a rejected write never replaces the payload with a zeroblob.

#### Streaming

`IDocumentStore.OpenBlobReadAsync(id)` returns a seekable read-only `Stream?` over SQLite's incremental
blob I/O (null when absent), and `PutBlobAsync(id, Stream source, long length)` writes one without
materializing it. **The asymmetry is the whole design: a read has to hand a `Stream` out, a write only
has to take one.** So the write consumes its source inside the call and owns nothing afterwards, and
`OpenBlobReadAsync` is the one member in the feature with a "dispose this" contract.

That stream owns a connection opened **outside the pool**, a deferred read transaction and the
`SqliteBlob`, and **disposes them in the opposite order — blob, transaction, connection**, each in its
own `finally`, so a failure part-way still releases the rest. Not a pooled lease — a forgotten one would
starve the pool; on its own connection the same mistake costs one handle. Open streams are still
**bounded** by a second `SemaphoreSlim` of `MaxPoolSize` slots (`BlobStreamSlot`, released idempotently
on dispose, on the not-found path and from the finalizer), a separate budget from the operation slots
precisely so the two cannot starve each other.

The read transaction is what makes the rowid safe (SQLite reuses a deleted row's rowid). **The
`BEGIN` is deferred and takes no lock of its own — but the rowid lookup that follows it does**, and
that lock is held by the **open `SqliteBlob` handle on the stream's connection** — measured, it
outlives the transaction's removal — so it is held until the stream is disposed whatever the
transaction does. In WAL mode it pins the log against truncation and leaves writers running. On a
shared-cache in-memory database it is table-level, so while a stream is open a write to the blob
table fails `SQLITE_LOCKED` (`SQLITE_LOCKED_SHAREDCACHE`) and `BusyTimeoutMs` does not apply —
SQLite does not invoke the busy handler for a shared-cache table conflict. Document tables, and
reads of the blob table, are unaffected. **On a file database in rollback-journal mode
(`EnableWalMode = false`) the lock is database-wide and the busy handler *is* invoked**, so a
concurrent writer on another connection — to the blob table *or* to a document table — waits and
then fails with plain `SQLITE_BUSY` (5/5, `database is locked`), while reads of either table are
unaffected; `BusyTimeoutMs` bounds each attempt but the derived `DefaultTimeout` decides how many
attempts run, so the elapsed time is a multiple of it.
→ rationale#blobs

**`OpenBlobReadAsync` is deliberately absent from `IDocumentTransaction`** — a stream outliving its
transaction would read through a connection already back in the pool. Inside a transaction, blobs are
read with `GetBlobAsync`.

**`length` means "consume exactly this many bytes", not "the source holds exactly this many".** A
seekable source is measured from its current position, so a wrong length in either direction throws
`ArgumentException` with no I/O done. A non-seekable one cannot be measured, and the copy deliberately
**does not read past `length` to check** — that read would block indefinitely on a live pipe and would
swallow a byte belonging to whatever follows in a framed stream. There, only a premature end is an error
(`EndOfStreamException`). A plain `CopyToAsync` is wrong separately: it would run off the end of a blob
that cannot grow. → rationale#blobs

**Reserve and fill are two statements, so the pair is always atomic:** outside an ambient transaction it
takes its own, and **inside a caller's transaction it takes a `SAVEPOINT`** (`GenerateSavepointSql`/
`GenerateRollbackToSavepointSql`/`GenerateReleaseSavepointSql`, the name generated and
identifier-validated like any other). Without either, the reserve
has already replaced the payload with zero bytes by the time a copy fails.

**The opening `SAVEPOINT` and the write take the caller's token; both the failure cleanup and the
successful `RELEASE` run on `CancellationToken.None`.** The release is the non-obvious half: once every
declared byte is written it is the point of no cancellation, because the work is already in the caller's
transaction and only the marker remains. Measured, a cancellation in that window made the call throw
while the payload stayed committable — so a caller who caught it and committed persisted a write they
were told had failed. **No other cancellable finalizer in the library has this shape**, and the reason
is structural: only the savepoint leaves work that the caller's *already-intended* commit will persist.
→ rationale#blobs

#### Corrupt blob rows

**A blob row is corrupt when its `data` column is not a BLOB**, and the same sentence governs it as
documents: row presence decides not-found; the payload decides corrupt. All five reads that depend on
the payload throw `CorruptDataException` carrying the id, the table and the offending storage class —
`GetBlobAsync` and `OpenBlobReadAsync`, which read it, plus `BlobLengthAsync`, `GetBlobMetadataAsync` and
`ListBlobsAsync`, which only *measure* it and are exactly why the check cannot live at the point of
reading. `BlobExistsAsync` still reports `true`, which is the point of the contract.

Two things make this bigger than SQL NULL: `length()` answers for a non-BLOB too (5 for `'hello'`), and
incremental blob I/O **opens a TEXT value** and reads its UTF-8 bytes. Both are wrong answers rather
than errors, which is why every blob read leads its projection with `typeof(data)` and funnels through
`DocumentOperations.EnsureBlobPayload`. **`QueryFirstBlobRowAsync` reads ordinal 1 only when the class
is `blob`, and that ordering is load-bearing** — `GetFieldValue<byte[]>` silently succeeds on TEXT,
INTEGER and REAL, so validating after reading would swap a detectable failure for wrong bytes.

The guard is on **reads only**: the deletes and all three write paths still work over a corrupt row,
because getting rid of one or overwriting it is the recovery. `ListBlobsAsync` fails the whole listing
rather than skipping the row, matching `GetAllAsync`. An empty blob (`x''` or `zeroblob(0)`) is a BLOB of
length 0 and stays legal everywhere. → rationale#blobs

#### Upgrading and rebuilding

`CreateBlobTableAsync` adds missing columns in place — `pragma_table_info` check, `ALTER TABLE ADD
COLUMN` under `BEGIN IMMEDIATE` with the check repeated inside the lock — rather than shipping an
`IMigration` a consumer must register: it is a reserved, store-owned table. `ALTER TABLE` only accepts a
constant default, so the timestamps are **nullable** and `version` defaults to 1; the fresh table
declares the same nullability so the two do not diverge.

What `ALTER TABLE` cannot do is reorder, so an upgraded table keeps `data` second — the slow layout —
which is why `IDocumentStore.RebuildBlobTableAsync()` exists: five steps — `DROP IF EXISTS` of the
scratch table, `CREATE`, `INSERT SELECT`, `DROP`, `RENAME` — in one transaction (200 MB in 823 ms),
returns false when there is nothing to do, never run implicitly.
It adds the metadata columns first, because a table that predates them ends in `data` like a current one
and the layout check alone reported it current. The warning naming it is logged by
`CreateBlobTableAsync` alone, when its own upgrade leaves the legacy order behind; detecting the order
anywhere else is silent, and `RebuildBlobTableAsync` logs its own work at Information.

Deliberately out of scope: `RebuildBlobTableAsync` is the only conversion offered (no online/chunked
variant), and blob ids carry no secondary indexes, so listing is ordered by id and nothing else.

### Transactions

`BeginTransactionAsync()` returns an `IDocumentTransaction` (`Core/DocumentStoreTransaction.cs`) that
holds **one rented connection** for its lifetime; `CommitAsync`/`RollbackAsync` finish it, and disposing
without committing rolls back. `ExecuteInTransactionAsync(Func<IDocumentTransaction, Task>)` is the
ergonomic wrapper. Every operation **that touches the connection** goes through `ActiveTransaction()`
first, so a call made after commit/rollback/disposal throws `InvalidOperationException` — or
`ObjectDisposedException` once disposed — instead of running on a connection the pool has already
re-leased. **That now includes the three connectionless members**: `GetTableName<T>()`,
`SerializeDocument<T>` and `DeserializeDocument<T>`
(`Core/DocumentStoreTransaction.cs:581`, `:589`, `:600`) run `ActiveTransaction()` before delegating to
`DocumentOperations`, discarding its `SqliteTransaction` — it is the throw that is wanted, not the
transaction. The contract is uniform across the surface: one object, one lifetime, one answer.

**Breaking**, pre-1.0 and deliberate: those three used to keep answering after the transaction had ended,
because there was no connection for them to run on the wrong one of. A `GetTableName<T>()` or
`DeserializeDocument<T>()` call made after commit, after rollback, or outside the `await using` block now
throws — `InvalidOperationException` after commit/rollback, `ObjectDisposedException` after disposal.
A consumer who did that resolves the name or deserializes on the **store**, which is unaffected, or moves
the call inside the block. **The ordering carve-out stands**: `SerializeDocument<T>(null)` still reports
`ArgumentNullException`, because `ArgumentNullException.ThrowIfNull(value)` is hoisted ahead of
`ActiveTransaction()` — argument validation precedes the state guard here as everywhere else, and a null
document is a caller bug whatever state the transaction is in. `GetTableName<T>()` takes no argument and
`DeserializeDocument<T>(string?)` legitimately answers `default` for null, so neither needs a hoist.

**The transaction object is the unit of work**: operations must be invoked **on it**, because operations
invoked on the store rent their own connection and commit independently. That is the point of the design
— under the old shared-connection model a concurrent request's writes silently joined another's
transaction and were rolled back with it.

**`TransactionMode`.** `BeginTransactionAsync`/`ExecuteInTransactionAsync` default to `Deferred` and
take `TransactionMode.Immediate` through an **overload**, not an inserted parameter
(`BeginTransactionAsync(default)` and `ExecuteInTransactionAsync(action, default)` still compile — the
`default` binds to the token overload, so they run `Deferred`; compile-verified). **`Deferred = 0` is load-bearing**: the tokenless overloads delegate with it,
so renumbering the enum would silently change what every existing caller gets.

The mode matters for exactly one shape, **read-then-write** — which is the shape the concurrency API
pushes. A deferred transaction pins a read snapshot at its first read; if another connection commits
before its first write, the upgrade fails with `SQLITE_BUSY_SNAPSHOT` (517), which `busy_timeout` cannot
retry and the provider retried anyway until *its* command timeout elapsed — a 30 s stall before an
unretryable error. `Immediate` takes the write lock at `BEGIN`, so that failure is unreachable;
contention becomes a plain `SQLITE_BUSY` wait which `busy_timeout` does retry. The cost is that the
write lock is held for the whole transaction including its reads, so concurrent writers serialize —
which is why it is opt-in. Past the wait the caller still sees `SQLITE_BUSY` and must retry. Tests need
a **file** database. → rationale#transactions

Deliberately **not** added: a general `SQLITE_BUSY` retry policy. If it ever returns, the right shape is
an opt-in retry on `ExecuteInTransactionAsync` alone with a documented idempotency requirement.

**Batch chunking.** A batch is split into chunks of `SqlGenerator.MaxBatchItemsPerStatement` (500) —
an upsert binds 2N parameters, so one unbounded statement blew past `SQLITE_MAX_VARIABLE_NUMBER` (32766)
at ~16383 items. `GenerateBulkUpsertSql`/`GenerateBulkDeleteSql` throw `ArgumentOutOfRangeException`
above the cap so the unbounded shape cannot be reintroduced. `DocumentOperations.RunBatchAsync` runs the
loop and sums affected rows; a multi-chunk batch is wrapped in a transaction so it stays all-or-nothing,
a single-chunk batch is left alone. `DocumentOperations` takes an `inAmbientTransaction` flag — explicit
rather than probed off `SqliteConnection`, which does not expose its pending transaction publicly.

Every item is validated **and serialized** before the first chunk runs, so a bad item anywhere throws
with nothing written. `UpsertManyAsync` rejects duplicate ids naming the id and both indices; SQLite
would otherwise fail the whole statement with the opaque `ON CONFLICT DO UPDATE command does not affect
row a second time`. `DeleteManyAsync` drops repeats silently — an `id IN (...)` list is unambiguous.

`GetManyAsync<T>` borrows that 500-item chunk size but runs its own loop rather than `RunBatchAsync`,
which sums affected-row counts a read never produces and opens a transaction a read does not need.
`SqlGenerator.GenerateBulkGetSql` reuses the `id IN (@Id0..@IdN)` shape and the caps of
`GenerateBulkDeleteSql`, and the batch writers bind explicit `@Id{i}`/`@Data{i}` parameters. The result
is an `IReadOnlyDictionary<string, T>` and not a list precisely so the caller can tell which ids were
missing: a missing id is an absent key, never a null value. An empty input short-circuits without a
round trip. Because a large read spans several statements, it is a point-in-time snapshot only when the
call is made on a transaction.

### Raw SQL escape hatch

The `Connection` property is gone (a pooled connection cannot be handed out to live indefinitely). Use
`ExecuteRawAsync(Func<SqliteConnection, CancellationToken, Task<T>>)`, available on both the store and a
transaction — on a transaction the callback gets that transaction's connection, so raw commands enlist
in it. The connection is valid only inside the callback.

**Create commands with `connection.CreateCommand()`**, which copies the connection's active transaction
onto the command; a directly constructed `new SqliteCommand(sql, connection)` leaves `Transaction` null
and the provider refuses to execute it while a transaction is pending.

**A connection a caller has had raw access to is retired, never recycled** — the store closes it and the
next rent opens a fresh one the factory configures from scratch. This is unconditional, has no opt-out,
and covers both halves of what a callback can leave behind: transaction state (which the dirty-session
guard could see) and **connection-local session state** (which nothing can). A session-scoped `PRAGMA`,
an `ATTACH`ed database and a `TEMP` table were each **measured** to be inherited by the next renter
before this; the rest of the `TEMP` schema, `DefaultTimeout`, registered functions/collations and loaded
extensions carry the same way by the same mechanism, and none of them is reachable by re-applying a
PRAGMA list, since `ATTACH` and `TEMP` are not PRAGMAs. A callback may therefore change whatever it
needs and leave it changed; the old requirement to restore it is **gone**.

The three sites are the two `DocumentStore.ExecuteRawAsync` overloads and `RunMigrationAsync`, all via
`PooledConnection.ReturnAfterExternalAccess` → the pool's unconditional discard. **The transaction path
is the fourth**, and it does not go through that member: `IDocumentTransaction.ExecuteRawAsync` hands out
the transaction's *own* connection, which returns through `DocumentStoreTransaction.Release()`, so the
transaction records the raw access in `_rawAccessed` and `Release()` discards instead of returning. One
raw callback per transaction therefore costs one open, not one per statement. **The retirement logs at
Debug, not Warning** (`RetireConnection` in the pool) — it is the expected outcome of every raw
call; Warning stays reserved for a connection that came back broken or dirty.

**The cost is one physical connection open per call, and it is not small.** Measured over 5000 trivial
`SELECT 1` callbacks: ~8 µs recycled against **~335 µs** retired on a WAL file database, and ~8 µs
against **~60 µs** on a shared-cache in-memory one. Paid only on the raw-SQL and migration paths — the
~20 document operations still go through the cheap `Return`, and the earlier evidence that re-applying
PRAGMAs per rent cost **+68% on a 4.5 µs read** is why that path was left alone rather than made
uniform. Prefer one callback doing several statements over several doing one each. → rationale#raw-sql

**`ReturnAfterExternalAccess` no longer probes.** With the connection discarded regardless, the expensive
`HasManagedTransaction` probe (223 ns, 192 B) had nothing left to decide and is **removed**, along with
`IsSessionDirty`'s `includeManagedTransaction` parameter. `SqliteSessionState` is now one probe —
`HasPendingTransaction` — serving the plain `Return` path alone. The provider-view observation it
encoded survives as a characterization test in `SqliteSessionStateTests`, where the two raw-COMMIT /
raw-ROLLBACK shapes are pinned as **invisible** to the surviving probe: that is the reason the discard is
unconditional rather than a verdict.

**Three synchronous members on `IDocumentOperations` make the hatch usable** without re-deriving what
the store already knows: `GetTableName<T>()` resolves the table through the store's *configured*
convention, `SerializeDocument<T>(value)` returns the same UTF-8 JSON bytes the store writes (for
binding to a raw `jsonb(@Data)`), and `DeserializeDocument<T>(json)` turns a raw `SELECT json(data)`
column back into `T`. They need no connection, take no token, and are present on both the store and a
transaction. `DeserializeDocument` returns `default` when the string itself is null or empty, and throws
`DocumentSerializationException` on malformed input; `SerializeDocument` throws `ArgumentNullException`
on a null value. **The JSON literal `null` is a different case and depends on `T`** — measured, STJ
returns `default` for a reference type or `Nullable<T>` and raises `JsonException` for any other value
type, which `JsonHelper` wraps as `DocumentSerializationException`. All three are state-guarded on both
objects: on the store they throw `ObjectDisposedException` after disposal, and on a transaction
`InvalidOperationException` after commit or rollback and `ObjectDisposedException` after disposal (see
Transactions). `SerializeDocument`'s null check runs ahead of that guard on both.

The same reasoning keeps teardown on `IDocumentOperations` rather than behind the hatch:
`DeleteAllAsync<T>` (`DELETE FROM [t]`, returns rows deleted, table survives), `DropTableAsync<T>` and
the two `DropIndexAsync` overloads. Both drops are `IF EXISTS`, so they are idempotent.
`DropIndexAsync<T>(x => x.Email)` derives its name through the same `JsonPathResolver` +
`GenerateIndexName` pair `CreateIndexAsync` uses; an index created under an explicit name has to go
through the string overload.

Deliberately *not* added: any predicate/projection query API — richer filtering stays raw SQL.

### Migrations

`IMigration` implementations provide `UpAsync`/`DownAsync`; applied versions are tracked in
`__store_migrations (version, name, applied_at, checksum)`. They are reached through **`IDocumentStore`**
— `MigrateAsync(migrations[, MigrationOptions])`, `GetAppliedMigrationsAsync`,
`GetCurrentMigrationVersionAsync`, `RollbackToVersionAsync` — and **not** through `IDocumentOperations`,
so a migration can never run on a caller's `IDocumentTransaction`: it owns its own transaction.
`MigrationRunner` is `internal`; each store method rents one pooled connection and builds a runner over
it. There is no DI registration and no migrate-on-startup hosted service.

**The two documented reads do not write.** `GetAppliedMigrationsAsync` and
`GetCurrentMigrationVersionAsync` probe `sqlite_master` for the history table and answer `[]`/`0` when
it is absent, rather than calling `EnsureMigrationTableExistsAsync`; on a legacy three-column table the
applied-migrations read projects `NULL AS checksum` rather than triggering `AddChecksumColumnAsync`.
`ReadHistorySchemaAsync` (table **and** column) serves that read; `HistoryTableExistsAsync` (presence
alone) serves the version read. Only `MigrateAsync` and `RollbackToVersionAsync` create and upgrade it.
Both reads used to write twice on every call, at a measured 60x cost on a legacy table.
→ rationale#migrations

**`GetAppliedMigrationsAsync` hands back a freshly built list of snapshots**, so
`MigrationHistoryRecord`'s four properties are `init` — a write to one never persisted and never could.
→ rationale#migrations

**"Already applied" is membership in the history table**, not `Version <= MAX(applied)` — the old
comparison silently skipped a back-filled migration and returned the same `false` as an already-applied
one. A version absent from history but below the current maximum throws `MigrationOutOfOrderException`
(carrying `Version`, `Name`, `CurrentVersion`) unless `MigrationOptions.AllowOutOfOrder` is set, which
applies it and logs a warning.

**Each apply and each rollback runs in its own explicit `BEGIN IMMEDIATE`, with the membership check
inside it.** The provider's default `BeginTransaction()` was already immediate, so the fix is the
*ordering*: the old code read the version before taking any lock, so two processes starting together
both ran `UpAsync` and the loser failed on the primary key. Transactions are per migration, not per run:
if 1 and 2 commit and 3 throws, 1 and 2 stay applied.

**What a migration author is told** — documented on `IMigration` itself, because that is where the
implementer is standing. The runner's transaction is already open when `UpAsync`/`DownAsync` receives
the connection, and the runner commits it, so the callback's SQL and the history row move as one unit.
An `UpAsync` that throws leaves nothing behind; a `DownAsync` that does leaves the migration **still
applied**.

- **Do not open, commit or roll back a transaction.** `connection.BeginTransaction()` throws, which is
  loud. A bare `COMMIT` is not — it ends the runner's transaction, making the work and its history row
  separately durable, and **no particular end state is guaranteed** afterwards.
- **Build commands with `connection.CreateCommand()`** — the same rule `ExecuteRawAsync` documents.
- **Do not call back into the store.** This is the run's only lease; at `MaxPoolSize = 1` it waits for a
  connection the run itself is holding. If it obtains another lease it runs on a *different* connection,
  so it is not enlisted in the migration's transaction and is not covered by its atomicity.
- **Override `Checksum` when you override `UpAsync` and change what runs.** The base value digests only
  the `upSql` handed to the constructor, so a subclass that adds or replaces work must `override` the
  (now `virtual`) property and return a value that changes with its own behaviour; an override that only
  delegates to `base.UpAsync` is already covered and needs nothing, and a `DownAsync` override needs
  nothing either. `public new string Checksum` is **silently ignored** — the runner reads through
  `IMigration`, so interface dispatch lands on the base. Nothing detects the omission; this is the
  subclass author's responsibility. Opting out is `=> null!` (the property is declared non-nullable),
  and it is one-way rather than a repair: a history row already holding a non-null checksum is simply
  never verified again. → rationale#migrations

`RollbackToVersionAsync` states the same shape its `MigrateAsync` sibling always did.

**Non-transactional statements stay unreachable from inside a migration, by design.** `VACUUM` fails
loudly; `PRAGMA foreign_keys = OFF` is **silently ignored**, so the 12-step table rebuild — the
canonical reason to want it — is not running under the assumption it was written against. Both belong
outside the runner, in `ExecuteRawAsync`, whose connection is retired afterwards so the PRAGMA needs no
restoring. An
opt-out flag that ran `UpAsync` outside the transaction was considered and **rejected**: it would
decouple the work from the history-row `INSERT`, and "half-applied" there is precise and unrecoverable.
`MigrationConnectionContractIntegrationTests` pins five of the rules above: the nested
`BeginTransaction`, the silently-ignored `foreign_keys = OFF`, one lease for the whole run, one
connection instance across every migration, and the bare `COMMIT`. → rationale#migrations

**Checksums.** `IMigration.Checksum` is a default interface member returning null (so existing
implementations still compile); `SqlMigration.Checksum` is **`virtual`** and returns the CRC-32C of
its **up** SQL only, as eight uppercase hex characters — the down SQL is not part of what was applied, and rollback
never verifies checksums at all. The checksum is stored with the history row and compared on later
runs, throwing `MigrationChecksumMismatchException` (`ExpectedChecksum` = stored, `ActualChecksum` =
supplied) unless `MigrationOptions.VerifyChecksums` is false. Either side null skips the check,
which keeps pre-checksum history usable: a legacy three-column table is `ALTER TABLE`-ed on first
use, re-checking `pragma_table_info` under an immediate transaction so two starting processes cannot
both issue the ALTER.

**A pre-0.7.0 checksum is rewritten once, not verified.** `SqlMigration` stored 64-character SHA-256
hex before 0.7.0, which cannot be compared with CRC-32C, and checking it would need SHA-256 back. So
`MigrationRunner.IsLegacySqlMigrationChecksum` — a `SqlMigration` whose `Checksum` is still the base
digest (`UpSqlChecksum`), a stored value of 64 uppercase hex characters, verification on — trusts the
row and `UPDATE`s it to the new value inside the apply transaction, logging at Information. Drift made
before the upgrade goes unreported; drift after it does not. A subclass override that returns its own
value and a custom `IMigration` are never rewritten, and with `VerifyChecksums = false` the row is
left alone until verification is turned on.

**Input is validated before anything runs**: a null element throws `ArgumentException` naming its
index, a duplicate version one naming the version and **both** indices, a negative rollback target throws
`ArgumentOutOfRangeException`, and `RollbackToVersionAsync` refuses the whole range when any migration in
it has no definition.

**`IMigration.Version` must be positive**, enforced at every entry point rather than only in
`SqlMigration`'s constructor — one `RequirePositiveVersion` helper called from three sites (`Validate`'s
per-element loop, plus `ApplyMigrationAsync`/`RollbackMigrationAsync`, which do not go through
`Validate`). A hand-written `IMigration` at version 0 used to **apply** while
`GetCurrentMigrationVersionAsync` answered `0` (the "nothing applied" sentinel) and
`RollbackToVersionAsync(0)` would not roll it back: applied, unreportable and unrollbackable.
**Behaviour break** for such a consumer, and the only outcome that says so. → rationale#migrations

Source breaks accepted: `MigrationRunner` is no longer public, the five members on `IDocumentStore` break
an external implementation of that interface. `MigrateAsync(migrations, default)` still compiles and
binds to the token overload, because the `MigrationOptions` overload was added rather than a parameter
inserted.

## AOT compatibility

The library is Native-AOT / trim compatible as a **single package**
(`<IsAotCompatible>true</IsAotCompatible>` turns on the trim + AOT analyzers). How each former blocker
was handled:

1. **Serialization** — `JsonHelper` goes through the AOT-safe `JsonTypeInfo<T>` overloads, resolving type
   metadata from `DocumentStoreOptions.SerializerOptions`. AOT consumers pass options backed by a
   source-generated `JsonSerializerContext`
   (`new JsonSerializerOptions { TypeInfoResolver = MyContext.Default }`). When none is supplied,
   `JsonHelper.CreateDefaultReflectionOptions()` provides a reflection fallback — the single
   quarantined, `[UnconditionalSuppressMessage]`-annotated spot. That suppression is unconditional, so
   it deletes the publish-time warning rather than answering it; what makes it honest is
   `DocumentStoreOptions.ThrowIfSerializerOptionsUnusable`, which runs at **both** boundaries so the
   helper is genuinely unreachable under AOT instead of merely documented as such.
   **Scope limit:** `IsDynamicCodeSupported` is false under Native AOT *or* wherever .NET's
   `DynamicCodeSupport` feature switch is set false, but a self-contained `PublishTrimmed` publish
   without AOT reports it **True** — so a trimmed-but-jitted deployment must supply a source-generated
   context itself, or the fallback will round-trip documents whose accessors the trimmer removed.
2. **Dapper** — removed entirely, replaced by `Core/SqliteCommandExtensions.cs` (explicit parameter
   binding + ordinal reads).
3. **LINQ-predicate query + `SelectAsync` projections** — removed (needed
   reflection/`Expression.Compile`). `ExpressionToJsonPath` was deleted; the surviving expression APIs
   only read member names.
4. **`SchemaIntrospector`** — the `dynamic` PRAGMA read was rewritten to ordinal `DbDataReader` access.

`examples/AotVerification` is the only gate for the AOT-null branch, since the xUnit runner is JIT. Its
three shapes and what each now asserts (they changed when the factory began snapshotting options) are
in → rationale#options-snapshot.

**No OpenSSL.** On Linux every `System.Security.Cryptography` hash goes through OpenSSL, which .NET
`dlopen`s on first use — `ldd` shows nothing, but an image without `libssl` (distroless, chiseled, a
bare Alpine) fails on the first call. Neither of the library's digests is a security boundary, so both
use `Core/Crc32C.cs` over `BitOperations.Crc32C` (BCL, SSE4.2/Arm64 CRC instruction, managed fallback).
Measured with `strace` on the AOT sample: 0.6.0 opened `libssl.so.3`/`libcrypto.so.3`, CRC-32C opens
neither. **Do not reintroduce a `System.Security.Cryptography` call.** One reference remains in the
AOT image and is not ours: System.Text.Json's `Marvin` seeds itself from `RandomNumberGenerator` when
`JsonDocument` validates duplicate property names; it is lazy and the AOT sample does not reach it.

When adding features, keep them AOT-clean: no reflection-based serialization (route through `JsonHelper`
+ `JsonTypeInfo<T>`), no `Expression.Compile`, no `dynamic`. A `dotnet build` must stay free of
`IL2xxx`/`IL3xxx` warnings.

## Conventions

- File-scoped namespaces; `sealed` on non-inheritable classes; `readonly` fields; `_camelCase` private
  fields. Expression-bodied members for one-liners.
- Library code uses `.ConfigureAwait(false)` on awaits and `Async` suffix on async methods.
- Validate arguments up front and fail fast (`ArgumentException`/`ArgumentNullException.ThrowIfNull`).
  Rethrow inside `catch` on transaction rollback rather than wrapping.
- All public API needs XML doc comments, and **a missing one fails the build rather than warning**:
  `GenerateDocumentationFile` is on for every project and `TreatWarningsAsErrors` makes `CS1591` an
  error, since `WarningsNotAsErrors` lists only the four `NU19xx` audit codes. The split is
  `IsPackable` — `Directory.Build.targets` adds `CS1591` to `NoWarn` for every non-packable project,
  so the five test, example and benchmark projects owe no docs and are **silent**, while the shipping
  library owes all of them and cannot build without them.
- Package versions are centralized in `Directory.Packages.props` (Central Package Management); csproj
  files carry a bare `<PackageReference Include="..." />` with no version.
- New features need both a unit and an integration test.
- **New API that takes options takes them through an overload, never an inserted parameter** — every
  caller passing a trailing `CancellationToken` positionally would break. `IndexOptions`,
  `BlobWriteOptions`, `MigrationOptions` and `TransactionMode` all arrived this way. A bare `default` at
  the call site is **not** ambiguous — overload resolution prefers the candidate needing no
  default-argument substitution, so it binds to the token overload (compile-verified for all four);
  only a `null!` between two reference-type overloads is (`ExistsAsync<T>(null!)`, CS0121).
- Don't add AI-attribution trailers (`Co-Authored-By: Claude`, "Generated with Claude Code") to commits
  or PRs.
- Never auto-commit — stage and commit only when the user explicitly asks.

## Where to look first

- `src/LiteDocumentStore/Core/DocumentStore.cs` — the public surface: rents a connection per operation
  and delegates to `DocumentOperations`.
- `src/LiteDocumentStore/Core/DocumentOperations.cs` — where every document operation is actually
  implemented (shared by the store and by transactions).
- `src/LiteDocumentStore/Core/SqliteConnectionPool.cs` — connection lifetime, PRAGMA-once configuration,
  the `:memory:` guard, both budgets.
- `src/LiteDocumentStore/Core/DocumentStoreOptions.cs` — the options, `Validate()` and `Clone()`;
  `SqliteConnectionStringGuard.cs` + `SqlitePageSizeGuard.cs` are the two guards it and the pool run.
- `src/LiteDocumentStore/Core/SqlGenerator.cs` — the JSONB SQL contract; change SQL here, nowhere else.
- `src/LiteDocumentStore/Conventions/TableNamingConventions.cs` + `TableNameCollisionGuard.cs` — how a
  type becomes a table name, the deliberately non-injective fold, and the guard that makes a residual
  collision loud.
- `src/LiteDocumentStore/Query/DocumentQuery.cs` — the composable filter builder; validation and
  bound-value normalization live here.
- `src/LiteDocumentStore/Query/DocumentPatch.cs` — the field-level update builder; the JSON-text
  carve-outs for `bool`/`decimal`/wide `ulong` live here.
- `src/LiteDocumentStore/Indexing/IndexOptions.cs` + `IndexFilter.cs` — the index DDL options and the
  value-free partial-index filter. The auto-derived *name* lives elsewhere:
  `Core/DocumentOperations.cs`, where `IndexNameDigest` is the one owner of the digest all three
  `Generate*IndexName` methods append.
- `src/LiteDocumentStore/Migrations/MigrationRunner.cs` — the history table, the membership check under
  `BEGIN IMMEDIATE`, and the checksum comparison.
- `src/LiteDocumentStore/Core/SqliteCommandExtensions.cs` — the raw ADO.NET helpers that replaced Dapper.
- `src/LiteDocumentStore/Serialization/JsonHelper.cs` — the AOT-safe serialization funnel
  (`JsonTypeInfo<T>` + reflection fallback).
- `src/LiteDocumentStore/Serialization/JsonPathResolver.cs` — expression-to-JSON-path derivation; where
  an index learns the name the serializer actually writes.
- `src/LiteDocumentStore/Serialization/ValueBinder.cs` — where a query or patch value learns the shape
  the serializer actually writes at its path (string enums, converters), with the fallback.
- `src/LiteDocumentStore/Extensions/ServiceCollectionExtensions.cs` — how consumers wire it up.
- `examples/AotVerification/` — end-to-end AOT smoke test with a source-generated context; CI publishes
  it Native-AOT with warnings as errors and runs the binary.
- `examples/Examples/Program.cs` — the sample dispatcher; add a new sample to the array there.
- `docs/DESIGN-RATIONALE.md` — why any of the above is the way it is.
