using System.Globalization;
using System.Text;
using VelaShell.PluginSdk.RemoteFs;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>Formats remote file transfer snapshots into compact localized status lines.</summary>
internal static class TransferPresentation
{
    internal static string StateKey(RemoteTransferSnapshot s) => s.State switch
    {
        RemoteTransferState.Queued => "TransferQueued",
        RemoteTransferState.Starting => "TransferStarting",
        RemoteTransferState.Running when s.TotalBytes >= 0 && s.TransferredBytes >= s.TotalBytes => "TransferFinalizing",
        RemoteTransferState.Running => s.Direction == RemoteTransferDirection.Download ? "TransferDownloading" : "TransferRunning",
        RemoteTransferState.CancelRequested => "TransferCancelling",
        RemoteTransferState.Succeeded => "TransferSucceeded",
        RemoteTransferState.Failed => "TransferFailed",
        RemoteTransferState.Cancelled => "TransferCancelled",
        RemoteTransferState.TimedOut => "TransferTimedOut",
        _ => "TransferUnknown"
    };

    internal static double? Percent(RemoteTransferSnapshot s) => s.TotalBytes < 0 ? null
        : s.TotalBytes == 0 ? (s.IsSuccess ? 100 : 0)
        : Math.Clamp((double)s.TransferredBytes / s.TotalBytes * 100, 0, 100);

    internal static string Text(Loc loc, RemoteTransferSnapshot s)
    {
        string bytes = s.TotalBytes < 0 ? loc.F("TransferBytesUnknown", s.TransferredBytes.ToString("N0"))
            : loc.F("TransferBytes", s.TransferredBytes.ToString("N0"), s.TotalBytes.ToString("N0"));
        string percent = Percent(s) is { } p ? p.ToString("0.0", CultureInfo.CurrentCulture) + "%" : loc["TransferUnknownTotal"];
        string speed = s.SpeedBytesPerSecond is { } rate ? loc.F("TransferRate", rate.ToString("N0")) : loc["TransferRateUnknown"];
        bool finalizing = StateKey(s) == "TransferFinalizing";
        string eta = !s.IsTerminal && !finalizing && s.EstimatedTimeRemaining is { } remaining
            ? loc.F("TransferEta", Math.Max(0, remaining.TotalSeconds).ToString("0")) : loc["TransferEtaUnknown"];
        string text = $"{loc[StateKey(s)]} · {bytes} · {percent} · {speed} · {eta}";
        return Cause(s) is { } cause ? $"{text} · {cause}" : text;
    }

    private const int MaxCauseLength = 160;

    private static string? Cause(RemoteTransferSnapshot s)
    {
        if (!s.IsTerminal || s.IsSuccess || string.IsNullOrWhiteSpace(s.ErrorMessage)) return null;
        var line = new StringBuilder(Math.Min(s.ErrorMessage.Length, MaxCauseLength + 1));
        foreach (char c in s.ErrorMessage)
        {
            if (line.Length > MaxCauseLength) break;
            if (!char.IsWhiteSpace(c) && !char.IsControl(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format)
                line.Append(c);
            else if (line.Length > 0 && line[^1] != ' ')
                line.Append(' ');
        }
        string cause = line.ToString().TrimEnd();
        if (cause.Length <= MaxCauseLength) return cause.Length == 0 ? null : cause;
        int cut = char.IsHighSurrogate(cause[MaxCauseLength - 2]) ? MaxCauseLength - 2 : MaxCauseLength - 1;
        return cause[..cut] + "…";
    }
}
