using System.Text.Json;

namespace LTEXP.Desktop.Core;

internal static class TapeProgress
{
    private const string VerifyPrefix = "Additional volume for selection: ";

    internal static bool NeedsNextBackupVolume(string line, string? batch)
    {
        if (batch is null || !line.StartsWith("[stderr] Volume ", StringComparison.Ordinal)) return false;
        string prefix = "[stderr] Volume ";
        int separator = line.IndexOf(" is closed.", prefix.Length, StringComparison.Ordinal);
        return separator > prefix.Length && Guid.TryParse(line[prefix.Length..separator], out _) &&
            line.Contains($"Resume with --batch {batch} and the next tape's --volume-uuid.", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryGetPending(string line, out string pending)
    {
        pending = "";
        if (line.StartsWith(VerifyPrefix, StringComparison.Ordinal))
        {
            pending = line[VerifyPrefix.Length..];
            return Guid.TryParse(pending, out _);
        }
        if (!line.StartsWith('{')) return false;
        try
        {
            using var document = JsonDocument.Parse(line);
            var report = document.RootElement;
            if (!report.TryGetProperty("status", out var status) || status.GetString() != "awaiting-volume" ||
                !report.TryGetProperty("pendingVolumeUuids", out var volumes) || volumes.ValueKind != JsonValueKind.Array)
                return false;
            pending = string.Join(", ", volumes.EnumerateArray().Select(item => item.GetGuid()));
            return pending.Length != 0;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException) { return false; }
    }
}
