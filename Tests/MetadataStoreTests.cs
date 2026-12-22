using System.Reflection;
using System.Text;
using FastAssetBundleLoader.Managers;
using Xunit;

namespace FastAssetBundleLoader.Tests;

public sealed class MetadataStoreTests
{
    private const string HashA = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string HashB = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
    private const string HashC = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC";
    private const string FingerprintA = "11111111111111111111111111111111";
    private const string FingerprintB = "22222222222222222222222222222222";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LoadsFourColumnRows(bool skipped)
    {
        using var cache = new TestCache();
        File.WriteAllText(cache.MetadataPath, Row(HashA, DateTime.UtcNow, skipped));
        var store = cache.Open();

        Assert.True(store.TryGetAndTouch(HashA.ToLowerInvariant(), out var shouldSkip));
        Assert.Equal(skipped, shouldSkip);
        store.Flush();

        var columns = Assert.Single(File.ReadAllLines(cache.MetadataPath)).Split('\t');
        Assert.Equal(4, columns.Length);
        Assert.Equal(HashA, columns[0]);
        Assert.Equal(skipped ? "" : HashA + ".assetbundle", Decode(columns[3]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsLegacyFiveColumnRowsAndPreservesValidNeighbors(bool skipped)
    {
        using var cache = new TestCache();
        File.WriteAllLines(cache.MetadataPath, new[]
        {
            Row(HashA, DateTime.UtcNow, skipped, legacy: true),
            Row(HashB, DateTime.UtcNow)
        });
        var legacyFile = cache.WriteFile(HashA + ".assetbundle");
        var currentFile = cache.WriteFile(HashB + ".assetbundle");

        var store = cache.Open();

        Assert.False(store.TryGetAndTouch(HashA, out _));
        Assert.True(store.TryGetAndTouch(HashB, out var shouldSkip));
        Assert.False(shouldSkip);
        Assert.False(File.Exists(legacyFile));
        Assert.True(File.Exists(currentFile));
        store.Flush();
        var columns = Assert.Single(File.ReadAllLines(cache.MetadataPath)).Split('\t');
        Assert.Equal(4, columns.Length);
        Assert.Equal(HashB, columns[0]);
    }

    [Fact]
    public void DropsMalformedRowsWithoutDroppingValidNeighborsOrDeletingTheirFiles()
    {
        using var cache = new TestCache();
        var now = DateTime.UtcNow;
        var good = Row(HashA, now);
        var bad = new[]
        {
            "",
            "too\tfew\tcolumns",
            Row("not-a-hash", now),
            Row(new string('Z', 32), now),
            Row(HashB, now).Replace(now.Ticks.ToString(), "-1"),
            Row(HashB, now).Replace(now.Ticks.ToString(), (DateTime.MaxValue.Ticks + 1).ToString()),
            $"{HashB}\t{now.Ticks}\t2\t",
            $"{HashB}\t{now.Ticks}\t0\t!!!",
            $"{HashB}\t{now.Ticks}\t0\t{Encode("../outside.assetbundle")}",
            $"{HashB}\t{now.Ticks}\t0\t{Encode(HashC + ".assetbundle")}",
            $"{HashB}\t{now.Ticks}\t1\t{Encode(HashB + ".assetbundle")}",
            good + "\textra\tcolumns"
        };
        File.WriteAllLines(cache.MetadataPath, bad.Prepend(good));
        var knownFile = cache.WriteFile(HashA + ".assetbundle");
        var foreignFile = cache.WriteFile("outside.assetbundle");
        var store = cache.Open();

        Assert.True(store.TryGetAndTouch(HashA, out var skipped));
        Assert.False(skipped);
        Assert.False(store.TryGetAndTouch(HashB, out _));
        Assert.False(store.TryGetAndTouch(HashC, out _));
        store.Flush();

        Assert.Single(File.ReadAllLines(cache.MetadataPath));
        Assert.True(File.Exists(knownFile));
        Assert.True(File.Exists(foreignFile));
    }

    [Fact]
    public void FlushRoundTripsCachedAndSkippedEntriesAndReplacesAnExistingFile()
    {
        using var cache = new TestCache();
        var store = cache.Open();
        store.SaveSkipped(HashB);
        store.SaveCached(HashA);
        store.Flush();
        var initialRows = File.ReadAllLines(cache.MetadataPath);
        Assert.Equal(new[] { HashA, HashB }, initialRows.Select(row => row.Split('\t')[0]));
        Assert.All(initialRows, row => Assert.Equal(4, row.Split('\t').Length));
        Assert.False(File.Exists(cache.MetadataPath + ".tmp"));

        store.Delete(HashB);
        store.SaveSkipped(HashC);
        store.Flush();
        var reloaded = cache.Open();

        Assert.True(reloaded.TryGetAndTouch(HashA, out var cachedSkip));
        Assert.False(cachedSkip);
        Assert.False(reloaded.TryGetAndTouch(HashB, out _));
        Assert.True(reloaded.TryGetAndTouch(HashC, out var skipped));
        Assert.True(skipped);
        Assert.False(File.Exists(cache.MetadataPath + ".tmp"));
    }

    [Fact]
    public void LearnsStreamHashesFromExistingCachedAndSkippedRowsAcrossReopen()
    {
        using var cache = new TestCache();
        File.WriteAllLines(cache.MetadataPath, new[] { Row(HashA, DateTime.UtcNow), Row(HashB, DateTime.UtcNow, skipped: true) });
        var store = cache.Open();
        Assert.False(store.TryGetStreamHash(FingerprintA, out _));
        store.RememberStreamHash(FingerprintA, HashA);
        Assert.True(store.TryGetAndTouch(HashA, out _));
        store.RememberStreamHash(FingerprintB, HashB);
        Assert.True(store.TryGetAndTouch(HashB, out _));
        store.Flush();

        var reopened = cache.Open();
        Assert.True(reopened.TryGetStreamHash(FingerprintA, out var cached));
        Assert.Equal(HashA, cached);
        Assert.True(reopened.TryGetAndTouch(cached, out var cachedSkip));
        Assert.False(cachedSkip);
        Assert.True(reopened.TryGetStreamHash(FingerprintB, out var skipped));
        Assert.Equal(HashB, skipped);
        Assert.True(reopened.TryGetAndTouch(skipped, out var shouldSkip));
        Assert.True(shouldSkip);
        Assert.All(File.ReadAllLines(cache.MetadataPath), row => Assert.Equal(4, row.Split('\t').Length));
    }

    [Fact]
    public void ExcludesPendingAndDeletedStreamHashesFromLookupsAndDisk()
    {
        using var cache = new TestCache();
        var store = cache.Open();
        store.RememberStreamHash(FingerprintA, HashA);
        store.RememberStreamHash(FingerprintB, HashB);
        store.SaveSkipped(HashB);
        store.Flush();
        Assert.False(store.TryGetStreamHash(FingerprintA, out _));
        Assert.DoesNotContain(FingerprintA, File.ReadAllText(cache.StreamHashesPath));

        store.SaveCached(HashA);
        store.Flush();
        Assert.True(store.TryGetStreamHash(FingerprintA, out _));
        Assert.Contains(FingerprintA, File.ReadAllText(cache.StreamHashesPath));
        store.Delete(HashA);
        Assert.False(store.TryGetStreamHash(FingerprintA, out _));
        store.Flush();
        Assert.DoesNotContain(FingerprintA, File.ReadAllText(cache.StreamHashesPath));
        var reopened = cache.Open();
        Assert.False(reopened.TryGetStreamHash(FingerprintA, out _));
        Assert.True(reopened.TryGetStreamHash(FingerprintB, out _));
    }

    [Fact]
    public void ExpirationRemovesOnlyTheStaleStreamMapping()
    {
        using var cache = new TestCache();
        var store = cache.Open();
        store.RememberStreamHash(FingerprintA, HashA);
        store.SaveCached(HashA);
        store.RememberStreamHash(FingerprintB, HashB);
        store.SaveCached(HashB);
        store.Flush();
        File.WriteAllLines(cache.MetadataPath, new[] { Row(HashA, DateTime.UtcNow.AddDays(-30)), Row(HashB, DateTime.UtcNow) });

        var reopened = cache.Open(retentionDays: 7);
        Assert.False(reopened.TryGetStreamHash(FingerprintA, out _));
        Assert.DoesNotContain(FingerprintA, File.ReadAllText(cache.StreamHashesPath));
        Assert.True(reopened.TryGetStreamHash(FingerprintB, out var live));
        Assert.Equal(HashB, live);
    }

    [Fact]
    public void RejectsDamagedMappingEvenWhenItPointsToAnotherKnownHash()
    {
        using var cache = new TestCache();
        var store = cache.Open();
        store.RememberStreamHash(FingerprintA, HashA);
        store.SaveCached(HashA);
        store.SaveSkipped(HashB);
        store.Flush();
        var index = File.ReadAllText(cache.StreamHashesPath);
        Assert.Contains($"{FingerprintA}\t{HashA}", index);
        File.WriteAllText(cache.StreamHashesPath, index.Replace(HashA, HashB));

        var reopened = cache.Open();
        Assert.False(reopened.TryGetStreamHash(FingerprintA, out _));
        Assert.True(reopened.TryGetAndTouch(HashA, out var cachedSkip));
        Assert.False(cachedSkip);
        Assert.True(reopened.TryGetAndTouch(HashB, out var skipped));
        Assert.True(skipped);
    }

    [Fact]
    public void UnwritableStreamIndexDoesNotBlockMetadataPersistence()
    {
        using var cache = new TestCache();
        Directory.CreateDirectory(cache.StreamHashesPath);
        var store = cache.Open();
        store.RememberStreamHash(FingerprintA, HashA);
        store.SaveCached(HashA);
        var bundle = cache.WriteFile(HashA + ".assetbundle");
        store.Flush();

        var reopened = cache.Open();
        Assert.False(reopened.TryGetStreamHash(FingerprintA, out _));
        Assert.True(reopened.TryGetAndTouch(HashA, out var shouldSkip));
        Assert.False(shouldSkip);
        Assert.True(File.Exists(bundle));
    }

    [Fact]
    public void CleanupDeletesOnlyExpiredOrUntrackedOwnedNamesAtCacheRoot()
    {
        using var cache = new TestCache();
        File.WriteAllLines(cache.MetadataPath, new[]
        {
            Row(HashA, DateTime.UtcNow.AddDays(-30)),
            Row(HashB, DateTime.UtcNow)
        });
        var expired = cache.WriteFile(HashA + ".assetbundle");
        var current = cache.WriteFile(HashB + ".assetbundle");
        var untracked = cache.WriteFile(HashC + ".assetbundle");
        var foreign = cache.WriteFile("mod-original.assetbundle");
        var invalidHash = cache.WriteFile(new string('Z', 32) + ".assetbundle");
        var otherExtension = cache.WriteFile(HashC + ".txt");
        var nested = cache.WriteFile("nested/" + HashC + ".assetbundle");

        var store = cache.Open(retentionDays: 7);

        Assert.False(File.Exists(expired));
        Assert.False(File.Exists(untracked));
        foreach (var kept in new[] { current, foreign, invalidHash, otherExtension, nested })
            Assert.True(File.Exists(kept), kept);
        Assert.False(store.TryGetAndTouch(HashA, out _));
        Assert.True(store.TryGetAndTouch(HashB, out _));
    }

    [Fact]
    public void ZeroRetentionPreservesOldEntriesButStillRemovesUntrackedOwnedFiles()
    {
        using var cache = new TestCache();
        File.WriteAllText(cache.MetadataPath, Row(HashA, DateTime.MinValue));
        var known = cache.WriteFile(HashA + ".assetbundle");
        var untracked = cache.WriteFile(HashB + ".assetbundle");

        var store = cache.Open(retentionDays: 0);

        Assert.True(File.Exists(known));
        Assert.False(File.Exists(untracked));
        Assert.True(store.TryGetAndTouch(HashA, out _));
    }

    private static string Row(string hash, DateTime time, bool skipped = false, bool legacy = false)
    {
        var fields = new List<string> { hash, time.Ticks.ToString(), skipped ? "1" : "0" };
        if (legacy)
            fields.Add("legacy-field");
        fields.Add(Encode(skipped ? "" : hash + ".assetbundle"));
        return string.Join('\t', fields);
    }

    private static string Encode(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
    private static string Decode(string value) => Encoding.UTF8.GetString(Convert.FromBase64String(value));

    private sealed class TestCache : IDisposable
    {
        private readonly List<MetadataStore> stores = new();
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "FastAssetBundleLoader.Tests", Guid.NewGuid().ToString("N"));
        public string MetadataPath => Path.Combine(Root, "metadata.tsv");
        public string StreamHashesPath => Path.Combine(Root, "stream-hashes-v1.tsv");

        public TestCache() => Directory.CreateDirectory(Root);

        public MetadataStore Open(int retentionDays = 0)
        {
            var store = new MetadataStore(MetadataPath, Root, retentionDays);
            stores.Add(store);
            return store;
        }

        public string WriteFile(string relativePath)
        {
            var path = Path.Combine(Root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "test data");
            return path;
        }

        public void Dispose()
        {
            // The production store lives until process exit and has no Dispose API.
            // Reflection is confined to test cleanup so timers cannot outlive these temporary files.
            foreach (var store in stores)
            {
                var timer = (Timer)typeof(MetadataStore).GetField("m_FlushTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
                timer.DisposeAsync().AsTask().GetAwaiter().GetResult();
                var method = typeof(MetadataStore).GetMethod("OnProcessExit", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var handler = (EventHandler)method.CreateDelegate(typeof(EventHandler), store);
                AppDomain.CurrentDomain.ProcessExit -= handler;
            }
            var allowedRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "FastAssetBundleLoader.Tests")) + Path.DirectorySeparatorChar;
            var target = Path.GetFullPath(Root);
            if (!target.StartsWith(allowedRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Test cleanup escaped its temporary directory.");
            Directory.Delete(target, recursive: true);
        }
    }
}
