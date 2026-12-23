using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LTEXP.Restore;

namespace LTEXP.Cli;

internal static class TapeJob
{
    private const string HelperEnvironmentVariable = "LTEXP_HEADLESS_EXE";
    private static readonly JsonSerializerOptions RangeJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    internal static Task Run(string command, Arguments args, CancellationToken token) =>
        Run(command, args, OpenNativeAsync, Console.Out, token);

    internal static async Task Run(string command, Arguments args,
        Func<string, CancellationToken, Task<ITapeSession>> openSession, TextWriter output, CancellationToken token)
    {
        string device = NormalizeDevice(args.Required("--device"));
        RangeDocument? ranges = null;
        string? readPath = null;
        string? mapPath = null;
        string? destination = null;
        switch (command)
        {
            case "tape-info":
                if (args.Optional("--map-out") is { } outputPath) mapPath = StandaloneDestination(outputPath);
                break;
            case "tape-read":
                readPath = args.Required("--path");
                ValidateLtfsPath(readPath);
                destination = StandaloneDestination(args.Required("--output"));
                break;
            case "tape-restore":
                ranges = await ReadRangesAsync(args.Required("--ranges"), token).ConfigureAwait(false);
                destination = SafePaths.Full(args.Required("--destination"));
                SafePaths.NoLinks(destination);
                break;
            default:
                throw new ArgumentException($"Unknown tape command '{command}'.", nameof(command));
        }

        token.ThrowIfCancellationRequested();
        object report;
        ITapeSession session = await openSession(device, token).ConfigureAwait(false);
        Exception? operationError = null;
        try
        {
            LtfsIndex index = session.Index;
            if (session.Version != index.Version)
                throw new InvalidDataException("Helper session and index volume identity differ.");
            if (command == "tape-info")
            {
                if (mapPath is not null)
                {
                    await using var mapOutput = new FileStream(mapPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await JsonSerializer.SerializeAsync(mapOutput, new
                    {
                        VolumeUuid = index.Version.VolumeUuid,
                        Generation = index.Version.Generation,
                        BlockSize = index.BlockSize,
                        Files = index.Files.Values.Where(file => !file.IsSymbolicLink && file.Extents.Count > 0)
                            .Select(file => new { file.Path, file.Length, file.Extents })
                    }, cancellationToken: token).ConfigureAwait(false);
                }
                report = new
                {
                    device,
                    volumeUuid = index.Version.VolumeUuid,
                    generation = index.Version.Generation,
                    blockSize = index.BlockSize,
                    fileCount = index.Files.Count,
                };
            }
            else
            {
                RestorePlan plan;
                Dictionary<string, string> targets;
                if (ranges is null)
                {
                    plan = RestorePlanner.Build(index, [new RestoreRequest("file", readPath!)]);
                    targets = new(StringComparer.Ordinal) { ["file"] = destination! };
                }
                else
                {
                    if (ranges.VolumeUuid != index.Version.VolumeUuid ||
                        (ranges.Generation is ulong generation && generation != index.Version.Generation))
                        throw new InvalidDataException("Inserted volume UUID or index generation does not match the ranges document.");
                    RangeEntry[] entries = ranges.Ranges!;
                    plan = RestorePlanner.Build(index, entries.Select(entry =>
                        new RestoreRequest(entry.Output, entry.Path, entry.Offset, entry.Length, entry.Sha256, entry.FileUid)));
                    targets = PrepareTargets(destination!, entries, token);
                }
                RestoreResult result = await RestoreExecutor.ExecuteAsync(plan, session, targets, cancellationToken: token)
                    .ConfigureAwait(false);
                report = new
                {
                    device,
                    volumeUuid = plan.Version.VolumeUuid,
                    generation = plan.Version.Generation,
                    files = result.Files.Select(file => new { id = file.Id, destination = file.Destination, length = file.Length, sha256 = file.Sha256 }),
                    readCalls = result.ReadCalls.ToString(CultureInfo.InvariantCulture),
                    sourceBytesRead = result.SourceBytesRead.ToString(CultureInfo.InvariantCulture),
                    discardedSourceBytes = result.DiscardedSourceBytes.ToString(CultureInfo.InvariantCulture),
                };
            }
        }
        catch (Exception error)
        {
            operationError = error;
            throw;
        }
        finally
        {
            try { await session.DisposeAsync().ConfigureAwait(false); }
            catch (Exception closeError) when (operationError is not null)
            {
                operationError.Data["TapeSessionCloseError"] = closeError;
                Console.Error.WriteLine($"Tape session cleanup failed: {closeError.Message}");
            }
        }

        await output.WriteLineAsync(JsonSerializer.Serialize(report)).ConfigureAwait(false);
    }

    internal static async Task<ITapeSession> OpenNativeAsync(string device, CancellationToken token)
    {
        string? configured = Environment.GetEnvironmentVariable(HelperEnvironmentVariable);
        string executable = Path.GetFullPath(string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(AppContext.BaseDirectory, "headless", "ltexp-headless.exe") : configured);
        if (!File.Exists(executable))
            throw new FileNotFoundException($"Native tape helper not found at '{executable}'. Deploy the headless runtime or set {HelperEnvironmentVariable}.", executable);
        return await NativeTapeSession.OpenAsync(executable, @"\\.\" + NormalizeDevice(device), token).ConfigureAwait(false);
    }

    private static string NormalizeDevice(string value)
    {
        if (value.StartsWith(@"\\.\", StringComparison.Ordinal)) value = value[4..];
        if (!value.StartsWith("TAPE", StringComparison.OrdinalIgnoreCase) ||
            !uint.TryParse(value.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out uint number))
            throw new ArgumentException("Expected a tape device name such as TAPE0.", "--device");
        return "TAPE" + number.ToString(CultureInfo.InvariantCulture);
    }

    private static string StandaloneDestination(string path)
    {
        string full = SafePaths.Full(path);
        SafePaths.ValidateName(Path.GetFileName(full));
        SafePaths.NoLinks(full);
        return full;
    }

    private static void ValidateLtfsPath(string path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/' || path.IndexOfAny(['\0', '\t', '\r', '\n']) >= 0 ||
            path[1..].Split('/').Any(part => part is "" or "." or ".."))
            throw new ArgumentException("Expected an absolute LTFS file path such as /batch/pack.tar.");
    }

    private static async Task<RangeDocument> ReadRangesAsync(string path, CancellationToken token)
    {
        using var stream = File.OpenRead(SafePaths.Full(path));
        RangeDocument? document = await JsonSerializer.DeserializeAsync<RangeDocument>(stream, RangeJson, token)
            .ConfigureAwait(false);
        if (document is null || document.VolumeUuid == Guid.Empty || document.Ranges is not { Length: > 0 })
            throw new InvalidDataException("Ranges document requires a volumeUuid and a nonempty ranges array.");
        foreach (RangeEntry entry in document.Ranges)
        {
            if (entry is null || entry.Output is null)
                throw new InvalidDataException("Each range requires an output file.");
            ValidateLtfsPath(entry.Path);
            foreach (string component in entry.Output.Split('/')) SafePaths.ValidateName(component);
            if (entry.Offset < 0 || entry.Length < 0)
                throw new InvalidDataException("Range offsets and lengths must be nonnegative.");
        }
        return document;
    }

    private static Dictionary<string, string> PrepareTargets(string root, RangeEntry[] entries, CancellationToken token)
    {
        var targets = new Dictionary<string, string>(StringComparer.Ordinal);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (RangeEntry entry in entries)
        {
            string fullPath = SafePaths.Child(root, entry.Output);
            if (!files.Add(fullPath) || directories.Contains(fullPath) || File.Exists(fullPath) || Directory.Exists(fullPath))
                throw new IOException($"Restore destination is unavailable: '{fullPath}'.");
            for (string? parent = Path.GetDirectoryName(fullPath); parent is not null && SafePaths.Contains(root, parent);
                parent = Path.GetDirectoryName(parent))
            {
                if (files.Contains(parent) || File.Exists(parent))
                    throw new IOException($"Restore path is both a file and a directory: '{parent}'.");
                directories.Add(parent);
            }
            targets.Add(entry.Output, fullPath);
        }
        foreach (string directory in directories)
        {
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(directory);
        }
        return targets;
    }

    private sealed record RangeDocument([property: JsonRequired] Guid VolumeUuid, ulong? Generation,
        [property: JsonRequired] RangeEntry[]? Ranges);

    private sealed record RangeEntry([property: JsonRequired] string Path, [property: JsonRequired] long Offset,
        [property: JsonRequired] long Length, [property: JsonRequired] string Output, string? Sha256, ulong? FileUid);

    internal interface ITapeSession : IRestoreRangeReader, IAsyncDisposable
    {
        LtfsIndex Index { get; }
    }


    internal sealed class NativeTapeSession : ITapeSession
    {
        private const int MaxHeader = 4096;
        private const int MaxCommand = 16384;
        private const int MaxRead = 4 * 1024 * 1024;
        private const int MaxBlock = 16 * 1024 * 1024;
        private const long MaxIndex = 256L * 1024 * 1024;
        private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(30);
        private static readonly UTF8Encoding ProtocolEncoding = new(false, true);
        private readonly Process process;
        private readonly Stream fromHelper;
        private readonly Stream toHelper;
        private readonly Task<string> stderr;
        private readonly CancellationToken jobToken;
        private readonly byte[] pipeBuffer = new byte[16 * 1024];
        private readonly byte[] readBuffer = new byte[256 * 1024];
        private int begin;
        private int end;
        private Task? pending;
        private bool ready;
        private bool cancelled;
        private bool disposed;
        private bool openingFailureConsumed;
        private Frame? terminalFrame;

        public LtfsIndex Index { get; private set; } = null!;
        public LtfsVolumeVersion Version { get; private set; }

        private NativeTapeSession(Process process, CancellationToken jobToken)
        {
            this.process = process;
            this.jobToken = jobToken;
            fromHelper = process.StandardOutput.BaseStream;
            toHelper = process.StandardInput.BaseStream;
            stderr = DrainDiagnosticsAsync(process.StandardError);
        }

        // The process arguments are configurable here so protocol tests can run the same adapter with a fake child.
        internal static async Task<NativeTapeSession> OpenAsync(string executable, string device, CancellationToken token,
            IReadOnlyList<string>? executablePrefix = null, bool fileFixture = false)
        {
            token.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = ProtocolEncoding,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(executable)!,
            };
            if (executablePrefix is not null)
                foreach (string argument in executablePrefix) start.ArgumentList.Add(argument);
            start.ArgumentList.Add(fileFixture ? "file" : "tape");
            start.ArgumentList.Add(device);
            Process child = Process.Start(start) ?? throw new IOException("Could not start the native tape helper.");
            var session = new NativeTapeSession(child, token);
            try
            {
                await session.AwaitProtocolAsync(session.InitializeAsync(), token).ConfigureAwait(false);
                return session;
            }
            catch (Exception error)
            {
                try { await session.DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanup) { error.Data["TapeSessionCloseError"] = cleanup; }
                throw;
            }
        }

        public async ValueTask<int> ReadAsync(string ltfsPath, long fileOffset, Memory<byte> destination,
            CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (cancelled || pending is not null) throw new InvalidOperationException("Tape session is busy or cancelled.");
            ValidateLtfsPath(ltfsPath);
            if (fileOffset < 0) throw new ArgumentOutOfRangeException(nameof(fileOffset));
            cancellationToken.ThrowIfCancellationRequested();
            int length = Math.Min(readBuffer.Length, destination.Length);
            if (length == 0) return 0;
            int count = await AwaitProtocolAsync(ReadRangeAsync(ltfsPath, fileOffset, length), cancellationToken)
                .ConfigureAwait(false);
            readBuffer.AsMemory(0, count).CopyTo(destination);
            return count;
        }

        private async Task<LtfsIndex> InitializeAsync()
        {
            Frame frame = await ReadFrameAsync().ConfigureAwait(false);
            if (frame.Event == "open")
            {
                openingFailureConsumed = true;
                if (frame.Status != "cancel_event_error") CheckLifecycle(frame);
                throw frame.Error();
            }
            frame.Expect("ready", 0);
            if (frame.Number("protocol") != 1 || frame.Number("blockSize") is not (> 0 and <= MaxBlock) ||
                !Guid.TryParseExact(frame.Text("uuid"), "D", out Guid uuid) || uuid == Guid.Empty ||
                frame.Text("cancelEvent") != CancelEventName)
                throw new InvalidDataException("Invalid native tape helper handshake.");
            ready = true;
            Version = new LtfsVolumeVersion(uuid, frame.Unsigned("generation"));
            var label = new LtfsVolumeLabel(uuid, frame.Number("blockSize"));

            string temporaryPath = Path.Join(Path.GetTempPath(), $"ltexp-index-{Guid.NewGuid():N}.xml");
            using var xml = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                16 * 1024, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            await SendAsync("index").ConfigureAwait(false);
            while (true)
            {
                frame = await ReadFrameAsync().ConfigureAwait(false);
                if (frame.Event == "index")
                {
                    frame.Expect("index", 0);
                    if (!frame.Flag("eof")) throw new InvalidDataException("Native tape helper did not finish reading the index.");
                    break;
                }
                frame.Expect("index_chunk", null);
                if (frame.Bytes is <= 0 || frame.Bytes > label.BlockSize || xml.Length > MaxIndex - frame.Bytes)
                    throw new InvalidDataException("Invalid native index chunk size or index exceeds 256 MiB.");
                await CopyPayloadAsync(xml, frame.Bytes).ConfigureAwait(false);
            }
            xml.Position = 0;
            Index = LtfsXml.ParseIndex(xml, label);
            if (Version != Index.Version)
                throw new InvalidDataException("Helper session and streamed index volume identity differ.");
            return Index;
        }

        private async Task<int> ReadRangeAsync(string path, long offset, int length)
        {
            await SendAsync(FormattableString.Invariant($"read\t{offset}\t{length}\t{path}")).ConfigureAwait(false);
            Frame frame = await ReadFrameAsync().ConfigureAwait(false);
            frame.Expect("read", null);
            if (frame.Bytes < 0 || frame.Bytes > length || frame.Bytes > MaxRead || (frame.Bytes == 0 && !frame.Flag("eof")))
                throw new InvalidDataException("Invalid native range response length.");
            await ReadPayloadAsync(readBuffer.AsMemory(0, frame.Bytes)).ConfigureAwait(false);
            return frame.Bytes;
        }

        private string CancelEventName => $@"Local\LTEXP.Headless.{process.Id.ToString(CultureInfo.InvariantCulture)}";

        private async Task<T> AwaitProtocolAsync<T>(Task<T> operation, CancellationToken token)
        {
            pending = operation;
            try { return await operation.WaitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                cancelled = true;
                SignalCancellation();
                throw;
            }
            finally
            {
                if (!cancelled) pending = null;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (disposed) return;
            disposed = true;
            Task close = CloseAsync();
            try
            {
                await close.WaitAsync(CleanupTimeout).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                try
                {
                    if (close.IsCompleted)
                    {
                        // An invalid frame can leave unread payload on the pipe.
                        SignalCancellation();
                        try { process.StandardInput.Close(); }
                        catch (IOException) { }
                        Task drain = fromHelper.CopyToAsync(Stream.Null);
                        await process.WaitForExitAsync().WaitAsync(CleanupTimeout).ConfigureAwait(false);
                        await drain.WaitAsync(CleanupTimeout).ConfigureAwait(false);
                    }
                    else
                    {
                        // Close already used the cooperative shutdown window. Reap the child
                        // before taking ownership of the pipe from the outstanding operation.
                        if (!process.HasExited) process.Kill();
                        await process.WaitForExitAsync().WaitAsync(CleanupTimeout).ConfigureAwait(false);
                        try { await close.WaitAsync(CleanupTimeout).ConfigureAwait(false); }
                        catch (Exception closeError) { error.Data["TapeShutdownError"] = closeError; }
                    }
                }
                catch (Exception recoveryError)
                {
                    error.Data["TapeRecoveryError"] = recoveryError;
                    if (!process.HasExited)
                    {
                        try
                        {
                            process.Kill();
                            await process.WaitForExitAsync().WaitAsync(CleanupTimeout).ConfigureAwait(false);
                        }
                        catch (Exception terminationError) { error.Data["TapeTerminationError"] = terminationError; }
                    }
                }
                string detail = stderr.IsCompletedSuccessfully ? stderr.Result.Trim() : "";
                if (detail.Length != 0) error.Data["TapeHelperStderr"] = detail;
                throw;
            }
            finally
            {
                process.Dispose();
            }
        }

        private async Task CloseAsync()
        {
            bool cancelling = cancelled || jobToken.IsCancellationRequested;
            if (cancelling)
            {
                // The helper installs its event at startup. Retry if cancellation beat installation.
                for (int attempt = 0; !process.HasExited && !SignalCancellation() && attempt < 100; attempt++)
                    await Task.Delay(20).ConfigureAwait(false);
            }
            if (pending is { } operation)
            {
                try { await operation.ConfigureAwait(false); }
                catch (Exception) when (cancelling) { }
                pending = null;
            }
            if (ready)
            {
                if (!cancelling && terminalFrame is null) await SendAsync("close").ConfigureAwait(false);
                Frame frame = terminalFrame ?? await ReadFrameAsync().ConfigureAwait(false);
                if (frame.Event != "closed" || frame.Bytes != 0) throw new InvalidDataException("Native tape helper did not acknowledge close.");
                CheckLifecycle(frame);
                if (frame.Status != "ok" && !(cancelling && frame.Status == "cancelled")) throw frame.Error();
            }
            else if (!openingFailureConsumed)
            {
                // Stop reading commands if startup failed after an invalid handshake.
                process.StandardInput.Close();
                await fromHelper.CopyToAsync(Stream.Null).ConfigureAwait(false);
            }
            await process.WaitForExitAsync().ConfigureAwait(false);
            await stderr.ConfigureAwait(false);
            if (ready && process.ExitCode != 0 && !(cancelling && process.ExitCode == 3))
                throw new IOException($"Native tape helper exited with code {process.ExitCode}.");
        }

        private bool SignalCancellation()
        {
            if (!OperatingSystem.IsWindows() || process.HasExited) return false;
            try
            {
                if (!EventWaitHandle.TryOpenExisting(CancelEventName, out EventWaitHandle? handle)) return false;
                using (handle) return handle.Set();
            }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static void CheckLifecycle(Frame frame)
        {
            long blocked = frame.Number("blockedWrites");
            long writes = frame.Number("indexWriteAttempts");
            long releases = frame.Number("releaseErrors");
            if (blocked != 0 || writes != 0 || releases != 0)
                throw new IOException($"Native tape helper lifecycle failed (blocked writes {blocked}, index write attempts {writes}, release errors {releases}).");
        }

        private async Task SendAsync(string command)
        {
            byte[] bytes = ProtocolEncoding.GetBytes(command + "\n");
            if (bytes.Length > MaxCommand) throw new ArgumentException("Tape command exceeds the helper line length limit.");
            await toHelper.WriteAsync(bytes).ConfigureAwait(false);
            await toHelper.FlushAsync().ConfigureAwait(false);
        }

        private async Task<Frame> ReadFrameAsync()
        {
            using var header = new MemoryStream(MaxHeader);
            while (true)
            {
                if (begin == end) await FillPipeBufferAsync().ConfigureAwait(false);
                int newline = Array.IndexOf(pipeBuffer, (byte)'\n', begin, end - begin);
                int count = (newline < 0 ? end : newline) - begin;
                if (header.Length + count > MaxHeader) throw new InvalidDataException("Native tape frame header exceeds the limit.");
                header.Write(pipeBuffer, begin, count);
                begin += count;
                if (newline >= 0) { begin++; break; }
            }
            using var json = JsonDocument.Parse(header.GetBuffer().AsMemory(0, (int)header.Length));
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid native tape frame.");
            var frame = new Frame(json.RootElement.Clone());
            if (frame.Event == "closed") terminalFrame = frame;
            return frame;
        }

        private async Task FillPipeBufferAsync()
        {
            begin = 0;
            end = await fromHelper.ReadAsync(pipeBuffer).ConfigureAwait(false);
            if (end == 0) throw new EndOfStreamException("Native tape helper closed its protocol pipe unexpectedly.");
        }

        private async Task ReadPayloadAsync(Memory<byte> destination)
        {
            while (!destination.IsEmpty)
            {
                if (begin == end) await FillPipeBufferAsync().ConfigureAwait(false);
                int count = Math.Min(end - begin, destination.Length);
                pipeBuffer.AsMemory(begin, count).CopyTo(destination);
                begin += count;
                destination = destination[count..];
            }
        }

        private async Task CopyPayloadAsync(Stream destination, int remaining)
        {
            while (remaining > 0)
            {
                if (begin == end) await FillPipeBufferAsync().ConfigureAwait(false);
                int count = Math.Min(end - begin, remaining);
                await destination.WriteAsync(pipeBuffer.AsMemory(begin, count)).ConfigureAwait(false);
                begin += count;
                remaining -= count;
            }
        }

        private static async Task<string> DrainDiagnosticsAsync(TextReader reader)
        {
            char[] buffer = new char[1024];
            var tail = new StringBuilder();
            int count;
            while ((count = await reader.ReadAsync(buffer).ConfigureAwait(false)) != 0)
            {
                tail.Append(buffer, 0, count);
                if (tail.Length > 8192) tail.Remove(0, tail.Length - 8192);
            }
            return tail.ToString();
        }

        private readonly record struct Frame(JsonElement Json)
        {
            internal string Event => Text("event");
            internal string Status => Text("status");
            internal int Bytes => checked((int)Number("bytes"));

            private JsonElement Field(string name) => Json.TryGetProperty(name, out JsonElement field)
                ? field : throw InvalidField(name);
            internal string Text(string name) => Field(name) is { ValueKind: JsonValueKind.String } field
                ? field.GetString()! : throw InvalidField(name);
            internal long Number(string name) => Field(name) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt64(out long value)
                ? value : throw InvalidField(name);
            internal ulong Unsigned(string name) => Field(name) is { ValueKind: JsonValueKind.Number } field && field.TryGetUInt64(out ulong value)
                ? value : throw InvalidField(name);
            internal bool Flag(string name) => Field(name) is { ValueKind: JsonValueKind.True or JsonValueKind.False } field
                ? field.GetBoolean() : throw InvalidField(name);
            private static InvalidDataException InvalidField(string name) => new($"Invalid or missing native tape frame field '{name}'.");

            internal void Expect(string @event, int? bytes)
            {
                if (Event != @event) throw new InvalidDataException($"Expected native tape '{@event}' frame, got '{Event}'.");
                if (Status != "ok") throw Error();
                if (bytes is int expected && Bytes != expected) throw InvalidField("bytes");
            }

            internal IOException Error()
            {
                string stage = Json.TryGetProperty("stage", out JsonElement value) && value.ValueKind == JsonValueKind.String
                    ? $", stage {value.GetString()}" : "";
                string code = Json.TryGetProperty("code", out value) && value.ValueKind == JsonValueKind.Number
                    ? $", code {value.GetRawText()}" : "";
                return new IOException($"Native tape helper {Event} failed ({Status}{stage}{code}).");
            }
        }
    }
}



