using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;
using DisposablePersonnel.Presentation;

internal static class OfflineImportPanelTests
{
    private const string Channel = "offline-fixture";
    private const string Profile = "processing-panel";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
    private static readonly ServiceRoleCatalog Roles = new ServiceRoleCatalog(new[] {
        new ServiceRole("crew", "Crewmember", ServiceBranch.Crew, true, true, false)
    });

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static void ProcessingPanelLargeRosters()
    {
        var root = Directory.CreateTempSubdirectory("dp-import-panel-").FullName;
        try
        {
            foreach (int count in new[] { 2000, 10000 })
            {
                var files = PersonnelDatabaseFiles.InApplicationData(root, Channel, Profile + count);
                string names = Path.Combine(root, "names-" + count + ".txt");
                File.WriteAllLines(names, Enumerable.Range(1, count).Select(i => "Synthetic crew " + i));
                var panel = new OfflineImportPanel(files, Roles, names);
                Check(panel.View.CanStart && panel.View.Status == null && !Directory.Exists(files.DirectoryPath),
                    "An idle panel opened storage before import was requested.");
                try
                {
                    Check(panel.TryStart(), "Import request was not accepted.");
                    var elapsed = System.Diagnostics.Stopwatch.StartNew();
                    var complete = WaitForTerminal(panel);
                    Console.WriteLine("IMPORT_METRIC count=" + count + " elapsed_ms=" + elapsed.ElapsedMilliseconds +
                        " peak_pending=" + complete.Status.PeakPending);
                    Check(complete.Status.Phase == ImportPhase.Completed && complete.Fraction == 1 &&
                        !complete.IsIndeterminate && complete.CanStart && !complete.CanCancel &&
                        complete.Status.Registration.Created == count && complete.Status.PeakPending <= 64 &&
                        complete.Counter == count.ToString("N0", CultureInfo.CurrentCulture) + " / " +
                            count.ToString("N0", CultureInfo.CurrentCulture),
                        "The finished view did not show the durable outcomes and correct total.");
                    Check(ReferenceEquals(complete, panel.View) && panel.ReadIndex.Count == count,
                        "Stable UI polls rebuilt the view or lost the committed roster.");
                    Check(panel.TryStart(), "A finished import could not be replayed.");
                    var replay = WaitForTerminal(panel).Status;
                    Check(replay.Registration.Created == 0 && replay.Registration.Unchanged == count,
                        "Re-import counted existing records as newly created.");
                }
                finally { panel.StopAsync().WaitAsync(Deadline).GetAwaiter().GetResult(); }

                Check(!panel.View.CanStart && !panel.TryStart(), "A closed profile accepted a new import.");
                using var stored = files.OpenPersonnel();
                Check(stored.Count == count && !File.Exists(files.OperationsPath) && !File.Exists(files.AnalyticsPath),
                    "The saved roster disagreed with the UI or touched unrelated stores.");
            }
        }
        finally { Directory.Delete(root, true); }
    }

    public static void ProcessingPanelFileFailure()
    {
        var root = Directory.CreateTempSubdirectory("dp-import-panel-input-").FullName;
        try
        {
            var files = PersonnelDatabaseFiles.InApplicationData(root, Channel, Profile);
            string names = Path.Combine(root, "private-input.txt");
            var panel = new OfflineImportPanel(files, Roles, names);
            try
            {
                Check(panel.TryStart(), "Optional names source was not accepted.");
                var empty = WaitForTerminal(panel);
                Check(empty.Status.Phase == ImportPhase.Completed && empty.Label == "No offline names to import",
                    "Missing optional file did not report an empty import.");
                File.WriteAllBytes(names, new byte[] { 0xFF });
                Check(panel.TryStart(), "Could not try the updated input.");
                var failed = WaitForTerminal(panel);
                Check(failed.Status.Phase == ImportPhase.Failed && failed.Status.ErrorCode == "source-read" &&
                    failed.Label == "Personnel import failed" && !failed.IsIndeterminate && failed.CanStart,
                    "Invalid UTF-8 did not produce a safe, retryable failure view.");
                File.WriteAllText(names, "Fixture recovery\n");
                Check(panel.TryStart() && WaitForTerminal(panel).Status.Registration.Created == 1,
                    "Fixed input did not resume normal import.");
            }
            finally { panel.StopAsync().WaitAsync(Deadline).GetAwaiter().GetResult(); }
        }
        finally { Directory.Delete(root, true); }
    }

    private static OfflineImportView WaitForTerminal(OfflineImportPanel panel)
    {
        OfflineImportView view = null;
        Check(SpinWait.SpinUntil(() =>
        {
            view = panel.View;
            if (!view.CanStart)
            {
                Check(view.CanCancel && (view.IsIndeterminate == !view.Fraction.HasValue) && view.Fraction != 1,
                    "An active import reported completion or disabled controls.");
                Check(view.Status.HandledRows <= view.Status.RowsRead,
                    "The panel displayed progress ahead of source reads.");
            }
            return view.CanStart;
        }, Deadline), "Timed out waiting for the import panel.");
        return view;
    }
}
