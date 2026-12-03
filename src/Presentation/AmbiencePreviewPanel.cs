using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;

namespace DisposablePersonnel.Presentation
{
    public sealed class AmbiencePreviewView
    {
        public bool CanPreview { get; }
        public string Status { get; }
        public string Speaker { get; }
        public string Dialogue { get; }

        internal AmbiencePreviewView(bool canPreview, string status = "", string speaker = "", string dialogue = "")
        {
            CanPreview = canPreview;
            Status = status;
            Speaker = speaker;
            Dialogue = dialogue;
        }
    }

    // Owned on the presentation thread. The worker reads a bounded catalogue
    // on demand and draws one isolated sample. It owns no game or provider data.
    public sealed class AmbiencePreviewPanel
    {
        private const string PreviewChannel = "ambience-preview";
        private const int PreviewInterval = 1000;
        private static readonly AmbienceSettings PreviewSettings =
            new AmbienceSettings(true, true, true, PreviewInterval, 10000, 30000, 4000);
        private static readonly AmbiencePreviewView Idle = new AmbiencePreviewView(true);
        private readonly string dialoguePath, namesPath;
        private readonly Random random = new Random();
        private AmbienceCatalog lastValid;
        private Task<AmbiencePreviewView> pending;
        private AmbiencePreviewView view = Idle;
        private bool showResult;

        public AmbiencePreviewPanel(string trustedDialoguePath, string trustedNamesPath)
        {
            if (string.IsNullOrWhiteSpace(trustedDialoguePath))
                throw new ArgumentException("Dialogue file path required.", nameof(trustedDialoguePath));
            if (string.IsNullOrWhiteSpace(trustedNamesPath))
                throw new ArgumentException("Name file path required.", nameof(trustedNamesPath));
            dialoguePath = trustedDialoguePath;
            namesPath = trustedNamesPath;
        }

        public AmbiencePreviewView View
        {
            get
            {
                if (pending?.IsCompleted == true)
                {
                    if (pending.Status == TaskStatus.RanToCompletion)
                        view = showResult ? pending.Result : Idle;
                    else
                    {
                        _ = pending.Exception;
                        view = showResult ? new AmbiencePreviewView(true, "Unable to preview dialogue.") : Idle;
                    }
                    pending = null;
                }
                return view;
            }
        }

        public bool TryPreview(AmbienceContext context, ServiceBranch branch)
        {
            if (!Enum.IsDefined(typeof(AmbienceContext), context)) throw new ArgumentOutOfRangeException(nameof(context));
            if (!Enum.IsDefined(typeof(ServiceBranch), branch)) throw new ArgumentOutOfRangeException(nameof(branch));
            if (!View.CanPreview) return false;
            showResult = true;
            view = new AmbiencePreviewView(false, "Reading local dialogue…");
            pending = Task.Run(() => LoadSample(context, branch));
            return true;
        }

        public void Dismiss()
        {
            showResult = false;
            if (View.CanPreview) view = Idle;
        }

        private AmbiencePreviewView LoadSample(AmbienceContext context, ServiceBranch branch)
        {
            string status;
            string fallback = lastValid == null ? "Using built-in dialogue." : "Using the previous valid dialogue.";
            try
            {
                var loaded = AmbienceDialogueFile.Read(dialoguePath, out bool usesDefaults);
                if (loaded.InvalidLines.Count == 0)
                {
                    lastValid = loaded;
                    status = usesDefaults ? "Built-in dialogue." : "Local dialogue loaded.";
                }
                else
                {
                    const int visibleLines = 6;
                    var lines = string.Join(", ", loaded.InvalidLines.Take(visibleLines));
                    if (loaded.InvalidLines.Count > visibleLines)
                        lines += " +" + (loaded.InvalidLines.Count - visibleLines).ToString(CultureInfo.InvariantCulture);
                    status = "Invalid lines " + lines + ". " + fallback;
                }
            }
            catch (Exception error) when (IsFileError(error))
            {
                status = "Unable to read the dialogue file. " + fallback;
            }
            if (lastValid == null) lastValid = AmbienceCatalog.Default();

            var speaker = ReadSpeaker();
            var actor = new AmbienceActor("preview-actor", speaker, branch, true);
            var scheduler = new DefaultAmbienceDialog(PreviewChannel, "preview-scene", context, PreviewSettings, lastValid);
            var sample = scheduler.Evaluate(PreviewInterval, false, true, new[] { actor }, random).Message;
            return sample == null
                ? new AmbiencePreviewView(true, status + " No dialogue matches this preview.")
                : new AmbiencePreviewView(true, status, speaker.Alias, sample.Text);
        }

        private PersonnelEntry ReadSpeaker()
        {
            try
            {
                var entries = OfflineNameFile.Read(namesPath, PreviewChannel, false).Entries;
                if (entries.Count > 0) return entries[0];
            }
            catch (Exception error) when (IsFileError(error)) { }
            return OfflineNames.Parse(PreviewChannel, "Preview crew", false).Entries[0];
        }

        private static bool IsFileError(Exception error)
            => error is IOException || error is UnauthorizedAccessException || error is ArgumentException;
    }
}
