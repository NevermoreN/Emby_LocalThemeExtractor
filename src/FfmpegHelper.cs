using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Logging;

namespace LocalThemeExtractor
{
    internal static class FfmpegHelper
    {
        internal sealed class MediaProbeResult
        {
            public double? DurationSeconds { get; set; }
            public int AudioIndex { get; set; }
        }

        private static string _ffmpegPath;
        private static string _ffprobePath;

        public static string FfmpegPath
        {
            get
            {
                if (_ffmpegPath != null) return _ffmpegPath;
                _ffmpegPath = FindBinary("ffmpeg", new[]
                {
                    "/app/emby/bin/ffmpeg",
                    "/usr/local/bin/ffmpeg",
                    "/usr/bin/ffmpeg",
                    "/app/ffmpeg",
                    "/usr/lib/jellyfin-ffmpeg/ffmpeg"
                });
                return _ffmpegPath;
            }
        }

        private static string FfprobePath
        {
            get
            {
                if (_ffprobePath != null) return _ffprobePath;

                string configured = Environment.GetEnvironmentVariable("FFPROBE_PATH");
                if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
                {
                    _ffprobePath = configured;
                    return _ffprobePath;
                }

                _ffprobePath = FindSiblingBinary(FfmpegPath, "ffprobe");
                return _ffprobePath;
            }
        }

        private static string FindBinary(string name, IEnumerable<string> candidates)
        {
            string configured = Environment.GetEnvironmentVariable(
                string.Equals(name, "ffmpeg", StringComparison.OrdinalIgnoreCase)
                    ? "FFMPEG_PATH"
                    : "FFPROBE_PATH");
            if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
                return configured;

            foreach (string candidate in candidates)
            {
                if (File.Exists(candidate)) return candidate;
            }

            string path = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrWhiteSpace(path))
            {
                foreach (string directory in path.Split(Path.PathSeparator))
                {
                    if (string.IsNullOrWhiteSpace(directory)) continue;
                    string candidate = Path.Combine(directory, name);
                    if (File.Exists(candidate)) return candidate;
                    candidate = Path.Combine(directory, name + ".exe");
                    if (File.Exists(candidate)) return candidate;
                }
            }

            return null;
        }

        private static string FindSiblingBinary(string binary, string name)
        {
            if (string.IsNullOrEmpty(binary)) return null;
            string directory = Path.GetDirectoryName(binary);
            if (!string.IsNullOrEmpty(directory))
            {
                string candidate = Path.Combine(directory, name);
                if (File.Exists(candidate)) return candidate;
                candidate = Path.Combine(directory, name + ".exe");
                if (File.Exists(candidate)) return candidate;
            }
            return FindBinary(name, new string[0]);
        }

        // ── Pick a decodable audio stream ───────────────────────────────

        /// <summary>
        /// Audio-relative index of the first stream ffmpeg can actually decode.
        /// 国产 4K WEB-DL（QHstudIo/OurTV 等）常把 Audio Vivid（菁彩声，tag av3a）放在
        /// 第一条音轨，ffmpeg 无此解码器，-map 0:a:0 会以 "no decoder found for: none"
        /// 瞬间失败；ffprobe 里这类轨的 codec_name 是 unknown/空。跳过它们选第一条
        /// 正常轨。探测不到就返回 0（维持旧行为）。
        /// </summary>
        public static async Task<int> GetDecodableAudioIndexAsync(
            string sourceUrl, ILogger logger, CancellationToken ct)
        {
            MediaProbeResult result = await ProbeMediaAsync(sourceUrl, logger, ct);
            return result?.AudioIndex ?? 0;
        }

