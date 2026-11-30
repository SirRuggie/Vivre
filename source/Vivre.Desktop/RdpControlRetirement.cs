using System.Diagnostics;
using System.Windows.Threading;
using AxMSTSCLib;
using Vivre.Core.Logging;

namespace Vivre.Desktop;

/// <summary>
/// Disposes a torn-down RDP ActiveX control OUTSIDE the caller's stack, and only once the control reports it
/// is fully disconnected.
/// </summary>
/// <remarks>
/// <para>Why this exists (APVHOP freeze, 2026-11-30): a dump of the frozen window showed the UI thread blocked
/// inside <c>AxHost.Dispose</c> → <c>IOleInPlaceObject.InPlaceDeactivate</c> → mstscax's own window procedure,
/// called synchronously from <c>RdpSessionView</c>'s Unloaded handler (itself running inside WPF's render-pass
/// Unloaded broadcast), immediately after <c>Disconnect()</c>. The native wait inside mstscax is not named by
/// the dump, so this class removes both suspected triggers rather than one: disposal never runs inside the
/// Unloaded/render callback (it is posted at Background priority), and never while the control still reports
/// a live or in-progress connection.</para>
/// <para>If the control does not reach <c>Connected == 0</c> within <see cref="DisconnectWait"/>, it is NOT
/// disposed: it is parked (kept referenced, out of the visual tree) and a warning is logged. One leaked control
/// is preferred to a frozen window that the operator can only kill. Every step writes a file-only breadcrumb
/// first, so if disposal itself ever hangs again the log names the session and the step.</para>
/// </remarks>
internal static class RdpControlRetirement
{
    /// <summary>How long a still-connected control may take to finish disconnecting before it is parked.</summary>
    internal static readonly TimeSpan DisconnectWait = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private const long SlowDisposeWarnMs = 2000;

    // Controls that never finished disconnecting. Kept referenced so no finalizer touches them; bounded by the
    // number of stuck closes in one app run.
    private static readonly List<AxMsRdpClient9NotSafeForScripting> Parked = [];

    /// <summary>Schedules disposal of <paramref name="rdp"/> and its host panel. The caller must already have
    /// unhooked its own event handlers, called Disconnect() if needed, and removed the panel from the host.</summary>
    public static void Retire(
        AxMsRdpClient9NotSafeForScripting rdp,
        System.Windows.Forms.Panel? panel,
        Dispatcher dispatcher,
        IActivityLog? log,
        string session,
        string reason)
    {
        var started = Stopwatch.StartNew();
        bool done = false;
        DispatcherTimer? poll = null;

        void Finish(bool dispose, string how)
        {
            if (done)
            {
                return;
            }

            done = true;
            poll?.Stop();
            rdp.OnDisconnected -= OnDisconnected;

            if (!dispose)
            {
                Parked.Add(rdp);
                log?.Warn(session,
                    $"Remote desktop control didn't finish disconnecting within {DisconnectWait.TotalSeconds:0}s " +
                    $"({reason}) — left undisposed so Vivre stays responsive. Restart Vivre to release it.");
                return;
            }

            // Posted, never inline: this keeps the dispose out of mstscax's own disconnect callback and out of
            // WPF's Unloaded/render pass.
            dispatcher.BeginInvoke(DispatcherPriority.Background, () => Dispose(rdp, panel, log, session, reason, how, started));
        }

        void OnDisconnected(object? sender, AxMSTSCLib.IMsTscAxEvents_OnDisconnectedEvent e) =>
            Finish(dispose: true, how: $"disconnect event (reason {e.discReason})");

        int state = ConnectedState(rdp);
        log?.Trace(session, $"[RDP teardown] start reason={reason} connected={state}");

        if (state == 0)
        {
            Finish(dispose: true, how: "already disconnected");
            return;
        }

        rdp.OnDisconnected += OnDisconnected;
        poll = new DispatcherTimer(PollInterval, DispatcherPriority.Background, (_, _) =>
        {
            if (ConnectedState(rdp) == 0)
            {
                Finish(dispose: true, how: "disconnected (polled)");
            }
            else if (started.Elapsed >= DisconnectWait)
            {
                Finish(dispose: false, how: "timeout");
            }
        }, dispatcher);
        poll.Start();
    }

    private static void Dispose(
        AxMsRdpClient9NotSafeForScripting rdp,
        System.Windows.Forms.Panel? panel,
        IActivityLog? log,
        string session,
        string reason,
        string how,
        Stopwatch started)
    {
        // Breadcrumb BEFORE the call: if Dispose blocks, this is the last line in the log.
        log?.Trace(session, $"[RDP teardown] disposing reason={reason} after={how} waitedMs={started.ElapsedMilliseconds}");
        var timer = Stopwatch.StartNew();
        try
        {
            rdp.Dispose();
            panel?.Dispose();
        }
        catch (Exception ex)
        {
            log?.Warn(session, $"Remote desktop control cleanup failed ({reason}): {ex.Message}");
            return;
        }

        long ms = timer.ElapsedMilliseconds;
        log?.Trace(session, $"[RDP teardown] disposed reason={reason} disposeMs={ms}");
        if (ms >= SlowDisposeWarnMs)
        {
            log?.Warn(session, $"Remote desktop control took {ms} ms to release ({reason}).");
        }
    }

    private static int ConnectedState(AxMsRdpClient9NotSafeForScripting rdp)
    {
        try
        {
            return rdp.Connected;
        }
        catch (Exception)
        {
            return 0; // the control can no longer answer — treat it as disconnected
        }
    }
}
