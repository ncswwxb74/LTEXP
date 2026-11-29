namespace LTEXP.Desktop.Core;

internal enum JobKind { Plan, Backup, Restore, TapeInfo, TapeRead, TapeRestore, TapeBackup, TapeRecover, Verify, TapeVerify, TapeImport }

internal sealed record JobRequest(JobKind Kind, string Title, IReadOnlyList<string> Arguments)
{
    public static JobRequest Archive(JobKind kind, string source, string history, string mode,
        string layout, bool strict, IReadOnlyList<string> volumes, string? device = null, string? volumeUuid = null, string? batch = null, IReadOnlyList<string>? selection = null)
    {
        if (kind is not (JobKind.Plan or JobKind.Backup or JobKind.TapeBackup)) throw new ArgumentOutOfRangeException(nameof(kind));
        if (mode is not ("full" or "incremental" or "differential") || layout is not ("tar" or "loose"))
            throw new ArgumentException("Select a backup mode and layout.");
        string verb = kind switch { JobKind.Plan => "plan", JobKind.Backup => "backup", _ => "tape-backup" };
        var args = new List<string> { verb, "--source",
            DirectoryPath(source, "Source"), "--history", FullPath(history, "History directory"),
            "--mode", mode, "--layout", layout };
        if (kind == JobKind.Backup) AddVolumes(args, volumes);
        if (kind == JobKind.TapeBackup)
        {
            args.AddRange(["--device", Required(device ?? "", "Tape device"), "--volume-uuid", GuidArgument(volumeUuid, "Volume UUID")]);
            args.AddRange(["--batch", string.IsNullOrWhiteSpace(batch) ? Guid.NewGuid().ToString("D") : GuidArgument(batch, "Batch GUID")]);
        }
        if (strict) args.Add("--strict");
        if (selection is not null) AddSelection(args, selection);
        return new(kind, $"{kind} · {source}", args.AsReadOnly());
    }

    public static JobRequest Restore(string manifest, string destination, IReadOnlyList<string> volumes,
        IReadOnlyList<string> selection, string? history = null)
    {
        manifest = FullPath(manifest, "Manifest");
        if (!File.Exists(manifest)) throw new ArgumentException("Select an existing manifest file.");
        var args = new List<string> { "restore", "--manifest", manifest, "--destination",
            FullPath(destination, "Destination directory") };
        AddVolumes(args, volumes);
        if (!string.IsNullOrWhiteSpace(history)) args.AddRange(["--history", FullPath(history, "History directory")]);
        AddSelection(args, selection);
        return new(JobKind.Restore, $"Restore · {Path.GetFileName(manifest)}", args.AsReadOnly());
    }

    public static JobRequest TapeRecover(string manifest, string history, string device, string destination, IReadOnlyList<string> selection)
    {
        manifest = FullPath(manifest, "Manifest");
        if (!File.Exists(manifest)) throw new ArgumentException("Select an existing manifest file.");
        var args = new List<string> { "tape-recover", "--manifest", manifest, "--history", FullPath(history, "History directory"),
            "--device", Required(device, "Tape device"), "--destination", FullPath(destination, "Destination directory") };
        AddSelection(args, selection);
        return new(JobKind.TapeRecover, $"Tape recovery · {Path.GetFileName(manifest)}", args.AsReadOnly());
    }

    public static JobRequest Verify(JobKind kind, string manifest, string history, string device,
        IReadOnlyList<string> volumes, IReadOnlyList<string> selection)
    {
        if (kind is not (JobKind.Verify or JobKind.TapeVerify)) throw new ArgumentOutOfRangeException(nameof(kind));
        manifest = FullPath(manifest, "Manifest");
        if (!File.Exists(manifest)) throw new ArgumentException("Select an existing manifest file.");
        var args = new List<string> { kind == JobKind.Verify ? "verify" : "tape-verify", "--manifest", manifest };
        if (kind == JobKind.Verify) AddVolumes(args, volumes);
        else args.AddRange(["--device", Required(device, "Tape device")]);
        if (!string.IsNullOrWhiteSpace(history)) args.AddRange(["--history", FullPath(history, "History directory")]);
        AddSelection(args, selection);
        return new(kind, $"{kind} · {Path.GetFileName(manifest)}", args.AsReadOnly());
    }

