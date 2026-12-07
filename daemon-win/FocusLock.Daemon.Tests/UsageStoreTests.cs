using FocusLock.Daemon.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace FocusLock.Daemon.Tests;

/// <summary>
/// Unit tests for <see cref="UsageStore"/>. Each test uses a private temp DB
/// path so parallel test runs stay isolated.
/// </summary>
public sealed class UsageStoreTests : IDisposable
{
    private readonly string _dbPath;

    public UsageStoreTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(),
            "UsageStoreTest_" + Guid.NewGuid().ToString("N") + ".db");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { /* best effort */ }
    }

    private UsageStore NewStore() => new(_dbPath, NullLogger<UsageStore>.Instance);

    [Fact]
    public void RunMigrations_OnEmptyDb_CreatesTablesAndIndex()
    {
        using (var store = NewStore()) store.RunMigrations();

        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT name FROM sqlite_master WHERE type IN ('table','index')";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) names.Add(reader.GetString(0));

        Assert.Contains("usage_samples", names);
        Assert.Contains("usage_meta",    names);
        Assert.Contains("idx_usage_day", names);
    }

    [Fact]
    public void UpsertSample_IdempotentOnPk_SumsSeconds()
    {
        using var store = NewStore();
        store.RunMigrations();

        store.UpsertSample("2026-07-20", "", "chrome.exe", "Chrome", seconds: 60, inFocusSeconds: 40, outFocusSeconds: 20);
        store.UpsertSample("2026-07-20", "", "chrome.exe", "Chrome", seconds: 30, inFocusSeconds: 20, outFocusSeconds: 10);
        // Different bundle_id → separate row.
        store.UpsertSample("2026-07-20", "", "code.exe",   "VS Code", seconds: 100, inFocusSeconds: 100, outFocusSeconds: 0);

        var rows = store.QueryRange("2026-07-20", "2026-07-20", topN: null, includeApps: null);
        Assert.Equal(2, rows.Count);

        var chrome = rows.Single(r => r.BundleId == "chrome.exe");
        Assert.Equal(90, chrome.Seconds);
        Assert.Equal(60, chrome.InFocusSeconds);
        Assert.Equal(30, chrome.OutFocusSeconds);
    }

    [Fact]
    public void QueryRange_RespectsRangeTopNAndIncludeApps()
    {
        using var store = NewStore();
        store.RunMigrations();

        store.UpsertSample("2026-07-18", "", "chrome.exe", "Chrome",  100, 100, 0);
        store.UpsertSample("2026-07-19", "", "code.exe",   "VS Code", 200, 200, 0);
        store.UpsertSample("2026-07-19", "", "slack.exe",  "Slack",    50,   0, 50);
        store.UpsertSample("2026-07-20", "", "chrome.exe", "Chrome",   30,  30, 0);

        // Date range: only 2026-07-19 rows.
        var justOneDay = store.QueryRange("2026-07-19", "2026-07-19", topN: null, includeApps: null);
        Assert.Equal(2, justOneDay.Count);
        Assert.Contains(justOneDay, r => r.BundleId == "code.exe");
        Assert.Contains(justOneDay, r => r.BundleId == "slack.exe");

        // topN = 1 across the full range: highest-total-seconds APP wins, and
        // every row for that app in the range is returned (code.exe totals
        // 200s and appears on one day, so one row).
        var topOne = store.QueryRange("2026-07-18", "2026-07-20", topN: 1, includeApps: null);
        Assert.Single(topOne);
        Assert.Equal("code.exe", topOne[0].BundleId);

        // include_apps filter: only chrome rows.
        var chromeOnly = store.QueryRange("2026-07-18", "2026-07-20", topN: null, includeApps: new[] { "chrome.exe" });
        Assert.Equal(2, chromeOnly.Count);
        Assert.All(chromeOnly, r => Assert.Equal("chrome.exe", r.BundleId));
    }

    [Fact]
    public void QueryRange_TopN_ReturnsEveryDayForEachTopApp()
    {
        // Regression for #652: topN must scope to top-N bundle_ids (by total
        // seconds across range), not top-N (day, bundle_id) rows. Chrome runs
        // 3h/day and Slack 1h/day for 7 days. With topN=2 we expect 14 rows
        // (2 apps × 7 days), not 2 rows.
        using var store = NewStore();
        store.RunMigrations();

        var days = new[]
        {
            "2026-07-20", "2026-07-21", "2026-07-22", "2026-07-23",
            "2026-07-24", "2026-07-25", "2026-07-26",
        };
        foreach (var d in days)
        {
            store.UpsertSample(d, "", "chrome.exe", "Chrome", 10800, 10800, 0); // 3h/day
            store.UpsertSample(d, "", "slack.exe",  "Slack",   3600,  3600, 0); // 1h/day
            store.UpsertSample(d, "", "notepad.exe","Notepad",   60,    60, 0); // noise
        }

        var rows = store.QueryRange(days[0], days[^1], topN: 2, includeApps: null);
        // 2 top apps × 7 days = 14 rows (notepad excluded).
        Assert.Equal(14, rows.Count);
        var distinctApps = rows.Select(r => r.BundleId).Distinct().ToList();
        Assert.Equal(2, distinctApps.Count);
        Assert.Contains("chrome.exe", distinctApps);
        Assert.Contains("slack.exe",  distinctApps);
        // Every day is represented for each top app.
        var chromeDays = rows.Where(r => r.BundleId == "chrome.exe").Select(r => r.Day).Distinct().Count();
        var slackDays  = rows.Where(r => r.BundleId == "slack.exe" ).Select(r => r.Day).Distinct().Count();
        Assert.Equal(7, chromeDays);
        Assert.Equal(7, slackDays);
    }

    [Fact]
    public void PruneOlderThan_DeletesMatchingRowsAndReturnsCount()
    {
        using var store = NewStore();
        store.RunMigrations();

        store.UpsertSample("2026-07-10", "", "chrome.exe", "Chrome", 10, 10, 0);
        store.UpsertSample("2026-07-15", "", "chrome.exe", "Chrome", 20, 20, 0);
        store.UpsertSample("2026-07-20", "", "chrome.exe", "Chrome", 30, 30, 0);

        var pruned = store.PruneOlderThan("2026-07-16");
        Assert.Equal(2, pruned);

        var remaining = store.QueryRange("2026-07-01", "2026-08-01", topN: null, includeApps: null);
        Assert.Single(remaining);
        Assert.Equal("2026-07-20", remaining[0].Day);

        // Second prune at the same cutoff: no rows to delete.
        Assert.Equal(0, store.PruneOlderThan("2026-07-16"));
    }

    [Fact]
    public void Meta_SetAndGet_RoundTrips_ReplaceSemantics()
    {
        using var store = NewStore();
        store.RunMigrations();

        Assert.Null(store.GetMeta("nope"));

        store.SetMeta("k1", "v1");
        Assert.Equal("v1", store.GetMeta("k1"));

        // INSERT OR REPLACE — second write overrides.
        store.SetMeta("k1", "v2");
        Assert.Equal("v2", store.GetMeta("k1"));

        // SeedMeta uses INSERT OR IGNORE — must NOT clobber a mutated value.
        store.SeedMeta(retentionDays: "365", sampleRateSeconds: 10, enabledAtUtc: "seed-ts");
        store.SetMeta("retention_days", "30");
        store.SeedMeta(retentionDays: "365", sampleRateSeconds: 10, enabledAtUtc: "later-ts");
        Assert.Equal("30", store.GetMeta("retention_days"));
    }
}
