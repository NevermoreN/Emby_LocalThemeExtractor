using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;

namespace LocalThemeExtractor
{
    public class ExtractionTask : IScheduledTask
    {
        public string Key         => "LocalThemeExtractorTask";
        public string Name        => "提取本地主题曲";
        public string Description => "利用 Emby 片头标记和 ffmpeg 从本地媒体库提取主题曲，无需外部下载。";
        public string Category    => "Local Theme Extractor";

        private readonly ILogger _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly string _dataPath;
        private readonly string _databasePath;

        // Cache writable checks per directory during one task run (thread-safe)
        private readonly ConcurrentDictionary<string, bool> _writableCache = new ConcurrentDictionary<string, bool>();
        private readonly ConcurrentDictionary<string, Task<FfmpegHelper.MediaProbeResult>> _probeCache =
            new ConcurrentDictionary<string, Task<FfmpegHelper.MediaProbeResult>>();
        private static readonly SemaphoreSlim RunGate = new SemaphoreSlim(1, 1);

        // 本次运行实际写出的 theme.mp3 数量（跳过/已存在不计）。只有 > 0 时才触发媒体库扫描。
        private int _created;
        private int _processed;
        private int _succeeded;
        private int _failed;
        private int _skippedExisting;
        private int _skippedBlacklist;
        private int _skipped;
        private int _nonFatalErrors;

        public ExtractionTask(ILogManager logManager, ILibraryManager libraryManager, IApplicationPaths applicationPaths)
        {
            _logger = logManager.GetLogger("LocalThemeExtractor");
            _libraryManager = libraryManager;
            _dataPath = ResolveDataPath(applicationPaths?.DataPath);
            _databasePath = Path.Combine(_dataPath, "library.db");
        }

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            // No auto trigger — user runs manually from Emby dashboard
            return Array.Empty<TaskTriggerInfo>();
        }

