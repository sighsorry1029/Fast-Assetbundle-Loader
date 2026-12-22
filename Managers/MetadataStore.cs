using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using FastAssetBundleLoader.Helpers;

namespace FastAssetBundleLoader.Managers;

internal sealed class MetadataStore
{
    private const string CachedBundleFileExtension = ".assetbundle";
    private const int FlushDelayMs = 60_000;

    private readonly string m_CachePath;
    private readonly Timer m_FlushTimer;
    private readonly string m_MetadataFilePath;
    private readonly string m_StreamHashesPath;
    private readonly Dictionary<string, string> m_StreamHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly int m_RetentionDays;
    private readonly object m_Lock = new();
    private readonly Dictionary<string, MetadataEntry> m_Metadata = new(StringComparer.OrdinalIgnoreCase);
    private bool m_IsDirty;

    public MetadataStore(string metadataFilePath, string cachePath, int retentionDays)
    {
        m_MetadataFilePath = metadataFilePath;
        m_StreamHashesPath = Path.Combine(cachePath, "stream-hashes-v1.tsv");
        m_CachePath = cachePath;
        m_RetentionDays = retentionDays;
        m_FlushTimer = new Timer(OnFlushTimer, null, Timeout.Infinite, Timeout.Infinite);

        Load();
        LoadStreamHashes();
        CleanupStaleEntries();

        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
    }

    public bool TryGetStreamHash(string fingerprint, [NotNullWhen(true)] out string? originalHash)
    {
        lock (m_Lock)
        {
            return m_StreamHashes.TryGetValue(fingerprint, out originalHash) && m_Metadata.ContainsKey(originalHash);
        }
    }

    public void RememberStreamHash(string fingerprint, string originalHash)
    {
        lock (m_Lock)
        {
            // The subsequent cache hit or completed job schedules the flush. Failed jobs
            // have no metadata and are excluded from both lookups and persistence.
            m_StreamHashes[fingerprint] = originalHash;
        }
    }

    public bool TryGetAndTouch(string originalHash, out bool shouldSkipCaching)
    {
        lock (m_Lock)
        {
            if (!m_Metadata.TryGetValue(originalHash, out var metadata))
            {
                shouldSkipCaching = false;
                return false;
            }

            metadata.LastAccessTimeUtc = DateTime.UtcNow;
            shouldSkipCaching = metadata.ShouldSkipCaching;
            MarkDirtyLocked();
            return true;
        }
    }

    public void SaveCached(string originalHash)
    {
        Save(originalHash, shouldSkipCaching: false);
    }

    public void SaveSkipped(string originalHash)
    {
        Save(originalHash, shouldSkipCaching: true);
    }

    private void Save(string originalHash, bool shouldSkipCaching)
    {
        lock (m_Lock)
        {
            m_Metadata[originalHash] = new MetadataEntry
            {
                LastAccessTimeUtc = DateTime.UtcNow,
                ShouldSkipCaching = shouldSkipCaching
            };
            MarkDirtyLocked();
        }
    }

    public void Delete(string originalHash)
    {
        lock (m_Lock)
        {
            if (!m_Metadata.Remove(originalHash))
            {
                return;
            }

            MarkDirtyLocked();
        }
    }

    public void Flush()
    {
        lock (m_Lock)
        {
            FlushDirtyLocked();
        }
    }

    private void Load()
    {
        if (!File.Exists(m_MetadataFilePath))
        {
            return;
        }

        var foundInvalidLine = false;
        foreach (var line in File.ReadAllLines(m_MetadataFilePath))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                foundInvalidLine = true;
                continue;
            }

            if (!TryParseLine(line, out var originalHash, out var metadata))
            {
                RuntimeHooks.Logger.LogWarning($"Ignoring invalid metadata line: {line}");
                foundInvalidLine = true;
                continue;
            }

