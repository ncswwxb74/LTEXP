using System.Collections.Generic;
using System.IO;

namespace LTEXP.Archive.Sources;

public enum SourceScanMode { Quick, Strict }
public enum SourceEntryKind { File, Directory, ReparsePoint }
public enum SourceIssueKind { HardLinkSkipped, UnsafePath, Unreadable, Changed, SelectionUnavailable }

// Raw FILETIME values in 100-nanosecond ticks since 1601-01-01 UTC.
public sealed record SourceTimes(long CreationFileTime, long LastWriteFileTime,
    long LastAccessFileTime, long ChangeFileTime);

public sealed record SourceFileIdentity(ulong VolumeSerialNumber, ulong FileIdLow, ulong FileIdHigh);

// Name is empty for the unnamed data stream and otherwise contains only the ADS name.
public sealed record SourceDataStream(string Name, long Length, string? Sha256);

// RawDataBase64 is the complete FSCTL_GET_REPARSE_POINT result, including its header.
public sealed record SourceReparsePoint(uint Tag, string? SubstituteName, string? PrintName,
    bool IsRelative, string RawDataBase64);

public sealed record SourceEntry(string RelativePath, SourceEntryKind Kind, FileAttributes Attributes,
    SourceTimes Times, SourceFileIdentity Identity, uint LinkCount, IReadOnlyList<SourceDataStream> Streams,
    SourceReparsePoint? ReparsePoint)
{
    public bool IsSkipped => Kind != SourceEntryKind.Directory && LinkCount > 1;
}

public sealed record SourceIssue(string RelativePath, SourceIssueKind Kind, string Message);

public sealed class SourceScanResult
{
    private readonly Dictionary<string, SourceEntry> byPath;

    private readonly HashSet<string> selectionAncestors;

    internal SourceScanResult(string rootPath, SourceScanMode mode, SourceEntry[] entries, SourceIssue[] issues,
        string[]? selection, HashSet<string> selectionAncestors)
    {
        RootPath = rootPath;
        Selection = selection is null ? null : System.Array.AsReadOnly(selection);
        this.selectionAncestors = selectionAncestors;
        Mode = mode;
        Entries = System.Array.AsReadOnly(entries);
        Issues = System.Array.AsReadOnly(issues);
        byPath = new(System.StringComparer.Ordinal);
        foreach (var entry in entries) byPath.TryAdd(entry.RelativePath, entry);
    }

    public string RootPath { get; }
    public SourceScanMode Mode { get; }
    public IReadOnlyList<string>? Selection { get; }
    public IReadOnlyList<SourceEntry> Entries { get; }
    public IReadOnlyList<SourceIssue> Issues { get; }

    internal bool IsSelectionAncestor(string path) => selectionAncestors.Contains(path);

    internal bool TryGetEntry(string path, out SourceEntry entry) => byPath.TryGetValue(path, out entry!);
}

public sealed class SourceChangedException : IOException
{
    public SourceChangedException(string relativePath, string message, System.Exception? innerException = null)
        : base(message, innerException) => RelativePath = relativePath;

    public string RelativePath { get; }
}


