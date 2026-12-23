using System.Collections.Concurrent;
using LTOG.Core;
using LTEXP.Desktop.Core;
using Microsoft.UI.Xaml.Controls;

namespace LTEXP.Desktop;

public sealed partial class PrototypeWindow
{
    private Button? _liveFormatButton;
    private Button? _liveEjectButton;
    private bool _liveFormatting;
    private static string LiveFormatter => Path.Combine(AppContext.BaseDirectory, "format", "ltexp-format.exe");
    private static bool HasLiveFormatter => File.Exists(LiveFormatter) &&
        File.Exists(Path.Combine(Path.GetDirectoryName(LiveFormatter)!, "ltfs.conf"));

    private void RefreshLiveDriveButtons()
    {
        bool ready = _liveDevices is not null && LiveDevice is not null && !_liveMaintenance && _liveRun is null;
        if (_liveFormatButton is not null) _liveFormatButton.IsEnabled = ready && HasLiveFormatter;
        if (_liveEjectButton is not null) _liveEjectButton.IsEnabled = ready;
    }

    private void ClearLiveTapeIdentity()
    {
        _liveVolume = null;
        SetLivePositionMap(null);
        RefreshFileLists();
    }

    private Task EjectLiveTapeAsync() => WithLiveDriveOperationAsync(async () =>
    {
        var device = LiveDevice ?? throw new InvalidOperationException(L("No Windows tape drive detected."));
        _liveLifetime.Token.ThrowIfCancellationRequested();
        ClearLiveTapeIdentity();
        UpdateLiveDriveStatus(F("Ejecting cartridge from {0}…", device));
        string command = $@"PrepareTape(\\.\{device}, TAPE_UNLOAD)";
        try
        {
            await Task.Run(() => NativeTape.Eject(device));
            string message = F("Eject completed on {0}.", device);
            UpdateLiveDriveStatus(message);
            AddLog("Eject", command, message, "Complete");
        }
        catch (Exception error)
        {
            UpdateLiveDriveStatus(F("Eject failed. {0}", error.Message));
            AddLog("Eject", command, error.Message, "Failed");
            throw;
        }
    });

    private Task FormatLiveTapeAsync() => WithLiveDriveOperationAsync(async () =>
    {
        if (_liveDevices.SelectedItem is not TapeDrive drive || !HasLiveFormatter) return;
        string device = drive.Device;
        var serial = new TextBox { Header = L("Tape serial (optional, 6 ASCII letters or digits)"), MaxLength = 6 };
        var name = new TextBox { Header = L("Volume label (optional, ASCII only)"), PlaceholderText = "LTFS VOLUME", MaxLength = 80 };
        var force = Check("Allow overwriting an existing LTFS volume");
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, Title = F("Format cartridge in {0}", device),
            Content = new StackPanel
            {
                Spacing = 10, Children = { Muted(drive.Display),
                    Muted(F("Formatting destroys all data on the inserted cartridge. Current read volume: {0}. Do not swap tapes or turn off the drive during formatting.",
                        _liveVolume?.ToString("D") ?? L("Unknown"))), serial, name, force }
            },
            PrimaryButtonText = L("Format"), CloseButtonText = L("Cancel"), DefaultButton = ContentDialogButton.Close
        };
        void Validate()
        {
            string s = serial.Text.Trim();
            dialog.IsPrimaryButtonEnabled = (s.Length == 0 || (s.Length == 6 && s.All(char.IsAsciiLetterOrDigit))) &&
                name.Text.All(c => c is >= ' ' and <= '~');
        }
        serial.TextChanged += (_, _) => Validate();
        name.TextChanged += (_, _) => Validate();
        Validate();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        _liveLifetime.Token.ThrowIfCancellationRequested();
        var args = new List<string> { "-i", "ltfs.conf", "-d", device };
        if (serial.Text.Trim() is { Length: > 0 } id) args.AddRange(["-s", id.ToUpperInvariant()]);
        if (name.Text.Trim() is { Length: > 0 } label) args.AddRange(["-n", label]);
        if (force.IsChecked == true) args.Add("-f");

        ClearLiveTapeIdentity();
        UpdateLiveDriveStatus(L("Formatting cartridge. Do not remove it or turn off the drive."));
        var output = new ConcurrentQueue<string>();
        string command = CommandLine.Format("ltexp-format.exe", args);
        _liveFormatting = true;
        try
        {
            var exit = await ArchiveRunner.RunExecutableAsync(LiveFormatter, args, line =>
            {
                output.Enqueue(line);
                while (output.Count > 500) output.TryDequeue(out _);
            }, CancellationToken.None);
            AddLog("Format", command, string.Join("\n", output), exit.Code == 0 ? "Complete" : "Failed");
            if (exit.Code != 0) throw new IOException(F("Tape formatting failed (exit {0}). See Logs for the formatter output.", exit.Code));
        }
        catch (Exception error)
        {
            UpdateLiveDriveStatus(F("Tape format not confirmed. {0}", error.Message));
            throw;
        }
        finally { _liveFormatting = false; }

        try { await ReadLiveTapeIndexAsync(); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new IOException(F("The formatter finished, but the new LTFS index could not be read. {0}", error.Message), error);
        }
    });
}