            m_Metadata[originalHash] = metadata;
        }

        if (foundInvalidLine)
        {
            lock (m_Lock)
            {
                MarkDirtyLocked();
            }
        }
    }

    private void LoadStreamHashes()
    {
        if (!File.Exists(m_StreamHashesPath))
        {
            return;
        }

        try
        {
            var lines = File.ReadAllLines(m_StreamHashesPath);
            if (lines.Length == 0 || lines[0] != IndexChecksum(lines))
            {
                throw new InvalidDataException("Invalid stream index checksum.");
            }

            for (var i = 1; i < lines.Length; i++)
            {
                var fields = lines[i].Split('\t');
                if (fields.Length != 2 || !IsValidHash(fields[0]) || !IsValidHash(fields[1]))
                {
                    throw new InvalidDataException("Invalid stream index entry.");
                }

                if (m_Metadata.ContainsKey(fields[1]))
                {
                    m_StreamHashes.Add(fields[0], fields[1]);
                }
            }
        }
        catch (Exception ex)
        {
            m_StreamHashes.Clear();
            RuntimeHooks.Logger.LogWarning($"Ignoring unavailable stream index. {ex.Message}");
        }
    }

    private void CleanupStaleEntries()
    {
        var shouldSave = false;

        lock (m_Lock)
        {
            if (m_RetentionDays > 0)
            {
                var now = DateTime.UtcNow;
                var maximumRetentionDays = now.Ticks / TimeSpan.TicksPerDay;
                var cutoff = m_RetentionDays > maximumRetentionDays
                    ? DateTime.MinValue
                    : new DateTime(
                        now.Ticks - ((long)m_RetentionDays * TimeSpan.TicksPerDay),
                        DateTimeKind.Utc);
                foreach (var staleMetadata in m_Metadata.Where(pair => pair.Value.LastAccessTimeUtc < cutoff).ToArray())
                {
                    m_Metadata.Remove(staleMetadata.Key);
                    shouldSave = true;

                    if (!staleMetadata.Value.ShouldSkipCaching)
                    {
                        var cachedBundleFileName = GetCachedBundleFileName(staleMetadata.Key);
                        var path = Path.Combine(m_CachePath, cachedBundleFileName);
                        DeleteCacheFile(path, $"Deleting expired cache {cachedBundleFileName}");
                    }
                }
            }

            var knownBundles = new HashSet<string>(
                m_Metadata
                    .Where(pair => !pair.Value.ShouldSkipCaching)
                    .Select(pair => GetCachedBundleFileName(pair.Key)),
                StringComparer.OrdinalIgnoreCase);

            foreach (var bundlePath in Directory.EnumerateFiles(m_CachePath, "*.assetbundle", SearchOption.TopDirectoryOnly))
            {
                var fileName = Path.GetFileName(bundlePath);
                if (!IsOwnedCachedBundleFileName(fileName) || knownBundles.Contains(fileName))
                {
                    continue;
                }

                shouldSave = true;
                DeleteCacheFile(bundlePath, $"Deleting untracked cache {fileName}");
            }

            if (shouldSave)
            {
                WriteMetadataFileLocked();
                m_IsDirty = false;
            }
        }
    }

    private void MarkDirtyLocked()
    {
        if (m_IsDirty)
        {
            return;
        }

        m_IsDirty = true;
        m_FlushTimer.Change(FlushDelayMs, Timeout.Infinite);
    }

    private void OnFlushTimer(object? state)
    {
        try
        {
            Flush();
        }
        catch (Exception exception)
        {
            lock (m_Lock)
            {
                if (m_IsDirty)
                {
                    m_FlushTimer.Change(FlushDelayMs, Timeout.Infinite);
                }
            }

            RuntimeHooks.Logger.LogWarning(
                $"Failed to flush asset bundle metadata. Retrying in {FlushDelayMs / 1000} seconds.{Environment.NewLine}{exception}");
        }
    }

    private void FlushDirtyLocked()
    {
        if (!m_IsDirty)
        {
            return;
        }

        WriteMetadataFileLocked();
        m_IsDirty = false;
    }

    private void WriteMetadataFileLocked()
    {
        var lines = m_Metadata
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => SerializeLine(pair.Key, pair.Value))
            .ToArray();
        WriteLinesAtomically(m_MetadataFilePath, lines);

        if (m_StreamHashes.Count == 0)
        {
            return;
        }

        try
        {
            var index = m_StreamHashes
                .Where(pair => m_Metadata.ContainsKey(pair.Value))
                .Select(pair => pair.Key + "\t" + pair.Value)
                .Prepend(string.Empty)
                .ToArray();
            index[0] = IndexChecksum(index);
            WriteLinesAtomically(m_StreamHashesPath, index);
        }
        catch (Exception ex)
        {
            // The four-column metadata and cached bundles remain usable without this index.
            RuntimeHooks.Logger.LogWarning($"Failed to save stream index. {ex.Message}");
        }
    }

    private static string IndexChecksum(string[] lines)
    {
        // Detect damaged mappings even if both halves still look like valid hash strings.
        var payload = string.Join("\n", lines, 1, lines.Length - 1);
        using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(payload), writable: false);
        return HashingHelper.ComputeHash(bytes);
    }

    private static void WriteLinesAtomically(string path, string[] lines)
    {
        var temporaryPath = path + ".tmp";
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        FileHelper.TryDeleteFile(temporaryPath, out _);
        File.WriteAllLines(temporaryPath, lines, Encoding.UTF8);

        if (File.Exists(path))
        {
            File.Replace(temporaryPath, path, null);
        }
        else
        {
            File.Move(temporaryPath, path);
        }
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        try
        {
            Flush();
        }
        catch
        {
            // Ignore shutdown persistence failures.
        }
    }

    private static string SerializeLine(string originalHash, MetadataEntry metadata)
    {
        var cachedBundleFileName = metadata.ShouldSkipCaching
            ? string.Empty
            : GetCachedBundleFileName(originalHash);
        var encodedFileName = Convert.ToBase64String(Encoding.UTF8.GetBytes(cachedBundleFileName));
        return string.Join(
            "\t",
            originalHash,
            metadata.LastAccessTimeUtc.Ticks.ToString(),
            metadata.ShouldSkipCaching ? "1" : "0",
            encodedFileName);
    }

    private static bool TryParseLine(string line, out string originalHash, out MetadataEntry metadata)
    {
        originalHash = string.Empty;
        metadata = null!;

        var parts = line.Split('\t');
        if (parts.Length != 4 || !IsValidHash(parts[0]))
        {
            return false;
        }

        if (!long.TryParse(parts[1], out var ticks) ||
            ticks < DateTime.MinValue.Ticks ||
            ticks > DateTime.MaxValue.Ticks)
        {
            return false;
        }

        if (parts[2] != "0" && parts[2] != "1")
        {
            return false;
        }

        var shouldSkipCaching = parts[2] == "1";

        string cachedBundleFileName;
        try
        {
            cachedBundleFileName = Encoding.UTF8.GetString(Convert.FromBase64String(parts[3]));
        }
        catch (FormatException)
        {
            return false;
        }

        if (shouldSkipCaching)
        {
            if (cachedBundleFileName.Length != 0)
            {
                return false;
            }
        }
        else if (!IsExpectedCachedBundleFileName(parts[0], cachedBundleFileName))
        {
            return false;
        }

        originalHash = parts[0];
        metadata = new MetadataEntry
        {
            LastAccessTimeUtc = new DateTime(ticks, DateTimeKind.Utc),
            ShouldSkipCaching = shouldSkipCaching
        };

        return true;
    }

    private static bool IsExpectedCachedBundleFileName(string hash, string? fileName)
    {
        return IsValidHash(hash) &&
               string.Equals(fileName, GetCachedBundleFileName(hash), StringComparison.Ordinal);
    }

    private static string GetCachedBundleFileName(string hash) => hash + CachedBundleFileExtension;

    private static bool IsOwnedCachedBundleFileName(string fileName)
    {
        return fileName.Length == 32 + CachedBundleFileExtension.Length &&
               fileName.EndsWith(CachedBundleFileExtension, StringComparison.Ordinal) &&
               IsValidHash(fileName.Substring(0, 32));
    }

    private static bool IsValidHash(string? hash)
    {
        if (hash == null || hash.Length != 32)
        {
            return false;
        }

        foreach (var character in hash)
        {
            if ((character < '0' || character > '9') &&
                (character < 'A' || character > 'F') &&
                (character < 'a' || character > 'f'))
            {
                return false;
            }
        }

        return true;
    }

    private static void DeleteCacheFile(string path, string logMessage)
    {
        RuntimeHooks.Logger.LogInfo(logMessage);

        if (FileHelper.TryDeleteFile(path, out var exception))
        {
            return;
        }

        RuntimeHooks.Logger.LogWarning($"Failed to delete cache file \"{path}\".{Environment.NewLine}{exception}");
    }

    private sealed class MetadataEntry
    {
        public bool ShouldSkipCaching { get; set; }
        public DateTime LastAccessTimeUtc { get; set; }
    }
}
