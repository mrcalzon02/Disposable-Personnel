using System;
using System.IO;
using System.Text;
using System.Threading;
using DisposablePersonnel.Core;
using DisposablePersonnel.Presentation;

internal static class AmbiencePreviewPanelTests
{
    public static void Run()
    {
        string root = Directory.CreateTempSubdirectory("dp-ambience-").FullName;
        try
        {
            string dialogue = Path.Combine(root, "ambience-dialog.txt");
            string names = Path.Combine(root, "offline-names.txt");
            var panel = new AmbiencePreviewPanel(dialogue, names);
            Check(panel.View.CanPreview && panel.View.Dialogue.Length == 0, "Preview is idle until requested.");

            var builtIn = Preview(panel, AmbienceContext.Deck, ServiceBranch.Crew);
            Check(builtIn.Status.Contains("Built-in") && builtIn.Speaker == "Preview crew" &&
                builtIn.Dialogue.Length > 0 && Directory.GetFileSystemEntries(root).Length == 0,
                "Missing inputs use built-in dialogue and a synthetic speaker without creating files.");

            const string example = "deck|crew|Coffee stock verified.\nmission|bot|Système prêt.";
            File.WriteAllText(dialogue, example, new UTF8Encoding(true, true));
            File.WriteAllText(names, "# Fixture\nAda\nBorel\n", new UTF8Encoding(false, true));
            var custom = Preview(panel, AmbienceContext.Mission, ServiceBranch.Bot);
            Check(custom.Status.Contains("Local") && custom.Speaker == "Ada" && custom.Dialogue == "Système prêt." &&
                File.ReadAllText(dialogue) == example, "Preview reads the requested scene and offline name without rewriting files.");

            File.WriteAllText(dialogue, "mission|bot|Do not apply this partial edit.\nmission|bot|<tag>");
            var invalidLine = Preview(panel, AmbienceContext.Mission, ServiceBranch.Bot);
            Check(invalidLine.Dialogue == custom.Dialogue && invalidLine.Status.Contains("Invalid lines 2") &&
                !invalidLine.Status.Contains("<tag>"), "An invalid line retains the last valid catalogue with line-only diagnostics.");

            File.WriteAllText(dialogue, "# Intentionally empty");
            var empty = Preview(panel, AmbienceContext.Mission, ServiceBranch.Bot);
            Check(empty.Dialogue.Length == 0 && empty.Status.Contains("No dialogue matches"),
                "An explicitly empty catalogue keeps dialogue disabled.");

            File.WriteAllBytes(dialogue, new byte[] { 0xff, 0xfe, 0x00, 0xd8 });
            var unreadable = Preview(panel, AmbienceContext.Mission, ServiceBranch.Bot);
            Check(unreadable.Dialogue.Length == 0 && unreadable.Status.Contains("Unable to read") &&
                !unreadable.Status.Contains(root), "Invalid UTF-8 retains the last valid catalogue without path details.");

            File.Delete(dialogue);
            Check(panel.TryPreview(AmbienceContext.Mission, ServiceBranch.Clone), "Retry starts after error.");
            panel.Dismiss();
            var dismissed = Wait(panel);
            Check(dismissed.Speaker.Length == 0 && dismissed.Dialogue.Length == 0,
                "Closing the preview hides the completed or pending sample.");
            Check(Preview(panel, AmbienceContext.Mission, ServiceBranch.Clone).Dialogue.Length > 0,
                "A later explicit preview works after closing and restoring built-in dialogue.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static AmbiencePreviewView Preview(AmbiencePreviewPanel panel, AmbienceContext context, ServiceBranch branch)
    {
        Check(panel.TryPreview(context, branch), "The preview worker accepts a new request.");
        return Wait(panel);
    }

    private static AmbiencePreviewView Wait(AmbiencePreviewPanel panel)
    {
        Check(SpinWait.SpinUntil(() => panel.View.CanPreview, TimeSpan.FromSeconds(15)), "Preview worker stalled.");
        return panel.View;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
