using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace LocalThemeExtractor
{
    /// <summary>
    /// Tracks per-item extraction failures in a persistent JSON file.
    /// Three tiers are kept for compatibility with the original behavior:
    /// count &lt; 3 uses normal detection, count 3-5 uses the tail fallback,
    /// and count 6+ is skipped until its cooldown expires.
    /// </summary>
    internal class FailureTracker
    {
        private const string FileName = "lte-failures.json";
        private static readonly TimeSpan DefaultBlacklistCooldown = TimeSpan.FromDays(7);

        private readonly string _filePath;
        private readonly int _maxRetries;
        private readonly TimeSpan _blacklistCooldown;
        private readonly Func<DateTime> _utcNow;
        private readonly Action<string> _warn;
        private readonly ConcurrentDictionary<string, FailureEntry> _failures;
        private readonly object _saveLock = new object();
        private readonly object _persistenceLock;
        private bool _migrationPending;
        private static readonly ConcurrentDictionary<string, object> PersistenceLocks =
            new ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        public FailureTracker(
            int maxRetries = 3,
            string dataPath = null,
            TimeSpan? blacklistCooldown = null,
            Func<DateTime> utcNow = null,
            Action<string> warn = null)
        {
            _maxRetries = Math.Max(1, maxRetries);
            _blacklistCooldown = blacklistCooldown ?? DefaultBlacklistCooldown;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
            _warn = warn;

            string root = string.IsNullOrWhiteSpace(dataPath) ? "/config/data" : dataPath;
            _filePath = Path.Combine(root, FileName);
            string lockKey;
            try { lockKey = Path.GetFullPath(_filePath); }
            catch { lockKey = _filePath; }
            _persistenceLock = PersistenceLocks.GetOrAdd(lockKey, _ => new object());
            _failures = Load();
            if (_migrationPending) PersistMigration();
        }

        /// <summary>
        /// count 6+ is temporarily skipped. An expired cooldown or a changed
        /// source identity allows the item to be tried again.
        /// </summary>
        public bool IsBlacklisted(string key, string sourceIdentity = null)
        {
            lock (_saveLock)
            {
                if (!_failures.TryGetValue(key, out FailureEntry entry)) return false;
                if (entry.Count < _maxRetries * 2) return false;
                if (HasSourceChanged(entry, sourceIdentity)) return false;

                return _utcNow() < entry.LastFailureUtc + _blacklistCooldown;
            }
        }

        /// <summary>count 3-5 uses the last-30-seconds fallback.</summary>
        public bool ShouldFallbackExtract(string key, string sourceIdentity = null)
        {
            lock (_saveLock)
            {
                if (!_failures.TryGetValue(key, out FailureEntry entry)) return false;
                if (HasSourceChanged(entry, sourceIdentity)) return false;
                return entry.Count >= _maxRetries && entry.Count < _maxRetries * 2;
            }
        }

        /// <summary>Record a failure and return the new failure count.</summary>
        public int RecordFailure(
            string key,
            string errorCategory = null,
            string sourceIdentity = null)
        {
            int count = 0;
            lock (_saveLock)
            {
                WithPersistenceLock(() =>
                {
                    FailureEntry entry;
                    if (!_failures.TryGetValue(key, out entry) || HasSourceChanged(entry, sourceIdentity))
                    {
                        entry = new FailureEntry();
                    }

                    entry.Count++;
                    entry.LastFailureUtc = _utcNow();
                    entry.ErrorCategory = errorCategory ?? "unknown";
                    entry.SourceIdentity = NormalizeSourceIdentity(sourceIdentity);
                    _failures[key] = entry;
                    count = entry.Count;
                    return true;
                });
            }
            return count;
        }

        /// <summary>Clear failure record on success.</summary>
        public void RecordSuccess(string key)
        {
            lock (_saveLock)
            {
                if (!_failures.ContainsKey(key)) return;
                WithPersistenceLock(() => _failures.TryRemove(key, out _));
            }
        }

        /// <summary>Clear one record and return whether it existed.</summary>
        public bool Reset(string key)
        {
            bool removed = false;
            lock (_saveLock)
            {
                if (!_failures.ContainsKey(key)) return false;
                WithPersistenceLock(() => removed = _failures.TryRemove(key, out _));
            }
            return removed;
        }

        /// <summary>Clear all records and return how many were removed.</summary>
        public int ResetAll()
        {
            int count = 0;
            lock (_saveLock)
            {
                WithPersistenceLock(() =>
                {
                    count = _failures.Count;
                    _failures.Clear();
                    return count > 0;
                });
            }
            return count;
        }

        private bool HasSourceChanged(FailureEntry entry, string sourceIdentity)
        {
            string normalized = NormalizeSourceIdentity(sourceIdentity);
            return !string.IsNullOrEmpty(normalized)
                && !string.IsNullOrEmpty(entry.SourceIdentity)
                && !string.Equals(entry.SourceIdentity, normalized, StringComparison.Ordinal);
        }

        private static string NormalizeSourceIdentity(string sourceIdentity)
        {
            if (string.IsNullOrEmpty(sourceIdentity)) return null;
            if (sourceIdentity.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                return sourceIdentity.ToLowerInvariant();

            using (SHA256 sha256 = SHA256.Create())
            {
                byte[] bytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(sourceIdentity));
                var builder = new StringBuilder("sha256:", bytes.Length * 2 + 7);
                foreach (byte value in bytes)
                    builder.Append(value.ToString("x2", CultureInfo.InvariantCulture));
                return builder.ToString();
            }
        }

        // The parser accepts both the current JSON array and the legacy one
        // object per line format used by earlier releases.
        private ConcurrentDictionary<string, FailureEntry> Load()
        {
            var result = new ConcurrentDictionary<string, FailureEntry>();
            if (!File.Exists(_filePath)) return result;

            try
            {
                string contents = File.ReadAllText(_filePath);
                foreach (string entry in ExtractJsonObjects(contents))
                {
                    string key = ReadJsonString(entry, "key");
                    Match countMatch = Regex.Match(entry, "\\\"count\\\"\\s*:\\s*(\\d+)");
                    if (string.IsNullOrEmpty(key) || !countMatch.Success) continue;

                    DateTime lastFailure = _utcNow();
                    bool hasValidTimestamp = false;
                    string timestamp = ReadJsonString(entry, "lastFailureUtc");
                    string errorCategory = ReadJsonString(entry, "errorCategory");
                    if (!string.IsNullOrEmpty(timestamp))
                    {
                        DateTime parsed;
                        if (DateTime.TryParse(
                            timestamp,
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.RoundtripKind,
                            out parsed))
                        {
                            lastFailure = parsed.ToUniversalTime();
                            hasValidTimestamp = true;
                        }
                    }
                    bool isLegacy = string.IsNullOrEmpty(errorCategory)
                        || string.Equals(errorCategory, "legacy", StringComparison.OrdinalIgnoreCase);
                    if (!hasValidTimestamp || isLegacy)
                    {
                        lastFailure = _utcNow();
                        errorCategory = "legacy-migrated";
                        _migrationPending = true;
                    }

                    result[key] = new FailureEntry
                    {
                        Count = int.Parse(countMatch.Groups[1].Value, CultureInfo.InvariantCulture),
                        LastFailureUtc = lastFailure,
                        ErrorCategory = errorCategory ?? "legacy",
                        SourceIdentity = NormalizeSourceIdentity(ReadJsonString(entry, "sourceIdentity"))
                    };
                }
            }
            catch (Exception ex)
            {
                Warn("无法读取失败记录，将从空记录开始: " + ex.Message);
            }
            return result;
        }

        private bool WithPersistenceLock(Func<bool> mutation)
        {
            bool changed;
            lock (_persistenceLock)
            {
                FileStream fileLock = null;
                bool persistenceAvailable = true;
                try
                {
                    fileLock = AcquireFileLock();
                    ReplaceFailures(Load());
                }
                catch (Exception ex)
                {
                    persistenceAvailable = false;
                    Warn("无法获取失败记录文件锁，将继续使用当前快照: " + ex.Message);
                }

                try
                {
                    changed = mutation();
                    if (changed && persistenceAvailable) SaveLocked();
                }
                finally
                {
                    if (fileLock != null) fileLock.Dispose();
                }
            }
            return changed;
        }

        private void PersistMigration()
        {
            lock (_persistenceLock)
            {
                FileStream fileLock = null;
                try
                {
                    fileLock = AcquireFileLock();
                    SaveLocked();
                    _migrationPending = false;
                }
                catch (Exception ex)
                {
                    Warn("无法保存失败记录迁移结果: " + ex.Message);
                }
                finally
                {
                    if (fileLock != null) fileLock.Dispose();
                }
            }
        }

        private FileStream AcquireFileLock()
        {
            string lockPath = _filePath + ".lock";
            string directory = Path.GetDirectoryName(lockPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            IOException lastError = null;
            for (int attempt = 0; attempt < 20; attempt++)
            {
                FileStream stream = null;
                try
                {
                    stream = new FileStream(lockPath, FileMode.OpenOrCreate,
                        FileAccess.ReadWrite, FileShare.ReadWrite);
                    stream.Lock(0, 1);
                    return stream;
                }
                catch (IOException ex)
                {
                    lastError = ex;
                    if (stream != null) stream.Dispose();
                    Thread.Sleep(50);
                }
                catch (PlatformNotSupportedException ex)
                {
                    if (stream != null) stream.Dispose();
                    throw new IOException("当前文件系统不支持失败记录锁", ex);
                }
                catch (NotSupportedException ex)
                {
                    if (stream != null) stream.Dispose();
                    throw new IOException("当前文件系统不支持失败记录锁", ex);
                }
            }

            throw new IOException("等待失败记录文件锁超时", lastError);
        }

        private void ReplaceFailures(ConcurrentDictionary<string, FailureEntry> latest)
        {
            _failures.Clear();
            foreach (var pair in latest)
                _failures[pair.Key] = pair.Value;
        }

        private static IEnumerable<string> ExtractJsonObjects(string contents)
        {
            int depth = 0;
            int start = -1;
            bool inString = false;
            bool escaped = false;

            for (int i = 0; i < contents.Length; i++)
            {
                char c = contents[i];
                if (inString)
                {
                    if (escaped)
                    {
                        escaped = false;
                    }
                    else if (c == '\\')
                    {
                        escaped = true;
                    }
                    else if (c == '"')
                    {
                        inString = false;
                    }
                    continue;
                }

                if (c == '"')
                {
                    inString = true;
                }
                else if (c == '{')
                {
                    if (depth == 0) start = i;
                    depth++;
                }
                else if (c == '}' && depth > 0)
                {
                    depth--;
                    if (depth == 0 && start >= 0)
                    {
                        yield return contents.Substring(start, i - start + 1);
                        start = -1;
                    }
                }
            }
        }

        private static string ReadJsonString(string json, string property)
        {
            Match match = Regex.Match(
                json,
                "\\\"" + Regex.Escape(property) + "\\\"\\s*:\\s*\\\"((?:\\\\.|[^\\\"\\\\])*)\\\"");
            if (!match.Success) return null;
            return UnescapeJson(match.Groups[1].Value);
        }

        private static string UnescapeJson(string value)
        {
            return value
                .Replace("\\\\", "\\")
                .Replace("\\\"", "\"");
        }

        private static string EscapeJson(string value)
        {
            return (value ?? string.Empty)
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\r", "\\r")
                .Replace("\n", "\\n");
        }

        private void SaveLocked()
        {
            try
            {
                var lines = new List<string>();
                foreach (var pair in _failures)
                {
                    FailureEntry entry = pair.Value;
                    lines.Add(string.Format(
                        CultureInfo.InvariantCulture,
                        "{{\"key\":\"{0}\",\"count\":{1},\"lastFailureUtc\":\"{2}\",\"errorCategory\":\"{3}\",\"sourceIdentity\":\"{4}\"}}",
                        EscapeJson(pair.Key),
                        entry.Count,
                        entry.LastFailureUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                        EscapeJson(entry.ErrorCategory),
                        EscapeJson(entry.SourceIdentity)));
                }

                string directory = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                string tempPath = _filePath + ".tmp." + Guid.NewGuid().ToString("N");
                try
                {
                    File.WriteAllText(tempPath, "[" + string.Join(",", lines) + "]");
                    PublishFailureFile(tempPath);
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tempPath)) File.Delete(tempPath);
                    }
                    catch (Exception ex)
                    {
                        Warn("无法清理失败记录临时文件: " + ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                Warn("无法保存失败记录: " + ex.Message);
            }
        }

        private void PublishFailureFile(string tempPath)
        {
            if (!File.Exists(_filePath))
            {
                File.Move(tempPath, _filePath);
                return;
            }

            try
            {
                File.Replace(tempPath, _filePath, null);
                return;
            }
            catch (PlatformNotSupportedException)
            {
                // Fall through to a same-directory rename sequence.
            }
            catch (NotSupportedException)
            {
                // Fall through to a same-directory rename sequence.
            }
            catch (IOException)
            {
                // Fall through to a same-directory rename sequence.
            }

            string backupPath = _filePath + ".old." + Guid.NewGuid().ToString("N");
            bool oldMoved = false;
            try
            {
                try
                {
                    File.Move(_filePath, backupPath);
                    oldMoved = true;
                }
                catch (FileNotFoundException)
                {
                    File.Move(tempPath, _filePath);
                    return;
                }

                File.Move(tempPath, _filePath);
                try { File.Delete(backupPath); } catch { }
            }
            catch
            {
                try
                {
                    if (oldMoved && !File.Exists(_filePath) && File.Exists(backupPath))
                        File.Move(backupPath, _filePath);
                }
                catch { }
                throw;
            }
            finally
            {
                try
                {
                    if (File.Exists(backupPath)) File.Delete(backupPath);
                }
                catch { }
            }
        }

        private void Warn(string message)
        {
            try { _warn?.Invoke(message); }
            catch { }
        }

        private sealed class FailureEntry
        {
            public int Count;
            public DateTime LastFailureUtc;
            public string ErrorCategory;
            public string SourceIdentity;
        }
    }
}
