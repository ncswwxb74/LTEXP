using LTEXP.Archive.TapeWriting;

namespace LTEXP.Cli;

internal static partial class PhysicalBackup
{
    private const string WriterExecutableVariable = "LTEXP_WRITER_EXE";

    private static async ValueTask<TapeLease> OpenPhysicalTape(string device, Guid volumeId, Guid batchId,
        CancellationToken token)
    {
        string? configured = Environment.GetEnvironmentVariable(WriterExecutableVariable);
        if (configured is not null && !Path.IsPathFullyQualified(configured))
            throw new ArgumentException($"{WriterExecutableVariable} must be an absolute path.");
        var executable = configured ?? Path.Combine(AppContext.BaseDirectory, "writer", "ltexp-write.exe");
        if (!File.Exists(executable))
            throw new FileNotFoundException($"Tape writer helper not found. Set {WriterExecutableVariable} to its absolute path.", executable);
        var volume = await NativeArchiveVolume.OpenAsync(executable, device, volumeId, batchId, cancellationToken: token);
        return new(volume, volume);
    }
}
