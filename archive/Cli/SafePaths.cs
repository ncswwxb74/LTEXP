namespace LTEXP.Cli;

internal static class SafePaths
{
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    internal static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    internal static bool Contains(string parent, string child) => Full(parent).Equals(Full(child), Comparison) || Full(child).StartsWith(Path.EndsInDirectorySeparator(Full(parent)) ? Full(parent) : Full(parent) + Path.DirectorySeparatorChar, Comparison);
    internal static void Separate(string first, string second)
    {
        if (Contains(first, second) || Contains(second, first)) throw new IOException($"Directories must be disjoint: {first}, {second}");
    }
    internal static void NoLinks(string path)
    {
        for (var info = new DirectoryInfo(Full(path)); info != null; info = info.Parent)
        {
            try { if ((File.GetAttributes(info.FullName) & FileAttributes.ReparsePoint) != 0) throw new IOException($"Reparse point in path: {info.FullName}"); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
    internal static void ValidateName(string name)
    {
        string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (string.IsNullOrEmpty(name) || name.EndsWith(' ') || name.EndsWith('.') || name.Any(c => c < 32 || "<>:\"/\\|?*".Contains(c)) ||
            stem is "CON" or "AUX" or "PRN" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(stem[3]))) throw new InvalidDataException($"Unrepresentable Windows name: {name}");
    }
    internal static string Child(string root, string relative)
    {
        if (relative == "") return Full(root);
        foreach (string part in relative.Split('/')) ValidateName(part);
        var path = Path.Join(Full(root), relative.Replace('/', Path.DirectorySeparatorChar));
        NoLinks(path);
        return path;
    }
}
