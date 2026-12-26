using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace LocalThemeExtractor;

internal static class LibraryDbHelper
{
	public struct LibraryInfo
	{
		public string Id;

		public string Name;

		public string CollectionType;
	}

	public struct IntroMarker
	{
		public long ItemId;

		public double StartSec;

		public double EndSec;
	}

	public struct EpisodeInfo
	{
		public long ItemId;

		public string Path;

		public long SeriesItemId;

		public string SeriesName;

		public string SeriesPath;

		public int SeasonNumber;

		public int EpisodeNumber;
	}

	public struct MovieInfo
	{
		public long ItemId;

		public string Name;

		public string Path;
	}

	private const int TypePhysicalFolder = 3;

	private const int TypeCollectionFolder = 4;

	private const int TypeMovie = 5;

	private const int TypeSeries = 6;

	private const int TypeEpisode = 8;

	// ItemExtradataTypes identifies type 2 as LibraryOptions in current Emby
	// databases. Type 3 is retained as a compatibility fallback for variants
	// that stored the same payload under the newer id.
	private const int ExtradataLibraryOptions = 2;

	private const int LegacyExtradataLibraryOptions = 3;

	private const int MarkerIntroStart = 1;

	private const int MarkerIntroEnd = 2;

	public static List<LibraryInfo> GetLibraries(string dbPath)
	{
		List<LibraryInfo> result = new List<LibraryInfo>();
		if (!File.Exists(dbPath))
		{
			return result;
		}
		string sql = "SELECT cf.Id, cf.Name, COALESCE((SELECT Value FROM ItemExtradata ie3 WHERE ie3.ItemId = cf.Id AND ie3.ExtradataTypeId = " + ExtradataLibraryOptions + " LIMIT 1), (SELECT Value FROM ItemExtradata ie2 WHERE ie2.ItemId = cf.Id AND ie2.ExtradataTypeId = " + LegacyExtradataLibraryOptions + " LIMIT 1)) FROM MediaItems cf WHERE cf.type = " + 4 + " ORDER BY cf.Name";
		SqliteReader.Query(dbPath, sql, delegate(Func<int, object> read)
		{
			string id = SqliteReader.GetLong(read, 0, 0L).ToString();
			string name = SqliteReader.GetString(read, 1) ?? "";
			string collectionType = ParseContentType(SqliteReader.GetString(read, 2) ?? "");
			result.Add(new LibraryInfo
			{
				Id = id,
				Name = name,
				CollectionType = collectionType
			});
		});
		return result;
	}

