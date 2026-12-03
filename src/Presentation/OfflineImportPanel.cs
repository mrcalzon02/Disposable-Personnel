using System;
using System.Globalization;
using System.Threading.Tasks;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;

namespace DisposablePersonnel.Presentation
{
    public sealed class OfflineImportView
    {
        public PersonnelImportStatus Status { get; }
        public string Label { get; }
        public string Counter { get; }
        public double? Fraction => Status?.Fraction;
        public bool IsIndeterminate { get; }
        public bool CanStart { get; }
        public bool CanPause { get; }
        public bool CanResume { get; }
        public bool CanCancel { get; }

        internal OfflineImportView(PersonnelImportStatus status, bool closing)
        {
            Status = status;
            var phase = status?.Phase;
            bool running = phase == ImportPhase.Opening || phase == ImportPhase.Reading || phase == ImportPhase.Processing;
            bool paused = phase == ImportPhase.Paused;
            CanStart = !closing && !running && !paused;
            CanPause = !closing && running;
            CanResume = !closing && paused;
            CanCancel = !closing && (running || paused);
            IsIndeterminate = !closing && running && !Fraction.HasValue;

            switch (phase)
            {
                case ImportPhase.Opening: Label = "Opening personnel registry"; break;
                case ImportPhase.Reading: Label = "Reading personnel source"; break;
                case ImportPhase.Processing: Label = "Processing personnel"; break;
                case ImportPhase.Paused: Label = "Personnel import paused"; break;
                case ImportPhase.Completed:
                    Label = status.HandledRows == 0 ? "No offline names to import" : "Personnel import complete";
                    break;
                case ImportPhase.Canceled: Label = "Personnel import canceled"; break;
                case ImportPhase.Failed: Label = "Personnel import failed"; break;
            }

            if (status == null) return;
            var culture = CultureInfo.CurrentCulture;
            string handled = status.HandledRows.ToString("N0", culture);
            Counter = status.TotalRows.HasValue
                ? handled + " / " + status.TotalRows.Value.ToString("N0", culture)
                : handled + " processed";
            if (CanCancel && status.Registration.Pending > 0)
                Counter += " · " + status.Registration.Pending.ToString("N0", culture) + " queued";
        }
    }

    // Owned by the mod profile on the presentation thread. Opening or closing a
    // menu leaves the job alone. Only an explicit action or profile shutdown stops it.
    public sealed class OfflineImportPanel
    {
        private readonly PersonnelDatabaseFiles files;
        private readonly ServiceRoleCatalog roles;
        private readonly string namesPath;
        private readonly bool allowTactical;
        private readonly string legacyJournalPath;
        private PersonnelImportJob job;
        private PersonnelReadIndex lastReadIndex;
        private bool closing;
        private OfflineImportView view = new OfflineImportView(null, false);

        public OfflineImportPanel(PersonnelDatabaseFiles files, ServiceRoleCatalog roles, string trustedNamesPath,
            bool allowTactical = false, string legacyJournalPath = null)
        {
            this.files = files ?? throw new ArgumentNullException(nameof(files));
            this.roles = roles ?? throw new ArgumentNullException(nameof(roles));
            if (string.IsNullOrWhiteSpace(trustedNamesPath))
                throw new ArgumentException("Name file path required.", nameof(trustedNamesPath));
            namesPath = trustedNamesPath;
            this.allowTactical = allowTactical;
            this.legacyJournalPath = legacyJournalPath;
        }

        public OfflineImportView View
        {
            get
            {
                var status = job?.Status;
                if (!ReferenceEquals(view.Status, status)) view = new OfflineImportView(status, closing);
                return view;
            }
        }

        public PersonnelReadIndex ReadIndex => job?.ReadIndex ?? lastReadIndex;

        public bool TryStart()
        {
            if (!View.CanStart) return false;
            lastReadIndex = ReadIndex;
            job = PersonnelImportJob.StartOfflineNamesForProfile(files, roles, namesPath, allowTactical,
                legacyJournalPath: legacyJournalPath);
            return true;
        }

        public void Pause() { if (View.CanPause) job.RequestPause(); }
        public void Resume() { if (View.CanResume) job.RequestResume(); }
        public void Cancel() { if (View.CanCancel) job.RequestCancel(); }

        // The profile owner can await shutdown off the presentation thread.
        public Task StopAsync()
        {
            closing = true;
            view = new OfflineImportView(job?.Status, true);
            job?.RequestCancel();
            return job == null ? Task.CompletedTask : job.Completion;
        }
    }
}
