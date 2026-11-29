using System;
using System.Linq;

namespace LTEXP.Archive.Sources;

internal sealed record SourcePaths(string RootPath, string Anchor, string[] Components)
{
    internal static SourcePaths ParseRoot(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        path = path.Replace('/', '\\');
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        string anchor;
        string[] components;
        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\')
        {
            anchor = @"\\?\" + char.ToUpperInvariant(path[0]) + @":\";
            components = SplitTail(path[3..]);
        }
        else if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            string[] network = SplitTail(path[2..]);
            if (network.Length < 2 || !IsSafeComponent(network[0]) || !IsSafeComponent(network[1]))
                throw new ArgumentException("Expected an absolute UNC share path.", nameof(path));
            anchor = @"\\?\UNC\" + network[0] + "\\" + network[1] + "\\";
            components = network[2..];
        }
        else throw new ArgumentException("Expected an absolute Windows drive or UNC share path.", nameof(path));
        if (components.Any(component => !IsSafeComponent(component)))
            throw new ArgumentException("The source root contains an unsafe Windows path component.", nameof(path));
        return new(anchor + string.Join('\\', components), anchor, components);
    }

    private static string[] SplitTail(string path)
    {
        if (path.Length == 0) return Array.Empty<string>();
        if (path.EndsWith('\\')) path = path[..^1];
        return path.Split('\\');
    }

    internal static bool IsSafeComponent(string name)
    {
        if (!IsSafeStreamName(name) || name.EndsWith('.') || name.EndsWith(' ') || name.Any(char.IsControl))
            return false;
        int firstDot = name.IndexOf('.');
        string stem = (firstDot < 0 ? name : name[..firstDot]).TrimEnd(' ').ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
            !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
              "123456789\u00b9\u00b2\u00b3".Contains(stem[3]));
    }

    internal static bool IsSafeStreamName(string name)
    {
        if (name.Length == 0) return false;
        for (int index = 0; index < name.Length; index++)
        {
            char c = name[index];
            if (c is '\0' or '\\' or '/' or ':' or '<' or '>' or '"' or '|' or '?' or '*') return false;
            if (char.IsHighSurrogate(c))
            {
                if (++index >= name.Length || !char.IsLowSurrogate(name[index])) return false;
            }
            else if (char.IsLowSurrogate(c)) return false;
        }
        return true;
    }
}

