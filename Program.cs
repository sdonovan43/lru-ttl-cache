using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace LruTtlCacheDemo;

// ============================================================================
// LruTtlCache<TKey, TValue>
//   * O(1) thread-safe LRU eviction (Dictionary + doubly linked list)
//   * Per-entry absolute TTL expiration (lazy on access + periodic sweeper)
//   * Pluggable clock so TTL behavior is deterministically unit-testable
//   * Optional background cleanup task (PeriodicTimer), disposed cleanly
//   * No external dependencies
// ============================================================================

internal sealed class LruTtlCache<TKey, TValue> : IDisposable where TKey : notnull
{
    private readonly object _gate = new();
    private readonly Dictionary<TKey, LinkedListNode<Entry>> _index;
    private readonly LinkedList<Entry> _order = new();          // First = MRU, Last = LRU
    private readonly Func<DateTimeOffset> _clock;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task? _cleanupTask;

    private long _hits, _misses, _evictions, _expired, _swept;

    public int Capacity { get; }
    public TimeSpan? DefaultTtl { get; }

    private sealed record Entry(TKey Key, TValue Value, DateTimeOffset? ExpiresAt)
    {
        public bool IsExpired(DateTimeOffset now) => ExpiresAt is { } e && now >= e;
    }

    public LruTtlCache(int capacity,
                       TimeSpan? defaultTtl = null,
                       TimeSpan? cleanupInterval = null,
                       Func<DateTimeOffset>? clock = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1, nameof(capacity));
        if (defaultTtl is { } d && d <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(defaultTtl), "Default TTL must be positive.");

        Capacity = capacity;
        DefaultTtl = defaultTtl;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _index = new Dictionary<TKey, LinkedListNode<Entry>>(capacity);

        if (cleanupInterval is { } interval && interval > TimeSpan.Zero)
            _cleanupTask = Task.Run(() => CleanupLoopAsync(interval));
    }

    public int Count { get { lock (_gate) return _index.Count; } }

    /// <summary>Look up a key; promotes it to most-recently-used. Expired entries are lazily removed.</summary>
    public bool TryGet(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        lock (_gate)
        {
            if (!_index.TryGetValue(key, out var node))
            {
                _misses++;
                value = default!;
                return false;
            }

            if (node.Value.IsExpired(_clock()))
            {
                _order.Remove(node);
                _index.Remove(key);
                _expired++;                    // expired-on-access counter
                _misses++;                     // an expired entry is also a miss
                value = default!;
                return false;
            }

            _order.Remove(node);               // promote to MRU
            _order.AddFirst(node);
            _hits++;
            value = node.Value.Value;
            return true;
        }
    }

    /// <summary>
    /// Insert or update a key. Returns the entry evicted to make room (null if nothing was evicted).
    /// </summary>
    public (TKey Key, TValue Value)? Set(TKey key, TValue value, TimeSpan? ttl = null)
    {
        var effective = ttl ?? DefaultTtl;
        if (effective is { } t && t <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(ttl), "TTL must be positive (null = never expires).");

        lock (_gate)
        {
            var now = _clock();

            if (_index.TryGetValue(key, out var existing))
            {
                // Replace in place, refresh TTL, promote to MRU.
                existing.Value = existing.Value with { Value = value, ExpiresAt = AbsoluteExpiry(effective, now) };
                _order.Remove(existing);
                _order.AddFirst(existing);
                return null;
            }

            (TKey Key, TValue Value)? evicted = null;
            if (_index.Count >= Capacity && _order.Last is { } lru)
            {
                _order.RemoveLast();
                _index.Remove(lru.Value.Key);
                _evictions++;
                evicted = (lru.Value.Key, lru.Value.Value);
            }

            var node = new LinkedListNode<Entry>(new Entry(key, value, AbsoluteExpiry(effective, now)));
            _order.AddFirst(node);
            _index[key] = node;
            return evicted;
        }
    }

    public bool Remove(TKey key)
    {
        lock (_gate)
        {
            if (!_index.TryGetValue(key, out var node)) return false;
            _order.Remove(node);
            _index.Remove(key);
            return true;
        }
    }

    /// <summary>Physically removes every expired entry; returns how many were removed.</summary>
    public int CleanupExpired()
    {
        lock (_gate)
        {
            var now = _clock();
            var expiredKeys = _order.Where(e => e.IsExpired(now)).Select(e => e.Key).ToList();
            foreach (var key in expiredKeys)
            {
                if (_index.TryGetValue(key, out var node))
                {
                    _order.Remove(node);
                    _index.Remove(key);
                }
                _swept++;
            }
            return expiredKeys.Count;
        }
    }

    public CacheStats Stats()
    {
        lock (_gate)
            return new CacheStats(_index.Count, Capacity, _hits, _misses, _evictions, _expired, _swept);
    }

    private async Task CleanupLoopAsync(TimeSpan interval)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token))
                CleanupExpired();
        }
        catch (OperationCanceledException)
        {
            // Expected on Dispose.
        }
    }

    private static DateTimeOffset? AbsoluteExpiry(TimeSpan? ttl, DateTimeOffset now) =>
        ttl is { } t ? now.Add(t) : null;

    public void Dispose()
    {
        _cts.Cancel();
        try { _cleanupTask?.Wait(TimeSpan.FromSeconds(2)); }
        catch (AggregateException) { /* cancellation may surface through the task */ }
        _cts.Dispose();
    }

    public readonly record struct CacheStats(int Count, int Capacity,
                                             long Hits, long Misses,
                                             long Evictions, long Expired, long Swept)
    {
        public double HitRatio => Hits + Misses == 0 ? 0d : (double)Hits / (Hits + Misses);
    }
}

