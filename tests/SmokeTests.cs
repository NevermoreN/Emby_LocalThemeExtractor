using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using LocalThemeExtractor;
using MediaBrowser.Model.Logging;
using Xunit;
using Xunit.Sdk;

namespace LocalThemeExtractor.Tests;

public class SmokeTests
{
    [Fact]
    public void ProbeOutputSkipsUnknownFirstAudioTrack()
    {
        const string output = "{\"streams\":[{\"index\":1,\"codec_name\":\"unknown\"},{\"index\":2,\"codec_name\":\"aac\"}],\"format\":{\"duration\":\"123.5\"}}";

        FfmpegHelper.MediaProbeResult result = FfmpegHelper.ParseProbeOutput(output);

        Assert.Equal(1, result.AudioIndex);
        Assert.Equal(123.5, result.DurationSeconds);
    }

    [Fact]
    public void ProbeOutputKeepsAudioIndexesWhenCodecFieldIsMissing()
    {
        const string output = "{\"streams\":[{\"index\":1},{\"index\":2,\"codec_name\":\"aac\"}],\"format\":{\"duration\":\"123.5\"}}";

        FfmpegHelper.MediaProbeResult result = FfmpegHelper.ParseProbeOutput(output);

        Assert.Equal(1, result.AudioIndex);
    }

    [Fact]
    public void FfmpegLogSanitizerRedactsUrlCredentials()
    {
        MethodInfo sanitizer = typeof(FfmpegHelper).GetMethod(
            "SafeLogValue", BindingFlags.Static | BindingFlags.NonPublic)!;

        string value = (string)sanitizer.Invoke(
            null,
            new object?[] { "https://user:s3cr3t@example.test/video?token=abc123&password=pw" })!;

        Assert.DoesNotContain("s3cr3t", value);
        Assert.DoesNotContain("abc123", value);
        Assert.DoesNotContain("pw", value);
        Assert.Contains("<redacted>", value);
    }