        public static async Task<MediaProbeResult> ProbeMediaAsync(
            string sourceUrl, ILogger logger, CancellationToken ct)
        {
            var result = new MediaProbeResult();
            string probe = FfprobePath;
            if (probe != null && File.Exists(probe))
            {
                string args = string.Format(
                    "-v error -select_streams a -show_entries stream=index,codec_name:format=duration -of json {0}",
                    QuoteArgument(sourceUrl));
                string output = await RunProcessCaptureStdoutAsync(probe, args, logger, ct);
                if (!string.IsNullOrEmpty(output))
                {
                    result = ParseProbeOutput(output);

                    if (result.DurationSeconds != null)
                        return result;
                }
            }

            if (FfmpegPath == null) return result;
            string stderr = await RunFfmpegCaptureStderrAsync(
                string.Format("-nostdin -i {0} -t 0 -f null -", QuoteArgument(sourceUrl)), logger, ct, true);
            if (stderr != null)
            {
                Match durationMatch = Regex.Match(stderr, @"Duration:\s*(\d+):(\d+):(\d+\.?\d*)");
                if (durationMatch.Success)
                {
                    double hours = double.Parse(durationMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                    double minutes = double.Parse(durationMatch.Groups[2].Value, CultureInfo.InvariantCulture);
                    double seconds = double.Parse(durationMatch.Groups[3].Value, CultureInfo.InvariantCulture);
                    result.DurationSeconds = hours * 3600 + minutes * 60 + seconds;
                }
            }
            return result;
        }

        internal static MediaProbeResult ParseProbeOutput(string output)
        {
            var result = new MediaProbeResult();
            if (string.IsNullOrEmpty(output)) return result;

            var durationMatch = Regex.Match(
                output, "\\\"duration\\\"\\s*:\\s*\\\"?([0-9]+(?:\\.[0-9]+)?)\\\"?",
                RegexOptions.IgnoreCase);
            if (durationMatch.Success && double.TryParse(
                durationMatch.Groups[1].Value, NumberStyles.Any,
                CultureInfo.InvariantCulture, out double duration))
            {
                result.DurationSeconds = duration;
            }

            var streamMatches = Regex.Matches(output, "\\{[^{}]*\\}", RegexOptions.Singleline);
            int relativeIndex = 0;
            foreach (Match match in streamMatches)
            {
                if (!Regex.IsMatch(match.Value, "\\\"index\\\"\\s*:", RegexOptions.IgnoreCase))
                    continue;

                int currentIndex = relativeIndex++;
                Match codecMatch = Regex.Match(
                    match.Value, "\\\"codec_name\\\"\\s*:\\s*\\\"([^\\\"]*)\\\"",
                    RegexOptions.IgnoreCase);
                if (!codecMatch.Success) continue;

                string codec = codecMatch.Groups[1].Value.Trim();
                if (codec.Length > 0 &&
                    !codec.Equals("unknown", StringComparison.OrdinalIgnoreCase) &&
                    !codec.Equals("none", StringComparison.OrdinalIgnoreCase))
                {
                    result.AudioIndex = currentIndex;
                    break;
                }
            }
            return result;
        }

        // ── Extract audio to memory (pipe:1) ────────────────────────────

        /// <summary>
        /// Extract an audio segment and return as byte[] in memory.
        /// ffmpeg outputs MP3 to stdout (pipe:1), no temp files written.
        /// </summary>
        public static async Task<byte[]> ExtractAudioToMemoryAsync(
            string sourceUrl,
            double startSec,
            double endSec,
            int bitrateKbps,
            bool useHwDecode,
            string hwDecoderName,
            ILogger logger,
            CancellationToken ct,
            int? audioIndex = null)
        {
            if (string.IsNullOrEmpty(FfmpegPath))
            {
                logger.Warn("[LTE] ffmpeg not found");
                return null;
            }

            double duration = endSec - startSec;
            if (duration <= 0)
            {
                logger.Warn("[LTE] Invalid segment: start={0} end={1}", startSec, endSec);
                return null;
            }

            // pipe:1 = output to stdout, -f mp3 = force MP3 format
            // -map 0:a instead of -vn: tells demuxer to only read audio packets,
            // saving bandwidth on CloudDrive (avoids reading interleaved video data)
            // No -hwaccel needed: audio-only extraction has no video decode
            // -ar 48000: keep the plugin's documented fixed 48 kHz output format.
            int aIdx = audioIndex ?? await GetDecodableAudioIndexAsync(sourceUrl, logger, ct);
            if (aIdx > 0)
                logger.Info("[LTE] 首音轨不可解码（av3a 菁彩声等），改用音轨 {0}", aIdx);
            string args = string.Format(CultureInfo.InvariantCulture,
                "-nostdin -ss {0:F3} -i {1} -t {2:F3} -map 0:a:{4} -acodec libmp3lame -ab {3}k -ar 48000 -f mp3 -y pipe:1",
                startSec, QuoteArgument(sourceUrl), duration, bitrateKbps, aIdx);

            logger.Info("[LTE] ffmpeg pipe extract: {0}s-{1}s from {2}", startSec, endSec, SafeLogValue(sourceUrl));
            return await RunFfmpegPipeAsync(args, logger, ct);
        }

        /// <summary>
        /// Extract directly to a temporary file. This avoids keeping the complete
        /// MP3 in managed memory and lets the caller atomically publish the file.
        /// </summary>
        public static async Task<bool> ExtractAudioToFileAsync(
            string sourceUrl,
            double startSec,
            double endSec,
            int bitrateKbps,
            bool useHwDecode,
            string hwDecoderName,
            string outputPath,
            ILogger logger,
            CancellationToken ct,
            int? audioIndex = null)
        {
            if (string.IsNullOrEmpty(FfmpegPath))
            {
                logger.Warn("[LTE] ffmpeg not found");
                return false;
            }

            double duration = endSec - startSec;
            if (duration <= 0 || string.IsNullOrEmpty(outputPath))
            {
                logger.Warn("[LTE] Invalid file segment: start={0} end={1}", startSec, endSec);
                return false;
            }

            if (File.Exists(outputPath))
            {
                logger.Warn("[LTE] Temporary output already exists, refusing to overwrite: {0}", outputPath);
                return false;
            }

            string directory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            int aIdx = audioIndex ?? await GetDecodableAudioIndexAsync(sourceUrl, logger, ct);
            if (aIdx > 0)
                logger.Info("[LTE] 首音轨不可解码（av3a 菁彩声等），改用音轨 {0}", aIdx);

            string args = string.Format(CultureInfo.InvariantCulture,
                "-nostdin -ss {0:F3} -i {1} -t {2:F3} -map 0:a:{4} -acodec libmp3lame -ab {3}k -ar 48000 -f mp3 -y {5}",
                startSec, QuoteArgument(sourceUrl), duration, bitrateKbps, aIdx,
                QuoteArgument(outputPath));

            logger.Info("[LTE] ffmpeg file extract: {0}s-{1}s from {2}", startSec, endSec, SafeLogValue(sourceUrl));
            string stderr;
            try
            {
                stderr = await RunProcessCaptureStderrAsync(FfmpegPath, args, logger, ct);
            }
            catch (OperationCanceledException)
            {
                TryDeleteFile(outputPath);
                throw;
            }

            if (stderr == null || !File.Exists(outputPath))
            {
                TryDeleteFile(outputPath);
                return false;
            }

            try
            {
                if (new FileInfo(outputPath).Length >= 1000)
                    return true;
            }
            catch
            {
            }

            TryDeleteFile(outputPath);
            return false;
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }

        // ── Silence detection (audio only, very low bandwidth) ──────────

        public static async Task<double?> DetectMusicStartAsync(
            string sourceUrl,
            double totalDurationSec,
            int lookbackSec,
            double minMusicSeconds,
            ILogger logger,
            CancellationToken ct,
            int? audioIndex = null)
        {
            if (string.IsNullOrEmpty(FfmpegPath)) return null;

            double scanStart = Math.Max(0, totalDurationSec - lookbackSec);

            // silencedetect 需要真解码，同样必须避开 av3a 等不可解码的首音轨
            int aIdx = audioIndex ?? await GetDecodableAudioIndexAsync(sourceUrl, logger, ct);
            string args = string.Format(CultureInfo.InvariantCulture,
                "-nostdin -ss {0:F0} -i {1} -map 0:a:{2} -af \"silencedetect=noise=-35dB:d=1.5\" -f null -",
                scanStart, QuoteArgument(sourceUrl), aIdx);

            logger.Info("[LTE] silencedetect (audio only, last {0}s): {1}", lookbackSec, SafeLogValue(sourceUrl));

            string stderr = await RunFfmpegCaptureStderrAsync(args, logger, ct);
            if (stderr == null) return null;

            var regex = new Regex(@"silence_end:\s*(\d+\.?\d*)", RegexOptions.IgnoreCase);
            double? bestMusicStart = null;

            foreach (Match m in regex.Matches(stderr))
            {
                double relSec = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                double absSec = scanStart + relSec;

                if ((totalDurationSec - 5 - absSec) >= minMusicSeconds)
                {
                    if (bestMusicStart == null || absSec > bestMusicStart)
                        bestMusicStart = absSec;
                }
            }

            if (bestMusicStart != null)
                logger.Info("[LTE] silence -> music at {0:F1}s (remaining {1:F0}s)",
                    bestMusicStart, totalDurationSec - bestMusicStart);
            else
                logger.Info("[LTE] no silence transition found (last {0}s)", lookbackSec);

            return bestMusicStart;
        }

        // ── Black-frame detection (needs video decode, high bandwidth) ──

        public static async Task<double?> DetectCreditsStartAsync(
            string sourceUrl,
            double totalDurationSec,
            int lookbackSec,
            bool useHwDecode,
            string hwDecoderName,
            ILogger logger,
            CancellationToken ct,
            double minRemainingSeconds = 0)
        {
            if (string.IsNullOrEmpty(FfmpegPath)) return null;

            double scanStart = Math.Max(0, totalDurationSec - lookbackSec);

            string validatedHwDecoder = ValidateHwDecoderName(hwDecoderName);
            string hwArg = useHwDecode && !string.IsNullOrEmpty(validatedHwDecoder)
                ? string.Format("-hwaccel {0} ", validatedHwDecoder)
                : "";

            string args = string.Format(CultureInfo.InvariantCulture,
                "-nostdin {0}-ss {1:F0} -i {2} -vf \"blackdetect=d=0.5:pix_th=0.10\" -an -f null -",
                hwArg, scanStart, QuoteArgument(sourceUrl));

            logger.Info("[LTE] blackdetect (video, last {0}s): {1}", lookbackSec, SafeLogValue(sourceUrl));

            string stderr = await RunFfmpegCaptureStderrAsync(args, logger, ct);
            if (stderr == null) return null;

            var regex = new Regex(@"black_start:(\d+\.?\d*)", RegexOptions.IgnoreCase);
            double? lastBlackAbsolute = null;

            foreach (Match m in regex.Matches(stderr))
            {
                double relSec = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                double absSec = scanStart + relSec;

                if (totalDurationSec - 5 - absSec < minRemainingSeconds)
                    continue;

                if (lastBlackAbsolute == null || absSec > lastBlackAbsolute)
                    lastBlackAbsolute = absSec;
            }

            if (lastBlackAbsolute != null)
                logger.Info("[LTE] black frame at {0:F1}s", lastBlackAbsolute);
            else
                logger.Info("[LTE] no black frame (last {0}s)", lookbackSec);

            return lastBlackAbsolute;
        }

        // ── Probe duration ───────────────────────────────────────────────

        public static async Task<double?> ProbeDurationAsync(
            string sourceUrl, ILogger logger, CancellationToken ct)
        {
            MediaProbeResult result = await ProbeMediaAsync(sourceUrl, logger, ct);
            return result?.DurationSeconds;
        }

        // ── Private: pipe stdout as binary ───────────────────────────────

        private static async Task<byte[]> RunFfmpegPipeAsync(
            string args, ILogger logger, CancellationToken ct)
        {
            try
            {
                ProcessStartInfo psi = CreateProcessStartInfo(FfmpegPath, args);

                using (var proc = Process.Start(psi))
                using (var ms = new MemoryStream())
                {
                    // Start draining both streams concurrently
                    var copyTask = proc.StandardOutput.BaseStream.CopyToAsync(ms, 81920, ct);
                    var stderrTask = proc.StandardError.ReadToEndAsync();

                    bool exited;
                    try
                    {
                        exited = await WaitForExitAsync(proc, 300000, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        KillAndWait(proc);
                        await DrainAsync(copyTask);
                        await DrainAsync(stderrTask);
                        throw;
                    }
                    if (!exited)
                    {
                        KillAndWait(proc);
                        await DrainAsync(copyTask);
                        await DrainAsync(stderrTask);
                        logger.Warn("[LTE] ffmpeg pipe timed out");
                        return null;
                    }

                    await copyTask;
                    string err = await stderrTask;

                    if (proc.ExitCode != 0)
                    {
                        string safeErr = SafeLogValue(err);
                        string errTail = safeErr.Length > 500 ? safeErr.Substring(safeErr.Length - 500) : safeErr;
                        logger.Warn("[LTE] ffmpeg pipe exit {0}: {1}", proc.ExitCode, SafeLogValue(errTail));
                        return null;
                    }

                    byte[] data = ms.ToArray();
                    if (data.Length < 1000)
                    {
                        logger.Warn("[LTE] ffmpeg output too small ({0} bytes)", data.Length);
                        return null;
                    }
                    logger.Info("[LTE] ffmpeg pipe OK: {0} bytes", data.Length);
                    return data;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.ErrorException("[LTE] ffmpeg pipe error", ex, Array.Empty<object>());
                return null;
            }
        }

        private static string ValidateHwDecoderName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            switch (name.Trim().ToLowerInvariant())
            {
                case "nvdec":
                case "vaapi":
                case "videotoolbox":
                case "dxva2":
                    return name.Trim().ToLowerInvariant();
                default:
                    return null;
            }
        }

        private static string QuoteArgument(string value)
        {
            if (value == null) return "\"\"";
            if (value.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
                throw new ArgumentException("命令参数包含非法换行或空字符");

            // ProcessStartInfo.Arguments is parsed by the runtime rather than a
            // shell. Unix keeps backslashes in ordinary paths literal, while the
            // Windows command-line parser requires the standard backslash rules
            // around quotes.
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                var builder = new StringBuilder("\"");
                int slashCount = 0;
                foreach (char ch in value)
                {
                    if (ch == '\\')
                    {
                        slashCount++;
                        continue;
                    }
                    if (ch == '\"')
                    {
                        builder.Append('\\', slashCount * 2 + 1);
                        builder.Append('\"');
                        slashCount = 0;
                        continue;
                    }
                    builder.Append('\\', slashCount);
                    builder.Append(ch);
                    slashCount = 0;
                }
                builder.Append('\\', slashCount * 2);
                builder.Append('\"');
                return builder.ToString();
            }

            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }

        // ── Private: capture stderr ──────────────────────────────────────

        private static async Task<string> RunFfmpegCaptureStderrAsync(
            string args, ILogger logger, CancellationToken ct, bool acceptNonZeroExit = false)
        {
            return await RunProcessCaptureStderrAsync(FfmpegPath, args, logger, ct, acceptNonZeroExit);
        }

        private static async Task<string> RunProcessCaptureStderrAsync(
            string binary, string args, ILogger logger, CancellationToken ct,
            bool acceptNonZeroExit = false)
        {
            try
            {
                ProcessStartInfo psi = CreateProcessStartInfo(binary, args);

                using (var proc = Process.Start(psi))
                {
                    var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                    var stderrTask = proc.StandardError.ReadToEndAsync();

                    bool exited;
                    try
                    {
                        exited = await WaitForExitAsync(proc, 600000, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        KillAndWait(proc);
                        await DrainAsync(stdoutTask);
                        await DrainAsync(stderrTask);
                        throw;
                    }
                    if (!exited)
                    {
                        KillAndWait(proc);
                        await DrainAsync(stdoutTask);
                        await DrainAsync(stderrTask);
                        return null;
                    }

                    await stdoutTask;
                    string stderr = await stderrTask;
                    return proc.ExitCode == 0 || acceptNonZeroExit ? stderr : null;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.Debug("[LTE] process error: {0}", ex.Message);
                return null;
            }
        }

        private static async Task<string> RunProcessCaptureStdoutAsync(
            string binary, string args, ILogger logger, CancellationToken ct)
        {
            try
            {
                ProcessStartInfo psi = CreateProcessStartInfo(binary, args);

                using (var proc = Process.Start(psi))
                {
                    var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                    var stderrTask = proc.StandardError.ReadToEndAsync();

                    bool exited;
                    try
                    {
                        exited = await WaitForExitAsync(proc, 120000, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        KillAndWait(proc);
                        await DrainAsync(stdoutTask);
                        await DrainAsync(stderrTask);
                        throw;
                    }
                    if (!exited)
                    {
                        KillAndWait(proc);
                        await DrainAsync(stdoutTask);
                        await DrainAsync(stderrTask);
                        return null;
                    }

                    string stdout = await stdoutTask;
                    await stderrTask;
                    return proc.ExitCode == 0 ? stdout : null;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.Debug("[LTE] process error: {0}", ex.Message);
                return null;
            }
        }

        private static ProcessStartInfo CreateProcessStartInfo(string binary, string args)
        {
            var psi = new ProcessStartInfo
            {
                FileName = binary,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            // Emby's Linux container binaries use a relative ELF interpreter
            // (lib/ld-linux-x86-64.so.2). Launching them from / reports ENOENT
            // even though the executable exists. Use the install root as cwd when
            // the matching loader is present, rather than relying on the server's cwd.
            string binaryDirectory = Path.GetDirectoryName(binary);
            string installRoot = !string.IsNullOrEmpty(binaryDirectory)
                ? Directory.GetParent(binaryDirectory)?.FullName
                : null;
            if (!string.IsNullOrEmpty(installRoot) &&
                File.Exists(Path.Combine(installRoot, "lib", "ld-linux-x86-64.so.2")))
            {
                psi.WorkingDirectory = installRoot;
            }

            return psi;
        }

        private static string SafeLogValue(string value)
        {
            if (string.IsNullOrEmpty(value)) return value;
            string sanitized = Regex.Replace(
                value,
                "([?&](?:api_key|apikey|token|access_token|auth_token|x-emby-token|password|passwd|pass|pwd|secret|client_secret)=)[^&\\s]+",
                "$1<redacted>",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return Regex.Replace(
                sanitized,
                "([a-z][a-z0-9+.-]*://)[^/@\\s]+:[^/@\\s]+@",
                "$1<redacted>@",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        private static async Task<bool> WaitForExitAsync(Process proc, int timeoutMs, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<bool>();
            EventHandler exited = (s, e) => tcs.TrySetResult(true);
            proc.EnableRaisingEvents = true;
            proc.Exited += exited;
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeoutCts.CancelAfter(timeoutMs);
                using (timeoutCts.Token.Register(() => tcs.TrySetCanceled()))
                {
                    try
                    {
                        if (proc.HasExited) return true;
                        await tcs.Task;
                        return true;
                    }
                    catch (OperationCanceledException)
                    {
                        if (ct.IsCancellationRequested) throw;
                        return false;
                    }
                    finally
                    {
                        proc.Exited -= exited;
                    }
                }
            }
        }

        private static void KillAndWait(Process proc)
        {
            try
            {
                if (!proc.HasExited) proc.Kill();
            }
            catch { }

            try { proc.WaitForExit(5000); } catch { }
        }

        private static async Task DrainAsync(Task task)
        {
            try { await task; } catch { }
        }
    }
}