// ============================================================================
// Program: unit-test style assertions, then an interactive CLI loop.
// ============================================================================

internal sealed class FakeClock
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
}

internal static class Program
{
    private static int _passed;
    private static readonly List<string> Failures = [];

    private static void Assert(bool condition, string testName)
    {
        if (condition) { _passed++; Console.WriteLine($"  [PASS] {testName}"); }
        else           { Failures.Add(testName); Console.WriteLine($"  [FAIL] {testName}"); }
    }

    private static int Main()
    {
        Console.WriteLine("== LRU+TTL cache self-tests ==");
        TestLruEvictionOrder();
        TestGetPromotesRecency();
        TestTtlExpiration();
        TestCleanupSweep();
        TestSetReplacesInPlaceAndRefreshesTtl();
        TestBackgroundCleanup();
        TestThreadSafety();

        Console.WriteLine($"== {_passed} passed, {Failures.Count} failed ==");
        if (Failures.Count > 0)
        {
            foreach (var f in Failures) Console.WriteLine($"  FAILED: {f}");
            return 1;
        }

        InteractiveLoop();
        return 0;
    }

    // ---------------------------------------------------------------- tests

    private static void TestLruEvictionOrder()
    {
        Console.WriteLine("- LRU eviction order");
        var clock = new FakeClock();
        using var cache = new LruTtlCache<string, int>(capacity: 3, clock: () => clock.Now);

        cache.Set("a", 1);
        cache.Set("b", 2);
        cache.Set("c", 3);

        var evicted = cache.Set("d", 4);               // 'a' is least recently used
        Assert(evicted is { Key: "a", Value: 1 }, "overflowing Set evicts least-recently-used key ('a')");
        Assert(!cache.TryGet("a", out _), "evicted key is no longer retrievable");
        Assert(cache.TryGet("c", out var cVal) && cVal == 3, "recently added key survives");
        Assert(cache.Count == 3, "count stays at capacity after eviction");
        Assert(cache.Stats().Evictions == 1, "eviction is counted in stats");
    }

    private static void TestGetPromotesRecency()
    {
        Console.WriteLine("- Get promotes recency");
        var clock = new FakeClock();
        using var cache = new LruTtlCache<string, int>(capacity: 3, clock: () => clock.Now);

        cache.Set("a", 1);
        cache.Set("b", 2);
        cache.Set("c", 3);
        cache.TryGet("a", out _);                      // 'a' becomes MRU, 'b' becomes LRU

        var evicted = cache.Set("d", 4);
        Assert(evicted is { Key: "b" }, "a recently read key is not evicted ('b' is, not 'a')");
        Assert(cache.TryGet("a", out _), "promoted key survives eviction");
    }

