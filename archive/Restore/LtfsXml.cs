using System.Collections.ObjectModel;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace LTEXP.Restore;

public readonly record struct LtfsVolumeVersion(Guid VolumeUuid, ulong Generation);

public sealed record LtfsVolumeLabel(Guid VolumeUuid, long BlockSize,
    char? IndexPartition = null, char? DataPartition = null);

public readonly record struct TapePosition(char Partition, ulong Block, long ByteOffset)
    : IComparable<TapePosition>
{
    public int CompareTo(TapePosition other)
    {
        int order = Partition.CompareTo(other.Partition);
        if (order != 0) return order;
        order = Block.CompareTo(other.Block);
        return order != 0 ? order : ByteOffset.CompareTo(other.ByteOffset);
    }
}

public readonly record struct LtfsExtent(char Partition, ulong StartBlock, long ByteOffset,
    long ByteCount, long FileOffset)
{
    public long FileEnd => checked(FileOffset + ByteCount);

    internal TapePosition PositionAt(long fileOffset, long blockSize)
    {
        // Compute relative block/byte coordinates without flattening the tape address.
        long delta = fileOffset - FileOffset;
        ulong fromStartBlock = (ulong)delta + (ulong)ByteOffset;
        return new TapePosition(Partition, checked(StartBlock + fromStartBlock / (ulong)blockSize),
            (long)(fromStartBlock % (ulong)blockSize));
    }
}

public sealed class LtfsFile
{
    public string Path { get; }
    public ulong? FileUid { get; }
    public long Length { get; }
    public bool IsSymbolicLink { get; }
    public IReadOnlyList<LtfsExtent> Extents { get; }

    internal LtfsFile(string path, ulong? fileUid, long length, bool isSymbolicLink, LtfsExtent[] extents)
    {
        Path = path;
        FileUid = fileUid;
        Length = length;
        IsSymbolicLink = isSymbolicLink;
        Extents = Array.AsReadOnly(extents);
    }
}

public sealed class LtfsIndex
{
    public LtfsVolumeVersion Version { get; }
    public long BlockSize { get; }
    public IReadOnlyDictionary<string, LtfsFile> Files { get; }
    internal IReadOnlyDictionary<ulong, LtfsFile> FilesByUid { get; }

    internal LtfsIndex(LtfsVolumeVersion version, long blockSize, Dictionary<string, LtfsFile> files,
        Dictionary<ulong, LtfsFile> filesByUid)
    {
        Version = version;
        BlockSize = blockSize;
        Files = new ReadOnlyDictionary<string, LtfsFile>(files);
        FilesByUid = new ReadOnlyDictionary<ulong, LtfsFile>(filesByUid);
    }
}

/// <summary>Parses the restore-relevant portion of a full LTFS index and its volume label.</summary>
public static class LtfsXml
{
    public static LtfsVolumeLabel ParseLabel(Stream xml)
    {
        XElement root = ReadRoot(xml, "ltfslabel");
        long blockSize = Number(Required(root, "blocksize"));
        if (blockSize == 0) throw Error(root, "Block size must be positive.");
        XElement? partitions = Optional(root, "partitions");
        char? index = partitions is null ? null : Partition(Required(partitions, "index"));
        char? data = partitions is null ? null : Partition(Required(partitions, "data"));
        if (index.HasValue && index == data) throw Error(root, "Label partitions must be distinct.");
        return new LtfsVolumeLabel(Uuid(root), blockSize, index, data);
    }

    public static LtfsIndex ParseIndex(Stream xml, LtfsVolumeLabel label)
    {
        ArgumentNullException.ThrowIfNull(label);
        if (label.BlockSize <= 0) throw new ArgumentOutOfRangeException(nameof(label));
        XElement root = ReadRoot(xml, "ltfsindex");
        Guid uuid = Uuid(root);
        if (uuid != label.VolumeUuid) throw Error(root, "Index and label volume UUIDs differ.");
        var version = new LtfsVolumeVersion(uuid, Unsigned(Required(root, "generationnumber")));
        bool legacy = ((string?)root.Attribute("version")) is "1.0" or "1.0.0";
        var files = new Dictionary<string, LtfsFile>(StringComparer.Ordinal);
        var filesByUid = new Dictionary<ulong, LtfsFile>();
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<(XElement Directory, string Path)>();
        pending.Push((Required(root, "directory"), ""));
        while (pending.TryPop(out var directory))
        {
            XElement? contents = Optional(directory.Directory, "contents");
            if (contents is null) continue;
            foreach (XElement child in contents.Elements())
            {
                bool isDirectory = child.Name.LocalName == "directory";
                if (!isDirectory && child.Name.LocalName != "file") continue;
                string path = directory.Path + "/" + Name(Required(child, "name"));
                if (!paths.Add(path)) throw Error(child, $"Duplicate LTFS path '{path}'.");
                if (isDirectory)
                {
                    pending.Push((child, path));
                    continue;
                }

                LtfsFile file = ReadFile(child, path, label, legacy);
                files.Add(path, file);
                if (file.FileUid is ulong uid && !filesByUid.TryAdd(uid, file))
                    throw Error(child, $"Duplicate file UID {uid}.");
            }
        }
        return new LtfsIndex(version, label.BlockSize, files, filesByUid);
    }

