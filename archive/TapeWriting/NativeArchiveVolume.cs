using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using LTEXP.Archive.Writing;

namespace LTEXP.Archive.TapeWriting;

public sealed record TapeIndexEvidence(Guid VolumeId, VolumeCommitStatus Status, int EngineResult,
    uint BeforeGeneration, uint AfterGeneration, bool BeforeDirty, bool AfterDirty,
    char IndexPartition, ulong IndexBlock, uint SuccessfulIndexWrites)
{
    public bool EngineSkippedWrite => EngineResult == 0 && SuccessfulIndexWrites == 0;
}

/// <summary>Owns a single writer helper bound to one loaded volume and one batch.</summary>
public sealed class NativeArchiveVolume : IArchiveVolume, IAsyncDisposable
{
    internal const int FrameLimit = 16 * 1024 * 1024;
    public const long DefaultReserveBytes = 128L * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly Process process;
    private readonly Task<string> diagnostics;
    private readonly Stream input;
    private readonly Stream output;
    private readonly SemaphoreSlim gate = new(1);
    private readonly string root;
    private readonly long reserve;
    private bool transportFault, writeStateUncertain, streamOpen, disposed;
    private uint verifiedGeneration;
    private int exitCode;

    private NativeArchiveVolume(Process process, Guid volume, Guid batch, long reserve)
    {
        this.process = process;
        VolumeId = volume;
        BatchId = batch;
        root = $"/LTEXP/{batch:N}/";
        this.reserve = reserve;
        input = process.StandardInput.BaseStream;
        output = process.StandardOutput.BaseStream;
        diagnostics = DrainDiagnosticsAsync(process.StandardError);
    }

    public Guid VolumeId { get; }
    public Guid BatchId { get; }
    public uint InitialIndexGeneration { get; private set; }
    public int BlockSize { get; private set; }
    public TapeIndexEvidence? LastCommitEvidence { get; private set; }

    public static Task<NativeArchiveVolume> OpenAsync(string writerExecutable, string device, Guid expectedVolumeId,
        Guid batchId, long reservedBytes = DefaultReserveBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        string name = device.StartsWith(@"\\.\", StringComparison.Ordinal) ? device[4..] : device;
        if (name.Length is < 5 or > 13 || !name.StartsWith("Tape", StringComparison.OrdinalIgnoreCase) ||
            !name[4..].All(char.IsAsciiDigit)) throw new ArgumentException("Expected TapeN or a Win32 tape device path.", nameof(device));
        return OpenCoreAsync(writerExecutable, name, expectedVolumeId, batchId, reservedBytes, cancellationToken);
    }

    internal static Task<NativeArchiveVolume> OpenFileFixtureAsync(string executable, string directory, Guid volume, Guid batch,
        CancellationToken cancellationToken = default) => OpenCoreAsync(executable, $"file:{Path.GetFullPath(directory)}", volume, batch,
            0, cancellationToken);

    private static async Task<NativeArchiveVolume> OpenCoreAsync(string executable, string device, Guid volume, Guid batch,
        long reserve, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (volume == Guid.Empty || batch == Guid.Empty) throw new ArgumentException("The volume and batch IDs must be nonempty.");
        ArgumentOutOfRangeException.ThrowIfNegative(reserve);
        if (!Path.IsPathFullyQualified(executable)) throw new ArgumentException("Use the absolute writer executable path.", nameof(executable));
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        foreach (string arg in new[] { "--stdio", "--device", device, "--uuid", volume.ToString("D"), "--batch", batch.ToString("D") })
            start.ArgumentList.Add(arg);
        var process = Process.Start(start) ?? throw new IOException("The tape writer process did not start.");
        var adapter = new NativeArchiveVolume(process, volume, batch, reserve);
        try
        {
            byte[] ready = CheckReply(await adapter.ReadReplyAsync().ConfigureAwait(false));
            if (ready.Length != 45 || ready[0] != 1 ||
                !Guid.TryParseExact(Encoding.ASCII.GetString(ready, 1, 36), "D", out var observedVolume) || observedVolume != volume)
                throw new IOException("The tape writer did not verify the expected volume and protocol.");
            adapter.InitialIndexGeneration = ReadUInt32(ready, 37);
            adapter.verifiedGeneration = adapter.InitialIndexGeneration;
            adapter.BlockSize = checked((int)ReadUInt32(ready, 41));
            if (adapter.InitialIndexGeneration == 0 || adapter.BlockSize is <= 0 or > FrameLimit)
                throw new IOException("The tape writer returned an invalid generation or block size.");
            cancellationToken.ThrowIfCancellationRequested();
            return adapter;
        }
        catch (Exception error)
        {
            adapter.transportFault = true;
            await adapter.DisposeAsync().ConfigureAwait(false);
            if (error is OperationCanceledException) throw;
            var diagnostic = await adapter.diagnostics.ConfigureAwait(false);
            throw new IOException($"Tape writer open failed (exit {adapter.exitCode}). {diagnostic.Trim()}", error);
        }
    }

    public async ValueTask<long> GetAvailableBytesAsync(CancellationToken cancellationToken)
    {
        byte[] reply = CheckReply(await ExchangeAsync(1, default, cancellationToken).ConfigureAwait(false));
        return Math.Max(0, CheckedSize(reply) - reserve);
    }

    public async ValueTask<long?> GetLengthAsync(string path, CancellationToken cancellationToken)
    {
        var result = await ExchangeAsync(2, EncodePath(path), cancellationToken).ConfigureAwait(false);
        return result.Status == 1 && result.Body.Length == 4 ? null : CheckedSize(CheckReply(result));
    }

    public ValueTask<Stream> OpenReadAsync(string path, CancellationToken cancellationToken) =>
        OpenStreamAsync(path, false, cancellationToken);

    public ValueTask<Stream> CreateStagingAsync(string path, CancellationToken cancellationToken) =>
        OpenStreamAsync(path, true, cancellationToken);

    private async ValueTask<Stream> OpenStreamAsync(string path, bool write, CancellationToken cancellationToken)
    {
        byte[] request = EncodePath(path);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CheckSession(requireStream: false);
            RequireEmpty(CheckReply(await TransmitAsync(write ? (byte)4 : (byte)3, request, cancellationToken).ConfigureAwait(false)));
            streamOpen = true;
            return new NativeTapeStream(this, write);
        }
        finally { gate.Release(); }
    }

