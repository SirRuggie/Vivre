using System.Windows;
using Vivre.Core.Remediation;
using Vivre.Desktop.ViewModels;
using Wpf.Ui.Controls;

namespace Vivre.Desktop;

/// <summary>Per-machine detail window: the box's Vitals (with inline triage actions), its update
/// picture, and its activity-log messages. Modeless — binds the live model so it tracks changes as
/// they happen. Built via <c>WorkspaceViewModel.CreateDetailViewModel</c>; the destructive triage
/// actions (free disk, end process) confirm here before calling the view model.</summary>
public partial class ComputerDetailWindow : FluentWindow
{
    public ComputerDetailWindow(ComputerDetailViewModel viewModel)
    {
        InitializeComponent();
        Title = $"Details — {viewModel.Computer.Name}";
        DataContext = viewModel;
        Closed += (_, _) => viewModel.StopRequeryTimer();
    }

    private ComputerDetailViewModel? ViewModel => DataContext as ComputerDetailViewModel;

    /// <summary>Free up disk space — destructive (deletes temp / cache / recycle-bin files), so confirm first.</summary>
    private async void OnFreeDiskSpace(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        if (await Dialogs.ConfirmAsync("Free up disk space", $"Clear TEMP, the Windows Update download cache, and the recycle bin on {vm.Computer.Name}?\n\n"
                      + "This permanently deletes eligible temporary files and recycle-bin contents. Known Vivre staged packages are preserved. Cleanup waits for its service-recovery checks to finish once started.", "Free up space"))
        {
            await vm.FreeDiskSpaceAsync();
        }
    }

    /// <summary>End a process — destructive, so confirm first. The clicked row's process is the button's DataContext.</summary>
    private async void OnEndProcess(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm || (sender as FrameworkElement)?.DataContext is not ProcessInfo process)
        {
            return;
        }

        if (await Dialogs.ConfirmAsync("End process", $"Force-end {process.Name} (PID {process.Id}) on {vm.Computer.Name}?\n\n"
                      + "Unsaved work in that process is lost.", "End process"))
        {
            await vm.EndProcessAsync(process);
        }
    }
}