    private static LtfsFile ReadFile(XElement file, string path, LtfsVolumeLabel label, bool legacy)
    {
        long length = Number(Required(file, "length"));
        XElement? uidElement = Optional(file, "fileuid");
        ulong? uid = uidElement is null ? null : Unsigned(uidElement);
        bool symlink = Optional(file, "symlink") is not null;
        XElement? info = Optional(file, "extentinfo");
        if (symlink && info is not null) throw Error(file, "Symbolic links cannot have extents.");

        var extents = new List<LtfsExtent>();
        long nextLegacyOffset = 0;
        foreach (XElement entry in info?.Elements().Where(e => e.Name.LocalName == "extent") ?? [])
        {
            var extent = new LtfsExtent(Partition(Required(entry, "partition")),
                Unsigned(Required(entry, "startblock")), Number(Required(entry, "byteoffset")),
                Number(Required(entry, "bytecount")),
                legacy ? nextLegacyOffset : Number(Required(entry, "fileoffset")));
            if (label.IndexPartition.HasValue && label.DataPartition.HasValue &&
                extent.Partition != label.IndexPartition && extent.Partition != label.DataPartition)
                throw Error(entry, "Extent partition is absent from the volume label.");
            if (extent.ByteOffset >= label.BlockSize || extent.ByteCount == 0 ||
                extent.FileOffset > length || extent.ByteCount > length - extent.FileOffset)
                throw Error(entry, $"Invalid extent bounds for '{path}'.");
            try { _ = extent.PositionAt(extent.FileEnd - 1, label.BlockSize); }
            catch (OverflowException) { throw Error(entry, $"Physical block overflow for '{path}'."); }
            extents.Add(extent);
            if (legacy) nextLegacyOffset = extent.FileEnd;
        }

        extents.Sort((a, b) => a.FileOffset.CompareTo(b.FileOffset));
        long end = 0;
        foreach (LtfsExtent extent in extents)
        {
            if (extent.FileOffset < end) throw Error(file, $"Overlapping logical extents for '{path}'.");
            end = extent.FileEnd;
        }
        return new LtfsFile(path, uid, length, symlink, extents.ToArray());
    }

    private static string Name(XElement element)
    {
        if (element.HasElements) throw Error(element, "Invalid LTFS name element.");
        string name = element.Value;
        string? encoded = (string?)element.Attribute("percentencoded");
        if (encoded is "true" or "1") name = Uri.UnescapeDataString(name);
        else if (encoded is not (null or "false" or "0"))
            throw Error(element, "Invalid name percentencoded attribute.");
        if (name.Length == 0 || name is "." or ".." || name.Contains('/') || name.Contains('\0'))
            throw Error(element, "Invalid LTFS path component.");
        return name;
    }

    private static XElement ReadRoot(Stream xml, string expected)
    {
        ArgumentNullException.ThrowIfNull(xml);
        using XmlReader reader = XmlReader.Create(xml, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            CloseInput = false,
        });
        XElement root = XDocument.Load(reader, LoadOptions.SetLineInfo | LoadOptions.PreserveWhitespace).Root!;
        if (root.Name.LocalName != expected) throw Error(root, $"Expected a {expected} document.");
        return root;
    }

    private static XElement Required(XElement parent, string name) =>
        Optional(parent, name) ?? throw Error(parent, $"Missing '{name}' element.");

    private static XElement? Optional(XElement parent, string name)
    {
        XElement? result = null;
        foreach (XElement child in parent.Elements())
        {
            if (child.Name.LocalName != name) continue;
            if (result is not null) throw Error(child, $"Duplicate '{name}' element.");
            result = child;
        }
        return result;
    }

    private static Guid Uuid(XElement parent)
    {
        XElement value = Required(parent, "volumeuuid");
        return Guid.TryParseExact(Scalar(value), "D", out Guid result)
            ? result : throw Error(value, "Invalid volume UUID.");
    }

    private static char Partition(XElement value)
    {
        string text = Scalar(value);
        return text is [>= 'a' and <= 'z'] ? text[0] : throw Error(value, "Invalid LTFS partition ID.");
    }

    private static long Number(XElement value) =>
        long.TryParse(Scalar(value), NumberStyles.None, CultureInfo.InvariantCulture, out long result)
            ? result : throw Error(value, $"Invalid nonnegative Int64 '{value.Name.LocalName}'.");

    private static ulong Unsigned(XElement value) =>
        ulong.TryParse(Scalar(value), NumberStyles.None, CultureInfo.InvariantCulture, out ulong result)
            ? result : throw Error(value, $"Invalid UInt64 '{value.Name.LocalName}'.");

    private static string Scalar(XElement element) => element.HasElements
        ? throw Error(element, "Expected a scalar XML element.") : element.Value.Trim();

    private static InvalidDataException Error(XElement element, string message) =>
        new($"{message} XML line {((IXmlLineInfo)element).LineNumber}.");
}