    private static string GuidArgument(string? value, string label) => Guid.TryParse(value, out var guid) && guid != Guid.Empty
        ? guid.ToString("D") : throw new ArgumentException($"Enter a valid {label}.");

    private static void AddSelection(List<string> args, IReadOnlyList<string> selection)
    {
        foreach (var path in selection.Distinct(StringComparer.Ordinal))
        {
            if (path.Split('/').Any(part => part is "" or "." or "..") || path.Contains('\\') || path.Contains(':'))
                throw new ArgumentException($"Enter a restore-relative path using / separators: {path}");
            args.AddRange(["--select", path]);
        }
    }

    public static JobRequest TapeRestore(string device, string ranges, string destination)
    {
        device = Required(device, "Tape device");
        ranges = FullPath(ranges, "Range document");
        if (!File.Exists(ranges)) throw new ArgumentException("Select an existing range document.");
        return new(JobKind.TapeRestore, $"Tape restore · {device}", Array.AsReadOnly(new[] {
            "tape-restore", "--device", device, "--ranges", ranges, "--destination", FullPath(destination, "Destination directory") }));
    }

    public static JobRequest TapeImport(string device, string history, string? batch = null)
    {
        var args = new List<string> { "tape-import", "--device", Required(device, "Tape device"),
            "--history", FullPath(history, "History directory") };
        if (!string.IsNullOrWhiteSpace(batch)) args.AddRange(["--batch", GuidArgument(batch, "Batch GUID")]);
        return new(JobKind.TapeImport, "Tape import", args.AsReadOnly());
    }

    public string? Option(string name)
    {
        for (int i = 1; i + 1 < Arguments.Count; i++)
            if (Arguments[i] == name) return Arguments[i + 1];
        return null;
    }

    internal JobRequest ResumeTapeBackup(string volumeUuid)
    {
        if (Kind != JobKind.TapeBackup) throw new InvalidOperationException("Select a tape backup to resume.");
        var args = Arguments.ToArray();
        int index = Array.IndexOf(args, "--volume-uuid");
        args[index + 1] = GuidArgument(volumeUuid, "Next volume UUID");
        return this with { Arguments = Array.AsReadOnly(args) };
    }

    public static JobRequest TapeInfo(string device)
    {
        device = Required(device, "Tape device");
        return new(JobKind.TapeInfo, $"Tape info · {device}", Array.AsReadOnly(new[] { "tape-info", "--device", device }));
    }

    public static JobRequest TapeRead(string device, string path, string output)
    {
        device = Required(device, "Tape device");
        if (!path.StartsWith('/') || path[1..].Split('/').Any(part => part is "" or "." or ".."))
            throw new ArgumentException("Enter an absolute LTFS file path, such as /folder/file.");
        return new(JobKind.TapeRead, $"Tape read · {path}", Array.AsReadOnly(new[] {
            "tape-read", "--device", device, "--path", path, "--output", FullPath(output, "Output file") }));
    }

    private static void AddVolumes(List<string> args, IReadOnlyList<string> volumes)
    {
        if (volumes.Count == 0) throw new ArgumentException("Add at least one directory-backed volume.");
        foreach (var volume in volumes) args.AddRange(["--volume-dir", FullPath(volume, "Volume directory")]);
    }

    private static string DirectoryPath(string path, string label)
    {
        path = FullPath(path, label);
        if (!Directory.Exists(path)) throw new ArgumentException($"{label} must be an existing directory.");
        return path;
    }

    private static string FullPath(string path, string label)
    {
        path = Required(path, label);
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException($"Enter a full path for {label.ToLowerInvariant()}.");
        return Path.GetFullPath(path);
    }

    private static string Required(string value, string label) => string.IsNullOrWhiteSpace(value)
        ? throw new ArgumentException($"{label} is required.") : value.Trim();
}