	/// <summary>
	/// 每部剧挑一集作为主题曲来源。
	/// 规则：只认「目标季的第 preferEpisode 集」（默认 S01E02）——第 1 集常有冷开场、
	/// 片头位置不同甚至没有 OP，第 2 集才是这部剧片头的稳定形态。
	/// 目标季 = preferSeason；preferSeason 传 0 时取有片头标记的最早正季；若整部剧
	/// 都没有正季号（无季号/绝对集数编排的动画，DB 里季号为 NULL→0），则按季 0 匹配。
	/// 存在正季时 S00 特别篇仍被排除——特别篇的片头往往和正片不是一首。
	/// 目标集不存在（或该集没有合格的片头标记）就整部剧跳过，不退而求其次选别的集。
	/// 跳过的数量通过 skippedNoTargetEpisode 返回；allMarkedSeriesIds 返回**所有**有合格
	/// 片头标记的系列 Id（含被跳过的）——调用方必须用它做片尾回退的排除表，否则被
	/// 跳过的剧会漏进片尾回退线被改做片尾提取。
	/// </summary>
	public static List<(EpisodeInfo ep, IntroMarker intro)> GetIntroEpisodesPerSeries(int preferSeason, int preferEpisode, int minIntroSeconds, ICollection<string> libraryIds, string dbPath, out int skippedNoTargetEpisode, out HashSet<long> allMarkedSeriesIds)
	{
		skippedNoTargetEpisode = 0;
		allMarkedSeriesIds = new HashSet<long>();
		List<(EpisodeInfo, IntroMarker)> list = new List<(EpisodeInfo, IntroMarker)>();
		if (!File.Exists(dbPath))
		{
			return list;
		}
		Dictionary<long, IntroMarker> episodeMarkers = new Dictionary<long, IntroMarker>();
		SqliteReader.Query(dbPath, "SELECT ItemId, StartPositionTicks, MarkerType FROM Chapters3 WHERE MarkerType IN (" + 1 + "," + 2 + ") ORDER BY ItemId, StartPositionTicks", delegate(Func<int, object> read)
		{
			long long4 = SqliteReader.GetLong(read, 0, 0L);
			long long5 = SqliteReader.GetLong(read, 1, 0L);
			int int3 = SqliteReader.GetInt(read, 2);
			double num3 = (double)long5 / 10000000.0;
			switch (int3)
			{
			case 1:
				episodeMarkers[long4] = new IntroMarker
				{
					ItemId = long4,
					StartSec = num3,
					EndSec = -1.0
				};
				break;
			case 2:
			{
				if (episodeMarkers.TryGetValue(long4, out var value4) && value4.EndSec < 0.0)
				{
					if (num3 - value4.StartSec >= (double)minIntroSeconds)
					{
						episodeMarkers[long4] = new IntroMarker
						{
							ItemId = long4,
							StartSec = value4.StartSec,
							EndSec = num3
						};
					}
					else
					{
						episodeMarkers.Remove(long4);
					}
				}
				break;
			}
			}
		});
		foreach (long item3 in (from kv in episodeMarkers
			where kv.Value.EndSec < 0.0
			select kv.Key).ToList())
		{
			episodeMarkers.Remove(item3);
		}
		if (episodeMarkers.Count == 0)
		{
			return list;
		}
		HashSet<long> physicalFolderIds = GetPhysicalFolderIds(dbPath, ParseCfIds(libraryIds));
		string text = string.Join(",", episodeMarkers.Keys);
		string text2 = BuildSeriesPfFilter(physicalFolderIds);
		Dictionary<long, List<(EpisodeInfo, IntroMarker)>> seriesMap = new Dictionary<long, List<(EpisodeInfo, IntroMarker)>>();
		SqliteReader.Query(dbPath, "SELECT ep.Id, ep.Path, ep.IndexNumber, ep.ParentIndexNumber,       ep.SeriesId, ep.SeriesName FROM MediaItems ep WHERE ep.type = " + 8 + "   AND ep.Id IN (" + text + ")   " + text2, delegate(Func<int, object> read)
		{
			long long2 = SqliteReader.GetLong(read, 0, 0L);
			string path = SqliteReader.GetString(read, 1) ?? "";
			int @int = SqliteReader.GetInt(read, 2);
			int int2 = SqliteReader.GetInt(read, 3);
			long long3 = SqliteReader.GetLong(read, 4, 0L);
			string seriesName = SqliteReader.GetString(read, 5) ?? "";
			if (episodeMarkers.TryGetValue(long2, out var value3))
			{
				EpisodeInfo episodeInfo = default(EpisodeInfo);
				episodeInfo.ItemId = long2;
				episodeInfo.Path = path;
				episodeInfo.SeriesItemId = long3;
				episodeInfo.SeriesName = seriesName;
				episodeInfo.SeasonNumber = int2;
				episodeInfo.EpisodeNumber = @int;
				EpisodeInfo item2 = episodeInfo;
				if (!seriesMap.ContainsKey(long3))
				{
					seriesMap[long3] = new List<(EpisodeInfo, IntroMarker)>();
				}
				seriesMap[long3].Add((item2, value3));
			}
		});
		if (seriesMap.Count == 0)
		{
			return list;
		}
		// 在按目标集过滤之前记下所有有合格标记的系列——排除表的语义必须是
		// 「有片头标记」而不是「命中了目标集」
		allMarkedSeriesIds.UnionWith(seriesMap.Keys);
		string text3 = string.Join(",", seriesMap.Keys);
		Dictionary<long, string> seriesPaths = new Dictionary<long, string>();
		SqliteReader.Query(dbPath, "SELECT Id, Path FROM MediaItems WHERE type = " + 6 + "   AND Id IN (" + text3 + ")", delegate(Func<int, object> read)
		{
			long @long = SqliteReader.GetLong(read, 0, 0L);
			string value2 = SqliteReader.GetString(read, 1) ?? "";
			seriesPaths[@long] = value2;
		});
		foreach (KeyValuePair<long, List<(EpisodeInfo, IntroMarker)>> item4 in seriesMap)
		{
			List<(EpisodeInfo, IntroMarker)> candidates = item4.Value;

			// 目标季。preferSeason > 0 时锁定该季（默认 1）；传 0 时取有片头标记的最早
			// 正季。全剧都没有正季号 = 无季号编排（绝对集数动画，DB 里季号 NULL→0），
			// 不是特别篇，此时按季 0 匹配；存在正季时 S00 特别篇仍被排除。
			int targetSeason = preferSeason;
			if (targetSeason <= 0)
			{
				targetSeason = int.MaxValue;
				foreach (var c in candidates)
				{
					if (c.Item1.SeasonNumber > 0 && c.Item1.SeasonNumber < targetSeason)
					{
						targetSeason = c.Item1.SeasonNumber;
					}
				}
				if (targetSeason == int.MaxValue)
				{
					targetSeason = 0;
				}
			}

			// 只认目标季的第 preferEpisode 集。这一集没有（或它的片头标记没通过
			// minIntroSeconds 过滤）就整部剧跳过，不回退到其它集。
			bool picked = false;
			foreach (var c in candidates)
			{
				if (c.Item1.SeasonNumber != targetSeason || c.Item1.EpisodeNumber != preferEpisode)
				{
					continue;
				}
				EpisodeInfo item = c.Item1;
				seriesPaths.TryGetValue(item.SeriesItemId, out item.SeriesPath);
				list.Add((item, c.Item2));
				picked = true;
				break;
			}
			if (!picked)
			{
				skippedNoTargetEpisode++;
			}
		}
		return list;
	}