        // ── Execute ──────────────────────────────────────────────────────

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            string status = "Completed";
            bool gateAcquired = false;
            try
            {
                await RunGate.WaitAsync(cancellationToken);
                gateAcquired = true;
                _created = 0;
                _processed = 0;
                _succeeded = 0;
                _failed = 0;
                _skippedExisting = 0;
                _skippedBlacklist = 0;
                _skipped = 0;
                _nonFatalErrors = 0;
                await ExecuteCore(cancellationToken, progress);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                status = "Cancelled";
                _logger.Info("[LTE] 任务已取消");
                throw;
            }
            catch (System.IO.FileNotFoundException ex)
            {
                status = "Failed";
                _logger.Error("[LTE] 缺少依赖: {0}。这通常由其他插件引起，不影响本插件功能。请检查 Emby 安装完整性。", ex.FileName ?? ex.Message);
                throw;
            }
            catch (Exception ex)
            {
                status = "Failed";
                _logger.ErrorException("[LTE] 任务异常终止", ex);
                throw;
            }
            finally
            {
                if (status == "Completed" && Volatile.Read(ref _nonFatalErrors) != 0)
                    status = "CompletedWithErrors";
                stopwatch.Stop();
                try
                {
                    _logger.Info(
                        "[LTE] 任务汇总。状态={0} 耗时={1:F1}s 处理={2} 成功={3} 失败={4} 已存在={5} 冷却跳过={6} 其他跳过={7} 写出={8}",
                        status,
                        stopwatch.Elapsed.TotalSeconds,
                        gateAcquired ? _processed : 0,
                        gateAcquired ? _succeeded : 0,
                        gateAcquired ? _failed : 0,
                        gateAcquired ? _skippedExisting : 0,
                        gateAcquired ? _skippedBlacklist : 0,
                        gateAcquired ? _skipped : 0,
                        gateAcquired ? _created : 0);
                }
                finally
                {
                    if (gateAcquired) RunGate.Release();
                }
            }
        }

        private async Task ExecuteCore(CancellationToken cancellationToken, IProgress<double> progress)
        {
            var config = Plugin.Instance?.GetCurrentOptions() ?? new LteOptions();
            config.Normalize();

            _logger.Info("[LTE] CONFIG: Instance={0} LibraryScope='{1}' Overwrite={2}",
                Plugin.Instance != null ? "OK" : "NULL",
                config.LibraryScope ?? "(null)",
                config.OverwriteExisting);

            var enabledLibs = ParseLibraryScope(config.LibraryScope);

            if (!string.IsNullOrWhiteSpace(config.LibraryScope) && enabledLibs != null && enabledLibs.Count == 0)
            {
                MarkNonFatalError();
                _logger.Warn("[LTE] 媒体库范围配置无法解析，已停止本次任务以避免扩大处理范围：{0}", config.LibraryScope);
                progress.Report(100);
                return;
            }

            var tracker = new FailureTracker(
                3,
                _dataPath,
                warn: message => _logger.Warn("[LTE] {0}", message));

            _writableCache.Clear();
            _probeCache.Clear();

            _logger.Info("[LTE] 任务开始。线程={0}，媒体库={1}",
                config.MaxParallelism,
                enabledLibs == null ? "全部" : string.Join(",", enabledLibs));

            progress.Report(0);

            // 提取阶段占 0-95，末尾的媒体库扫描占 95-100，这样扫描期间进度条还在动。
            // 下面三个阶段内部仍按 0-100 报进度，由 SubProgress 折算。
            var work = new SubProgress(progress, 0, 95);

            // ── TV (intro markers) ─────────────────────────────────────
            var processedSeriesIds = new HashSet<long>();
            double tvEnd = (config.TvExtractIntro && config.TvFallbackToCredits) ? 33 :
                           config.TvExtractIntro ? 50 : 0;

            if (config.TvExtractIntro)
                processedSeriesIds = await ProcessTv(config, enabledLibs, tracker, work, 0, tvEnd, cancellationToken);

            // ── TV fallback (credits) ──────────────────────────────────
            double tvFallbackEnd = config.MovieExtractCredits ? 50 : 100;
            if (config.TvFallbackToCredits)
                await ProcessTvFallback(config, enabledLibs, processedSeriesIds, tracker,
                    work, tvEnd, tvFallbackEnd, cancellationToken);

            // ── Movies ─────────────────────────────────────────────────
            double movieFrom = (config.TvExtractIntro || config.TvFallbackToCredits) ? 50 : 0;
            if (config.MovieExtractCredits)
                await ProcessMovies(config, enabledLibs, tracker, work, movieFrom, 100, cancellationToken);

            // ── 触发媒体库扫描 ─────────────────────────────────────────
            // Emby 只在媒体库扫描时登记新的 theme.mp3；不扫的话文件已经在盘上、界面里
            // 却听不到。只在本次真的写出过文件时才扫，避免每次空跑都拖一遍全库扫描。
            if (_created > 0)
            {
                _logger.Info("[LTE] 本次写出 {0} 个主题曲，开始扫描媒体库以登记", _created);
                try
                {
                    await _libraryManager.ValidateMediaLibrary(
                        new SubProgress(progress, 95, 100), cancellationToken);
                    _logger.Info("[LTE] 媒体库扫描完成");
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    MarkNonFatalError();
                    // 文件已经写好了，扫描失败不影响成果，手动扫一次即可
                    _logger.Error("[LTE] 媒体库扫描失败（文件已写入，手动扫描一次即可）：{0}", ex.Message);
                }
            }
            else
            {
                _logger.Info("[LTE] 本次没有新写出主题曲，跳过媒体库扫描");
            }

            progress.Report(100);
            _logger.Info("[LTE] 任务完成");
        }

        // ── TV series processing ─────────────────────────────────────────

        private async Task<HashSet<long>> ProcessTv(
            LteOptions config, HashSet<string> enabledLibs, FailureTracker tracker,
            IProgress<double> progress, double pctFrom, double pctTo,
            CancellationToken ct)
        {
            var seriesList = LibraryDbHelper.GetIntroEpisodesPerSeries(
                config.TvPreferSeasonNumber, config.TvPreferEpisodeNumber,
                config.TvMinIntroSeconds, enabledLibs,
                _databasePath,
                out int skippedNoTargetEp, out HashSet<long> allSeriesWithIntro);

            string seasonDesc = config.TvPreferSeasonNumber > 0
                ? "S" + config.TvPreferSeasonNumber.ToString("D2")
                : "最早有标记的季";
            _logger.Info("[LTE] 电视剧：{0} 个系列命中 {1}E{2:D2}",
                seriesList.Count, seasonDesc, config.TvPreferEpisodeNumber);
            if (skippedNoTargetEp > 0)
                _logger.Info("[LTE] 电视剧：{0} 个系列有片头标记但采样集不合格，整部跳过（不参与片尾回退）", skippedNoTargetEp);

            // 排除表用「所有有片头标记的系列」（含被跳过的）——被 E02 规则跳过的剧
            // 是「不采」，不是「改用片尾回退采」；否则回退线会给它们写上错误的片尾曲，
            // 还会因默认不覆盖而永久堵死日后的正确提取。

            var pending = new List<(LibraryDbHelper.EpisodeInfo, LibraryDbHelper.IntroMarker)>();
            int skippedBlacklist = 0;
            foreach (var item in seriesList)
            {
                string key = "tv:" + item.Item1.SeriesItemId;
                if (tracker.IsBlacklisted(key, GetSourceIdentity(item.Item1.Path))) { skippedBlacklist++; continue; }
                string seriesDir = GetSeriesDir(item.Item1);
                if (string.IsNullOrEmpty(seriesDir)) { MarkSkipped(); continue; }
                string themeFile = Path.Combine(seriesDir, "theme.mp3");
                if (!config.OverwriteExisting && File.Exists(themeFile))
                {
                    Interlocked.Increment(ref _skippedExisting);
                    tracker.RecordSuccess(key);
                    continue;
                }
                pending.Add(item);
            }

            if (skippedBlacklist > 0)
            {
                Interlocked.Add(ref _skippedBlacklist, skippedBlacklist);
                _logger.Info("[LTE] 电视剧：{0} 个系列因多次失败已跳过", skippedBlacklist);
            }
            _logger.Info("[LTE] 电视剧：待处理 {0} 个系列", pending.Count);
            await RunParallel(pending, config,
                async (item, cfg, tok) => { await ProcessOneTvSeries(item.Item1, item.Item2, cfg, tracker, tok); },
                progress, pctFrom, pctTo, ct,
                tracker,
                item => "tv:" + item.Item1.SeriesItemId,
                item => GetSourceIdentity(item.Item1.Path));

            return allSeriesWithIntro;
        }

        private async Task ProcessOneTvSeries(
            LibraryDbHelper.EpisodeInfo ep, LibraryDbHelper.IntroMarker marker,
            LteOptions config, FailureTracker tracker, CancellationToken ct)
        {
            string key = "tv:" + ep.SeriesItemId;
            string seriesDir = GetSeriesDir(ep);
            if (string.IsNullOrEmpty(seriesDir)) { MarkSkipped(); return; }
            if (!IsDirectoryWritable(seriesDir)) { MarkSkipped(); return; }

            string mediaUrl = StrmHelper.ResolveMediaUrl(ep.Path);
            if (string.IsNullOrEmpty(mediaUrl)) { MarkSkipped(); return; }

            string outputPath = Path.Combine(seriesDir, "theme.mp3");
            double startSec = marker.StartSec;
            double endSec   = marker.EndSec;

            // 3+ failures: skip markers, extract last 30s as fallback
            if (tracker.ShouldFallbackExtract(key, GetSourceIdentity(ep.Path)))
            {
                FfmpegHelper.MediaProbeResult probe = await GetMediaProbeAsync(mediaUrl, ct);
                double? totalDur = probe?.DurationSeconds;
                if (totalDur == null)
                {
                    int count = RecordFailure(tracker, key, "probe", GetSourceIdentity(ep.Path));
                    _logger.Warn("[LTE] 电视剧兜底探测失败（第{0}次）：{1}", count, ep.SeriesName);
                    return;
                }
                if (totalDur < 60) { MarkSkipped(); return; }
                var tailRange = GetTailRange(totalDur.Value, 30, 5);
                startSec = tailRange.Item1;
                endSec   = tailRange.Item2;
                _logger.Info("[LTE] 电视剧兜底截取最后30s [{0}]", ep.SeriesName);
            }
            else
            {
                _logger.Info("[LTE] 电视剧 [{0}] S{1:D2}E{2:D2} {3:F1}s-{4:F1}s",
                    ep.SeriesName, ep.SeasonNumber, ep.EpisodeNumber,
                    startSec, endSec);
            }

            FfmpegHelper.MediaProbeResult mediaProbe = await GetMediaProbeAsync(mediaUrl, ct);
            int audioIndex = mediaProbe?.AudioIndex ?? 0;

            bool extracted = await ExtractAndCommitThemeAsync(
                mediaUrl, startSec, endSec,
                config.AudioBitrateKbps, config.UseHwDecode, config.HwDecoderName,
                outputPath, _logger, ct, audioIndex);

            if (extracted)
            {
                tracker.RecordSuccess(key);
                _logger.Info("[LTE] 电视剧保存：{0}", outputPath);
            }
            else
            {
                int count = RecordFailure(tracker, key, "extract", GetSourceIdentity(ep.Path));
                _logger.Warn("[LTE] 电视剧提取失败（第{0}次）：{1}", count, ep.SeriesName);
            }
        }

        // ── TV fallback (credits detection) ──────────────────────────────

        private async Task ProcessTvFallback(
            LteOptions config, HashSet<string> enabledLibs,
            HashSet<long> excludeSeriesIds, FailureTracker tracker,
            IProgress<double> progress, double pctFrom, double pctTo,
            CancellationToken ct)
        {
            var episodes = LibraryDbHelper.GetTvSeriesForFallback(excludeSeriesIds, enabledLibs, _databasePath);
            _logger.Info("[LTE] 电视剧片尾回退：共 {0} 个无片头标记的系列", episodes.Count);

            var pending = new List<LibraryDbHelper.EpisodeInfo>();
            int skippedBlacklist = 0;
            foreach (var ep in episodes)
            {
                string key = "tvfb:" + ep.SeriesItemId;
                if (tracker.IsBlacklisted(key, GetSourceIdentity(ep.Path))) { skippedBlacklist++; continue; }
                string seriesDir = GetSeriesDir(ep);
                if (string.IsNullOrEmpty(seriesDir)) { MarkSkipped(); continue; }
                string themeFile = Path.Combine(seriesDir, "theme.mp3");
                if (!config.OverwriteExisting && File.Exists(themeFile))
                {
                    Interlocked.Increment(ref _skippedExisting);
                    tracker.RecordSuccess(key);
                    continue;
                }
                pending.Add(ep);
            }

            if (skippedBlacklist > 0)
            {
                Interlocked.Add(ref _skippedBlacklist, skippedBlacklist);
                _logger.Info("[LTE] 电视剧片尾回退：{0} 个系列因多次失败已跳过", skippedBlacklist);
            }
            _logger.Info("[LTE] 电视剧片尾回退：待处理 {0} 个系列", pending.Count);
            await RunParallel(pending, config,
                async (ep, cfg, tok) => { await ProcessOneTvSeriesFallback(ep, cfg, tracker, tok); },
                progress, pctFrom, pctTo, ct,
                tracker,
                ep => "tvfb:" + ep.SeriesItemId,
                ep => GetSourceIdentity(ep.Path));
        }

        private async Task ProcessOneTvSeriesFallback(
            LibraryDbHelper.EpisodeInfo ep, LteOptions config,
            FailureTracker tracker, CancellationToken ct)
        {
            string key = "tvfb:" + ep.SeriesItemId;
            string seriesDir = GetSeriesDir(ep);
            if (string.IsNullOrEmpty(seriesDir)) { MarkSkipped(); return; }
            if (!IsDirectoryWritable(seriesDir)) { MarkSkipped(); return; }

            string mediaUrl = StrmHelper.ResolveMediaUrl(ep.Path);
            if (string.IsNullOrEmpty(mediaUrl)) { MarkSkipped(); return; }

            FfmpegHelper.MediaProbeResult probe = await GetMediaProbeAsync(mediaUrl, ct);
            double? totalDur = probe?.DurationSeconds;
            if (totalDur == null)
            {
                int count = RecordFailure(tracker, key, "probe", GetSourceIdentity(ep.Path));
                _logger.Warn("[LTE] 电视剧片尾探测失败（第{0}次）：{1}", count, ep.SeriesName);
                return;
            }
            if (totalDur < config.MovieMinCreditsSeconds + 60) { MarkSkipped(); return; }

            int audioIndex = probe.AudioIndex;

            double creditsEnd = totalDur.Value - 5;
            double extractStart, extractEnd;

            // 3+ failures: skip detection, extract last 30s
            if (tracker.ShouldFallbackExtract(key, GetSourceIdentity(ep.Path)))
            {
                var tailRange = GetTailRange(totalDur.Value, 30, 5);
                extractStart = tailRange.Item1;
                extractEnd   = tailRange.Item2;
                _logger.Info("[LTE] 回退兜底截取最后30s [{0}]", ep.SeriesName);
            }
            else
            {
                var range = await DetectExtractRange(
                    mediaUrl, totalDur.Value, creditsEnd,
                    config.MovieCreditsLookbackSeconds, config.MovieMinCreditsSeconds,
                    config.UseHwDecode, config.HwDecoderName, false, 0, ct, audioIndex);

                if (range == null)
                {
                    int count = RecordFailure(tracker, key, "detection", GetSourceIdentity(ep.Path));
                    _logger.Info("[LTE] 回退：未检测到片尾起点（第{0}次）：{1}", count, ep.SeriesName);
                    return;
                }
                extractStart = range.Value.Item1;
                extractEnd   = range.Value.Item2;

                _logger.Info("[LTE] 电视剧片尾回退 [{0}] S{1:D2}E{2:D2} {3:F1}s-{4:F1}s",
                    ep.SeriesName, ep.SeasonNumber, ep.EpisodeNumber,
                    extractStart, extractEnd);
            }

            string outputPath = Path.Combine(seriesDir, "theme.mp3");

            bool extracted = await ExtractAndCommitThemeAsync(
                mediaUrl, extractStart, extractEnd,
                config.AudioBitrateKbps, config.UseHwDecode, config.HwDecoderName,
                outputPath, _logger, ct, audioIndex);

            if (extracted)
            {
                tracker.RecordSuccess(key);
                _logger.Info("[LTE] 电视剧片尾回退保存：{0}", outputPath);
            }
            else
            {
                int count = RecordFailure(tracker, key, "extract", GetSourceIdentity(ep.Path));
                _logger.Warn("[LTE] 电视剧片尾回退失败（第{0}次）：{1}", count, ep.SeriesName);
            }
        }

        // ── Movie processing ─────────────────────────────────────────────

        private async Task ProcessMovies(
            LteOptions config, HashSet<string> enabledLibs, FailureTracker tracker,
            IProgress<double> progress, double pctFrom, double pctTo,
            CancellationToken ct)
        {
            var movies = LibraryDbHelper.GetAllMovies(enabledLibs, _databasePath);
            _logger.Info("[LTE] 电影：共 {0} 部", movies.Count);

            var pending = new List<LibraryDbHelper.MovieInfo>();
            int skippedBlacklist = 0;
            foreach (var movie in movies)
            {
                if (string.IsNullOrEmpty(movie.Path)) { MarkSkipped(); continue; }
                string key = "movie:" + movie.ItemId;
                if (tracker.IsBlacklisted(key, GetSourceIdentity(movie.Path))) { skippedBlacklist++; continue; }
                string dir = GetMovieDir(movie.Path);
                if (string.IsNullOrEmpty(dir)) { MarkSkipped(); continue; }
                string themeFile = Path.Combine(dir, "theme.mp3");
                if (!config.OverwriteExisting && File.Exists(themeFile))
                {
                    Interlocked.Increment(ref _skippedExisting);
                    tracker.RecordSuccess(key);
                    continue;
                }
                pending.Add(movie);
            }

            if (skippedBlacklist > 0)
            {
                Interlocked.Add(ref _skippedBlacklist, skippedBlacklist);
                _logger.Info("[LTE] 电影：{0} 部因多次失败已跳过", skippedBlacklist);
            }
            _logger.Info("[LTE] 电影：待处理 {0} 部", pending.Count);
            await RunParallel(pending, config,
                async (movie, cfg, tok) => { await ProcessOneMovie(movie, cfg, tracker, tok); },
                progress, pctFrom, pctTo, ct,
                tracker,
                movie => "movie:" + movie.ItemId,
                movie => GetSourceIdentity(movie.Path));
        }

        private async Task ProcessOneMovie(
            LibraryDbHelper.MovieInfo movie, LteOptions config,
            FailureTracker tracker, CancellationToken ct)
        {
            string key = "movie:" + movie.ItemId;
            string mediaUrl = StrmHelper.ResolveMediaUrl(movie.Path);
            if (string.IsNullOrEmpty(mediaUrl)) { MarkSkipped(); return; }

            string movieDir = GetMovieDir(movie.Path);
            if (!IsDirectoryWritable(movieDir)) { MarkSkipped(); return; }
            string outputPath = Path.Combine(movieDir, "theme.mp3");

            FfmpegHelper.MediaProbeResult probe = await GetMediaProbeAsync(mediaUrl, ct);
            double? totalDur = probe?.DurationSeconds;
            if (totalDur == null)
            {
                int count = RecordFailure(tracker, key, "probe", GetSourceIdentity(movie.Path));
                _logger.Warn("[LTE] 电影探测失败（第{0}次）：{1}", count, movie.Name);
                return;
            }
            if (totalDur < config.MovieMinCreditsSeconds + 60) { MarkSkipped(); return; }

            int audioIndex = probe.AudioIndex;

            double creditsEnd = totalDur.Value - 5;
            double extractStart, extractEnd;

            // 3+ failures: skip detection, extract last 30s
            if (tracker.ShouldFallbackExtract(key, GetSourceIdentity(movie.Path)))
            {
                var tailRange = GetTailRange(totalDur.Value, 30, 5);
                extractStart = tailRange.Item1;
                extractEnd   = tailRange.Item2;
                _logger.Info("[LTE] 电影兜底截取最后30s [{0}]", movie.Name);
            }
            else
            {
                var range = await DetectExtractRange(
                    mediaUrl, totalDur.Value, creditsEnd,
                    config.MovieCreditsLookbackSeconds, config.MovieMinCreditsSeconds,
                    config.UseHwDecode, config.HwDecoderName,
                    config.MovieFallbackToEndWindow, config.MovieFallbackWindowSeconds, ct, audioIndex);

                if (range == null)
                {
                    int count = RecordFailure(tracker, key, "detection", GetSourceIdentity(movie.Path));
                    _logger.Info("[LTE] 电影：所有检测均无结果（第{0}次）：{1}", count, movie.Name);
                    return;
                }

                extractStart = range.Value.Item1;
                extractEnd   = range.Value.Item2;
                if (extractEnd - extractStart < 10) { MarkSkipped(); return; }

                _logger.Info("[LTE] 电影提取 [{0}] {1:F1}s-{2:F1}s", movie.Name, extractStart, extractEnd);
            }

            bool extracted = await ExtractAndCommitThemeAsync(
                mediaUrl, extractStart, extractEnd,
                config.AudioBitrateKbps, config.UseHwDecode, config.HwDecoderName,
                outputPath, _logger, ct, audioIndex);

            if (extracted)
            {
                tracker.RecordSuccess(key);
                _logger.Info("[LTE] 电影保存：{0}", outputPath);
            }
            else
            {
                int count = RecordFailure(tracker, key, "extract", GetSourceIdentity(movie.Path));
                _logger.Warn("[LTE] 电影提取失败（第{0}次）：{1}", count, movie.Name);
            }
        }

        // ── Unified detection: silence → blackframe → fallback window ────

        /// <summary>
        /// Returns (extractStart, extractEnd).
        /// 1. silencedetect (audio only, ~2MB) — cheapest, runs first
        /// 2. blackdetect (video decode, ~200MB) — only if silence found nothing
        /// 3. fixed end window — no I/O, last resort
        /// Silence false positives (dialogue pauses) are filtered by minMusicSeconds:
        /// a pause at -35s leaving only 30s would barely qualify; the code picks
        /// the LATEST qualifying transition, which is closest to actual credits.
        /// </summary>
        private async Task<(double, double)?> DetectExtractRange(
            string mediaUrl, double totalDur, double creditsEnd,
            int lookbackSec, int minCreditsSeconds,
            bool useHwDecode, string hwDecoderName,
            bool allowFallbackWindow, int fallbackWindowSeconds,
            CancellationToken ct, int? audioIndex = null)
        {
            // 1. silencedetect — audio only, cheap (~2MB)
            double? musicStart = await FfmpegHelper.DetectMusicStartAsync(
                mediaUrl, totalDur, lookbackSec, minCreditsSeconds, _logger, ct, audioIndex);
            if (musicStart != null)
            {
                _logger.Info("[LTE] silencedetect 命中: {0:F1}s", musicStart);
                double end = Math.Min(musicStart.Value + 180, creditsEnd);
                return (musicStart.Value, end);
            }

            // 2. blackdetect — video decode, expensive (~200MB), only when silence found nothing
            double? blackStart = await FfmpegHelper.DetectCreditsStartAsync(
                mediaUrl, totalDur, lookbackSec, useHwDecode, hwDecoderName, _logger, ct,
                minCreditsSeconds);
            if (blackStart != null && (creditsEnd - blackStart.Value) >= minCreditsSeconds)
            {
                _logger.Info("[LTE] blackdetect 命中: {0:F1}s", blackStart);
                double end = Math.Min(blackStart.Value + 180, creditsEnd);
                return (blackStart.Value, end);
            }

            // 3. Fixed end window — no extra I/O, last resort
            if (allowFallbackWindow)
            {
                double fallbackStart = Math.Max(0, creditsEnd - fallbackWindowSeconds);
                _logger.Info("[LTE] 固定窗口: 最后 {0}s", fallbackWindowSeconds);
                return (fallbackStart, creditsEnd);
            }

            return null;
        }

        // ── Helpers ──────────────────────────────────────────────────────

        private async Task<FfmpegHelper.MediaProbeResult> GetMediaProbeAsync(
            string mediaUrl, CancellationToken ct)
        {
            Task<FfmpegHelper.MediaProbeResult> probeTask = _probeCache.GetOrAdd(
                mediaUrl,
                key => FfmpegHelper.ProbeMediaAsync(key, _logger, ct));
            try
            {
                return await probeTask;
            }
            catch
            {
                _probeCache.TryRemove(mediaUrl, out _);
                throw;
            }
        }

        private async Task<bool> ExtractAndCommitThemeAsync(
            string mediaUrl, double startSec, double endSec,
            int bitrateKbps, bool useHwDecode, string hwDecoderName,
            string outputPath, ILogger logger, CancellationToken ct, int? audioIndex)
        {
            string dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tempPath = outputPath + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                bool extracted = await FfmpegHelper.ExtractAudioToFileAsync(
                    mediaUrl, startSec, endSec, bitrateKbps,
                    useHwDecode, hwDecoderName, tempPath, logger, ct, audioIndex);
                if (!extracted) return false;

                PublishThemeFile(tempPath, outputPath);

                // 计数放在这里而不是三个调用点，保证不会漏
                Interlocked.Increment(ref _created);
                Interlocked.Increment(ref _succeeded);
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (IOException ex)
            {
                _logger.Warn("[LTE] 主题曲文件写入失败: {0}", ex.Message);
                return false;
            }
            catch (UnauthorizedAccessException ex)
            {
                _logger.Warn("[LTE] 主题曲文件无权写入: {0}", ex.Message);
                return false;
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

        private static void PublishThemeFile(string tempPath, string outputPath)
        {
            if (!File.Exists(outputPath))
            {
                File.Move(tempPath, outputPath);
                return;
            }

            try
            {
                File.Replace(tempPath, outputPath, null);
                return;
            }
            catch (PlatformNotSupportedException)
            {
                // Some FUSE implementations expose rename but not replace.
            }
            catch (NotSupportedException)
            {
                // Some FUSE implementations expose rename but not replace.
            }
            catch (IOException)
            {
                // Retry below with a same-directory rename sequence.
            }

            string backupPath = outputPath + ".old." + Guid.NewGuid().ToString("N");
            bool oldMoved = false;
            try
            {
                try
                {
                    File.Move(outputPath, backupPath);
                    oldMoved = true;
                }
                catch (FileNotFoundException)
                {
                    // The destination disappeared between the existence check
                    // and the fallback. Publish the fresh file as a new file.
                    File.Move(tempPath, outputPath);
                    return;
                }

                File.Move(tempPath, outputPath);
                try { File.Delete(backupPath); } catch { }
            }
            catch
            {
                try
                {
                    if (oldMoved && !File.Exists(outputPath) && File.Exists(backupPath))
                        File.Move(backupPath, outputPath);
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

        private async Task RunParallel<T>(
            List<T> items, LteOptions config,
            Func<T, LteOptions, CancellationToken, Task> action,
            IProgress<double> progress, double pctFrom, double pctTo,
            CancellationToken ct,
            FailureTracker tracker = null,
            Func<T, string> keySelector = null,
            Func<T, string> sourceSelector = null)
        {
            if (items.Count == 0) { progress.Report(pctTo); return; }

            int parallelism = Math.Max(1, Math.Min(config.MaxParallelism, items.Count));
            int next = -1;
            int done = 0;
            var workers = new List<Task>(parallelism);

            async Task WorkerAsync()
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int index = Interlocked.Increment(ref next);
                    if (index >= items.Count) return;

                    try
                    {
                        await action(items[index], config, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        MarkNonFatalError();
                        if (tracker != null && keySelector != null)
                        {
                            int count = RecordFailure(
                                tracker,
                                keySelector(items[index]),
                                "exception",
                                sourceSelector == null ? null : sourceSelector(items[index]));
                            _logger.Warn("[LTE] 处理错误（第{0}次）: {1}", count, ex.Message);
                        }
                        else
                        {
                            Interlocked.Increment(ref _failed);
                            _logger.Warn("[LTE] 处理错误: {0}", ex.Message);
                        }
                    }
                    finally
                    {
                        Interlocked.Increment(ref _processed);
                        int d = Interlocked.Increment(ref done);
                        progress.Report(pctFrom + (pctTo - pctFrom) * d / items.Count);
                    }

                    if (config.ThrottleSeconds > 0 && parallelism == 1 && index + 1 < items.Count)
                        await Task.Delay(TimeSpan.FromSeconds(config.ThrottleSeconds), ct);
                }
            }

            for (int i = 0; i < parallelism; i++)
                workers.Add(WorkerAsync());

            await Task.WhenAll(workers);
        }

        private int RecordFailure(
            FailureTracker tracker,
            string key,
            string errorCategory,
            string sourceIdentity)
        {
            MarkNonFatalError();
            Interlocked.Increment(ref _failed);
            return tracker.RecordFailure(key, errorCategory, sourceIdentity);
        }

        private void MarkNonFatalError()
        {
            Interlocked.Exchange(ref _nonFatalErrors, 1);
        }

        private void MarkSkipped()
        {
            Interlocked.Increment(ref _skipped);
        }

        private static HashSet<string> ParseLibraryScope(string scope)
        {
            return LibraryScopeParser.Parse(scope);
        }

        private static string ResolveDataPath(string dataPath)
        {
            if (!string.IsNullOrWhiteSpace(dataPath))
                return dataPath;

            // Emby always provides IApplicationPaths in normal operation. Keep a
            // legacy fallback for hosts that construct the task without DI so the
            // task fails in the same place as before instead of throwing in its
            // constructor.
            return "/config/data";
        }

        private static string GetSourceIdentity(string itemPath)
        {
            return itemPath;
        }

        private static string GetSeriesDir(LibraryDbHelper.EpisodeInfo ep)
        {
            if (!string.IsNullOrEmpty(ep.SeriesPath)) return ep.SeriesPath;
            if (string.IsNullOrEmpty(ep.Path)) return null;
            string seasonDir = Path.GetDirectoryName(ep.Path);
            string seriesDir = seasonDir != null ? Path.GetDirectoryName(seasonDir) : null;
            return string.IsNullOrEmpty(seriesDir) ? seasonDir : seriesDir;
        }

        private static string GetMovieDir(string moviePath)
        {
            if (File.Exists(moviePath))   return Path.GetDirectoryName(moviePath);
            if (Directory.Exists(moviePath)) return moviePath;
            return null;
        }

        private static (double, double) GetTailRange(double totalDuration, double requestedSeconds, double tailTrimSeconds)
        {
            double end = Math.Max(0, totalDuration - Math.Max(0, tailTrimSeconds));
            double start = Math.Max(0, end - Math.Max(0, requestedSeconds));
            return (start, end);
        }

        /// <summary>
        /// Quick check: can we create files in this directory?
        /// Result cached per directory to avoid repeated I/O during one task run.
        /// </summary>
        private bool IsDirectoryWritable(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return false;

            string cacheKey;
            try { cacheKey = Path.GetFullPath(dir); }
            catch { return false; }
            return _writableCache.GetOrAdd(cacheKey, key =>
            {
                string probe = Path.Combine(dir, ".lte_write_test." + Guid.NewGuid().ToString("N"));
                bool writable;
                try
                {
                    using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        stream.WriteByte(0);
                    File.Delete(probe);
                    writable = true;
                }
                catch
                {
                    writable = false;
                }

                if (!writable)
                    _logger.Info("[LTE] 挂载点不可写，将跳过该路径下所有项：{0}", key);

                return writable;
            });
        }

        /// <summary>
        /// 把子任务的 0-100 进度映射到父进度条的一段区间上。
        /// 不用 System.Progress&lt;T&gt;：它是异步投递的，多线程并发上报会乱序，
        /// 导致进度条来回跳。这里同步转发，并且只升不降。
        /// </summary>
        private sealed class SubProgress : IProgress<double>
        {
            private readonly IProgress<double> _parent;
            private readonly double _from;
            private readonly double _to;
            private readonly object _lock = new object();
            private double _last;

            public SubProgress(IProgress<double> parent, double from, double to)
            {
                _parent = parent;
                _from = from;
                _to = to;
                _last = from;
            }

            public void Report(double value)
            {
                double clamped = Math.Max(0, Math.Min(100, value));
                double pct = _from + (_to - _from) * clamped / 100.0;
                lock (_lock)
                {
                    if (pct <= _last) return;
                    _last = pct;
                }
                _parent.Report(pct);
            }
        }
    }
}
