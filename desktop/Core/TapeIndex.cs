using System.Globalization;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;

namespace LTEXP.Desktop.Core;

public sealed record IndexEntry(string Name, string TapePath, bool IsFolder, long? Size,
    string Modified, IReadOnlyList<IndexEntry> Children, ulong? FileUid = null)
{
    public override string ToString() => Name;
    public string SizeText => Size is { } bytes ? $"{bytes:N0} B" : "";
    internal DateTimeOffset? ModifiedUtc => DateTimeOffset.TryParse(Modified, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal, out var date) ? date.ToUniversalTime() : null;
    public string DisplayModified => ModifiedUtc is { } date ? date.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : Modified;
    public string DisplayType => IsFolder ? LTEXP.Desktop.Ui.Text("File folder") :
        Path.GetExtension(Name) is { Length: > 1 } extension ?
            LTEXP.Desktop.Ui.Format("{0} file", extension[1..].ToUpperInvariant()) : LTEXP.Desktop.Ui.Text("File");
    public string Glyph => IsFolder ? "\uE8B7" : "\uE8A5";
}

internal sealed record TapeIndex(string Name, string Volume, string Generation, IndexEntry Root,
    IReadOnlyList<IndexEntry> Entries)
{
    // Legacy LTOG snapshots use LTFS element names independently of XML namespaces.
    public static TapeIndex Read(Stream source)
    {
        using var reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        var index = XDocument.Load(reader, LoadOptions.PreserveWhitespace).Root;
        if (index?.Name.LocalName != "ltfsindex" || Child(index, "directory") is not { } tree)
            throw new InvalidDataException("This XML does not contain an LTFS index directory.");

        var entries = new List<IndexEntry>();
        var root = ReadEntry(tree, "/", 0, entries);
        var volume = Text(index, "volumeuuid").Trim();
        var generation = Text(index, "generationnumber").Trim();
        return new(string.IsNullOrWhiteSpace(root.Name) ? (volume.Length > 0 ? volume : LTEXP.Desktop.Ui.Text("Unlabeled volume")) : root.Name,
            volume, generation.Length > 0 ? generation : "?", root, entries);
    }

    private static IndexEntry ReadEntry(XElement element, string parent, int depth, List<IndexEntry> entries)
    {
        if (depth > 512) throw new InvalidDataException("The index directory tree exceeds 512 levels.");
        bool folder = element.Name.LocalName == "directory";
        var nameElement = Child(element, "name");
        var name = ReadName(nameElement);
        if (depth > 0 && (name.Length == 0 || name is "." or ".." || name.Contains('/') || name.Contains('\0')))
            throw new InvalidDataException($"The index contains an invalid entry name under {parent}.");
        var path = depth == 0 ? "/" : parent.TrimEnd('/') + "/" + name;
        var children = new List<IndexEntry>();
        if (folder && Child(element, "contents") is { } contents)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var child in contents.Elements().Where(e => e.Name.LocalName is "file" or "directory"))
            {
                var entry = ReadEntry(child, path, depth + 1, entries);
                if (!names.Add(entry.Name)) throw new InvalidDataException($"Duplicate index path {entry.TapePath}.");
                children.Add(entry);
            }
            children.Sort((a, b) => a.IsFolder != b.IsFolder ? (a.IsFolder ? -1 : 1)
                : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        }
        long? size = !folder && long.TryParse(Text(element, "length"), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var bytes) && bytes >= 0 ? bytes : null;
        var modified = Text(element, "modifytime");
        ulong? uid = ulong.TryParse(Text(element, "fileuid"), NumberStyles.None, CultureInfo.InvariantCulture, out var fileUid) ? fileUid : null;
        var result = new IndexEntry(name, path, folder, size, modified, children, uid);
        if (depth > 0) entries.Add(result);
        return result;
    }

    // Apply the same percentencoded name convention as the archive LTFS reader.
    private static string ReadName(XElement? element)
    {
        if (element is null) return "";
        if (element.HasElements) throw new InvalidDataException("Invalid LTFS name element.");
        return (string?)element.Attribute("percentencoded") switch
        {
            "true" or "1" => Uri.UnescapeDataString(element.Value),
            null or "false" or "0" => element.Value,
            _ => throw new InvalidDataException("Invalid LTFS name percentencoded attribute.")
        };
    }

    private static XElement? Child(XElement parent, string name) =>
        parent.Elements().FirstOrDefault(e => e.Name.LocalName == name);

    private static string Text(XElement parent, string name) => Child(parent, name)?.Value ?? "";
}

internal sealed class IndexLibrary(string directory)
{
    public static IndexLibrary ForCurrentUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LTEXP", "Indexes"));

    public IEnumerable<string> Files() => Directory.Exists(directory)
        ? Directory.EnumerateFiles(directory, "*.xml").OrderBy(File.GetCreationTimeUtc) : [];

    public static TapeIndex ReadFile(string path)
    {
        using var stream = File.OpenRead(path);
        return TapeIndex.Read(stream);
    }

    public (string Path, TapeIndex Index) Import(string source)
    {
        Directory.CreateDirectory(directory);
        var staged = Path.Combine(directory, $"{Guid.NewGuid():N}.partial");
        try
        {
            File.Copy(source, staged);
            using var stream = File.OpenRead(staged);
            var destination = Path.Combine(directory, Convert.ToHexString(SHA256.HashData(stream)) + ".xml");
            stream.Position = 0;
            var index = TapeIndex.Read(stream);
            stream.Dispose();
            try { File.Move(staged, destination); }
            catch (IOException) when (File.Exists(destination)) { }
            return (destination, index);
        }
        finally { File.Delete(staged); }
    }
}
