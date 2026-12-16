using CommunityToolkit.Mvvm.ComponentModel;
using Wpf.Ui.Controls;

namespace Vivre.Desktop;

/// <summary>
/// One how-to entry in the Help window — a collapsible, searchable card. Task-oriented ("How do
/// I…"), grouped by <see cref="Category"/>, with concise verb-first steps.
/// </summary>
public partial class HelpTopic : ObservableObject
{
    public required string Category { get; init; }
    public required string Title { get; init; }
    public SymbolRegular Icon { get; init; } = SymbolRegular.Info24;

    /// <summary>Extra search terms not already in the title/steps.</summary>
    public string Keywords { get; init; } = string.Empty;

    /// <summary>The steps / points — already prefixed ("1.", "2.", "•") in the text.</summary>
    public required IReadOnlyList<string> Lines { get; init; }

    /// <summary>Optional tip / caveat shown in a subtle box at the bottom.</summary>
    public string? Tip { get; init; }

    /// <summary>Collapsed by default; the search auto-expands matches.</summary>
    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    /// <summary>Lower-cased text the search matches against.</summary>
    public string Haystack => $"{Title} {Keywords} {string.Join(" ", Lines)} {Tip}".ToLowerInvariant();
}

/// <summary>The full "How to use Vivre" guide, in usage order. Edit here to add/adjust topics.</summary>
public static class HelpContent
{
    public const string GettingStarted = "Getting started";
    public const string Machines = "Fleet ▸ Health";
    public const string Updates = "Fleet ▸ Patching";
    public const string Tips = "Tips & shortcuts";
    public const string Trouble = "Troubleshooting";
    public const string CrossDomainRdp = "Cross-Domain RDP";

