using System;
using DisposablePersonnel.Core;
using DisposablePersonnel.Presentation;
using UnityEngine;
using UnityEngine.UI;

namespace DisposablePersonnel.Mod
{
    internal sealed partial class OfflinePersonnelOptions
    {
        private static readonly (AmbienceContext Context, ServiceBranch Branch, string Label)[] PreviewScenes =
        {
            (AmbienceContext.Deck, ServiceBranch.Crew, "Deck · Crew"),
            (AmbienceContext.Deck, ServiceBranch.Clone, "Deck · Clone"),
            (AmbienceContext.Deck, ServiceBranch.Bot, "Deck · Bot"),
            (AmbienceContext.Mission, ServiceBranch.Clone, "Mission · Clone"),
            (AmbienceContext.Mission, ServiceBranch.Bot, "Mission · Bot")
        };

        private AmbiencePreviewPanel ambience;
        private AmbiencePreviewView ambienceDrawn;
        private RectTransform ambiencePanel;
        private Button ambienceScenePicker, ambiencePreviewButton;
        private Text ambienceScene, ambienceStatus, ambienceSpeaker, ambienceLine;
        private int ambienceSceneIndex;

        private void BuildAmbience(AmbiencePreviewPanel controller)
        {
            ambience = controller ?? throw new ArgumentNullException(nameof(controller));
            ambiencePanel = Corner(root, "Default Ambience Dialog", -20, -62, 434, 290);
            ambiencePanel.gameObject.AddComponent<Image>().color = BackgroundColor;
            AddLabel(Row(ambiencePanel, "Ambience title", 12, -10, 296, 26),
                "Default Ambience Dialog", 18, TextAnchor.MiddleLeft);
            AddButton(Row(ambiencePanel, "Back", 316, -10, 106, 28), "Back", CloseAmbience, out _);
            AddLabel(Row(ambiencePanel, "Dialogue file location", 12, -44, 410, 21),
                "Local app data / DisposablePersonnel / ambience-dialog.txt", 14, TextAnchor.MiddleLeft);
            ambienceScenePicker = AddButton(Row(ambiencePanel, "Choose preview scene", 12, -76, 204, 32),
                PreviewScenes[0].Label, CycleAmbienceScene, out ambienceScene);
            ambiencePreviewButton = AddButton(Row(ambiencePanel, "Preview dialogue", 224, -76, 198, 32),
                "Preview dialogue", PreviewAmbience, out _);
            ambienceStatus = AddLabel(Row(ambiencePanel, "Dialogue status", 12, -116, 410, 49),
                "", 14, TextAnchor.MiddleLeft);
            ambienceSpeaker = AddLabel(Row(ambiencePanel, "Synthetic speaker", 12, -174, 410, 32),
                "", 14, TextAnchor.MiddleLeft);
            ambienceLine = AddLabel(Row(ambiencePanel, "Synthetic dialogue", 12, -208, 410, 70),
                "", 16, TextAnchor.UpperLeft);
            ambienceSpeaker.supportRichText = false;
            ambienceLine.supportRichText = false;
            ambiencePanel.gameObject.SetActive(false);
        }

        private void OpenAmbience()
        {
            panel.gameObject.SetActive(false);
            ambiencePanel.gameObject.SetActive(true);
            RefreshAmbience();
        }

        private void HideAmbience()
        {
            ambiencePanel.gameObject.SetActive(false);
            ambience.Dismiss();
        }

        private void CloseAmbience()
        {
            HideAmbience();
            panel.gameObject.SetActive(true);
            Refresh();
        }

        private void CycleAmbienceScene()
        {
            ambience.Dismiss();
            ambienceSceneIndex = (ambienceSceneIndex + 1) % PreviewScenes.Length;
            ambienceScene.text = PreviewScenes[ambienceSceneIndex].Label;
            RefreshAmbience();
        }

        private void PreviewAmbience()
        {
            var scene = PreviewScenes[ambienceSceneIndex];
            ambience.TryPreview(scene.Context, scene.Branch);
            RefreshAmbience();
        }

        private void RefreshAmbience()
        {
            var view = ambience.View;
            if (ReferenceEquals(view, ambienceDrawn)) return;
            ambienceDrawn = view;
            ambiencePreviewButton.interactable = view.CanPreview;
            ambienceScenePicker.interactable = view.CanPreview;
            ambienceStatus.text = view.Status;
            ambienceSpeaker.text = view.Speaker.Length == 0 ? "" : "Synthetic preview · " + view.Speaker;
            ambienceLine.text = view.Dialogue;
        }
    }
}
