using System.Windows;
using FluentMessageBox = Wpf.Ui.Controls.MessageBox;
using FluentResult = Wpf.Ui.Controls.MessageBoxResult;

namespace Vivre.Desktop;

/// <summary>
/// The one place Vivre builds its pop-ups. Call sites pass only wording; button layout, default button and
/// Cancel/Escape results are fixed here so every confirm behaves the same way.
/// <para>Two styles on purpose:</para>
/// <list type="bullet">
/// <item><b>Async (Fluent, themed):</b> <see cref="ConfirmAsync"/> / <see cref="InformAsync"/> — use wherever the caller
/// can await. Escape or the close button is never the primary choice.</item>
/// <item><b>Sync (Windows message box):</b> <see cref="Confirm"/> / <see cref="Notify"/> — only where the caller must
/// answer synchronously (Window.Closing, a <c>Func&lt;bool&gt;</c> guard). WPF-UI has no synchronous modal, and pumping
/// a nested frame to fake one invites the re-entrancy freezes docs/freeze-hunting-playbook.md records. These default to
/// the safe answer (No / Cancel) unless a site explicitly asks otherwise.</item>
/// </list>
/// Dialogs with a third (Secondary) button, such as the pending-reboot choice, keep their tested factories.
/// </summary>
internal static class Dialogs
{
    /// <summary>Fluent confirm: true only when the operator clicks <paramref name="primary"/>.</summary>
    public static async Task<bool> ConfirmAsync(string title, string content, string primary, string close = "Cancel") =>
        await new FluentMessageBox
        {
            Title = title,
            Content = content,
            PrimaryButtonText = primary,
            CloseButtonText = close,
        }.ShowDialogAsync() == FluentResult.Primary;

    /// <summary>Fluent information/warning with a single close button.</summary>
    public static async Task InformAsync(string title, string content, string close = "OK") =>
        await new FluentMessageBox
        {
            Title = title,
            Content = content,
            CloseButtonText = close,
        }.ShowDialogAsync();

    /// <summary>Synchronous confirm. Yes/No by default with No as the default button; with
    /// <paramref name="okCancel"/>, OK/Cancel. Returns true only for Yes/OK.</summary>
    public static bool Confirm(Window? owner, string title, string message,
        MessageBoxImage image = MessageBoxImage.Warning, bool okCancel = false, bool defaultAccept = false)
    {
        MessageBoxButton buttons = okCancel ? MessageBoxButton.OKCancel : MessageBoxButton.YesNo;
        MessageBoxResult accept = okCancel ? MessageBoxResult.OK : MessageBoxResult.Yes;
        MessageBoxResult decline = okCancel ? MessageBoxResult.Cancel : MessageBoxResult.No;
        MessageBoxResult defaultResult = defaultAccept ? accept : decline;
        MessageBoxResult result = owner is null
            ? MessageBox.Show(message, title, buttons, image, defaultResult)
            : MessageBox.Show(owner, message, title, buttons, image, defaultResult);
        return result == accept;
    }

    /// <summary>Synchronous Save / Don't save / Cancel prompt for unsaved script edits (Yes = save, No = discard,
    /// Cancel or Escape = cancel). Yes stays the default button, as before.</summary>
    public static MessageBoxResult AskSaveChanges(Window? owner)
    {
        const string message = "Save changes to the current script before continuing?";
        const string title = "Unsaved script changes";
        return owner is null
            ? MessageBox.Show(message, title, MessageBoxButton.YesNoCancel, MessageBoxImage.Warning)
            : MessageBox.Show(owner, message, title, MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
    }

    /// <summary>Synchronous single-button notice (OK).</summary>
    public static void Notify(Window? owner, string title, string message, MessageBoxImage image = MessageBoxImage.Warning)
    {
        if (owner is null)
        {
            MessageBox.Show(message, title, MessageBoxButton.OK, image);
        }
        else
        {
            MessageBox.Show(owner, message, title, MessageBoxButton.OK, image);
        }
    }
}
