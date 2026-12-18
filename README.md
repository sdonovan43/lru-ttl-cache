# LruTtlCache — thread-safe in-memory LRU cache with TTL (.NET 10)

Single-file console app (`Program.cs`) containing:

- **`LruTtlCache<TKey, TValue>`** — O(1) LRU eviction (dictionary + linked list), per-entry TTL with
  lazy expiration on access plus a background `PeriodicTimer` sweeper, injectable clock, exact
  hit/miss/eviction/expired/swept stats. No external packages.
- **Self-tests** — unit-test style assertions run automatically at startup (exit code 1 on failure).
- **Interactive CLI** — `set`, `get`, `del`, `cleanup`, `stats`, `help`, `quit`.

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download) — verified with **10.0.405** (`dotnet --version` should print 10.x)
- VS Code with the **C# Dev Kit** extension (`ms-dotnettools.csdevkit`) — VS Code will prompt you
  to install it when the folder is opened (see `.vscode/extensions.json`)

## Run

Open the `lru-ttl-cache` folder in VS Code (*File → Open Folder*), then:

| Action | How |
|---|---|
| Build | `Ctrl+Shift+B` (default build task: `dotnet build`) |
| Run without debugging | `Ctrl+F5`, or terminal: `dotnet run` |
| Debug with breakpoints | `F5` → *Launch LruTtlCache (F5)* |
| Replay the scripted session | `F5` → *Launch with smoke-input.txt piped* |

From a terminal anywhere:

```
cd lru-ttl-cache
dotnet run                          # interactive CLI
type smoke-input.txt | dotnet run   # Windows scripted demo (eviction demo included)
```

> The self-tests run first every time; the CLI only starts if all assertions pass.
> Exit code is `1` if any test fails, `0` otherwise.

## Try it

```
lru> set a 1
lru> set b 2 5          # 5-second TTL
lru> get a
lru> stats              # hits/misses/evictions/expired/swept + hit ratio
lru> cleanup            # force an expired-entry sweep now
```

Capacity is 8 — set 9+ distinct keys and the least-recently-used key is evicted (named in the output).

## Self-tests

25 assertions across 7 groups run at startup (verified passing on .NET 10.0.405):

| Group | What it proves |
|---|---|
| LRU eviction order | Overflowing `Set` evicts the least-recently-used key; count stays at capacity |
| Get promotes recency | A recently read key survives eviction that would otherwise remove it |
| TTL expiration | Entries expire after their TTL (deterministic via injected `FakeClock`); expired-on-access is counted separately |
| Manual cleanup sweep | `CleanupExpired()` removes exactly the expired entries and is idempotent |
| Set replaces in place | Update refreshes the TTL and never evicts |
| Background cleanup task | The `PeriodicTimer` sweeper physically removes expired entries |
| Thread safety | Concurrent load never exceeds capacity; stats accounting has no lost updates |

## CLI commands

| Command | Effect |
|---|---|
| `set <key> <value> [ttlSeconds]` | Insert or update. Omitted TTL uses the default (60s); `ttl <= 0` is rejected |
| `get <key>` | Read; promotes the key to most-recently-used |
| `del <key>` | Remove a key |
| `cleanup` | Force a sweep of expired entries now |
| `stats` | hits / misses / evictions / expired / swept + hit ratio |
| `help` | Show the command list |
| `quit` | Exit (EOF also exits, so piping input works) |

## Stats semantics

- **hits / misses** — every `Get` is exactly one of the two; an access to an expired entry counts
  as a miss *and* increments `expired`.
- **evictions** — entries dropped to make room (capacity pressure).
- **expired** — entries observed as expired on access (removed lazily at that moment).
- **swept** — entries physically removed by `cleanup` / the background sweeper.

## Design notes

- O(1) operations: `Dictionary<TKey, LinkedListNode<Entry>>` + `LinkedList<Entry>` (head = MRU, tail = LRU), all under a single lock.
- TTL is stored as an absolute deadline and enforced lazily on access, plus physically by the sweeper.
- The clock is injectable (`Func<DateTimeOffset>`), which makes TTL tests deterministic.
- `Set` returns the evicted entry so callers can name the evicted key.
- `ttl: null` means "use the default TTL"; there is no never-expire sentinel (possible future overload).

## Project layout

```
lru-ttl-cache/
├── Program.cs              # cache + self-tests + CLI (the whole app)
├── LruTtlCache.csproj      # net10.0, no package references
├── LruTtlCache.sln         # optional; also opens in Visual Studio
├── smoke-input.txt         # scripted CLI session for piping
├── .gitignore
└── .vscode/
    ├── launch.json         # F5 configs (plain + piped stdin)
    ├── tasks.json          # build (default) and run tasks
    ├── settings.json       # default project for the C# tools
    └── extensions.json     # C# Dev Kit recommendation
```
