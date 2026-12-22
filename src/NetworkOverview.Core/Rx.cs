using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace NetworkOverview.Core;

/// <summary>Case-insensitive pattern tests that keep every pattern. The classification rules use far more patterns
/// than the 15 that the static Regex methods cache, so most of them were parsed again for every device.</summary>
internal static class Rx
{
    static readonly ConcurrentDictionary<string, Regex> cache = new();

    public static bool IsMatch(string input, string pattern) =>
        cache.GetOrAdd(pattern, static p => new Regex(p, RegexOptions.IgnoreCase)).IsMatch(input);
}