    private static void TestTtlExpiration()
    {
        Console.WriteLine("- TTL expiration");
        var clock = new FakeClock();
        using var cache = new LruTtlCache<string, int>(capacity: 10, clock: () => clock.Now);

        cache.Set("short", 1, TimeSpan.FromSeconds(5));
        cache.Set("long", 2, TimeSpan.FromSeconds(60));

        clock.Now = clock.Now.AddSeconds(4);
        Assert(cache.TryGet("short", out _), "entry is alive before its TTL elapses");

        clock.Now = clock.Now.AddSeconds(2);           // total 6s > 5s TTL
        Assert(!cache.TryGet("short", out _), "entry expires after its TTL elapses");
        Assert(cache.TryGet("long", out _), "sibling entry with a longer TTL is unaffected");

        var s = cache.Stats();
        Assert(s.Expired == 1, "expired-on-access is counted separately from plain misses");
        Assert(s.Misses == 1 && s.Hits == 2, "hit/miss accounting is exact");
    }

    private static void TestCleanupSweep()
    {
        Console.WriteLine("- Manual cleanup sweep");
        var clock = new FakeClock();
        using var cache = new LruTtlCache<string, int>(capacity: 10, clock: () => clock.Now);

        cache.Set("a", 1, TimeSpan.FromSeconds(1));
        cache.Set("b", 2, TimeSpan.FromSeconds(60));
        cache.Set("c", 3, TimeSpan.FromSeconds(1));

        clock.Now = clock.Now.AddSeconds(2);
        Assert(cache.CleanupExpired() == 2, "CleanupExpired removes exactly the expired entries");
        Assert(cache.Count == 1 && cache.TryGet("b", out _), "live entry survives the sweep");
        Assert(cache.Stats().Swept == 2, "swept counter tracks background/manual removals");
        Assert(cache.CleanupExpired() == 0, "CleanupExpired is idempotent");
    }

    private static void TestSetReplacesInPlaceAndRefreshesTtl()
    {
        Console.WriteLine("- Set replaces in place and refreshes TTL");
        var clock = new FakeClock();
        using var cache = new LruTtlCache<string, int>(capacity: 2, clock: () => clock.Now);

        cache.Set("a", 1);
        var evicted = cache.Set("a", 2);
        Assert(evicted is null, "updating an existing key does not evict anything");
        Assert(cache.Count == 1 && cache.TryGet("a", out var v) && v == 2, "update replaces the value in place");

        cache.Set("t", 1, TimeSpan.FromSeconds(5));
        clock.Now = clock.Now.AddSeconds(4);
        cache.Set("t", 2, TimeSpan.FromSeconds(5));    // re-Set refreshes the deadline
        clock.Now = clock.Now.AddSeconds(4);           // 8s after first write, 4s after refresh
        Assert(cache.TryGet("t", out _), "re-Set refreshes the TTL deadline");
    }

    private static void TestBackgroundCleanup()
    {
        Console.WriteLine("- Background cleanup task");
        using var cache = new LruTtlCache<string, int>(capacity: 10,
            defaultTtl: TimeSpan.FromMilliseconds(30),
            cleanupInterval: TimeSpan.FromMilliseconds(20));

        for (int i = 0; i < 5; i++) cache.Set($"k{i}", i);
        Assert(cache.Stats().Count == 5, "entries present before expiry");

        Thread.Sleep(300);                             // sweeper runs every 20ms; all TTLs dead
        Assert(cache.Stats().Swept == 5 && cache.Count == 0,
               "background sweeper physically removed all expired entries");
    }

    private static void TestThreadSafety()
    {
        Console.WriteLine("- Thread safety under concurrent load");
        const int capacity = 64, workers = 4, iters = 5_000;
        long getAttempts = 0;

        using var cache = new LruTtlCache<int, int>(capacity: capacity,
            defaultTtl: TimeSpan.FromMilliseconds(50),
            cleanupInterval: TimeSpan.FromMilliseconds(5));

        Parallel.For(0, workers, w =>
        {
            var rnd = new Random(w);
            for (int i = 0; i < iters; i++)
            {
                cache.Set(w * 10_000 + i % 200, i);    // working set (200/worker) > capacity -> churn
                if (rnd.Next(4) == 0)
                {
                    Interlocked.Increment(ref getAttempts);
                    cache.TryGet(rnd.Next(workers * 200), out _);
                }
            }
        });

        var s = cache.Stats();
        Assert(s.Count <= capacity, "count never exceeds capacity under concurrent load");
        Assert(s.Evictions > 0, "evictions occurred under concurrent load");
        Assert(s.Hits + s.Misses == getAttempts,
               "stats accounting is exact despite concurrent gets (no lost updates)");
        Assert(cache.Count == cache.Stats().Count, "Count and Stats agree while the sweeper runs");
    }

