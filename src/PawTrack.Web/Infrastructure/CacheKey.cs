using System.Globalization;

namespace PawTrack.Web.Infrastructure;

// The version is part of every key, so bumping it makes all existing entries unreachable: the next request for each
// key misses and caches a fresh value, and the old entries expire on their own. This is helpful during a deploy.
// Builds keys like "v1:visits:1:250:Dog:Salem%3AOR". Each part is escaped so a ':' inside a value can't move the
// boundary between parts (species "Dog" + city "Salem:OR" and species "Dog:Salem" + city "OR" would otherwise share a key).
// Bump Version when the key format or a cached type changes, so entries already in Redis aren't read as the new shape.
public static class CacheKey
{
    private const string Version = "v1";

    public static string For(string name, params object?[] parts) =>
        string.Join(':', parts.Select(Escape).Prepend(name).Prepend(Version));

    // null and "" both become an empty part; endpoints already treat an empty filter as no filter.
    private static string Escape(object? part) => Uri.EscapeDataString(Convert.ToString(part, CultureInfo.InvariantCulture) ?? "");
}