    public static IReadOnlyList<HelpTopic> Topics { get; } =
    [
        new HelpTopic
        {
            Category = "People", Icon = SymbolRegular.Person24, Title = "How do I find and copy people's email addresses?",
            Keywords = "AD directory username email lookup nickname ambiguous review CSV export",
            Lines =
            [
                "1. Open People. Use Add for one name, username, or email, or Paste list to open an editable list with one person per line, then Add people. Comma names such as Smith, John stay together; existing results are preserved.",
                "2. Unique enabled exact matches resolve automatically. Review matches (N) walks all pending matches, including filtered-out rows, and disables at zero. To revisit a row, select it and use Open review at the bottom-right (double-click or Enter also opens it). Drag the divider above review for more room; compare accounts and check disabled/no-email warnings before choosing a match or skipping.",
                "3. Copy all resolved emails on the toolbar copies unique emails across all results, including filtered-out rows; unresolved entries and missing emails are excluded. It is available once adding and lookup have finished, so a copied list is never a partial one. Right-click rows to copy selected fields or change a match. Column widths/order are remembered; Actions has separate resets for results and review layouts.",
                "4. Stop remains on the toolbar; Actions > Look up again retries failed, stopped, and not-found entries. Edit entry and retry corrects a single input without resetting the rest. Directory failures are shown separately from Not found.",
                "5. Actions > Export all to CSV keeps every row and its status, including filtered-out entries. Export during lookup is a snapshot; export again afterward to keep later results. Copying emails is not a full export. Exit offers Export CSV and exit, Exit without exporting, or Cancel; failed/canceled exports keep the session. Stop and wait for lookup to finish before exporting on exit.",
                "6. Showing X of Y reflects your filters; resolved/review counts cover all entries. Clear filters restores the view without changing results. An empty view offers Paste list; a filter with no matches offers Clear filters. Lookup progress and errors remain visible above the grid.",
                "7. Right-click selected rows > Remove from results removes only those local entries, never AD accounts. Undo removal restores the last removed rows and their decisions until the next result change; filters and copying do not expire Undo. Removal/Undo wait for adding and lookup to finish. Clear results still asks before clearing the session.",
            ],
            Tip = "Reads your current AD domain with your Windows login; no RSAT or server login is needed. DOMAIN\\username must belong to that domain. No guessed email addresses or email sending. Stop waits for the pending bounded directory request.",
        },
        // ---------------- Getting started ----------------
        new HelpTopic
        {
            Category = GettingStarted, Icon = SymbolRegular.Settings24, Title = "How do settings changes save?",
            Keywords = "settings save CU invalid number validation reload",
            Lines =
            [
                "CU KB, build revision, and month are a draft until you click Save CU settings; all three save together. The status confirms success or explains why nothing saved.",
                "Reload saved CU discards your CU edits and reads the current shared values. If another operator changes the CU first, reload and review before saving. Read from package keeps its existing review dialog and uses the same grouped save.",
                "To clear the CU configuration, empty all three fields and click Save CU settings.",
                "Numeric preferences still apply when you leave the field. Invalid values stay visible with the allowed range beside them; the previous setting remains active until corrected.",
                "Activity shows the originating tab and its instance number when available. Search or copy Activity to retain that attribution; app-wide messages have no tab.",
            ],
        },
        new HelpTopic
        {
            Category = GettingStarted, Icon = SymbolRegular.Info24, Title = "What is Vivre?",
            Keywords = "overview about intro what does",
            Lines =
            [
                "Vivre manages your Windows / SCCM machines at scale from one tabbed grid.",
                "• Each row is one machine; ping it, pull its health, run scripts or SCCM actions, and patch it.",
                "• The left nav has two Fleet sections: Health (ping, vitals, SCCM actions) and Patching (Windows Update).",
                "• Pick machines, then act on them from the toolbar or the right-click menu.",
            ],
            Tip = "Most per-machine actions live on the right-click menu. Select rows first, then right-click.",
        },
        new HelpTopic
        {
            Category = GettingStarted, Icon = SymbolRegular.Add24, Title = "How do I load machines into a tab?",
            Keywords = "add computer paste import names list",
            Lines =
            [
                "Quick add: type a name in the \"Add computer…\" box (top-right) and press Enter — several at once works too (separate them with commas, semicolons or spaces).",
                "A list: click Paste; both entry methods accept lines, spaces, tabs, commas, and semicolons. Add is the default and keeps existing results and selection; duplicates are ignored.",
                "Choose Create a new tab with this list in Paste to keep the current tab untouched and open the names in a fresh tab in the same section. To replace membership, choose Replace in Paste, or Lists ▾ ▸ Open list. Retained machines keep their results; removing machines asks first and waits until active operations and monitor probes finish.",
            ],
        },
        new HelpTopic
        {
            Category = GettingStarted, Icon = SymbolRegular.Info24, Title = "What does the Linux label mean?",
            Keywords = "AD operating system Linux Ubuntu RedHat CentOS Amazon directory",
            Lines =
            [
                "Linux beside a hostname means the current AD domain reports a recognized Linux operating system. Hover the label to see the original AD value.",
                "Labels load in the background using your Windows login, separately from scans. No Linux login or RSAT module is needed.",
                "AD information can be outdated. Missing or unavailable AD data leaves machines unlabeled; it does not mean Windows. Other domains are not searched.",
                "This label does not change any checks or actions, or add Linux software or service checks.",
            ],
        },
        new HelpTopic
        {
            Category = GettingStarted, Icon = SymbolRegular.Save24, Title = "How do I save and reuse a machine list?",
            Keywords = "named lists save open delete restore recover search rename tab title",
            Lines =
            [
                "1. Load the machines you want in the tab.",
                "2. Right-click the tab and choose Save tab as list, or click Lists ▾ (top-right command bar) ▸ Save tab as list… — the name box uses the associated saved-list name, or the tab title for a new list; you can change it in the prompt. Choose a folder from the dropdown, or use New folder to create one. New lists default to Top level (no folder); an existing list keeps its folder unless you choose another. After a successful save, that tab takes the saved list's name.",
                "3. Later, Lists ▾ ▸ Open list to load it into a tab — the tab automatically takes the list's name.",
                "Lists ▾ ▸ Organize lists opens one window: search/select a list, choose its folder, then Move. New folder, Rename folder and Remove folder are available there; removing a folder keeps its lists at the top level. You can also right-click a saved list under Open list ▸ Move to folder…. Creating a folder is saved immediately, even if you later cancel saving a list.",
                "Existing saved names require overwrite approval; if another Vivre instance changes the file before saving, the save is refused so you can review it again.",
                "Invalid names show an error in the same dialog; characters such as / : and | are not silently renamed.",
                "The line above the filters shows the associated list and unsaved membership changes; Saved confirms a successful save. Status compares with the last open/save, not continuous disk monitoring.",
                "Opening a saved list in a populated tab offers Append list, Replace list, or New tab (default). Empty tabs open the list directly. Append keeps existing results and the current tab identity; Replace removes rows outside the opened list.",
                "If that list is already open in another tab in this Fleet section, choose OK to switch to it or Cancel to stay here; its machines and results are unchanged. When reopening the current tab's own list, Append and Replace remain available; choosing New tab instead offers to keep the existing tab.",
                "Scans, selection, sorting, and tab renaming do not change saved-list membership; returning to the saved membership clears the changed state.",
                "Lists ▾ ▸ Delete list removes a saved list; Restore deleted list brings it back, even after restarting Vivre. Choose another name if the original is in use; restore never overwrites.",
                "Open, Delete, and Restore list menus have search boxes. Restored lists do not replace the machines in your current tab.",
                "An empty Health or Patching tab offers Paste machines and Open list directly. If filters hide every row, Clear filter restores the view without changing machines or results.",
                "Recovery keeps deletions made by this version under %APPDATA%\\Vivre\\Lists\\Deleted until restored; older permanent deletions cannot be recovered.",
            ],
            Tip = "Lists are plain-text .txt files (or .vlist files for names with punctuation) under %APPDATA%\\Vivre\\Lists. Bookmark-style folder assignments are stored separately in list-folders.json; moving a list never rewrites its machine file.",
        },
        new HelpTopic
        {
            Category = GettingStarted, Icon = SymbolRegular.Tabs24, Title = "How do I work with tabs?",
            Keywords = "tab new close rename workspace multiple close others right health patching handoff",
            Lines =
            [
                "Right-click a Health tab ▸ Open tab in Patching to copy all its machine names into a new Patching tab with the same title, including machines hidden by filters or not selected.",
                "The Health tab and existing Patching tabs stay unchanged. The new tab gets a distinct Patching name and normal update defaults. Normal monitoring and Auto-check on load apply; update scans, installs, and reboots still require your action.",
                "Each tab is independent — its own machine list, selection, and running operations.",
                "Machine names stay fixed at the left when horizontally scrolling either fleet grid; other columns can still be resized and reordered.",
                "• New tab: the \"+\" by the tabs, or Ctrl+T.",
                "• Rename: double-click the tab (or F2).",
                "• Tab menu: focus the tab and press the Menu key or Shift+F10; filter buttons and tab-close buttons show a keyboard focus outline.",
                "• Close: the \"✕\" on the tab, middle-click it, or Ctrl+W (it asks first if the tab has machines or a running op).",
                "• Right-click a tab for Close other tabs / Close tabs to the right (browser-style) — plus Clear this tab and Close all tabs.",
                "• Clear this tab asks before removing machines and results; wait for active work to finish, or Stop and wait for cancellation first.",
                "• Closing Vivre or choosing tray Exit warns about active work, monitoring, and scheduled operations across tabs. Cancel keeps Vivre open; remote work or scheduled tasks may continue after exit.",
            ],
        },
        new HelpTopic
        {
            Category = GettingStarted, Icon = SymbolRegular.Person24, Title = "How do I set the account Vivre uses?",
            Keywords = "credentials login password settings admin remote",
            Lines =
            [
                "1. Open Settings (left navigation) ▸ Remote credentials.",
                "2. Choose \"Use my Windows login\", or pick \"Use these credentials\" and enter Domain / Username / Password. Click Apply for either choice, including switching back to Windows login.",
                "The Applied line shows the identity currently in use. Editing the choice or fields does not change it until Apply. Explicit credentials apply to supported remote connections; SMB/DCOM fallback uses your Windows login.",
            ],
            Tip = "Credentials are held in memory for the session only — never written to disk. Set an admin account here if your login can't reach the targets.",
        },
        new HelpTopic
        {
            Category = GettingStarted, Icon = SymbolRegular.ArrowSwap24, Title = "How do I switch between Health and Patching?",
            Keywords = "mode view toggle switch update health patching fleet section nav",
            Lines =
            [
                "Click Fleet ▸ Health or Fleet ▸ Patching in the left navigation.",
                "Or press Ctrl+M to toggle between them — the nav highlight follows.",
                "Health shows the machines / health-check view; Patching shows the Windows Update view.",
                "Each section has its own independent set of tabs, so you can have different machine lists in Health and Patching simultaneously.",
            ],
        },
        new HelpTopic
        {
            Category = GettingStarted, Icon = SymbolRegular.PaintBrush24, Title = "How do I change the theme?",
            Keywords = "dark light system appearance color",
            Lines =
            [
                "Settings (left navigation) ▸ Appearance ▸ App theme ▸ Light / Dark / System. Your choice is remembered across launches.",
                "Personal preferences save in the background in the order you change them. When closing, Vivre waits up to three seconds for pending saves. If a save fails or takes longer, a warning explains that the latest preferences may not survive restart. Fix the storage problem and reapply any missing preferences after reopening.",
            ],
        },
        new HelpTopic
        {
            Category = GettingStarted, Icon = SymbolRegular.Filter24, Title = "How do I filter or find machines in a big list?",
            Keywords = "filter search find chip errors reboot pending offline done up to date unhealthy not scanned scheduled updates available subset narrow clear",
            Lines =
            [
                "Use the filter bar above the grid (works in both Machines and Windows Update views).",
                "• Type in the search box to show only machines whose name contains that text.",
                "• Click a chip to show only a state. The chips differ by view — Health: All · Reboot pending · Errors · Offline · Unhealthy; Patching adds Updates · Up to date · Not scanned · Scheduled (and Server 2016 (N) once a vitals check confirms a 2016 box).",
                "• Click the lit chip again (or All) to clear the filter; if a filter leaves the grid empty, the overlay offers a Clear filter button.",
                "The \"Showing N of M\" count tells you how many match. Filters update live — a machine that errors mid-run pops into the Errors chip on its own.",
            ],
            Tip = "Filtering is the fast way to work a large fleet: filter to Errors to see only what failed, or Reboot pending to find what still needs a restart.",
        },
        new HelpTopic
        {
            Category = GettingStarted, Icon = SymbolRegular.CheckboxChecked24, Title = "How do I act on just the failed (or filtered) machines?",
            Keywords = "select shown subset retry failed errors reinstall reboot filtered just those",
            Lines =
            [
                "1. Filter the grid to the subset you want (e.g. the Errors chip).",
                "2. Click Select shown — it selects every row the filter is showing.",
                "3. Run the action (Install, Scan, right-click ▸ Reboot, etc.) — it acts on just that selection.",
                "So \"retry the failures\" is: Errors → Select shown → Install.",
            ],
        },
        new HelpTopic
        {
            Category = GettingStarted, Icon = SymbolRegular.Save24, Title = "How do I export a report (for a ticket / write-up)?",
            Keywords = "export csv report excel ticket maintenance window save what got patched",
            Lines =
            [
                "Right-click ▸ Export ▸ Shown rows + columns (CSV)… — saves the rows currently shown (it respects the filter) to a CSV.",
                "Columns match the grid you right-clicked: its visible columns, in their current order — hidden columns stay out, and custom columns are included where they appear (the Health grid).",
                "Opens cleanly in Excel.",
            ],
            Tip = "Filter first to scope the report — e.g. in a Patching tab, filter to Up to date and export to record exactly what got patched this window.",
        },

        // ---------------- Machines view ----------------
        new HelpTopic
        {
            Category = Machines, Icon = SymbolRegular.ArrowSync24, Title = "How do I check if machines are online?",
            Keywords = "ping reachable online offline status dot",
            Lines =
            [
                "Click Ping All (or F5). Use the Ping All dropdown ▸ Ping Offline only to re-check just the offline and never-checked ones, or ▸ Ping selected (N) for just the rows you selected.",
                "The dot (the \"Online\" column in Health; \"Ping\" in Patching) shows: green ✓ online · red ✕ offline · grey ? not checked yet.",
            ],
            Tip = "Ping is ICMP. If you've set explicit credentials, Vivre also tries an authenticated WMI check, so ping-blocked boxes can still show online.",
        },
        new HelpTopic
        {
            Category = Machines, Icon = SymbolRegular.Heart24, Title = "How do I pull SCCM client health?",
            Keywords = "check all health site code agent version reboot pending missing updates",
            Lines =
            [
                "Click Check Vitals. For each machine it pulls SCCM client health — site code, agent version, last reboot, the health dots — and its Vitals score in the same pass (see the Vitals topic). To check only the rows you selected, use the Check Vitals dropdown ▸ Check Vitals — selected (N).",
                "Health dots (green = good, red = needs attention): Reboot pending · Updates missing · Install running · Users online.",
                "A grey ? means that reading couldn't be taken — treat it as unknown, not good.",
                "By default this happens automatically when you load a list — Vivre pings + checks vitals on those machines so the grid fills itself, and Monitor keeps the online dot live (in Patching tabs it also keeps Reboot pending live). Turn it off in Settings (left navigation) ▸ Auto-check on load for a frozen snapshot; the buttons (Ping All / Check Vitals) re-check on demand either way. It only ever touches the machines you loaded, never the wider network.",
            ],
            Tip = "Triggering health/actions usually needs admin rights on the target — set credentials in Settings if you see \"access denied\".",
        },
        new HelpTopic
        {
            Category = Machines, Icon = SymbolRegular.Pulse24, Title = "How do I see why a machine is sick? (Vitals)",
            Keywords = "vitals vitality score health disk memory cpu uptime stopped services event log unhealthy triage",
            Lines =
            [
                "Click Check Vitals — the same button that pulls SCCM client health also reads deep OS health: system-drive free space, memory and CPU load, uptime, plus (for context) any stopped auto-start services.",
                "It rolls the reliable signals (disk, memory, CPU, uptime, reboot-pending) into a 0–100 vitality score shown as a coloured chip in the Vitals column: green = Healthy (80+), amber = Warning (50–79), red = Critical (under 50). Offline/Unknown show grey. A box whose health was read over the WinRM backup channel is floored to amber even with a high number — see the amber-flag topic.",
                "Stopped auto-start services are shown for triage but NOT scored — they're too noisy (idle-by-design services) to trust on their own; the section only appears when something is actually stopped.",
                "Hover the chip to see why (the top reasons), or right-click ▸ Details… ▸ Vitals for the full breakdown — drives, plus stopped services by name when present. The bottom bar tallies the fleet, e.g. \"Vitals: Healthy 40 · Warning 6 · Critical 2\".",
                "Use the Unhealthy filter chip to show just the Warning/Critical/Offline machines, then sort by the Vitals column to put the sickest first.",
            ],
            Tip = "Read-only — one click, no confirm. Reading the service list over WinRM needs admin rights on the target; anything it can't read is skipped rather than counted against the score. See \"What does the Vitality score mean?\" for the full scoring breakdown.",
        },
        new HelpTopic
        {
            Category = Machines, Icon = SymbolRegular.HeartPulse24, Title = "What does the Vitality score mean?",
            Keywords = "vitality score band healthy warning critical offline unknown penalty points rubric calculation formula disk memory cpu uptime reboot how scored why number",
            Lines =
            [
                "Every machine starts at 100. Check Vitals subtracts points for each problem found; the total clamps to 0–100 and maps to a colour band.",
                "Bands: 80–100 Healthy (green) · 50–79 Warning (amber) · below 50 Critical (red) · Offline (dark grey — no score) · Unknown (grey — vitals never read).",
                "Disk (system drive free): below 15% → −8 · below 10% → −20 · below 5% → −40.",
                "Memory used: above 90% → −10 · above 95% → −20.",
                "CPU load: above 85% → −6 · above 95% → −15.",
                "Reboot pending (CBS / Windows Update / pending computer rename / SCCM signals) → −10.",
                "Uptime over 60 days → −5.",
                "WinRM unusable (health read over the DCOM/SMB backup channel) → −12, and the chip is floored to amber (Warning) even when the number is 80+ — see the amber-flag topic.",
                "A signal that can't be read is \"unknown\" and is never penalised — a box that only answers some probes still scores fairly.",
                "The Vitals chip shows the top 3 worst reasons (the highest-penalty problems) as the \"why\" behind the number. Hover the chip to read them; open right-click ▸ Details… ▸ Vitals for the full breakdown and inline triage actions.",
                "CPU and memory are point-in-time samples taken at check time — a momentary spike during the check can temporarily lower a score. Re-run Check Vitals when the box is idle to clear it.",
                "The Unhealthy filter chip includes Offline machines — not just Warning/Critical. An offline box counts as unhealthy even though its internals are unknown (you can't read the vitals of a machine that doesn't answer).",
                "Stopped auto-start services are gathered but deliberately NOT scored — they're dominated by benign noise on healthy boxes (trigger/delayed-start services, updaters), so they appear in Details ▸ Vitals (with a Start button) when any are stopped, but never move the number.",
            ],
            Tip = "\"Vitality 100 (Healthy)\" means no penalty fired. The only ways to drop below 80 are a scored signal (disk, memory, CPU, reboot pending, uptime) exceeding its threshold — or the WinRM-degraded penalty.",
        },
        new HelpTopic
        {
            Category = Machines, Icon = SymbolRegular.PlugDisconnected24,
            Title = "Why is a machine amber-flagged or showing \"WinRM unavailable\"?",
            Keywords = "winrm kerberos dcom smb fallback connection unavailable degraded needs attention amber 0x80090322 0x80090303 spn quickconfig session ended not domain joined",
            Lines =
            [
                "Some machines refuse WinRM (the fast remote-PowerShell channel) — a Kerberos/SPN problem, a stopped WinRM service, or a dropped session. Rather than fail, Vivre automatically reads their health over a backup channel (DCOM/SMB) using your current Windows login — no password prompt, the same way SCCM reaches them.",
                "So you still get real vitals — but the row is flagged amber and \"needs attention\" so a machine on the backup channel never looks identical to a fully-healthy one.",
                "To see exactly what happened: right-click ▸ Details… ▸ Vitals. A Connection box at the top shows a plain-English summary, and the \"What happened & how to fix\" expander reveals the actual WinRM error (selectable, so you can copy it for a ticket) plus the fix.",
                "Most common (0x80090322): the host runs a web app under a domain service account — e.g. SSRS on the Deltek Vision servers — and that account owns the host's HTTP SPN for report single sign-on. Kerberos can't hand the same hostname to WinRM too, so WinRM is rejected. This is BY DESIGN — don't 'fix' the SPN or you'll break the app's SSO. Vivre just uses the DCOM/SMB backup; nothing to do.",
                "Other causes: the box genuinely isn't domain-joined / has no SPN (0x80090303) → join it / register the SPN only if you need WinRM; or the WinRM service isn't running → run \"winrm quickconfig\" on the host; or a one-off dropped session, which usually clears itself on the next Check Vitals.",
            ],
            Tip = "This is health-channel only — scans, installs and other actions still just work on these machines (over the same backup channel where needed); they don't show any \"degraded\" wording — and the Check software action reads over that same backup channel, so it works on these boxes too. The amber flag is only there so you know the box could use a WinRM fix when you have time.",
        },
        new HelpTopic
        {
            Category = Machines, Icon = SymbolRegular.Wrench24, Title = "How do I fix a sick machine? (triage actions)",
            Keywords = "fix repair remediate triage start service free disk space cleanup end kill process heal",
            Lines =
            [
                "Open right-click ▸ Details… ▸ Vitals. If vitals haven't been read yet, click Check Vitals in the Vitals tab — it runs health and vitals for just this machine in one pass (the toolbar's Check Vitals sweeps the whole tab). Once vitals are populated, the breakdown lets you act in place:",
                "• Stopped auto-start service — click Start next to it to start it now.",
                "• Low drive — click Free up space… to clear eligible TEMP files, the Windows Update cache, and the recycle bin (asks first). Reports Completed, Partially completed, or Failed with reasons; measured free-space change is shown only when available.",
                "• A hog — click Load under Top processes, then End next to a runaway one (asks first).",
                "Free up space refuses conflicts with patching or software staging on the same host across tabs and Details windows. Known Vivre package/work paths are preserved. Once started, cleanup finishes its Windows Update service-recovery checks even if the caller stops waiting. This is separate from the Server 2016 panel's component Clean up. After remediation, Vivre re-checks vitals.",
            ],
            Tip = "Free up space and End process change the machine, so they confirm first; starting a service is one-click. All actions use your session/admin credential and land in the activity log.",
        },
        new HelpTopic
        {
            Category = Machines, Icon = SymbolRegular.Pulse24, Title = "How do I keep statuses live?",
            Keywords = "monitor watch continuous auto refresh default pause toggle",
            Lines =
            [
                "Monitor is ON by default — Vivre starts watching online/offline the moment a list loads, re-checking every machine on a timer.",
                "It keeps watching even while a long operation (a Reboot & verify, an install) runs — only the rows that operation is actually working on are left alone, so every other machine's online dot and reboot state stay live throughout.",
                "Turn the Monitor toggle off for a frozen snapshot and back on to resume. Stop also pauses monitoring and cancels running operations.",
            ],
        },
        new HelpTopic
        {
            Category = Machines, Icon = SymbolRegular.Play24, Title = "How do I run a PowerShell script?",
            Keywords = "run script powershell saved library command right-click",
            Lines =
            [
                "Changing scripts or closing an editor with unsaved changes offers Save, Discard or Cancel. Saving over an existing script shows its destination and asks before replacing it. Declining or a changed file keeps your edits open. Stop an active script run before closing its runner.",
                "Untouched built-in scripts update automatically. Your edited copies are preserved; their notice offers Reset to the shipped version, with a separate replacement confirmation. Library refreshes preserve unsaved editor text.",
                "1. Select the machines.",
                "2. Right-click ▸ Run script ▸ Selected machines… (or All machines…) — opens the Run Script window.",
                "3. Pick a saved script (grouped by category) or paste your own, review it, then click Run.",
                "Search scripts by name or category in Run Script or the Scripts page. The open script stays visible so edits and selection are protected; the Scripts page explains when it does not match. No-match views offer Clear search; an empty library offers Add script.",
                "Mutating and custom scripts ask you to approve the captured script and target count. Verified read-only built-ins stay one-click. Conflicting patching, staging or cleanup blocks a mutating script on that host.",
                "If a mutating script stops with errors or is cancelled, verify the host and service recovery before retrying conflicting work. A cancelled client request is not proof that remote work stopped.",
                "Output lands per-machine in the Command result column and in the window's log. Captured streams and displayed text have limits; a truncation notice means some output was omitted, not that execution stopped.",
                "Note: double-clicking a row opens that machine's Details, not the script runner.",
            ],
            Tip = "The window opens for review — it never auto-runs — so a stray click can't fire a script across your fleet.",
        },
        new HelpTopic
        {
            Category = Machines, Icon = SymbolRegular.Copy24, Title = "How do I stage software to machines (without installing)?",
            Keywords = "stage deploy software copy push package msi exe agent files folder script setup application install prep",
            Lines =
            [
                "1. Select machines and use Actions > Stage software, or select the machines (or none = all) and right-click ▸ Software ▸ Stage software….",
                "2. Pick a package: a single .msi/.exe, or a folder of files (an installer plus your own install script).",
                "   • Pick from the package library dropdown, or Browse file… / Browse folder… to anything anywhere. (Set package library folder… remembers a folder of packages for next time.)",
                "The package library loads in the background. You can browse to a package while it loads; a late library result does not replace your choice.",
                "3. Set where to drop it (default C:\\Windows\\Temp\\VivrePackages). A single file lands right there; a folder gets its own subfolder so its files stay together.",
                "4. Click Stage. Vivre copies the files to each machine and reports the path per row (Command result): \"staged to C:\\Windows\\Temp\\VivrePackages\\…\".",
                "Vivre first copies into a separate temporary location and verifies the package contents before replacing the selected package. Replacing a folder removes obsolete files from that package; neighboring packages are left alone.",
                "If copying or verification fails, the previous package stays in place. If replacement or recovery fails, check Command result and Activity for the recovery path before retrying. Keep any reported recovery backup until you have checked the package.",
                "Stop cancels work that has not been dispatched. A copy or replacement already sent may finish; wait for its row result and check any recovery guidance before retrying.",
                "5. Install it your way — e.g. right-click ▸ Run script ▸ pointing at the staged path (C:\\Windows\\Temp\\VivrePackages\\<package>\\install.ps1), or your normal batch / Company Portal flow.",
            ],
            Tip = "Vivre only delivers the files — it doesn't run them — so security agents (SentinelOne/CrowdStrike) that disrupt WinRM during an install can't break the copy, and you keep full control of the install. It copies over the fast SMB admin share (\\\\machine\\C$), falling back to WinRM (chunked + SHA-256 verified) where SMB is blocked. WinRM uses a temporary ZIP on local disk and bounded transfer chunks. If temporary-file cleanup cannot finish, the result shows the pending path and the next staging request to that host retries cleanup. Either way it needs admin rights on the target.",
        },
        new HelpTopic
        {
            Category = Machines, Icon = SymbolRegular.Search24, Title = "How do I check what software is installed (e.g. is CrowdStrike on it)?",
            Keywords = "software installed check agent crowdstrike sentinelone version column present missing inventory product app",
            Lines =
            [
                "1. Select machines and use Actions > Check software, or select the machines (or none = all) and right-click ▸ Software ▸ Check software….",
                "2. Type a product name (or part of one) — e.g. CrowdStrike, SentinelOne, Chrome — or tap a quick-pick button, then Check (or press Enter).",
                "3. Optional: tick \"Also check its service is running\" to confirm the agent is actually live. The service name pre-fills (it's remembered per product — CrowdStrike → CSFalconService) — change it if needed.",
                "4. The Software column shows Installed, Not installed (a completed search with no match), or Could not check. Amber flags incomplete reads and service-query failures; an installed match is also amber if its service is missing or stopped. Drag the right edge of the Software header to widen it. Right-click the machine → Details → Software for full, selectable diagnostics; the tooltip stays concise. An unreachable machine remains unknown until a later successful check.",
                "Product and service searches are separate: a running service does not prove the product is registered as installed. Click the Software column header to sort missing or amber results to the top.",
                "Need a report for your boss? After a check, right-click ▸ Export ▸ Software report (CSV)… saves a per-machine CSV (machine, product, version, installed, service running, result and failure/warning reasons). On-demand only — checking never writes a file by itself.",
            ],
            Tip = "It searches the registry's installed-programs list (fast, and won't trigger an MSI repair the way Win32_Product can), plus the service list when asked. Handy to confirm an agent actually landed AND is running after a deploy. It even works on boxes where WinRM is unavailable for any reason (Kerberos-rejected, service stopped, session dropped) — it falls back to the same read-only DCOM backup channel the health numbers use, running on your ambient Windows login (an explicit alternate credential applies to the WinRM path only). Read-only — it never changes the machine.",
        },
        new HelpTopic
        {
            Category = Machines, Icon = SymbolRegular.Settings24, Title = "How do I customize the grid columns?",
            Keywords = "columns custom hide show add column grid layout serial script one-liner customize remove tailor probe cancelled stop",
            Lines =
            [
                "Open it from Settings (left navigation) ▸ Grid columns ▸ Manage columns…, or right-click the grid ▸ Columns… — works even before you've added any machines.",
                "• Hide columns you don't use — untick them under \"Show columns\" (Name always stays). Saved across launches.",
                "• Add a predefined column from the gallery (Serial, Model, Days since reboot, Free C: (GB), Logged-on user, OS) — one click.",
                "• Add your own — a column name + a PowerShell one-liner. It runs on every machine and whatever it prints fills the cell, e.g. (Get-CimInstance Win32_BIOS).SerialNumber.",
                "Custom columns sort (numeric-aware) and are included when you export the Health grid (right-click ▸ Export ▸ Shown rows + columns (CSV)…). Use Refresh values to re-run them.",
                "Stop cancels a running fill — cells still waiting show \"cancelled\" and the progress counter freezes where it was; removing a column mid-fill cancels just that column's fill (other columns keep filling).",
            ],
            Tip = "Custom columns are read-only — they run your one-liner per machine and show the result, nothing more. Column widths/order are remembered separately for Health and Patching; right-click a grid and choose Reset column layout to restore defaults. A column whose script errors shows \"ERR: …\" for that machine; the rest still fill. A cell can also read \"Offline\", \"timed out\", \"WinRM n/a\" or \"error\" for a box that couldn't be read.",
        },
        new HelpTopic
        {
            Category = Machines, Icon = SymbolRegular.Wrench24, Title = "How do I run an SCCM client action?",
            Keywords = "client action machine policy hardware inventory update scan trigger schedule stop cancel timed out busy",
            Lines =
            [
                "Select the machines, then right-click ▸ SCCM client actions ▸ and pick one (Machine Policy Retrieval & Evaluation, Hardware Inventory, Software Update Scan, …).",
                "Actions run on all selected machines at once; each row shows its own result in the Command result column (and Last status), and Stop cancels the batch.",
                "A box that doesn't answer shows \"Timed out\" (after 60s), \"WinRM busy\" (try again shortly), or \"WinRM unavailable\" (for installed software on that box, Software ▸ Check software… still works) — the rest of the selection is unaffected.",
            ],
        },
        new HelpTopic
        {
            Category = Machines, Icon = SymbolRegular.PlugConnected24, Title = "How do I retry WinRM after a connection repair?",
            Keywords = "winrm kerberos retry recover cache credentials connection repair",
            Lines =
            [
                "Select the machine(s), then right-click ▸ Connection > Retry WinRM. It makes a fresh connection check with your current remote credentials, even when Vivre cached an earlier Kerberos rejection. Each dispatched check is limited to 25 seconds.",
                "A verified connection clears that connection's cached rejection so later operations can use WinRM again. The row and Activity report success, failure, timeout, or cancellation; Stop cancels outstanding checks.",
                "This is a connection check only: it does not enable remoting, change server configuration, or replay a script, installation, or reboot. Check Vitals again to refresh the existing health snapshot.",
                "Saving changed credentials permits a fresh attempt for that identity. Routine monitoring still avoids repeatedly retrying a cached Kerberos rejection.",
            ],
        },
        new HelpTopic
        {
            Category = Machines, Icon = SymbolRegular.PlugConnected24, Title = "How do I enable WinRM on a machine?",
            Keywords = "winrm psremoting enable dcom remoting unreachable",
            Lines =
            [
                "Select the machine(s), right-click ▸ Connection > Enable WinRM (PSRemoting)…, and confirm.",
                "It runs Enable-PSRemoting over DCOM — a different channel — so it works on boxes WinRM can't reach yet.",
                "Machines run in parallel (a few at a time), and a box that doesn't answer times out after ~25 seconds instead of holding up the rest. The Stop button cancels whatever hasn't finished.",
            ],
        },
        new HelpTopic
        {
            Category = Machines, Icon = SymbolRegular.ArrowClockwise24, Title = "How do I reboot machines now?",
            Keywords = "reboot restart force shutdown this pc own machine local host vivre host",
            Lines =
            [
                "Select the machines, right-click ▸ Reboot (force now)…, and confirm the machine count, scope, and force consequences. The approved targets stay fixed while the prompt is open.",
                "Runs shutdown /r /f /t 5 (a 5-second grace so the command returns cleanly) — any unsaved work on those machines is lost.",
                "If the backup channel cannot confirm the reboot request, the row says Reboot not confirmed while Vivre checks for a restart. A definite start failure is reported as failed; no restart evidence leaves the outcome Unverified. Creating the helper service alone never proves a reboot.",
                "If your OWN machine is in the selection, the confirm names it and warns that rebooting it terminates Vivre and abandons any wave in flight against the other machines. It's a warning only — nothing is blocked, and the same machines still reboot.",
            ],
            Tip = "To reboot at a set time instead, use right-click ▸ Schedule ▸ Reboot…. Housekeeping is automatic: when a list loads (with auto-check on load on), Vivre quietly removes any leftover Vivre_Reboot_* helper services an earlier reboot left behind.",
        },
        new HelpTopic
        {
            Category = Machines, Icon = SymbolRegular.Wrench24, Title = "How do I put machines into WhatsUp Gold maintenance?",
            Keywords = "whatsup gold wug maintenance mode monitoring alerts suppress enter exit patching check state read",
            Lines =
            [
                "Select the machines (or none = all), right-click ▸ WhatsUp Gold > WhatsUp Gold maintenance….",
                "Pick Enter (suppress alerts) or Exit (resume) — the button label follows your choice — enter the WUG server + your WUG login, then click it. The Reason field only appears when you pick Enter (it's the note WUG records; Exit doesn't need one).",
                "The window closes right away and the work runs in the background: each machine's row shows progress, with a summary in the activity log — handy to silence monitoring while you patch, then resume after.",
                "It requires one unambiguous WUG device identity. An ambiguous name is skipped without changing maintenance; use the fully qualified name in your machine list and retry. If that full name still identifies multiple devices, resolve the duplicate identity in WUG first.",
                "Rows distinguish ambiguous device, lookup failed, and no matching device. In a mixed batch, uniquely resolved devices can still be changed; Activity reports confirmed changes and skipped coverage. If WUG reports only partial batch success, individual rows remain change not confirmed because WUG does not identify which devices succeeded. IP fallback cannot override a conflicting name match.",
                "Not sure it'll connect? Click Test connection first — it checks the server and your login. If the WhatsUp Gold PowerShell module isn't installed yet, an Install module button appears to add it for you.",
                "Want to see where things stand first? Right-click ▸ WhatsUp Gold > Check WhatsUp Gold state… (works from both the Health and Patching grids). The server is pre-filled from Settings (read-only) — enter your WUG login and click Check. It reads each in-scope machine's current WUG state without changing anything; results fill in row by row in the Command result column as WUG answers (no long silent wait), with a summary in the activity log. The toolbar Stop can halt the check part-way — machines it never reached read \"not checked (read stopped)\". Unknown means the state couldn't be read — not that the machine is out of maintenance; \"not checked (read stopped)\" is a different thing: it means the check was stopped before it ever got to that machine.",
                "In-maintenance machines also show WHY: the row reads e.g. in maintenance — \"Rebuilding - SB\" (admin_sbridges, since 2026-05-27, 54d) — the reason note, who set it, and when it entered. Hover the cell for the full text if it's cut off, and the activity log adds a digest naming every in-maintenance machine. Only machines actually in maintenance pay the small extra lookup, so the check stays as fast as before for everything else; if the extra detail can't be read, the row simply shows plain \"in maintenance\" and the summary says the reason lookup failed.",
                "Settings ▸ WhatsUp Gold ▸ \"State check — simultaneous lookups\" sets how many machines the state check queries at once (default 2 — the measured sweet spot). Raising it past 2 gives little extra speed and just loads the WUG server; the change applies to the next check.",
            ],
            Tip = "Runs on this PC against the WUG server (not on the targets). The WUG login is asked each time and never saved (only the server address is remembered); the WhatsUpGoldPS module auto-installs for your user if it's missing.",
        },
        new HelpTopic
        {
            Category = Machines, Icon = SymbolRegular.Eye24, Title = "How do I see one machine's full details?",
            Keywords = "details window os operating system per machine double click",
            Lines =
            [
                "Double-click a row to open its Details window. Or right-click the machine ▸ Details….",
                "Shows its OS (caption + build), update state, reboot status, scheduled task, and that machine's messages.",
            ],
        },
        new HelpTopic
        {
            Category = Machines, Icon = SymbolRegular.History24, Title = "How do I see a machine's history?",
            Keywords = "messages activity log history per machine",
            Lines =
            [
                "Right-click the machine ▸ Show messages — opens the activity log filtered to just that machine.",
                "Or open the full log any time: click Activity log in the status bar (bottom-right) to open the dock — search by machine or text.",
                "In the log, right-click a line ▸ Copy (or Copy all, which copies every line the current search shows) to copy entries out — they paste as tab-separated time / machine / origin / message.",
            ],
        },
        new HelpTopic
        {
            Category = Machines, Icon = SymbolRegular.Copy24, Title = "How do I copy info out (e.g. to Excel)?",
            Keywords = "copy export clipboard names rows online offline",
            Lines =
            [
                "Right-click ▸ Copy ▸, then choose what to copy:",
                "• The clicked row's Update message / Reboot message / Command result / Last error.",
                "• Name(s) or Selected rows (name, online state, site code, agent version, status, last error, command result) for the current selection.",
                "• All online devices / All offline devices.",
                "Everything is copied newline-separated, ready to paste into Excel.",
            ],
        },
        new HelpTopic
        {
            Category = Machines, Icon = SymbolRegular.Delete24, Title = "How do I remove machines from a tab?",
            Keywords = "remove delete offline clear",
            Lines =
            [
                "Actions ▸ Remove offline (N) — all in tab drops the offline (red) machines from the tab; N is how many it will remove. Offline rows that a running operation still owns (for example a box mid-reboot or mid-install) are kept, and the Activity log says how many. Removed machines stay in any saved list. Actions ▸ Clear results — all in tab clears the Command result column. Both include unselected rows.",
                "Patching puts Scan/Install first, followed by the grouped health checks; Stop stays on the toolbar. The other Actions shortcuts require selected machines and show their selected count.",
                "Or select machines and press Delete (it confirms for large selections).",
            ],
            Tip = "Removing only takes them out of this tab — they stay in any saved list, so you can re-load them.",
        },

        // ---------------- Windows Update view ----------------
        new HelpTopic
        {
            Category = Updates, Icon = SymbolRegular.ArrowSwap24, Title = "How do I get to Windows Update / Patching?",
            Keywords = "switch update mode view patching fleet section nav",
            Lines =
            [
                "Click Fleet ▸ Patching in the left navigation (or press Ctrl+M from Health). The grid swaps to the patch columns and the patch actions appear.",
            ],
        },
        new HelpTopic
        {
            Category = Updates, Icon = SymbolRegular.Tabs24, Title = "Where do a machine's updates and the activity log show?",
            Keywords = "bottom panel dock tab activity updates close hide collapse",
            Lines =
            [
                "Both share one panel at the bottom of the window. It opens ONLY via the status-bar toggle (bottom-right) — labelled \"Updates & Activity\" in Patching, \"Activity log\" in Health.",
                "• Updates — shows the clicked machine's Applicable / Installed updates, with a filter box and All / None.",
                "• Activity — the shared log.",
                "While the panel is open, clicking a machine switches it to that machine's Updates tab. Drag the handle on the panel's top edge (the divider bar) to resize it.",
                "Click Close (top-right of the panel) to dismiss it and hand the grid back the full height.",
            ],
        },
        new HelpTopic
        {
            Category = Updates, Icon = SymbolRegular.Settings24, Title = "How do I choose the update source?",
            Keywords = "source windows microsoft update wsus managed drivers exclude",
            Lines =
            [
                "Click Update options in the Patching command bar ▸ Source to choose Windows Update, Microsoft Update, or Managed for this tab only. The active source appears beside the tab name, in the banner, and in the button tooltip.",
                "New tabs start with Windows Update, drivers off, no exclusions, and applicable updates; options stay in memory for this tab only.",
                "A scan already dispatched keeps the settings it started with; changes apply to subsequent scans. In compact toolbar mode, read the source beside the tab name.",
                "Update options ▸ Include drivers to also scan/install drivers (off by default). The summary above the Patching filters shows this tab's source, driver setting, and exclusion count, including in compact mode.",
                "Update options ▸ Exclude updates… to skip any update whose title contains your terms (e.g. \"SQL\").",
            ],
        },
        new HelpTopic
        {
            Category = Updates, Icon = SymbolRegular.Search24, Title = "How do I scan for updates?",
            Keywords = "scan find applicable available count",
            Lines =
            [
                "Select machines (or none = all), then click Scan all — or Scan (N) with a selection (right-click: Scan selected (N)).",
                "Each row's Status chip and Windows update message show what was found. To see a machine's update list, open the bottom panel (the Updates & Activity toggle, bottom-right) and click the machine; a never-scanned machine's Updates tab offers a \"Scan this machine\" button.",
            ],
        },
        new HelpTopic
        {
            Category = Updates, Icon = SymbolRegular.CheckboxChecked24, Title = "How do I pick which updates to install?",
            Keywords = "select choose checklist applicable tick tab bottom panel filter size catalog mb download",
            Lines =
            [
                "Open the bottom panel (the Updates & Activity toggle, bottom-right), then click a machine — the panel shows its updates. On the Applicable tab, tick/untick the updates you want.",
                "Use All / None to select quickly, or the filter box to find an update by KB or title. With a filter typed, All ticks only the updates shown; None clears every update, shown or hidden. If ticked updates are hidden by the filter, the Uninstall confirmation says how many.",
                "New applicable updates come back ticked after a scan; updates you deliberately unticked stay unticked. A successful install unticks its completed selection, but if a fresh scan reports it as applicable again, it comes back ticked. Untick everything and that machine is skipped (\"No updates selected\"). A machine that's never been scanned installs everything applicable.",
                "The Size column shows each update's download size — the size Windows reports, the same as BatchPatch. Once in a while Windows reports a wildly wrong size for a big cumulative update; when that happens Vivre shows the real download size from Microsoft's update catalog instead. A dash (—) means no size was available — usually one of those big updates on a machine that can't reach the catalog (offline or locked-down). It never blocks installing.",
                "After an install, updates that landed show a session chip (\"Installed\" / \"Installed — reboot pending\") and the header counts \"N installed this session\"; a red banner calls out partial failures, and while a reboot is pending an amber banner shows and Install checked is disabled until the restart.",
            ],
        },
        new HelpTopic
        {
            Category = Updates, Icon = SymbolRegular.ArrowDownload24, Title = "How do I install updates?",
            Keywords = "install patch download progress reboot pending pre-flight winrm",
            Lines =
            [
                "Select machines, then click Install all — or Install (N) with a selection (the confirm reads \"Install on N\"). Or Ctrl+Enter.",
                "If any target already has a reboot pending, Install shows the pending count and original target scope. Install anyway is the main action and does not reboot; Force-reboot first is a separate choice that only reboots, so installation must be started again afterward. Force-reboot first closes applications and loses unsaved work; it acts on exactly the pending subset shown. Wait for those machines to return before installing, or choose Install anyway. That approval applies only to this immediate Windows Update install: pending-reboot flags may be bypassed, but active or staged servicing transactions still defer. Install CU, cleanup and uninstall keep their reboot guards.",
                "Progress shows live download then install percent; the chip turns green (Done) or amber (reboot pending).",
                "A required reboot is reported, not forced — reboot when you're ready.",
                "Check Vitals recognises Server 2012 (6.2.9200) and Server 2012 R2 (6.3.9600) as normal Windows Update targets. A box whose OS build is still unknown is skipped with \"Unknown OS build — run Check Vitals first so Vivre can pick the right update lane.\" Recognition does not guarantee that Microsoft offers updates for that OS.",
                "Settings ▸ Max simultaneous installs bounds how many boxes install at once (default 50).",
                "Settings ▸ Patching ▸ Max simultaneous CU file transfers separately limits CU package checks, copies and verification across tabs (1–200; default 2). Remote installation does not hold a file-transfer slot.",
            ],
        },
        new HelpTopic
        {
            Category = Updates, Icon = SymbolRegular.Subtract24, Title = "How do I uninstall updates?",
            Keywords = "uninstall remove dism installed scope",
            Lines =
            [
                "1. Click a machine to open its Updates tab, switch to the Installed tab, and Scan.",
                "2. Tick the updates to remove (greyed rows can't be removed by any engine), then click Uninstall checked.",
                "Vivre uses Windows Update's remover first, then DISM.",
            ],
            Tip = "Cumulative & servicing-stack updates are permanent — Windows refuses to remove them (error 0x800F0825). That's expected, not a bug.",
        },
        new HelpTopic
        {
            Category = Updates, Icon = SymbolRegular.CalendarClock24, Title = "How do I schedule an install or reboot for later?",
            Keywords = "schedule task later time install reboot cancel one-time time zone timezone utc azure your time",
            Lines =
            [
                "Select machines, right-click ▸ Schedule ▸, then:",
                "Both schedule dialogs show the captured target count and Vivre host timezone with the offset for the chosen date. All targets use the same instant; a repeated daylight-saving hour states the offset used, and nonexistent spring-forward times are refused.",
                "Changing selection while the dialog is open does not change its targets; a renamed target or closed tab cancels approval so you can review it again.",
                "• Install updates… — pick a date/time to install.",
                "• Reboot… — pick a date/time, review the target count and lost-work warning, then explicitly click Schedule forced reboot. Pressing Enter in a date/time field does not approve it.",
                "• Cancel Vivre scheduled tasks - reviews the selected machine count before removing all Vivre_* install/reboot schedules; Keep schedules changes nothing, and removing a schedule does not stop work already running; the row then reads 'Scheduled task cancelled' until its next action ('Cancel had errors' if the target reported problems removing it). If the machine couldn't actually remove the task, the row KEEPS its Scheduled marker and reads 'Cancel failed — task may still fire', so you never mistake a failed cancel for a cancelled task.",
                "A box that doesn't answer within about a minute fails on its own row and the rest of the list still completes — one dead box no longer holds everything up. A schedule that couldn't be confirmed still shows as Scheduled with 'couldn't confirm — verify on the box' (never silently unscheduled: a hidden armed reboot is worse than a reboot that never comes), and a cancel that couldn't be confirmed keeps the Scheduled marker.",
                "The time you pick is YOUR local time (this PC's). Every selected machine runs at that same moment — a box in another time zone (e.g. a UTC cloud VM) still fires at your chosen instant, not its own local clock.",
                "A scheduled task shows as a neutral 'Scheduled' status pill and a '<action> scheduled for <time> (your time)' message in the Windows update row; the Scheduled filter chip lists those machines. When several tasks are known, the row shows the next time and how many other tasks remain. It advances as times pass; a passed time is not proof that a task ran.",
                "If your OWN machine is in the selection, the Schedule reboot window names it and warns that rebooting it terminates Vivre and abandons any wave in flight against the other machines. It's a warning only — nothing is blocked, and the same machines are still scheduled. (Scheduling an install doesn't warn: a scheduled install reports a reboot, it doesn't force one.)",
            ],
            Tip = "Scheduling registers a one-time task that runs as SYSTEM, so it needs admin rights on the target.",
        },
        new HelpTopic
        {
            Category = Updates, Icon = SymbolRegular.Color24, Title = "How do I read the status chips and progress?",
            Keywords = "chip color status progress bar meaning idle scanning done error reach windows update retry transient",
            Lines =
            [
                "The Status chip colour: grey = idle · blue = working (scanning/downloading/installing) · accent = updates available · amber = reboot pending · green = up to date · red = error. 2016 boxes also show Staging / Cleaning up / Rebooting / Cleaned pills.",
                "During install the Progress bar fills (download is the first half, install the second).",
                "When an operation finishes while you're watching, a banner summarises how many succeeded / failed — and if the window isn't focused, a Windows tray notification announces it instead.",
                "\"Can't reach WU\" (red): the machine couldn't reach Windows Update — usually a brief network blip. Vivre quietly retries a few times first (you'll see \"Couldn't reach Windows Update — retrying (N/3)…\"); if it still can't get through it stops and tells you, rather than wrongly showing the box as \"Up to date.\" Just run Scan/Install again once the network settles. If the same machines fail every time, they probably can't reach Microsoft's update servers at all (firewall or proxy); try Update options ▸ Managed (WSUS/SCCM) for those.",
            ],
        },
        new HelpTopic
        {
            Category = Updates, Icon = SymbolRegular.ArrowClockwiseDashes24, Title = "Reboot and verify after patching",
            Keywords = "reboot verify wave confirm rescan ubr build 2016 wua outcome back online remaining up to date installed unverified couldn't confirm servicing wait settle nothing to commit force reboot",
            Lines =
            [
                "After installing updates, a banner above the grid in every Patching view counts the machines that need a reboot (and how many are CU lane). Click Select them to select exactly those machines (it never reboots), then Reboot & verify… in the banner, and confirm the machine count and consequences — nothing reboots without your confirm. Until machines are selected, Reboot & verify is disabled and shows \"Select machines first\" beside it. The button shows how many selected machines it will reboot, for example Reboot & verify (1)…; it does not act on the whole banner count unless you selected them all.",
                "You can also select machines yourself and use right-click ▸ Reboot & verify…:",
                "1. Select the machines you want to reboot.",
                "2. Right-click ▸ Reboot & verify…",
                "3. Review the selected-machine count and restart consequences, then click Reboot & verify. The approved target set stays fixed even if the selection changes while confirmation is open.",
                "Reboot & verify… appears only in Patching, on rows that are reboot-pending — and on a red failed-install row whose reboot is still pending, so a failed patch that needs its reboot can always be rebooted. If you don't see it, the box has nothing pending.",
                "Before rebooting, Vivre makes sure each box is safe to restart. If Windows is still installing updates (servicing is active), it WAITS — re-checking on a short interval — and reboots the moment servicing finishes, so it never reboots into a long \"Stopping\" hang. If servicing hasn't finished within the max wait (default 20 minutes; change it in Settings ▸ \"Reboot & verify — max wait for in-progress servicing\"), Vivre stops WITHOUT rebooting: it does NOT force a reboot through active servicing. The row then reads \"servicing still running … — not rebooted; use Force reboot to override,\" so the decision stays yours.",
                "If a box has nothing staged or pending to commit (no reboot is queued for it), Vivre stops calmly and the row shows a neutral \"Nothing to commit\" — that's informational (grey), not an error: there was simply nothing to reboot for.",
                "Machines with nobody logged on reboot gracefully — forced after 8 minutes (20 for Server 2016 CU lane boxes). If anyone is logged on, including a disconnected session, the reboot call Vivre sends is refused, so Vivre forces it immediately — unsaved work is lost.",
                "If your OWN machine is in the selection, the confirm names it and warns that rebooting it terminates Vivre and abandons the rest of the wave against the other machines. It's a warning only — nothing is blocked, and the same machines still reboot.",
                "While offline, Vivre keeps watching — the row shows how long it's been down, flagging \"Overdue\" past ~90 minutes. After ~4½ hours it stops live-tracking and marks the row red (\"hasn't returned after N min — no longer tracking it live. Use Verify once it's back up.\"); a box that never goes down after an accepted forced reboot is also marked red rather than watched forever. If that forced request was uncertain, it stays Unverified when restart cannot be established.",
                "An uncertain backup-channel start is shown as Reboot not confirmed while Vivre checks for restart evidence. The normal escalation schedule stays the same; uncertainty adds no retry. If no restart can be established, the outcome is Unverified rather than a claimed success or failure.",
                "When a box comes back online:",
                "• Server 2016 boxes configured for the CU lane: the build number (UBR) is read over DCOM and compared to the expected value. If it matches, the update committed — the row turns green. A rolled-back UBR is caught and shown as failed (red). A non-flagged 2016 box verifies via the normal re-scan like any other box.",
                "• All other boxes: Vivre re-scans Windows Update (read-only — no installs, no further reboots). The outcome reads \"Back online · installed N · up to date\" (green), \"N remaining\" (if more updates apply), or \"couldn't rescan\" if the scan didn't complete. \"installed N\" only appears when an install in this session actually installed (or failed) something — a standalone reboot never claims \"installed 0\".",
                "Outcomes at a glance:",
                "  Back online · installed N · up to date — fully patched.",
                "  Back online · installed N · N remaining — more updates still apply; run Install again.",
                "  Back online · installed N · M failed (· R remaining) — some updates failed; see the activity log.",
                "  Installed N · up to date — the install needed no reboot at all.",
                "  Back online · reboot still pending — re-check — another reboot is needed; run again when ready.",
                "  Back online · couldn't rescan — the re-scan didn't complete; use Scan to re-check.",
                "  Back online · couldn't confirm reboot state — the reboot-pending check didn't answer (it's bounded at ~2 minutes); the Pending Reboot column shows \"?\" — re-check when convenient. Never shown as \"up to date\". Because the update re-scan here already came back clean, this one clears itself to green once background monitoring confirms no reboot is pending — but ONLY on a box that can answer the WinRM reboot-pending check. On a Kerberos-broken box that check is switched off for the session, so the row stays as it is until you re-check it yourself.",
                "  Unverified — the box came back on the network but the reboot couldn't be confirmed within ~30 minutes (e.g. its build was unreadable, its update re-scan didn't complete, or it never appeared to go down) — a neutral outcome, neither green nor red. Only the \"couldn't confirm reboot state\" case above (clean re-scan, reboot alone unconfirmed) self-heals later; the others stay Unverified until you re-check them with Verify.",
                "  Unverified also covers two cases on the automatic check that follows a Force reboot: it gave up after 5 minutes, or you started a Check All / Check Vitals (or another reboot) on that machine while it was still running. In the second case the older check's result is discarded rather than allowed to overwrite the newer one, and the log says so. Either way the machine is left Unverified, never green — re-check it when you're ready.",
                "  Nothing to commit — the box had no staged or pending reboot, so nothing was rebooted; neutral (grey), not a failure.",
                "If a box outlasts the live watch, re-check it once it's back up — that's exactly what the red no-longer-tracking row is asking for. For a Server 2016 box, click Verify in the 2016 action bar; for any other box, select it and click Scan (or use \"Scan this machine\" in its Updates tab) to confirm it landed.",
                "A manual reboot now verifies too: right-click ▸ Reboot (force now) arms the same post-reboot check. When the box returns and its reboot-pending state reads clean, Vivre runs the read-only rescan on its own and shows the same verified / \"N remaining\" / Unverified outcome as Reboot & verify — no extra click needed.",
            ],
            Tip = "Reboot & verify reboots ONLY the machines you select and confirm — never the rest of the fleet. Right-click ▸ Reboot (force now) confirms the selected count and forced-close consequences, then rejoins the same verify arc. Neither confirmation displays a machine-name list; a separate warning remains when the selection includes the machine running Vivre.",
        },
        new HelpTopic
        {
            Category = Updates, Icon = SymbolRegular.Box24, Title = "Patch a Windows Server 2016 box",
            Keywords = "2016 14393 cumulative cu lcu stage reboot wave verify kb msu catalog",
            Lines =
            [
                "Server 2016 boxes marked for the CU lane get their monthly cumulative update (CU) through their own lane, because normal Windows Update often fails on them. Do these steps in order. The 2016 bar shows the same steps and names the next one.",
                "1. Set the CU: in Settings ▸ Server 2016 cumulative update, enter this month's KB and build number and click Save CU settings. Put the Catalog .msu in the CU package folder (see the tip below).",
                "2. Check Vitals on your machines. Each confirmed 2016 box adds to a \"Server 2016 (N)\" filter chip. Click the chip to open the 2016 bar.",
                "   The bar shows this month's CU, a progress line (CU set · CU lane machines · Scanned N of M · Reboot needed N · Verified N of M) and one \"Next:\" sentence. Cleanup is not tracked there, because Vivre cannot know about a cleanup done in an earlier session.",
                "3. Mark the machines for the CU lane: right-click a 2016 row ▸ Use CU lane. A \"CU lane\" pill appears. Install CU and Verify act only on these machines; if none are marked, the button shows a reminder and touches nothing. See \"CU lane vs Windows Update\" for which boxes need it.",
                "4. Scan the CU lane machines (Scan in the toolbar). Install CU needs a scan from this session; otherwise it shows a \"Scan before installing CU\" reminder first.",
                "5. Install CU (no reboot): copies and installs the CU but does NOT reboot. Installation can affect performance. The row turns amber with \"CU installed — reboot needed\".",
                "   Targets: the selected CU lane machines, or all CU lane machines in the tab when none are selected; the bar shows the count. A selection with no eligible machines shows guidance and never targets other rows.",
                "   Before installing, Checking CU package runs in the background so you can keep using Vivre. If the .msu is missing, Vivre shows how to add it and installs nothing. Stop cancels waiting without starting installation; an already-running file read may finish in the background. Clicking Install CU again while the same check is open does not start another run.",
                "   You can also start from Install in the toolbar: when the batch includes CU lane machines, Vivre asks whether to Install CU first (see \"CU lane vs Windows Update\"). Before that dialog opens, Vivre reads the build on those machines, which can take several seconds; a \"Checking the build…\" bar shows above the grid meanwhile, and extra Install clicks are ignored, so only one dialog opens. Either way, continue with step 6.",
                "6. Reboot & verify (usually at night): select the machines that show \"CU installed — reboot needed\", click Reboot & verify, and confirm. Each machine reboots and is tracked until its build confirms the CU took.",
                "   A banner above the grid in every Patching view counts every machine that needs a reboot, including these CU lane machines. Select them selects exactly those machines (it never reboots); then click Reboot & verify… in the banner and confirm. The same action is on the right-click menu. Until machines are selected, Reboot & verify is disabled and shows \"Select machines first\" beside it.",
                "7. Check the result: the progress line reads Verified N of N and the \"Next:\" line starts with \"Done\". For a machine that came back late, click Verify in the 2016 bar. Verify only reads the build; it is safe any time.",
                "Before patching (optional) — Clean up: Windows Server 2016 collects old update pieces in a hidden store. Clean up tells Windows to clear that backlog; it speeds up Windows Update and makes room before a CU (without it, installation can stall). Many operators run it on all 2016 boxes at the start of the month and patch later. It works on any 2016 box, marked or not: the selected ones, or all of them when none are selected. It never reboots and is safe any time.",
                "Clean up on a backlogged box can run for hours. The row shows a live \"Cleaning — 12m\" readout (with a percent when Windows reports one) so you can see it's still working even while the percent sits still; it only flags \"looks stalled (may still be working)\" or \"still going, check the box\" as a heads-up — it won't give up on a working box. When it finishes you'll see one of these results: \"Cleaned — ready to install CU\" (green, good to go), \"Cleaned — reboot-pending\" (amber — reboot before you install the CU), \"Cleaned · locked files (see log)\" (green — the backlog cleared, but security software held some files open so Windows couldn't remove the rest; CU installation isn't blocked, and the activity log explains how to reclaim it), or, if the box already has a reboot waiting, \"Couldn't clean up — reboot to clear the pending state first\" (it didn't run, to avoid clashing with Windows servicing).",
            ],
            Tip = "Set the month's KB, build number, and month label in Settings ▸ Server 2016 cumulative update, then click Save CU settings (the card holds the catalog and update-history links — copy this month's KB and build number from them), and drop the Catalog .msu in the CU package folder before installing the CU. Shortcut: once the .msu is in the CU package folder, Settings ▸ Server 2016 cumulative update ▸ Read from package reads the KB, build number, and architecture off the file (and suggests a month label like July 2026 from the file's date) and asks you to confirm — it refuses anything that isn't a genuine Server 2016 cumulative update and never changes your values without showing you.",
        },
        new HelpTopic
        {
            Category = Updates, Icon = SymbolRegular.Box24, Title = "Patch a Windows Server 2016 box — CU lane vs Windows Update",
            Keywords = "2016 14393 staged direct flag mark dism windows update decision dialog minor updates cumulative cu",
            Lines =
            [
                "Most Server 2016 boxes patch fine through normal Windows Update — that's the default now, the same as a 2019 or 2022 box. Only the boxes whose monthly cumulative update keeps failing through Windows Update need the CU lane.",
                "What the CU lane flag means: a box you mark as \"CU lane\" gets its monthly cumulative update delivered and installed with the full package (DISM) instead of through Windows Update. The badge shows configuration, not completed installation. Flag only the boxes that need it.",
                "1. Flag a box: right-click its row in a Patching tab ▸ Use CU lane. A small \"CU lane\" pill appears on the row. To undo, right-click ▸ Remove CU lane flag.",
                "2. Click Install (or Install all). If the run includes a flagged box whose cumulative update isn't staged yet, Vivre asks what to do (it also warns when the Settings KB doesn't match what the scan actually found):",
                "   • Install CU (no reboot) (recommended) — copies + installs this month's cumulative update on those boxes (size and installation time vary); you finish it later with Reboot & verify. Other machines in the run install normally at the same time. Then follow steps 6–7 of \"Patch a Windows Server 2016 box\" (Reboot & verify, then check Verified).",
                "     Max simultaneous CU file transfers in Settings defaults to 2 (range 1–200) and is saved for your Windows login. It controls per-host CU checks, copying and verification across tabs; waiting rows show Queued. Changes affect waiting work without interrupting active transfers. Slots are released before remote installation, so servers can install while more packages copy. Higher values increase controller disk/network load. Initial package-choice preflight, Max simultaneous installs and separate Vivre instances remain independent; this is not a bandwidth cap.",
                "   • Install minor updates only — installs everything except the cumulative update now (the CU is installed separately). You'll be reminded that minor updates may need a reboot.",
                "   • Skip CU — install other N: leave the CU machines untouched and install updates only on the other machines counted in this batch.",
                "   • Cancel, Escape, or closing the dialog — start no installations from this batch. Work already running continues.",
                "3. A box already at this month's build is detected up front and skipped automatically (\"Already current — skipped\") — it just installs its minor updates.",
                "Manage your flagged boxes in Settings ▸ CU lane machines: see the whole list, remove a box (sends it back to normal Windows Update), or Clear all.",
            ],
            Tip = "Set this month's KB + build number in Settings ▸ Server 2016 cumulative update before installing the CU or using \"Install minor updates only\" — both need to know which update is the cumulative one. Flagging is remembered between sessions. Shortcut: once the .msu is in the CU package folder, Settings ▸ Server 2016 cumulative update ▸ Read from package reads the KB, build number, and architecture off the file (and suggests a month label like July 2026 from the file's date) and asks you to confirm — it refuses anything that isn't a genuine Server 2016 cumulative update and never changes your values without showing you.",
        },
        new HelpTopic
        {
            Category = Updates, Icon = SymbolRegular.Box24, Title = "A flagged 2016 box with only small updates installs them normally",
            Keywords = "staged 2016 flagged minor updates no cumulative cu install office defender dotnet needs staging dialog skip everyday",
            Lines =
            [
                "Configuring a Server 2016 box for the CU lane only changes how its monthly cumulative update is delivered — it doesn't hold back the box's other updates.",
                "So if you click Install on a flagged box that has no cumulative update waiting after a scan this session (just smaller things like Office, Defender or .NET), Vivre installs those normally through Windows Update — it won't stop to ask you to install a CU. (An unscanned flagged box still asks, to be safe.)",
                "You're only asked to Install CU (or to choose \"Install minor updates only\") when a flagged box actually has this month's cumulative update pending.",
            ],
            Tip = "Flagging a box is safe: it never blocks that box's everyday updates — it only routes the monthly cumulative update through the CU lane when one is due.",
        },

        // ---------------- Tips & shortcuts ----------------
        new HelpTopic
        {
            Category = Tips, Icon = SymbolRegular.Keyboard24, Title = "Keyboard shortcuts",
            Keywords = "keyboard shortcuts hotkeys accelerators ctrl f5 f2",
            Lines =
            [
                "• Ctrl+T new tab · Ctrl+W close tab · F2 rename tab · Ctrl+L focus the add box.",
                "• Ctrl+M toggle Fleet ▸ Health / Patching · F5 Ping All · Ctrl+Enter Install.",
                "• Shift+F10 (or the Menu key) opens the right-click menu from the keyboard, including a focused workspace tab.",
                "• Delete removes the selected machines · Ctrl+C copies the selected rows.",
                "• F1 opens this guide.",
            ],
        },
        new HelpTopic
        {
            Category = Tips, Icon = SymbolRegular.Cursor24, Title = "Getting around faster",
            Keywords = "tips selection multi-select right click count",
            Lines =
            [
                "• Right-click is the hub — Reboot, Schedule, Details, Run script, SCCM client actions, Enable WinRM all live there.",
                "• Select multiple machines with Ctrl+click / Shift+click; the command-bar selection chip shows the selected count.",
                "• Status dots use colour AND shape (✓ / ✕ / ?), so they're readable at a glance.",
                "• Buttons and actions show what they'll target — \"Install (12)\", \"Scan (3)\".",
            ],
        },

        // ---------------- Troubleshooting ----------------
        new HelpTopic
        {
            Category = Trouble, Icon = SymbolRegular.Warning24, Title = "\"Online · no ConfigMgr client\"",
            Keywords = "no configmgr client sccm not installed health",
            Lines =
            [
                "The machine is reachable but has no SCCM client, so client actions and SCCM health won't apply.",
                "Ping/Run Script/reboot/Windows Update still work (those don't need the SCCM client).",
            ],
        },
        new HelpTopic
        {
            Category = Trouble, Icon = SymbolRegular.PlugDisconnected24, Title = "A machine won't respond to remote actions",
            Keywords = "winrm unreachable access denied credentials cannot connect",
            Lines =
            [
                "• Try right-click ▸ Connection > Enable WinRM (PSRemoting)… — it works over DCOM, a different channel — to turn on remoting.",
                "• Set an admin account in Settings (left navigation) ▸ Remote credentials if your login can't reach the target.",
                "• After repairing a Kerberos or connection problem, select the machine and use Retry WinRM to check it again without restarting Vivre.",
                "• Confirm the box is online (Ping All) and not blocked by firewall.",
            ],
        },
        new HelpTopic
        {
            Category = Trouble, Icon = SymbolRegular.PlugDisconnected24, Title = "\"WinRM temporarily unavailable\"",
            Keywords = "winrm unhealthy temporarily unavailable reboot pending stuck initialsessionstate shells maxshellsperuser",
            Lines =
            [
                "A WinRM shell couldn't start on that machine. This is usually transient — the box was momentarily busy, or too many remoting shells were open at once — and it clears on its own; Vivre backs off and retries automatically.",
                "Vivre won't tell you to reboot a healthy box. If the machine genuinely is reboot-pending, the row already shows the \"Reboot pending\" pill (and offers Reboot & verify) — that's the only case a reboot is the fix.",
            ],
        },
        new HelpTopic
        {
            Category = Trouble, Icon = SymbolRegular.Prohibited24, Title = "An update \"could not be removed\"",
            Keywords = "uninstall failed 0x800F0825 permanent cumulative servicing stack",
            Lines =
            [
                "Cumulative and servicing-stack updates are permanent — Windows blocks removal (error 0x800F0825).",
                "This is by design, on any tool. The per-update reason is shown so you can tell it apart from a real failure.",
            ],
        },
        new HelpTopic
        {
            Category = Trouble, Icon = SymbolRegular.Clock24, Title = "An install seems stuck / \"No response\"",
            Keywords = "stuck hung no response frozen downloading timeout dead session",
            Lines =
            [
                "A genuinely slow update keeps sending heartbeats and is fine — leave it.",
                "If the session goes fully silent (~90s, no heartbeat), Vivre flags \"No response\" — the box dropped or hung.",
                "Hit Stop, then re-scan once it's reachable to see its true state.",
            ],
        },

        // ---------------- Cross-Domain RDP ----------------
        new HelpTopic
        {
            Category = CrossDomainRdp, Icon = SymbolRegular.Desktop24, Title = "What is Cross-Domain RDP?",
            Keywords = "rdp remote desktop cross domain sessions tree hosts folders",
            Lines =
            [
                "Cross-Domain RDP is an embedded remote-desktop manager built into Vivre.",
                "• Open it from Cross-Domain RDP in the left navigation.",
                "• A folder tree of hosts on the left; live, tabbed RDP sessions on the right.",
                "• Sessions stay connected when you switch to another section and back.",
                "• The remote image is magnified to match your display scale, so it's readable on high-DPI screens.",
            ],
            Tip = "It's for hosts on other domains — Vivre hands the saved credentials straight to the session.",
        },
        new HelpTopic
        {
            Category = CrossDomainRdp, Icon = SymbolRegular.Folder24, Title = "How do I add a folder or host (and save its login)?",
            Keywords = "add folder host credentials password domain username save dpapi inherit move drag",
            Lines =
            [
                "1. Select where it should go (a folder to nest inside, or nothing for the top level).",
                "2. Click \"Folder\" or \"Host\" and fill in the details.",
                "3. For a host, enter the Server, then a Domain / Username / Password to log in with.",
                "4. Leave a host's Username blank to inherit the folder's credentials instead. The Add host dialog shows which folder the host goes into and whose login a blank Username would use; a new host with a Username also needs its Password.",
                "Right-click an item for Edit / Remove / Connect; drag a host or folder to move it (no prompt; drag it back to undo). Remove asks first and can't be undone: adding a host back means entering its server and login again.",
            ],
            Tip = "Passwords are encrypted with Windows DPAPI (your Windows account, this PC) in %APPDATA%\\Vivre\\rdpcreds.json — they don't roam to other users or machines.",
        },
        new HelpTopic
        {
            Category = CrossDomainRdp, Icon = SymbolRegular.Folder24, Title = "Recovering saved RDP connections and logins",
            Keywords = "rdp backup recovery save failed corrupt unreadable missing login credentials",
            Lines =
            [
                "Vivre prepares each save in a separate file before replacing the saved tree or credential store. Replacing a valid saved file keeps its previous version as a .bak backup.",
                "If a saved file cannot be read, Vivre tries its backup and reports recovery in the RDP problem bar above the host list (and in Activity). A backup may be older than your latest edit; review recovered connections before using them.",
                "If neither copy can be loaded, Vivre blocks saves instead of overwriting the files with an empty tree. Keep the existing files, restore known-good copies, and reopen Vivre.",
                "A login save and a connection-tree save are separate. If the login saves but the tree save fails, the RDP problem bar tells you which part succeeded. The tree edit remains unsaved; resolve the storage error and retry, or reopen the tab to reload the saved tree.",
                "A recovered tree may refer to a login missing from an older credential backup. Vivre reports that explicitly; re-enter the full login or restore the matching credential file. It does not silently substitute a blank password or another login.",
                "Credential files and their backups remain encrypted with Windows DPAPI. Restore them under the same Windows account on the same PC; copying them to another account does not make the passwords usable.",
            ],
            Tip = "The files are rdphosts.json and rdpcreds.json under %APPDATA%\\Vivre; backups append .bak. Save failures, recovery notices and connect problems (no server address, unreadable login) appear in the RDP problem bar above the host list; close it with its ✕. Activity keeps the full history.",
        },
        new HelpTopic
        {
            Category = CrossDomainRdp, Icon = SymbolRegular.Desktop24, Title = "How do I connect, go full-screen, and disconnect?",
            Keywords = "connect double click full screen disconnect reconnect dropped session tab",
            Lines =
            [
                "Connect: select a host and click Connect, or just double-click it — it opens a session tab on the right. If that host already has a tab open, Connect switches to it instead of opening a second one (a second login would take over the first); click Reconnect there if it dropped.",
                "Switch sessions with the tabs above the remote view; switch to a machine tab and back without dropping them. The dot on each tab shows its state: green connected, amber connecting, red disconnected or failed.",
                "Full screen: click Full screen (Ctrl+Alt+Break toggles back out). Full screen shows the remote at the monitor's native resolution — crisper but smaller than the windowed view; that's deliberate.",
                "Close a session: click the ✕ on its tab, or select it and click Close session. This disconnects and closes the tab (unlike a dropped connection, which keeps its tab for Reconnect).",
                "Dropped connection: if a session drops (network blip, server reboot, idle timeout, an admin disconnect) it stays open as disconnected — a clean drop shows a plain \"Disconnected\" note, a genuine failure shows the real reason — click Reconnect to rebuild it. Signing out inside the remote (Start ▸ Sign out, or logoff) closes its tab automatically; that's not an error.",
                "While you drag-resize, the image may show brief borders for a second until it re-fits; on some pane sizes a 1-3 pixel unpainted edge at the right/bottom is normal.",
            ],
        },
    ];
}