    // ------------------------------------------------------------- CLI mode

    private static void InteractiveLoop()
    {
        Console.WriteLine();
        Console.WriteLine("== Interactive mode (capacity 8, default TTL 60s, sweeper every 30s) ==");
        using var cache = new LruTtlCache<string, string>(
            capacity: 8,
            defaultTtl: TimeSpan.FromSeconds(60),
            cleanupInterval: TimeSpan.FromSeconds(30));

        PrintHelp();

        while (true)
        {
            Console.Write("lru> ");
            var line = Console.ReadLine();
            if (line is null) break;                   // stdin closed (EOF)

            var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (tokens.Length == 0) continue;

            try
            {
                switch (tokens[0].ToLowerInvariant())
                {
                    case "quit":
                    case "exit":
                    case "q":
                        return;

                    case "help":
                        PrintHelp();
                        break;

                    case "stats":
                        var st = cache.Stats();
                        Console.WriteLine($"  count={st.Count}/{st.Capacity}  hits={st.Hits}  misses={st.Misses}  " +
                                          $"evictions={st.Evictions}  expired={st.Expired}  swept={st.Swept}  " +
                                          $"hitRatio={st.HitRatio:P1}");
                        break;

                    case "get" when tokens.Length == 2:
                        if (cache.TryGet(tokens[1], out var value))
                            Console.WriteLine($"  HIT   {tokens[1]} = {value}");
                        else
                            Console.WriteLine($"  MISS  {tokens[1]}");
                        break;

                    case "set" when tokens.Length is >= 3 and <= 4:
                        TimeSpan? ttl = null;
                        if (tokens.Length == 4)
                        {
                            if (!double.TryParse(tokens[3], CultureInfo.InvariantCulture, out var secs) || secs <= 0)
                            {
                                Console.WriteLine("  TTL must be a positive number of seconds.");
                                break;
                            }
                            ttl = TimeSpan.FromSeconds(secs);
                        }
                        var evicted = cache.Set(tokens[1], tokens[2], ttl);
                        Console.Write($"  OK    set {tokens[1]} = {tokens[2]}");
                        if (ttl is { } t) Console.Write($" (ttl {t.TotalSeconds:0.#}s)");
                        Console.WriteLine(evicted is { } e ? $"   -> evicted '{e.Key}' (LRU)" : string.Empty);
                        break;

                    case "del" when tokens.Length == 2:
                        Console.WriteLine(cache.Remove(tokens[1])
                            ? $"  OK    removed {tokens[1]}"
                            : $"  MISS  {tokens[1]} not present");
                        break;

                    case "cleanup":
                        Console.WriteLine($"  swept {cache.CleanupExpired()} expired entries");
                        break;

                    default:
                        Console.WriteLine("  Unknown command - type 'help'.");
                        break;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  error: {ex.Message}");
            }
        }
    }

    private static void PrintHelp()
    {
        Console.WriteLine("  Commands:");
        Console.WriteLine("    set <key> <value> [ttlSeconds]   insert/update (default TTL 60s; ttl<=0 rejected)");
        Console.WriteLine("    get <key>                        read (promotes to most-recently-used)");
        Console.WriteLine("    del <key>                        remove a key");
        Console.WriteLine("    cleanup                          force a sweep of expired entries now");
        Console.WriteLine("    stats                            hits/misses/evictions/expired/swept + hit ratio");
        Console.WriteLine("    help                             this text");
        Console.WriteLine("    quit                             exit");
        Console.WriteLine("  Eviction demo: set 9+ distinct keys; capacity is 8, so the LRU key is evicted.");
    }
}
