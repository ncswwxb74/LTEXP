using System.Text;
using System.Text.Json;
using LTEXP.Cli;
using LTEXP.Restore;

internal static partial class Program
{
    private static Task<TapeJob.NativeTapeSession> OpenFixture(string mode, CancellationToken token = default)
    {
        string executable = Environment.ProcessPath!;
        var prefix = new List<string>();
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            prefix.Add(typeof(Program).Assembly.Location);
        prefix.Add(mode);
        return TapeJob.NativeTapeSession.OpenAsync(executable, @"\\.\TAPE0", token, prefix);
    }

    private static async Task NativeProtocolRoundTrip()
    {
        using var scratch = new Scratch();
        using var output = new StringWriter();
        string target = scratch.Child("out");
        await TapeJob.Run("tape-read", Args(["--device", "TAPE0", "--path", "/hello world.txt", "--output", target]),
            async (_, token) => await OpenFixture("normal", token), output, default);
        Equal("hello", File.ReadAllText(target));
        using var report = JsonDocument.Parse(output.ToString());
        Equal("3", report.RootElement.GetProperty("readCalls").GetString());
    }

    private static async Task NativeProtocolRejectsBadAndShortFrames()
    {
        await Throws<InvalidDataException>(async () => { await using var session = await OpenFixture("wrong-index"); });
        await Throws<IOException>(async () => { await using var session = await OpenFixture("bad-cleanup"); },
            error => error.Message.Contains("index write attempts 1", StringComparison.Ordinal));
        await using var shortSession = await OpenFixture("short-frame");
        await Throws<EndOfStreamException>(async () => await shortSession.ReadAsync("/hello world.txt", 0, new byte[5], default));
        await Throws<IOException>(async () => await shortSession.DisposeAsync());
    }

