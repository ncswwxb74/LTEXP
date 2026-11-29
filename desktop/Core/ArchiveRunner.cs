using System.Diagnostics;
using System.Text;

namespace LTEXP.Desktop.Core;

internal sealed record JobExit(int Code, bool CancellationRequested, bool Forced);

internal sealed class ArchiveRunner(string appDirectory, TimeSpan? cancellationGrace = null)
{
    public string Executable { get; } = Path.Combine(appDirectory, "LTEXP.Archive.exe");

    public async Task<JobExit> RunAsync(JobRequest request, Action<string> output, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!File.Exists(Executable))
            throw new FileNotFoundException("Place LTEXP.Archive.exe and its dependencies beside the desktop app.", Executable);

        var start = new ProcessStartInfo(Executable)
        {
            WorkingDirectory = appDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in request.Arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start LTEXP.Archive.exe.");
        using var cancelSignal = new CancellationTokenSource();
        using var registration = cancellation.Register(cancelSignal.Cancel);
        var cancelled = Task.Delay(Timeout.InfiniteTimeSpan, cancelSignal.Token);
        var stdout = PumpAsync(process.StandardOutput, "", output);
        var stderr = PumpAsync(process.StandardError, "[stderr] ", output);
        var exited = process.WaitForExitAsync();
        var finished = Task.WhenAll(exited, stdout, stderr);
        bool cancellationSent = false;
        bool forced = false;
        if (await Task.WhenAny(finished, cancelled).ConfigureAwait(false) == cancelled && !process.HasExited)
        {
            cancellationSent = true;
            output("[desktop] Cancellation requested. Waiting for cleanup…");
            var signal = SignalCancellationAsync(process);
            if (await Task.WhenAny(exited, Task.Delay(cancellationGrace ?? TimeSpan.FromSeconds(15))).ConfigureAwait(false)
                != exited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    forced = true;
                    output("[desktop] Cleanup timed out. Terminated the archive process tree.");
                }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            await signal.ConfigureAwait(false);
        }
        await finished.ConfigureAwait(false);
        await cancelSignal.CancelAsync().ConfigureAwait(false);
        return new(process.ExitCode, cancellationSent, forced);
    }

    private static async Task SignalCancellationAsync(Process process)
    {
        try
        {
            using var input = process.StandardInput;
            await input.WriteLineAsync("cancel").ConfigureAwait(false);
            await input.FlushAsync().ConfigureAwait(false);
        }
        catch (IOException) { }
        catch (InvalidOperationException) when (process.HasExited) { }
    }

    private static async Task PumpAsync(StreamReader reader, string prefix, Action<string> output)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            output(prefix + line);
    }
}
