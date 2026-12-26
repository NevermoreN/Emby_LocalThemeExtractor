using System;
using System.IO;

namespace LocalThemeExtractor;

internal static class StrmHelper
{
	public static string ResolveMediaUrl(string itemPath)
	{
		if (string.IsNullOrWhiteSpace(itemPath))
		{
			return null;
		}
		if (string.Equals(Path.GetExtension(itemPath), ".strm", StringComparison.OrdinalIgnoreCase))
		{
			try
			{
				foreach (string rawLine in File.ReadAllLines(itemPath))
				{
					string text = rawLine.Trim();
					if (text.Length == 0 || text.StartsWith("#", StringComparison.Ordinal))
						continue;
					if (text.IndexOfAny(new[] { '\r', '\n', '\0', '\"' }) >= 0)
						return null;
					return text;
				}
				return null;
			}
			catch
			{
				return null;
			}
		}
		if (!File.Exists(itemPath))
		{
			return null;
		}
		return itemPath;
	}

	public static string GetItemDirectory(string itemPath)
	{
		if (string.IsNullOrEmpty(itemPath))
		{
			return null;
		}
		if (File.Exists(itemPath))
		{
			return Path.GetDirectoryName(itemPath);
		}
		if (Directory.Exists(itemPath))
		{
			return itemPath;
		}
		return null;
	}
}