    private static async Task NativeProtocolCooperativeCancel()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var scratch = new Scratch();
        using var cts = new CancellationTokenSource();
        string target = scratch.Child("out");
        string signal = scratch.Child("read-started");
        Task run = TapeJob.Run("tape-read", Args(["--device", "TAPE0", "--path", "/hello world.txt", "--output", target]),
            async (_, token) => await OpenFixture("cancel-read:" + signal, token), TextWriter.Null, cts.Token);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!File.Exists(signal) && !run.IsCompleted)
                await Task.Delay(20, timeout.Token);
        }
        finally { cts.Cancel(); }
        await Throws<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)),
            error => !error.Data.Contains("TapeSessionCloseError"));
        Equal("cancelled", File.ReadAllText(signal));
        True(!File.Exists(target));
    }

    private static async Task NativeFixture(string helper, string fixture, string output)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var session = await TapeJob.NativeTapeSession.OpenAsync(helper, fixture, timeout.Token, fileFixture: true);
        var plan = RestorePlanner.Build(session.Index,
        [
            new("tar", "/pack.tar", ExpectedSha256: "c9d8e188ae0a6f30900a4d77badb26fd75ad6c826af69c74f3a09450ba62dedc"),
            new("member", "/pack.tar", 512, 24, "387577c223ef466968d99dfd18e7c9a88f1378d9aa7b8ec3338b07cf8eef8732"),
            new("offset64", "/large", 4_294_967_396, 8),
        ]);
        True(plan.Reads.First().SourceOffset == 700);
        var outputs = new Dictionary<string, string>
        {
            ["tar"] = Path.Join(output, "pack.tar"),
            ["member"] = Path.Join(output, "member"),
            ["offset64"] = Path.Join(output, "offset64"),
        };
        var result = await RestoreExecutor.ExecuteAsync(plan, session, outputs, cancellationToken: timeout.Token);
        Equal("offset64", File.ReadAllText(outputs["offset64"]));
        Console.WriteLine($"PASS managed adapter with native filedebug helper, {result.ReadCalls} reads");
    }

    private static async Task<int> FakeHelper(string[] args)
    {
        if (args.Length == 2) args = ["normal", .. args];
        if (args.Length != 3 || args[1] != "tape" || args[2] != @"\\.\TAPE0") return 41;
        string mode = args[0];
        bool cancel = mode.StartsWith("cancel-read:", StringComparison.Ordinal);
        string eventName = $@"Local\LTEXP.Headless.{Environment.ProcessId}";
        using EventWaitHandle? cancelEvent = OperatingSystem.IsWindows()
            ? new EventWaitHandle(false, EventResetMode.ManualReset, eventName) : null;
        var pipe = Console.OpenStandardOutput();
        async Task Frame(object header, ReadOnlyMemory<byte> payload = default)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(header);
            await pipe.WriteAsync(bytes.AsMemory(0, 2));
            await pipe.WriteAsync(bytes.AsMemory(2));
            await pipe.WriteAsync(new byte[] { (byte)'\n' });
            await pipe.WriteAsync(payload);
            await pipe.FlushAsync();
        }
        await Frame(new { @event = "ready", status = "ok", protocol = 1, uuid = Volume, generation = Generation,
            blockSize = 8, bytes = 0, cancelEvent = eventName });
        if (await Console.In.ReadLineAsync() != "index") return 42;
        byte[] xml = Encoding.UTF8.GetBytes(mode == "wrong-index" ? IndexText.Replace(Volume.ToString(), Guid.NewGuid().ToString()) : IndexText);
        for (int position = 0; position < xml.Length; position += 8)
        {
            ReadOnlyMemory<byte> chunk = xml.AsMemory(position, Math.Min(8, xml.Length - position));
            await Frame(new { @event = "index_chunk", status = "ok", code = 0, bytes = chunk.Length, eof = false }, chunk);
        }
        await Frame(new { @event = "index", status = "ok", code = 0, bytes = 0, eof = true });
        string? command;
        bool cancelled = false;
        while ((command = await Console.In.ReadLineAsync()) is not (null or "close"))
        {
            string[] fields = command.Split('\t');
            if (fields.Length != 4 || fields[0] != "read" || fields[3] is not ("/hello world.txt" or "/pack.tar")) return 43;
            long offset = long.Parse(fields[1]);
            int length = int.Parse(fields[2]);
            if (mode == "short-frame")
            {
                await Frame(new { @event = "read", status = "ok", code = 0, bytes = 5, eof = false }, new byte[] { 4 });
                return 46;
            }
            if (cancel)
            {
                string signal = mode["cancel-read:".Length..];
                File.WriteAllText(signal, "waiting");
                if (cancelEvent is null || !cancelEvent.WaitOne(TimeSpan.FromSeconds(15))) return 44;
                await Frame(new { @event = "read", status = "cancelled", code = -1, bytes = 0, eof = false });
                File.WriteAllText(signal, "cancelled");
                cancelled = true;
                break;
            }
            byte[] payload;
            bool eof;
            if (fields[3] == "/pack.tar")
            {
                bool first = offset >= Large && offset < Large + 3 && offset + length <= Large + 3;
                bool second = offset >= Large + 5 && offset < Large + 8 && offset + length <= Large + 8;
                if (!first && !second) return 45;
                payload = Enumerable.Range(0, Math.Min(length, 2)).Select(i => (byte)(offset - Large + 11 + i)).ToArray();
                eof = false;
            }
            else
            {
                int count = Math.Min(Math.Min(length, 2), 5 - (int)offset);
                payload = Encoding.UTF8.GetBytes("hello").AsSpan((int)offset, count).ToArray();
                eof = offset + count == 5;
            }
            await Frame(new { @event = "read", status = "ok", code = 0, bytes = payload.Length, eof }, payload);
        }
        int indexWriteAttempts = mode == "bad-cleanup" ? 1 : 0;
        await Frame(new { @event = "closed", status = cancelled ? "cancelled" : "ok", bytes = 0,
            blockedWrites = 0, indexWriteAttempts, releaseErrors = 0 });
        return cancelled ? 3 : 0;
    }
}