    public async ValueTask FlushStagingAsync(string path, CancellationToken cancellationToken) =>
        RequireEmpty(CheckReply(await ExchangeAsync(8, EncodePath(path), cancellationToken).ConfigureAwait(false)));

    public async ValueTask PublishAsync(string stagingPath, string finalPath, bool replace, CancellationToken cancellationToken)
    {
        byte[] from = EncodePath(stagingPath), to = EncodePath(finalPath);
        byte[] payload = new byte[1 + from.Length + to.Length];
        payload[0] = replace ? (byte)1 : (byte)0;
        from.CopyTo(payload, 1);
        to.CopyTo(payload, 1 + from.Length);
        RequireEmpty(CheckReply(await ExchangeAsync(9, payload, cancellationToken).ConfigureAwait(false)));
    }

    public async ValueTask DiscardAsync(string path, CancellationToken cancellationToken) =>
        RequireEmpty(CheckReply(await ExchangeAsync(10, EncodePath(path), cancellationToken).ConfigureAwait(false)));

    public async ValueTask<VolumeCommit> CommitAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CheckSession(requireStream: false);
            LastCommitEvidence = null;
            try
            {
                byte[] data = CheckReply(await TransmitAsync(11, default, cancellationToken).ConfigureAwait(false));
                if (data.Length != 32 || data[0] > 3 || data[1] > 1 || data[2] > 1 || ReadUInt32(data, 28) != 0)
                    throw new IOException("Invalid commit evidence from writer.");
                var evidence = new TapeIndexEvidence(VolumeId, (VolumeCommitStatus)data[0],
                    BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4)), ReadUInt32(data, 8), ReadUInt32(data, 12),
                    data[1] != 0, data[2] != 0, (char)data[3], BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(16)),
                    ReadUInt32(data, 24));
                bool matchesPrior = evidence.BeforeGeneration == verifiedGeneration && evidence.IndexBlock >= 4 &&
                    evidence.IndexPartition is >= 'a' and <= 'z';
                var status = evidence.Status switch
                {
                    VolumeCommitStatus.Committed when matchesPrior && evidence.EngineResult == 0 && evidence.BeforeDirty &&
                        !evidence.AfterDirty && evidence.AfterGeneration > verifiedGeneration && evidence.SuccessfulIndexWrites > 0
                        => VolumeCommitStatus.Committed,
                    VolumeCommitStatus.AlreadyCommitted when matchesPrior && evidence.EngineSkippedWrite && !evidence.BeforeDirty &&
                        !evidence.AfterDirty && evidence.AfterGeneration == verifiedGeneration => VolumeCommitStatus.AlreadyCommitted,
                    VolumeCommitStatus.Failed when evidence.EngineResult < 0 => VolumeCommitStatus.Failed,
                    _ => VolumeCommitStatus.Uncertain
                };
                LastCommitEvidence = evidence with { Status = status };
                if (status is VolumeCommitStatus.Committed or VolumeCommitStatus.AlreadyCommitted)
                    verifiedGeneration = evidence.AfterGeneration;
                else writeStateUncertain = true;
                return new VolumeCommit(status, evidence.AfterGeneration,
                    $"before={evidence.BeforeGeneration} after={evidence.AfterGeneration} dirty={evidence.BeforeDirty}->{evidence.AfterDirty} " +
                    $"writes={evidence.SuccessfulIndexWrites} position={evidence.IndexPartition}:{evidence.IndexBlock} rc={evidence.EngineResult}");
            }
            catch (IOException e)
            {
                writeStateUncertain = true;
                return new VolumeCommit(VolumeCommitStatus.Uncertain, verifiedGeneration, e.Message);
            }
        }
        finally { gate.Release(); }
    }

    internal async ValueTask<int> ReadStreamAsync(Memory<byte> destination, CancellationToken ct)
    {
        if (destination.IsEmpty) return 0;
        byte[] count = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(count, Math.Min(destination.Length, FrameLimit));
        byte[] payload = CheckReply(await ExchangeAsync(6, count, ct, requireStream: true).ConfigureAwait(false));
        if (payload.Length > destination.Length) throw new IOException("Native read exceeded the requested length.");
        payload.CopyTo(destination);
        return payload.Length;
    }

    internal async ValueTask WriteStreamAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (!data.IsEmpty)
        {
            try { RequireEmpty(CheckReply(await ExchangeAsync(5, data, ct, requireStream: true).ConfigureAwait(false))); }
            catch (IOException e) when (e is not ArchiveVolumeFullException)
            {
                writeStateUncertain = true;
                throw;
            }
        }
    }

    internal async ValueTask CloseStreamAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!streamOpen || disposed) return;
            streamOpen = false;
            if (!transportFault && !writeStateUncertain)
                RequireEmpty(CheckReply(await TransmitAsync(7, default, CancellationToken.None).ConfigureAwait(false)));
        }
        finally { gate.Release(); }
    }

    private byte[] EncodePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!path.StartsWith(root, StringComparison.Ordinal) || path[root.Length..].Split('/').Any(p => p.Length == 0 ||
            p is "." or ".." || p.Any(ch => ch < 32 || ch is '\\' or ':')) || StrictUtf8.GetByteCount(path) >= 16384)
            throw new ArgumentException("Expected a valid path in this batch namespace.", nameof(path));
        return StrictUtf8.GetBytes(path + '\0');
    }

    private async ValueTask<Reply> ExchangeAsync(byte op, ReadOnlyMemory<byte> data, CancellationToken ct, bool requireStream = false)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            CheckSession(requireStream);
            return await TransmitAsync(op, data, ct).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private void CheckSession(bool requireStream)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (transportFault || writeStateUncertain) throw new IOException("Reopen and reconcile the indexed volume before further operations.");
        if (streamOpen != requireStream) throw new InvalidOperationException("This volume supports one stream at a time. Close it before using other operations.");
    }

    private async ValueTask<Reply> TransmitAsync(byte op, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Once sent, drain the reply to preserve alignment and learn the authoritative operation result.
        byte[] header = new byte[5];
        header[0] = op;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1), data.Length);
        try
        {
            await input.WriteAsync(header).ConfigureAwait(false);
            if (!data.IsEmpty) await input.WriteAsync(data).ConfigureAwait(false);
            await input.FlushAsync().ConfigureAwait(false);
            return await ReadReplyAsync().ConfigureAwait(false);
        }
        catch (IOException)
        {
            transportFault = true;
            throw;
        }
    }

    private async ValueTask<Reply> ReadReplyAsync()
    {
        byte[] header = new byte[5];
        await output.ReadExactlyAsync(header).ConfigureAwait(false);
        uint length = ReadUInt32(header, 1);
        if (header[0] > 3 || length > FrameLimit || (header[0] != 0 && length != 4))
            throw new IOException("Invalid frame from the tape writer.");
        byte[] reply = new byte[length];
        await output.ReadExactlyAsync(reply).ConfigureAwait(false);
        return new Reply(header[0], reply);
    }

    private static byte[] CheckReply(Reply r)
    {
        if (r.Status == 0) return r.Body;
        int code = BinaryPrimitives.ReadInt32LittleEndian(r.Body);
        return r.Status switch
        {
            1 => throw new FileNotFoundException($"LTFS entry is absent ({code})."),
            2 => throw new ArchiveVolumeFullException($"LTFS volume is full ({code})."),
            _ => throw new IOException($"WinLtfs operation failed ({code}).")
        };
    }

    private static void RequireEmpty(byte[] payload)
    {
        if (payload.Length != 0) throw new IOException("Unexpected payload from the tape writer.");
    }

    private static long CheckedSize(byte[] payload) => payload.Length == 8 &&
        BinaryPrimitives.ReadInt64LittleEndian(payload) is >= 0 and var size ? size : throw new IOException("Invalid LTFS length.");
    private static uint ReadUInt32(byte[] data, int index) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(index));
    private readonly record struct Reply(byte Status, byte[] Body);

    private static async Task<string> DrainDiagnosticsAsync(StreamReader reader)
    {
        char[] buffer = new char[2048];
        var tail = new StringBuilder(8192);
        int count;
        while ((count = await reader.ReadAsync(buffer).ConfigureAwait(false)) != 0)
        {
            if (tail.Length + count > 8192) tail.Remove(0, tail.Length + count - 8192);
            tail.Append(buffer, 0, count);
        }
        return tail.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            disposed = true;
            try
            {
                if (!transportFault)
                    RequireEmpty(CheckReply(await TransmitAsync(12, default, CancellationToken.None).ConfigureAwait(false)));
            }
            finally
            {
                await input.DisposeAsync().ConfigureAwait(false);
                await output.DisposeAsync().ConfigureAwait(false);
                await process.WaitForExitAsync().ConfigureAwait(false);
                exitCode = process.ExitCode;
                await diagnostics.ConfigureAwait(false);
                process.Dispose();
            }
        }
        finally { gate.Release(); }
    }
}


