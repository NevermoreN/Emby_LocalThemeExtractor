using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace LocalThemeExtractor
{
    /// <summary>
    /// Tracks per-item extraction failures in a persistent JSON file.
    /// Three tiers:
    ///   count &lt; 3  → normal detection + extraction
    ///   count 3-5  → skip detection, extract last 30s as fallback
    ///   count &gt;= 6 → permanently skip (truly hopeless)
    /// Thread-safe for concurrent access from parallel tasks.
    /// </summary>
    internal class FailureTracker
    {
        private const string FileName = "lte-failures.json";
        private readonly string _filePath;
        private readonly int _maxRetries;
        private readonly ConcurrentDictionary<string, int> _failures;
        private readonly object _saveLock = new object();

        public FailureTracker(int maxRetries = 3, string dataPath = null)
        {
            _maxRetries = maxRetries;
            string root = string.IsNullOrWhiteSpace(dataPath) ? "/config/data" : dataPath;
            _filePath = Path.Combine(root, FileName);
            _failures = Load();
        }

        /// <summary>count >= 6: truly give up, skip permanently.</summary>
        public bool IsBlacklisted(string key)
        {
            return _failures.TryGetValue(key, out int count) && count >= _maxRetries * 2;
        }

        /// <summary>count 3-5: normal detection failed 3 times, use last-30s fallback.</summary>
        public bool ShouldFallbackExtract(string key)
        {
            return _failures.TryGetValue(key, out int count) && count >= _maxRetries && count < _maxRetries * 2;
        }

        /// <summary>Record a failure. Returns the new failure count.</summary>
        public int RecordFailure(string key)
        {
            int newCount = _failures.AddOrUpdate(key, 1, (_, old) => old + 1);
            Save();
            return newCount;
        }

        /// <summary>Clear failure record on success.</summary>
        public void RecordSuccess(string key)
        {
            if (_failures.TryRemove(key, out _))
                Save();
        }

        // ── Persistence (small JSON array, with legacy line compatibility) ─

        private ConcurrentDictionary<string, int> Load()
        {
            var result = new ConcurrentDictionary<string, int>();
            if (!File.Exists(_filePath)) return result;

            try
            {
                string contents = File.ReadAllText(_filePath);
                foreach (Match entry in Regex.Matches(contents, "\\{[^{}]*\\}"))
                {
                    var keyMatch = Regex.Match(entry.Value, "\"key\"\\s*:\\s*\"([^\"]+)\"");
                    var countMatch = Regex.Match(entry.Value, "\"count\"\\s*:\\s*(\\d+)");
                    if (keyMatch.Success && countMatch.Success)
                    {
                        string key = keyMatch.Groups[1].Value
                            .Replace("\\\"", "\"")
                            .Replace("\\\\", "\\");
                        int count = int.Parse(countMatch.Groups[1].Value);
                        result[key] = count;
                    }
                }
            }
            catch { }
            return result;
        }

        private void Save()
        {
            lock (_saveLock)
            {
                try
                {
                    var lines = new List<string>();
                    foreach (var kv in _failures)
                    {
                        string escaped = kv.Key.Replace("\\", "\\\\").Replace("\"", "\\\"");
                        lines.Add(string.Format("{{\"key\":\"{0}\",\"count\":{1}}}", escaped, kv.Value));
                    }
                    string directory = Path.GetDirectoryName(_filePath);
                    if (!string.IsNullOrEmpty(directory))
                        Directory.CreateDirectory(directory);

                    string tempPath = _filePath + ".tmp." + Guid.NewGuid().ToString("N");
                    try
                    {
                        File.WriteAllText(tempPath, "[" + string.Join(",", lines) + "]");
                        if (File.Exists(_filePath))
                            File.Replace(tempPath, _filePath, null);
                        else
                            File.Move(tempPath, _filePath);
                    }
                    finally
                    {
                        try
                        {
                            if (File.Exists(tempPath)) File.Delete(tempPath);
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }
    }
}
