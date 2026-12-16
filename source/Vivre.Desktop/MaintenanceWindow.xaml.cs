using System.Security;
using System.Windows;
using Vivre.Core.Configuration;
using Vivre.Core.Models;
using Vivre.Desktop.ViewModels;
using Wpf.Ui.Controls;

namespace Vivre.Desktop;

/// <summary>
/// Collects WhatsUp Gold server + credentials and an Enter/Exit choice, then kicks off the
/// maintenance set in the background and closes — progress shows in the main window (each row's
/// Command result column + the activity log). The WUG credential is read from the
/// <see cref="PasswordBox"/> as a <see cref="SecureString"/> and handed straight through — never
/// stored; only the server address is remembered.
///
/// <para>A "Test connection" button runs a pre-flight check (module present + server reachable
/// + credentials valid) so fixable problems are caught inside the dialog before it fires.
/// OnRun also runs the same pre-flight gate and keeps the dialog open on failure.</para>
/// </summary>
public partial class MaintenanceWindow : FluentWindow
{
    private readonly WorkspaceViewModel _vm;
    private readonly IReadOnlyList<Computer> _computers;
    // The WUG server address is a machine-wide operational setting (shared across operators).
    private readonly SharedSettingsStore _shared;

    public MaintenanceWindow(WorkspaceViewModel vm, IReadOnlyList<Computer> computers)
    {
        _shared = vm.SharedStore;
        InitializeComponent();
        _vm = vm;
        _computers = computers;

        Intro.Text = $"Set WhatsUp Gold maintenance for the {computers.Count} machine(s) in scope. Names are "
            + "matched to WUG devices by name first, then by IP if no name match is found. When you click Set, "
            + "this window closes and progress shows on each row (Command result) and in the activity log.";
        ReasonBox.Text = $"SB {DateTime.Now:yyyyMMdd} | OS Updates";

        try
        {
            ServerBox.Text = _shared.Load().WugServer;
        }
        catch (Exception ex)
        {
            ServerBox.Text = "10.70.25.111"; // a read failure just falls back to the default
            vm.Activity.Warn(null, $"WUG maintenance: could not read the saved WUG server, using the default: {ex.Message}");
        }

        // The initial Checked event during InitializeComponent hits the null-guard, so sync the
        // mode-dependent UI now rather than trusting the XAML default to match the default mode.
        OnModeChanged(this, new RoutedEventArgs());
    }

    // ── Testing state helpers ─────────────────────────────────────────────────────────────────────

    private void SetTestingState(bool active)
    {
        RunButton.IsEnabled = !active;
        TestButton.IsEnabled = !active;
        InstallButton.IsEnabled = !active;
        Spinner.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
    }

    // ── Test connection ───────────────────────────────────────────────────────────────────────────

