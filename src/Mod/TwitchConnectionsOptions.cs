using System;
using System.Globalization;
using DisposablePersonnel.Presentation;
using UnityEngine;
using UnityEngine.UI;

namespace DisposablePersonnel.Mod
{
    internal sealed partial class OfflinePersonnelOptions
    {
        private TwitchConnectionPanel twitch;
        private TwitchConnectionView twitchDrawn;
        private RectTransform connectionsPanel;
        private Text twitchAccount, twitchStatus, twitchPersonnel, recruitmentLabel, connectLabel, suspendLabel, tacticalLabel, speechLabel;
        private Button connectTwitch, resumeSaved, suspendTwitch, disconnectTwitch, recruitment, browseTwitch, tacticalRecruitment, speechToggle;

        private void BuildConnections(TwitchConnectionPanel controller)
        {
            twitch = controller ?? throw new ArgumentNullException(nameof(controller));
            connectionsPanel = Corner(root, "Twitch Connections", -20, -62, 434, 445);
            connectionsPanel.gameObject.AddComponent<Image>().color = BackgroundColor;
            AddLabel(Row(connectionsPanel, "Connections title", 12, -10, 296, 26),
                "Twitch Connections", 18, TextAnchor.MiddleLeft);
            AddButton(Row(connectionsPanel, "Back", 316, -10, 106, 28), "Back", CloseConnections, out _);

            twitchAccount = AddLabel(Row(connectionsPanel, "Paired account", 12, -45, 410, 30),
                "", 14, TextAnchor.MiddleLeft);
            twitchAccount.supportRichText = false;
            twitchStatus = AddLabel(Row(connectionsPanel, "Twitch status", 12, -78, 410, 42),
                "", 15, TextAnchor.MiddleLeft);
            twitchStatus.supportRichText = false;
            twitchPersonnel = AddLabel(Row(connectionsPanel, "Registered Twitch personnel", 12, -120, 410, 21),
                "", 14, TextAnchor.MiddleLeft);

            connectTwitch = AddButton(Row(connectionsPanel, "Connect", 12, -148, 154, 32),
                "Sign in with Twitch", () => twitch.TryConnect(), out connectLabel);
            suspendTwitch = AddButton(Row(connectionsPanel, "Suspend", 176, -148, 116, 32),
                "Cancel", () => twitch.TrySuspend(), out suspendLabel);
            disconnectTwitch = AddButton(Row(connectionsPanel, "Disconnect", 302, -148, 120, 32),
                "Unpair", () => twitch.TryDisconnect(), out _);

            resumeSaved = AddButton(Row(connectionsPanel, "Resume saved pairing", 12, -188, 410, 30),
                "Resume saved pairing (no browser)", () => twitch.TryResumeSaved(), out _);
            AddLabel(Row(connectionsPanel, "Channel notice", 12, -227, 410, 42),
                "Tell chat names may become crew or compatible clone names. !crew limits participation; !retire opts out.",
                14, TextAnchor.MiddleLeft);
            recruitment = AddButton(Row(connectionsPanel, "Recruitment", 12, -279, 410, 32),
                "Notice shared · Enable recruitment", ToggleRecruitment, out recruitmentLabel);
            tacticalRecruitment = AddButton(Row(connectionsPanel, "Clone recruitment", 12, -320, 410, 30),
                "Enable clone recruitment and names", () => twitch.SetTacticalRecruitmentEnabled(!twitch.TacticalRecruitmentEnabled), out tacticalLabel);
            speechToggle = AddButton(Row(connectionsPanel, "Speech bubbles", 12, -361, 410, 30),
                "Enable visible operative chat", () => twitch.SetSpeechEnabled(!twitch.SpeechEnabled), out speechLabel);
            browseTwitch = AddButton(Row(connectionsPanel, "Twitch personnel", 12, -402, 410, 30),
                "Browse Twitch personnel", OpenTwitchRoster, out _);
            connectionsPanel.gameObject.SetActive(false);
        }

        private void OpenConnections()
        {
            panel.gameObject.SetActive(false);
            connectionsPanel.gameObject.SetActive(true);
            RefreshConnections();
        }

        private void CloseConnections()
        {
            connectionsPanel.gameObject.SetActive(false);
            panel.gameObject.SetActive(true);
            Refresh();
        }

        private void ToggleRecruitment()
            => twitch.SetRecruitmentEnabled(!twitch.View.RecruitmentEnabled);

        private void RefreshConnections()
        {
            var view = twitch.View;
            browseTwitch.interactable = twitch.CanBrowseRoster;
            bool clones = NativeOperativeBinding.HasCloneRoles(roles);
            tacticalRecruitment.interactable = clones && view.CanChangeRecruitment && view.RecruitmentEnabled;
            tacticalLabel.text = !clones ? "Clone names unavailable in this build" : twitch.TacticalRecruitmentEnabled
                ? "Disable clone recruitment and names" : "Enable clone recruitment and names";
            bool speech = clones && NativeSpeechBubble.Enabled && twitch.SpeechSupported;
            speechToggle.interactable = speech && twitch.TacticalRecruitmentEnabled && view.CanChangeRecruitment;
            speechLabel.text = !speech ? "Speech bubbles unavailable in this build" : twitch.SpeechEnabled
                ? "Disable visible operative chat" : "Enable visible operative chat";
            if (ReferenceEquals(view, twitchDrawn)) return;
            twitchDrawn = view;
            twitchAccount.text = view.IsPaired ? "Paired: " + view.PairedAccount +
                (view.SavedForRestart ? " · Saved" : " · Session only") : "Account: not verified";
            twitchStatus.text = view.Status;
            connectLabel.text = view.IsPaired ? "Resume chat" : "Sign in with Twitch";
            suspendLabel.text = view.IsPaired ? "Suspend chat" : "Cancel";
            twitchPersonnel.text = view.RegisteredPersonnel.HasValue
                ? string.Format(CultureInfo.CurrentCulture, "{0:N0} registered personnel", view.RegisteredPersonnel.Value)
                : "";
            connectTwitch.interactable = view.CanConnect;
            resumeSaved.interactable = view.CanConnect && !view.IsPaired;
            suspendTwitch.interactable = view.CanSuspend;
            disconnectTwitch.interactable = view.CanDisconnect;
            recruitment.interactable = view.CanChangeRecruitment;
            recruitmentLabel.text = view.RecruitmentEnabled
                ? "Disable recruitment" : "Notice shared · Enable recruitment";
        }
    }
}