	public static List<EpisodeInfo> GetTvSeriesForFallback(HashSet<long> excludeSeriesIds, ICollection<string> libraryIds, string dbPath)
	{
		List<EpisodeInfo> list = new List<EpisodeInfo>();
		if (!File.Exists(dbPath))
		{
			return list;
		}
		string text = BuildSeriesPfFilter(GetPhysicalFolderIds(dbPath, ParseCfIds(libraryIds)));
		string sql = "SELECT ep.Id, ep.Path, ep.IndexNumber, ep.ParentIndexNumber,       ep.SeriesId, ep.SeriesName FROM MediaItems ep INNER JOIN (   SELECT SeriesId,          MAX(ParentIndexNumber * 10000 + IndexNumber) as maxKey   FROM MediaItems   WHERE type = " + 8 + "     AND Path IS NOT NULL   GROUP BY SeriesId ) best ON ep.SeriesId = best.SeriesId       AND (ep.ParentIndexNumber * 10000 + ep.IndexNumber) = best.maxKey WHERE ep.type = " + 8 + "   AND ep.Path IS NOT NULL   " + text;
		Dictionary<long, EpisodeInfo> seriesMap = new Dictionary<long, EpisodeInfo>();
		SqliteReader.Query(dbPath, sql, delegate(Func<int, object> read)
		{
			long long2 = SqliteReader.GetLong(read, 0, 0L);
			string path = SqliteReader.GetString(read, 1) ?? "";
			int @int = SqliteReader.GetInt(read, 2);
			int int2 = SqliteReader.GetInt(read, 3);
			long long3 = SqliteReader.GetLong(read, 4, 0L);
			string seriesName = SqliteReader.GetString(read, 5) ?? "";
			if ((excludeSeriesIds == null || !excludeSeriesIds.Contains(long3)) && !seriesMap.ContainsKey(long3))
			{
				seriesMap[long3] = new EpisodeInfo
				{
					ItemId = long2,
					Path = path,
					SeriesItemId = long3,
					SeriesName = seriesName,
					SeasonNumber = int2,
					EpisodeNumber = @int
				};
			}
		});
		if (seriesMap.Count == 0)
		{
			return list;
		}
		string text2 = string.Join(",", seriesMap.Keys);
		Dictionary<long, string> seriesPaths = new Dictionary<long, string>();
		SqliteReader.Query(dbPath, "SELECT Id, Path FROM MediaItems WHERE type = " + 6 + "   AND Id IN (" + text2 + ")", delegate(Func<int, object> read)
		{
			long @long = SqliteReader.GetLong(read, 0, 0L);
			string value2 = SqliteReader.GetString(read, 1) ?? "";
			seriesPaths[@long] = value2;
		});
		foreach (KeyValuePair<long, EpisodeInfo> item in seriesMap)
		{
			EpisodeInfo value = item.Value;
			seriesPaths.TryGetValue(value.SeriesItemId, out value.SeriesPath);
			list.Add(value);
		}
		return list;
	}

	public static List<MovieInfo> GetAllMovies(ICollection<string> libraryIds, string dbPath)
	{
		List<MovieInfo> result = new List<MovieInfo>();
		if (!File.Exists(dbPath))
		{
			return result;
		}
		string text = BuildMoviePfFilter(GetPhysicalFolderIds(dbPath, ParseCfIds(libraryIds)));
		SqliteReader.Query(dbPath, "SELECT Id, Name, Path FROM MediaItems WHERE type = " + 5 + "   AND Path IS NOT NULL   " + text, delegate(Func<int, object> read)
		{
			long @long = SqliteReader.GetLong(read, 0, 0L);
			string name = SqliteReader.GetString(read, 1) ?? "";
			string path = SqliteReader.GetString(read, 2) ?? "";
			result.Add(new MovieInfo
			{
				ItemId = @long,
				Name = name,
				Path = path
			});
		});
		return result;
	}