    private async void OnTestConnection(object sender, RoutedEventArgs e)
    {
        try
        {
            string server = ServerBox.Text.Trim();
            string user   = UserBox.Text.Trim();
            // Capture once — stays valid across awaits while the window is open.
            SecureString pw = PasswordBox.SecurePassword;

            if (server.Length == 0 || user.Length == 0 || pw.Length == 0)
            {
                ShowStatus("Enter the WhatsUp Gold server, username, and password.");
                return;
            }

            SetTestingState(true);
            ShowStatus("Testing connection…");

            var result = await _vm.TestWugConnectionAsync(server, user, pw);

            if (!result.ModulePresent)
            {
                ShowStatus("WhatsUpGoldPS isn't installed. Install it from the PowerShell Gallery? Needs internet/PSGallery.");
                InstallButton.Visibility = Visibility.Visible;
            }
            else if (result.Connected)
            {
                ShowStatus($"Connected to WhatsUp Gold at {server} as {user}. ✓");
                InstallButton.Visibility = Visibility.Collapsed;
            }
            else
            {
                ShowStatus(result.Error ?? "Connection failed (no detail available).");
                InstallButton.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            ShowStatus($"Test failed unexpectedly: {ex.Message}");
        }
        finally
        {
            SetTestingState(false);
        }
    }

    // ── Install module ────────────────────────────────────────────────────────────────────────────

    private async void OnInstallModule(object sender, RoutedEventArgs e)
    {
        try
        {
            SetTestingState(true);
            ShowStatus("Installing WhatsUpGoldPS from the PowerShell Gallery…");

            var (ok, err) = await _vm.InstallWugModuleAsync();

            if (ok)
            {
                InstallButton.Visibility = Visibility.Collapsed;
                ShowStatus("Module installed. Click Test connection to verify.");
            }
            else
            {
                ShowStatus(err ?? "Installation failed (no detail available).");
            }
        }
        catch (Exception ex)
        {
            ShowStatus($"Install failed unexpectedly: {ex.Message}");
        }
        finally
        {
            SetTestingState(false);
        }
    }

    // ── Set maintenance (pre-flight gated) ───────────────────────────────────────────────────────

    private async void OnRun(object sender, RoutedEventArgs e)
    {
        string server = ServerBox.Text.Trim();
        string user   = UserBox.Text.Trim();
        // Capture once — stays valid across awaits while the window is open; also safe after Close().
        SecureString pw = PasswordBox.SecurePassword;

        if (server.Length == 0 || user.Length == 0 || pw.Length == 0)
        {
            ShowStatus("Enter the WhatsUp Gold server, username, and password.");
            return;
        }

        bool enable = EnterRadio.IsChecked == true;

        try
        {
            SetTestingState(true);
            ShowStatus("Testing connection…");

            var pre = await _vm.TestWugConnectionAsync(server, user, pw);

            if (!pre.ModulePresent)
            {
                ShowStatus("WhatsUpGoldPS isn't installed. Install it from the PowerShell Gallery? Needs internet/PSGallery.");
                InstallButton.Visibility = Visibility.Visible;
                return; // keep dialog open
            }

            if (!pre.Connected)
            {
                ShowStatus(pre.Error ?? "Connection failed (no detail available).");
                return; // keep dialog open
            }

            // Pre-flight passed — remember the server address (never the credentials).
            try
            {
                // Sibling-safe: Update reads the shared file fresh and changes ONLY WugServer; a degraded read
                // refuses the write (throws) rather than stomping the other operational keys with defaults.
                _shared.Update(s => s.WugServer = server);
            }
            catch (Exception ex)
            {
                // Best-effort — remembering the server address is a convenience, not required to proceed —
                // but the shared store's Update is synchronous and surfaces failures through its CALLER, so
                // never swallow it silently: report via the store's shared activity-log hook and continue.
                SharedSettingsStore.ActivityLog?.Error(null,
                    $"Couldn't save the WhatsUp Gold server address for next time — {ex.Message}. The maintenance action itself still ran.");
            }

            // Fire-and-forget: the VM runs it in the background and reports per-row + to the activity
            // log, so we close immediately and the user can keep working / start another. The password
            // was captured synchronously above, so closing the window can't invalidate it.
            _vm.SetWugMaintenanceAsync(_computers, enable, server, user, pw, ReasonBox.Text.Trim()).Forget(_vm.Activity, "WUG maintenance");
            Close();
        }
        catch (Exception ex)
        {
            ShowStatus($"Unexpected error: {ex.Message}");
        }
        finally
        {
            // Only re-enable if we didn't close — IsLoaded is false once Close() has been called.
            if (IsLoaded)
            {
                SetTestingState(false);
            }
        }
    }

    // ── Misc ──────────────────────────────────────────────────────────────────────────────────────

    // Keep the action button's label and the Reason field in step with the chosen mode
    // (Enter -> "Set maintenance" + Reason shown, Exit -> "Exit maintenance" + Reason hidden).
    // EnterRadio's initial IsChecked="True" can raise Checked during InitializeComponent — before
    // RunButton/ReasonSection exist — so guard against the not-yet-realized controls.
    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        if (RunButton is null || EnterRadio is null || ReasonSection is null)
        {
            return;
        }

        bool enter = EnterRadio.IsChecked == true;
        RunButton.Content = enter ? "Set maintenance" : "Exit maintenance";
        ReasonSection.Visibility = enter ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowStatus(string message)
    {
        StatusText.Text = message;
        StatusText.Visibility = Visibility.Visible;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
