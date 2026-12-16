using System.Windows;

namespace Vivre.Desktop;

/// <summary>
/// The one way Vivre copies text. Windows can refuse the clipboard while another program (an RDP session, Excel)
/// holds it; WPF already retries briefly inside <see cref="Clipboard.SetText(string)"/>, and when it still fails
/// the reason goes to <paramref name="report"/> instead of escaping as an unhandled error or being swallowed.
/// </summary>
internal static class ClipboardText
{
    /// <summary>Copies <paramref name="text"/>; returns false (and reports why) when it is empty or the copy fails.
    /// <paramref name="writer"/> replaces the real clipboard in probes and tests.</summary>
    public static bool TryCopy(string? text, Action<string> report, Action<string>? writer = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            report("Nothing to copy; the clipboard was left unchanged.");
            return false;
        }

        try
        {
            (writer ?? Clipboard.SetText)(text);
            return true;
        }
        catch (Exception ex)
        {
            report($"Could not copy: {ex.Message}");
            return false;
        }
    }
}
