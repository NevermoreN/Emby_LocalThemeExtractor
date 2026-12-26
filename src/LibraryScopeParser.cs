using System;
using System.Collections.Generic;

namespace LocalThemeExtractor;

internal static class LibraryScopeParser
{
    public static HashSet<string> Parse(string scope)
    {
        if (string.IsNullOrWhiteSpace(scope)) return null;

        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (string part in scope.Split(','))
        {
            string id = part.Trim();
            if (!string.IsNullOrEmpty(id)) result.Add(id);
        }

        foreach (string id in result)
        {
            if (!long.TryParse(id, out _))
                return new HashSet<string>(StringComparer.Ordinal);
        }

        // An explicit selection with no usable tokens remains empty. Numeric
        // validation happens before the database filter is built.
        return result;
    }
}