	private static HashSet<long> ParseCfIds(ICollection<string> cfIds)
	{
		// null means that the user left the scope empty and explicitly requested all
		// libraries. An empty set means that a non-empty scope was supplied but no
		// valid numeric library id could be parsed. Keep those cases distinct so a
		// malformed selection cannot silently widen the scan to every library.
		if (cfIds == null)
		{
			return null;
		}
		HashSet<long> hashSet = new HashSet<long>();
		foreach (string cfId in cfIds)
		{
			if (long.TryParse(cfId, out var result))
			{
				hashSet.Add(result);
			}
		}
		return hashSet;
	}

	private static HashSet<long> GetPhysicalFolderIds(string dbPath, HashSet<long> cfIds)
	{
		if (cfIds == null)
		{
			// A null scope means that the user selected all libraries. Preserve the
			// null marker so the caller can omit the physical-folder filter.
			return null;
		}

		HashSet<long> pfIds = new HashSet<long>();
		if (cfIds.Count == 0)
		{
			return pfIds;
		}
		string text = string.Join(",", cfIds);
		HashSet<string> physicalPaths = new HashSet<string>(StringComparer.Ordinal);
		string optionsSql = "SELECT Value FROM ItemExtradata WHERE ExtradataTypeId = " + ExtradataLibraryOptions + "   AND ItemId IN (" + text + ") UNION ALL SELECT Value FROM ItemExtradata legacy WHERE legacy.ExtradataTypeId = " + LegacyExtradataLibraryOptions + "   AND legacy.ItemId IN (" + text + ")   AND NOT EXISTS (SELECT 1 FROM ItemExtradata current WHERE current.ItemId = legacy.ItemId AND current.ExtradataTypeId = " + ExtradataLibraryOptions + ")";
		SqliteReader.Query(dbPath, optionsSql, delegate(Func<int, object> read)
		{
			foreach (string item in ParsePathInfos(SqliteReader.GetString(read, 0) ?? ""))
			{
				if (!string.IsNullOrEmpty(item))
				{
					physicalPaths.Add(item);
				}
			}
		});
		if (physicalPaths.Count == 0)
		{
			return pfIds;
		}
		List<string> list = new List<string>();
		foreach (string item2 in physicalPaths)
		{
			list.Add("'" + item2.Replace("'", "''") + "'");
		}
		SqliteReader.Query(dbPath, "SELECT Id FROM MediaItems WHERE type = " + 3 + "   AND Path IN (" + string.Join(",", list) + ")", delegate(Func<int, object> read)
		{
			pfIds.Add(SqliteReader.GetLong(read, 0, 0L));
		});
		return pfIds;
	}

	private static string BuildSeriesPfFilter(HashSet<long> allowedPfIds)
	{
		if (allowedPfIds == null)
		{
			return "";
		}
		if (allowedPfIds.Count == 0)
		{
			return "AND 1 = 0";
		}
		string text = string.Join(",", allowedPfIds);
		return "AND ep.SeriesId IN (SELECT ItemId FROM AncestorIds2 WHERE AncestorId IN (" + text + ")   AND ItemId IN (SELECT Id FROM MediaItems WHERE type = " + 6 + "))";
	}

	private static string BuildMoviePfFilter(HashSet<long> allowedPfIds)
	{
		if (allowedPfIds == null)
		{
			return "";
		}
		if (allowedPfIds.Count == 0)
		{
			return "AND 1 = 0";
		}
		string text = string.Join(",", allowedPfIds);
		return "AND Id IN (SELECT ItemId FROM AncestorIds2 WHERE AncestorId IN (" + text + "))";
	}

	private static List<string> ParsePathInfos(string json)
	{
		List<string> list = new List<string>();
		if (string.IsNullOrEmpty(json))
		{
			return list;
		}
		Match match = Regex.Match(json, "\"PathInfos\"\\s*:\\s*\\[([^\\]]*)\\]", RegexOptions.Singleline);
		if (!match.Success)
		{
			return list;
		}
		foreach (Match item in Regex.Matches(match.Groups[1].Value, "\"Path\"\\s*:\\s*\"([^\"]+)\""))
		{
			if (item.Success)
			{
				string path = item.Groups[1].Value
					.Replace("\\\\", "\\")
					.Replace("\\\"", "\"")
					.Replace("\\/", "/");
				list.Add(path);
			}
		}
		return list;
	}

	private static string ParseContentType(string json)
	{
		if (string.IsNullOrEmpty(json))
		{
			return "";
		}
		int num = json.IndexOf("\"ContentType\":\"", StringComparison.Ordinal);
		if (num < 0)
		{
			return "";
		}
		int num2 = num + "\"ContentType\":\"".Length;
		int num3 = json.IndexOf('"', num2);
		if (num3 < 0)
		{
			return "";
		}
		return json.Substring(num2, num3 - num2);
	}
}