    [Fact]
    public async Task ProbeFallsBackToFfmpegWhenDurationIsMissing()
    {
        if (OperatingSystem.IsWindows())
            throw SkipException.ForSkip("The fake ffmpeg executable uses a Unix shell script.");

        string root = Path.Combine(Path.GetTempPath(), "lte-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string ffmpeg = Path.Combine(root, "ffmpeg");
        string ffprobe = Path.Combine(root, "ffprobe");
        string? oldFfmpeg = Environment.GetEnvironmentVariable("FFMPEG_PATH");
        string? oldFfprobe = Environment.GetEnvironmentVariable("FFPROBE_PATH");

        try
        {
            File.WriteAllText(ffprobe, "#!/bin/sh\nprintf '%s\\n' '{\"streams\":[{\"index\":1,\"codec_name\":\"aac\"}],\"format\":{\"duration\":\"N/A\"}}'\n");
            File.WriteAllText(ffmpeg, "#!/bin/sh\nprintf '%s\\n' '  Duration: 00:02:03.50, start: 0.000000, bitrate: 1000 kb/s' >&2\nexit 1\n");
#pragma warning disable CA1416
            File.SetUnixFileMode(ffmpeg, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(ffprobe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
#pragma warning restore CA1416
            Environment.SetEnvironmentVariable("FFMPEG_PATH", ffmpeg);
            Environment.SetEnvironmentVariable("FFPROBE_PATH", ffprobe);
            ResetFfmpegPathCache();

            FfmpegHelper.MediaProbeResult result = await FfmpegHelper.ProbeMediaAsync(
                "sample.mkv", new NullLogger(), CancellationToken.None);

            Assert.Equal(123.5, result.DurationSeconds);
            Assert.Equal(0, result.AudioIndex);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FFMPEG_PATH", oldFfmpeg);
            Environment.SetEnvironmentVariable("FFPROBE_PATH", oldFfprobe);
            ResetFfmpegPathCache();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task FfmpegCancellationPropagatesAndCleansTemporaryOutput()
    {
        if (OperatingSystem.IsWindows())
            throw SkipException.ForSkip("The fake ffmpeg executable uses a Unix shell script.");

        string root = Path.Combine(Path.GetTempPath(), "lte-ffmpeg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string ffmpeg = Path.Combine(root, "ffmpeg");
        string ffprobe = Path.Combine(root, "ffprobe");
        string output = Path.Combine(root, "theme.tmp.mp3");
        string? oldFfmpeg = Environment.GetEnvironmentVariable("FFMPEG_PATH");
        string? oldFfprobe = Environment.GetEnvironmentVariable("FFPROBE_PATH");

        try
        {
            File.WriteAllText(ffprobe, "#!/bin/sh\nprintf '%s\\n' '{\"streams\":[{\"index\":0,\"codec_name\":\"aac\"}],\"format\":{\"duration\":\"120\"}}'\n");
            File.WriteAllText(ffmpeg, "#!/bin/sh\nexec sleep 30\n");
#pragma warning disable CA1416
            File.SetUnixFileMode(ffmpeg, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(ffprobe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
#pragma warning restore CA1416
            Environment.SetEnvironmentVariable("FFMPEG_PATH", ffmpeg);
            Environment.SetEnvironmentVariable("FFPROBE_PATH", ffprobe);
            ResetFfmpegPathCache();

            using var cancellation = new CancellationTokenSource(150);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                FfmpegHelper.ExtractAudioToFileAsync(
                    "sample.mkv", 0, 10, 192, false, "nvdec", output,
                    new NullLogger(), cancellation.Token));

            Assert.False(File.Exists(output));
        }
        finally
        {
            Environment.SetEnvironmentVariable("FFMPEG_PATH", oldFfmpeg);
            Environment.SetEnvironmentVariable("FFPROBE_PATH", oldFfprobe);
            ResetFfmpegPathCache();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task FfmpegFileExtractionPublishesAValidOutputPath()
    {
        if (OperatingSystem.IsWindows())
            throw SkipException.ForSkip("The fake ffmpeg executable uses a Unix shell script.");

        string root = Path.Combine(Path.GetTempPath(), "lte-extract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string ffmpeg = Path.Combine(root, "ffmpeg");
        string output = Path.Combine(root, "folder with spaces", "theme.tmp.mp3");
        string? oldFfmpeg = Environment.GetEnvironmentVariable("FFMPEG_PATH");

        try
        {
            File.WriteAllText(ffmpeg, "#!/bin/sh\nout=''\nfor arg in \"$@\"; do out=\"$arg\"; done\nhead -c 2048 /dev/zero > \"$out\"\n");
#pragma warning disable CA1416
            File.SetUnixFileMode(ffmpeg, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
#pragma warning restore CA1416
            Environment.SetEnvironmentVariable("FFMPEG_PATH", ffmpeg);
            ResetFfmpegPathCache();

            bool extracted = await FfmpegHelper.ExtractAudioToFileAsync(
                "source file with spaces.mkv", 1, 11, 192, false, "nvdec", output,
                new NullLogger(), CancellationToken.None, 1);

            Assert.True(extracted);
            Assert.True(File.Exists(output));
            Assert.Equal(2048, new FileInfo(output).Length);

            bool refusedExisting = await FfmpegHelper.ExtractAudioToFileAsync(
                "source file with spaces.mkv", 1, 11, 192, false, "nvdec", output,
                new NullLogger(), CancellationToken.None, 1);
            Assert.False(refusedExisting);
            Assert.Equal(2048, new FileInfo(output).Length);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FFMPEG_PATH", oldFfmpeg);
            ResetFfmpegPathCache();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task FfmpegUsesInstallRootWhenTheBinaryHasRelativeLoaderLayout()
    {
        if (OperatingSystem.IsWindows())
            throw SkipException.ForSkip("The fake ffmpeg executable uses a Unix shell script.");

        string root = Path.Combine(Path.GetTempPath(), "lte-ffmpeg-layout-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "bin"));
        Directory.CreateDirectory(Path.Combine(root, "lib"));
        string ffmpeg = Path.Combine(root, "bin", "ffmpeg");
        string output = Path.Combine(root, "theme.tmp.mp3");
        string cwdFile = output + ".cwd";
        string? oldFfmpeg = Environment.GetEnvironmentVariable("FFMPEG_PATH");

        try
        {
            // Emby packages the relative ELF loader under the install root.
            File.WriteAllText(Path.Combine(root, "lib", "ld-linux-x86-64.so.2"), "placeholder");
            File.WriteAllText(ffmpeg, "#!/bin/sh\nout=''\nfor arg in \"$@\"; do out=\"$arg\"; done\nhead -c 2048 /dev/zero > \"$out\"\nprintf '%s' \"$PWD\" > \"$out.cwd\"\n");
#pragma warning disable CA1416
            File.SetUnixFileMode(ffmpeg, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
#pragma warning restore CA1416
            Environment.SetEnvironmentVariable("FFMPEG_PATH", ffmpeg);
            ResetFfmpegPathCache();

            bool extracted = await FfmpegHelper.ExtractAudioToFileAsync(
                "source.mkv", 1, 11, 192, false, "", output,
                new NullLogger(), CancellationToken.None, 0);

            Assert.True(extracted);
            Assert.Equal(Path.GetFullPath(root), File.ReadAllText(cwdFile));
        }
        finally
        {
            Environment.SetEnvironmentVariable("FFMPEG_PATH", oldFfmpeg);
            ResetFfmpegPathCache();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ThemeFilePublisherReplacesExistingOutputWithoutLeavingTempFile()
    {
        string root = Path.Combine(Path.GetTempPath(), "lte-publish-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string output = Path.Combine(root, "theme.mp3");
        string temp = Path.Combine(root, "theme.mp3.tmp");

        try
        {
            File.WriteAllText(output, "old");
            File.WriteAllText(temp, "new");
            MethodInfo publisher = typeof(ExtractionTask).GetMethod(
                "PublishThemeFile", BindingFlags.Static | BindingFlags.NonPublic)!;

            publisher.Invoke(null, new object[] { temp, output });

            Assert.Equal("new", File.ReadAllText(output));
            Assert.False(File.Exists(temp));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static void ResetFfmpegPathCache()
    {
        typeof(FfmpegHelper).GetField("_ffmpegPath", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, null);
        typeof(FfmpegHelper).GetField("_ffprobePath", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, null);
    }

    [Fact]
    public void OptionsNormalizeExternalValuesBeforeExecution()
    {
        var options = new LteOptions
        {
            MaxParallelism = 0,
            TvPreferEpisodeNumber = 0,
            AudioBitrateKbps = 999,
            HwDecoderName = "  VAAPI "
        };

        options.Normalize();

        Assert.Equal(1, options.MaxParallelism);
        Assert.Equal(1, options.TvPreferEpisodeNumber);
        Assert.Equal(320, options.AudioBitrateKbps);
        Assert.Equal("vaapi", options.HwDecoderName);
    }

    [Fact]
    public void ExplicitlyMalformedLibraryScopeStaysEmpty()
    {
        Assert.Null(LibraryScopeParser.Parse("  "));
        Assert.Equal(new[] { "12", "34" }, LibraryScopeParser.Parse("12, 34"));
        Assert.Empty(LibraryScopeParser.Parse(", ,"));
        Assert.Empty(LibraryScopeParser.Parse("abc"));
    }

    [Fact]
    public void StrmResolverUsesFirstContentLineAndRejectsUnsafeContent()
    {
        string root = Path.Combine(Path.GetTempPath(), "lte-strm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string valid = Path.Combine(root, "valid.strm");
        string invalid = Path.Combine(root, "invalid.strm");

        try
        {
            File.WriteAllText(valid, "# comment\n\n  https://media.example/video?id=42  \nignored\n");
            File.WriteAllText(invalid, "https://media.example/\"unsafe\"\n");

            Assert.Equal("https://media.example/video?id=42", StrmHelper.ResolveMediaUrl(valid));
            Assert.Null(StrmHelper.ResolveMediaUrl(invalid));
            Assert.Null(StrmHelper.ResolveMediaUrl(Path.Combine(root, "missing.mkv")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void LibraryScopeFilteringPreservesAllAndFailClosedSemantics()
    {
        MethodInfo parseCfIds = typeof(LibraryDbHelper).GetMethod(
            "ParseCfIds", BindingFlags.Static | BindingFlags.NonPublic)!;
        MethodInfo getPhysicalFolderIds = typeof(LibraryDbHelper).GetMethod(
            "GetPhysicalFolderIds", BindingFlags.Static | BindingFlags.NonPublic)!;
        MethodInfo buildMovieFilter = typeof(LibraryDbHelper).GetMethod(
            "BuildMoviePfFilter", BindingFlags.Static | BindingFlags.NonPublic)!;

        Assert.Null(parseCfIds.Invoke(null, new object?[] { null }));
        Assert.Empty((HashSet<long>)parseCfIds.Invoke(null, new object?[] { new[] { "not-a-number" } })!);
        Assert.Null(getPhysicalFolderIds.Invoke(null, new object?[] { "/missing/library.db", null }));
        Assert.Equal("", buildMovieFilter.Invoke(null, new object?[] { null }));
        Assert.Contains("1 = 0", (string)buildMovieFilter.Invoke(
            null, new object?[] { new HashSet<long>() })!);
    }

    [Fact]
    public void LibraryDbQueriesApplyAllAndExplicitScopes()
    {
        string root = Path.Combine(Path.GetTempPath(), "lte-sqlite-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string dbPath = Path.Combine(root, "library.db");

        try
        {
            ExecuteSqlite(dbPath, @"
CREATE TABLE MediaItems (
    Id INTEGER PRIMARY KEY,
    Name TEXT,
    Path TEXT,
    type INTEGER,
    ParentId INTEGER,
    IndexNumber INTEGER,
    ParentIndexNumber INTEGER,
    SeriesId INTEGER,
    SeriesName TEXT
);
CREATE TABLE Chapters3 (ItemId INTEGER, StartPositionTicks INTEGER, MarkerType INTEGER);
CREATE TABLE ItemExtradata (ItemId INTEGER, ExtradataTypeId INTEGER, Value TEXT);
CREATE TABLE AncestorIds2 (ItemId INTEGER, AncestorId INTEGER);
INSERT INTO MediaItems (Id, Name, Path, type) VALUES
    (100, 'Movies', NULL, 4),
    (10, 'Physical', '/media', 3),
    (11, 'Category', '/media/category', 3),
    (12, 'Wrong Physical', '/wrong', 3),
    (1, 'Included', '/media/included.mkv', 5),
    (2, 'Excluded', '/other/excluded.mkv', 5),
    (3, 'Wrong Option', '/wrong/excluded.mkv', 5);
INSERT INTO MediaItems
    (Id, Name, Path, type, ParentId, IndexNumber, ParentIndexNumber, SeriesId, SeriesName)
VALUES
    (200, 'Series', '/media/category/Series', 6, 11, NULL, NULL, NULL, NULL),
    (201, 'Episode', '/media/category/Series/episode.mkv', 8, 200, 1, 1, 200, 'Series');
INSERT INTO ItemExtradata (ItemId, ExtradataTypeId, Value) VALUES
    (100, 3, '{""PathInfos"":[{""Path"":""\/wrong""}],""ContentType"":""tvshows""}'),
    (100, 2, '{""PathInfos"":[{""Path"":""\/media""}],""ContentType"":""movies""}');
INSERT INTO AncestorIds2 (ItemId, AncestorId) VALUES
    (1, 10),
    (3, 12),
    (11, 10),
    (200, 10),
    (201, 10);
INSERT INTO Chapters3 (ItemId, StartPositionTicks, MarkerType) VALUES
    (201, 0, 1),
    (201, 60000000, 2);
");

            Assert.Equal(new[] { "Included", "Excluded", "Wrong Option" },
                LibraryDbHelper.GetAllMovies(null, dbPath).ConvertAll(movie => movie.Name));
            Assert.Equal("movies", LibraryDbHelper.GetLibraries(dbPath)[0].CollectionType);
            Assert.Equal(new[] { "Included" },
                LibraryDbHelper.GetAllMovies(new[] { "100" }, dbPath).ConvertAll(movie => movie.Name));
            Assert.Single(LibraryDbHelper.GetTvSeriesForFallback(null, new[] { "100" }, dbPath));
            var introSamples = LibraryDbHelper.GetIntroEpisodesPerSeries(
                0, 1, 5, new[] { "100" }, dbPath,
                out int skippedNoTargetEpisode, out HashSet<long> markedSeries);
            Assert.Single(introSamples);
            Assert.Equal(0, skippedNoTargetEpisode);
            Assert.Contains(200L, markedSeries);
            Assert.Empty(LibraryDbHelper.GetAllMovies(new[] { "not-a-number" }, dbPath));
        }
        catch (DllNotFoundException)
        {
            throw SkipException.ForSkip("libsqlite3.so.0 is unavailable on this test host.");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static void ExecuteSqlite(string dbPath, string sql)
    {
        IntPtr db = IntPtr.Zero;
        IntPtr error = IntPtr.Zero;
        int result = sqlite3_open_v2(dbPath, out db, 2 | 4, IntPtr.Zero);
        if (result != 0)
            throw new InvalidOperationException("sqlite3_open_v2 failed with code " + result);

        try
        {
            result = sqlite3_exec(db, sql, IntPtr.Zero, IntPtr.Zero, out error);
            if (result != 0)
            {
                string message = error == IntPtr.Zero ? "unknown" : Marshal.PtrToStringAnsi(error) ?? "unknown";
                throw new InvalidOperationException("sqlite3_exec failed with code " + result + ": " + message);
            }
        }
        finally
        {
            if (error != IntPtr.Zero) sqlite3_free(error);
            if (db != IntPtr.Zero) sqlite3_close(db);
        }
    }

    [DllImport("libsqlite3.so.0", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_open_v2(string filename, out IntPtr db, int flags, IntPtr vfs);

    [DllImport("libsqlite3.so.0", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close(IntPtr db);

    [DllImport("libsqlite3.so.0", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_exec(
        IntPtr db, string sql, IntPtr callback, IntPtr argument, out IntPtr errorMessage);

    [DllImport("libsqlite3.so.0", CallingConvention = CallingConvention.Cdecl)]
    private static extern void sqlite3_free(IntPtr pointer);

    [Fact]
    public void FailureTrackerPersistsToTheConfiguredDataPath()
    {
        string dataPath = Path.Combine(Path.GetTempPath(), "lte-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var tracker = new FailureTracker(3, dataPath);
            Assert.Equal(1, tracker.RecordFailure("movie:42"));
            Assert.Equal(1, tracker.RecordFailure("tv:7"));

            var reloaded = new FailureTracker(3, dataPath);
            Assert.False(reloaded.IsBlacklisted("movie:42"));
            Assert.False(reloaded.ShouldFallbackExtract("movie:42"));
            Assert.False(reloaded.IsBlacklisted("tv:7"));
        }
        finally
        {
            if (Directory.Exists(dataPath)) Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void FailureTrackerUsesFallbackAndBlacklistThresholds()
    {
        string dataPath = Path.Combine(Path.GetTempPath(), "lte-thresholds-" + Guid.NewGuid().ToString("N"));
        try
        {
            var tracker = new FailureTracker(3, dataPath);
            Assert.False(tracker.ShouldFallbackExtract("movie:99"));
            Assert.False(tracker.IsBlacklisted("movie:99"));

            for (int i = 0; i < 3; i++) tracker.RecordFailure("movie:99");
            Assert.True(tracker.ShouldFallbackExtract("movie:99"));
            Assert.False(tracker.IsBlacklisted("movie:99"));

            for (int i = 0; i < 3; i++) tracker.RecordFailure("movie:99");
            Assert.False(tracker.ShouldFallbackExtract("movie:99"));
            Assert.True(tracker.IsBlacklisted("movie:99"));
        }
        finally
        {
            if (Directory.Exists(dataPath)) Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void FailureTrackerKeepsConcurrentUpdates()
    {
        string dataPath = Path.Combine(Path.GetTempPath(), "lte-concurrent-failures-" + Guid.NewGuid().ToString("N"));
        try
        {
            var tracker = new FailureTracker(3, dataPath);
            Parallel.For(0, 16, _ => tracker.RecordFailure("movie:concurrent"));

            var reloaded = new FailureTracker(3, dataPath);
            Assert.True(reloaded.IsBlacklisted("movie:concurrent"));
        }
        finally
        {
            if (Directory.Exists(dataPath)) Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void FailureTrackerMergesUpdatesFromSeparateInstances()
    {
        string dataPath = Path.Combine(Path.GetTempPath(), "lte-concurrent-instances-" + Guid.NewGuid().ToString("N"));
        try
        {
            var first = new FailureTracker(3, dataPath);
            var second = new FailureTracker(3, dataPath);
            Parallel.Invoke(
                () => { for (int i = 0; i < 8; i++) first.RecordFailure("movie:first"); },
                () => { for (int i = 0; i < 8; i++) second.RecordFailure("movie:second"); });

            var reloaded = new FailureTracker(3, dataPath);
            Assert.True(reloaded.IsBlacklisted("movie:first"));
            Assert.True(reloaded.IsBlacklisted("movie:second"));
        }
        finally
        {
            if (Directory.Exists(dataPath)) Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void FailureTrackerReleasesBlacklistAfterCooldown()
    {
        string dataPath = Path.Combine(Path.GetTempPath(), "lte-cooldown-" + Guid.NewGuid().ToString("N"));
        DateTime now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        try
        {
            var tracker = new FailureTracker(
                3,
                dataPath,
                TimeSpan.FromHours(1),
                () => now);

            for (int i = 0; i < 6; i++)
                tracker.RecordFailure("movie:cooldown", "extract", "/media/a.mkv");

            Assert.True(tracker.IsBlacklisted("movie:cooldown", "/media/a.mkv"));
            now = now.AddHours(1).AddSeconds(1);
            Assert.False(tracker.IsBlacklisted("movie:cooldown", "/media/a.mkv"));
        }
        finally
        {
            if (Directory.Exists(dataPath)) Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void FailureTrackerResetsCountWhenSourceIdentityChanges()
    {
        string dataPath = Path.Combine(Path.GetTempPath(), "lte-source-change-" + Guid.NewGuid().ToString("N"));
        try
        {
            var tracker = new FailureTracker(3, dataPath);
            for (int i = 0; i < 6; i++)
                tracker.RecordFailure("movie:source", "extract", "/media/old.mkv");

            Assert.True(tracker.IsBlacklisted("movie:source", "/media/old.mkv"));
            Assert.False(tracker.IsBlacklisted("movie:source", "/media/new.mkv"));
            Assert.Equal(1, tracker.RecordFailure("movie:source", "probe", "/media/new.mkv"));
            Assert.False(tracker.ShouldFallbackExtract("movie:source", "/media/new.mkv"));
        }
        finally
        {
            if (Directory.Exists(dataPath)) Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void FailureTrackerReadsLegacyLineFormatAndCanResetAll()
    {
        string dataPath = Path.Combine(Path.GetTempPath(), "lte-legacy-failures-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataPath);
        string filePath = Path.Combine(dataPath, "lte-failures.json");
        try
        {
            File.WriteAllText(filePath, "{\"key\":\"movie:legacy\",\"count\":6}\n");
            var tracker = new FailureTracker(3, dataPath);

            // Legacy records receive a fresh cooldown timestamp during migration.
            Assert.True(tracker.IsBlacklisted("movie:legacy"));
            Assert.Equal(1, tracker.ResetAll());
            Assert.False(tracker.IsBlacklisted("movie:legacy"));
        }
        finally
        {
            if (Directory.Exists(dataPath)) Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void FailureTrackerMigratesLegacyTimestampAndExpiresAfterCooldown()
    {
        string dataPath = Path.Combine(Path.GetTempPath(), "lte-legacy-timestamp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataPath);
        string filePath = Path.Combine(dataPath, "lte-failures.json");
        DateTime now = new DateTime(2026, 12, 28, 0, 0, 0, DateTimeKind.Utc);
        try
        {
            File.WriteAllText(filePath,
                "[{\"key\":\"movie:legacy-time\",\"count\":6,\"lastFailureUtc\":\"2026-12-28T00:00:00.0000000Z\",\"errorCategory\":\"legacy\"}]");
            var tracker = new FailureTracker(3, dataPath, TimeSpan.FromHours(1), () => now);

            Assert.True(tracker.IsBlacklisted("movie:legacy-time"));
            var reloaded = new FailureTracker(3, dataPath, TimeSpan.FromHours(1), () => now.AddHours(2));
            Assert.False(reloaded.IsBlacklisted("movie:legacy-time"));
        }
        finally
        {
            if (Directory.Exists(dataPath)) Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void FailureTrackerPersistsSourcePathsContainingBraces()
    {
        string dataPath = Path.Combine(Path.GetTempPath(), "lte-braced-source-" + Guid.NewGuid().ToString("N"));
        try
        {
            const string source = "/media/series {tmdb-123}/episode.mkv";
            var tracker = new FailureTracker(3, dataPath);
            tracker.RecordFailure("tv:braced", "probe", source);

            var reloaded = new FailureTracker(3, dataPath);
            for (int i = 0; i < 5; i++)
                reloaded.RecordFailure("tv:braced", "probe", source);

            Assert.True(reloaded.IsBlacklisted("tv:braced", source));
            Assert.False(reloaded.IsBlacklisted("tv:braced", "/media/series {tmdb-456}/episode.mkv"));
            Assert.DoesNotContain(source, File.ReadAllText(Path.Combine(dataPath, "lte-failures.json")));
        }
        finally
        {
            if (Directory.Exists(dataPath)) Directory.Delete(dataPath, true);
        }
    }
}
