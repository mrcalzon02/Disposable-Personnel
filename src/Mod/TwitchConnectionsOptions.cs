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
        private Text twitchStatus, twitchPersonnel, recruitmentLabel;
        private Button connectTwitch, suspendTwitch, disconnectTwitch, recruitment;

        private void BuildConnections(TwitchConnectionPanel controller)
        {
            twitch = controller ?? throw new ArgumentNullException(nameof(controller));
            connectionsPanel = Corner(root, "Twitch Connections", -20, -62, 434, 248);
            connectionsPanel.gameObject.AddComponent<Image>().color = BackgroundColor;
            AddLabel(Row(connectionsPanel, "Connections title", 12, -10, 296, 26),
                "Twitch Connections", 18, TextAnchor.MiddleLeft);
            AddButton(Row(connectionsPanel, "Back", 316, -10, 106, 28), "Back", CloseConnections, out _);

            twitchStatus = AddLabel(Row(connectionsPanel, "Twitch status", 12, -47, 410, 34),
                "", 15, TextAnchor.MiddleLeft);
            twitchStatus.supportRichText = false;
            twitchPersonnel = AddLabel(Row(connectionsPanel, "Registered Twitch personnel", 12, -83, 410, 21),
                "", 14, TextAnchor.MiddleLeft);

            connectTwitch = AddButton(Row(connectionsPanel, "Connect", 12, -112, 130, 30),
                "Connect", () => twitch.TryConnect(), out _);
            suspendTwitch = AddButton(Row(connectionsPanel, "Suspend", 152, -112, 130, 30),
                "Suspend", () => twitch.TrySuspend(), out _);
            disconnectTwitch = AddButton(Row(connectionsPanel, "Disconnect", 292, -112, 130, 30),
                "Disconnect", () => twitch.TryDisconnect(), out _);

            AddLabel(Row(connectionsPanel, "Channel notice", 12, -151, 410, 42),
                "Tell viewers their chat names may become crew names before enabling recruitment. !retire opts out.",
                14, TextAnchor.MiddleLeft);
            recruitment = AddButton(Row(connectionsPanel, "Recruitment", 12, -203, 410, 32),
                "Notice shared · Enable recruitment", ToggleRecruitment, out recruitmentLabel);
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
            if (ReferenceEquals(view, twitchDrawn)) return;
            twitchDrawn = view;
            twitchStatus.text = view.Status;
            twitchPersonnel.text = view.RegisteredPersonnel.HasValue
                ? string.Format(CultureInfo.CurrentCulture, "{0:N0} registered personnel", view.RegisteredPersonnel.Value)
                : "";
            connectTwitch.interactable = view.CanConnect;
            suspendTwitch.interactable = view.CanSuspend;
            disconnectTwitch.interactable = view.CanDisconnect;
            recruitment.interactable = view.CanChangeRecruitment;
            recruitmentLabel.text = view.RecruitmentEnabled
                ? "Disable recruitment" : "Notice shared · Enable recruitment";
        }
    }
}
