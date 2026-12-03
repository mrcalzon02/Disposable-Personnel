using System.Globalization;
using DisposablePersonnel.Presentation;
using UnityEngine;
using UnityEngine.UI;

namespace DisposablePersonnel.Mod
{
    internal sealed partial class OfflinePersonnelOptions
    {
        private RectTransform careerPanel;
        private Text careerName, careerStatus, careerOutcomes, careerStats;
        private PersonnelCareerView drawnCareer;

        private void BuildCareer()
        {
            careerPanel = Corner(root, "Personnel career", -20, -62, 530, 160);
            careerPanel.gameObject.AddComponent<Image>().color = BackgroundColor;
            careerName = AddLabel(Row(careerPanel, "Personnel name", 12, -10, 380, 26), "", 18, TextAnchor.MiddleLeft);
            careerName.supportRichText = false;
            AddButton(Row(careerPanel, "Back to roster", 408, -10, 110, 28), "Back", CloseCareer, out _);
            careerStatus = AddLabel(Row(careerPanel, "Deployments", 12, -50, 506, 23), "", 15, TextAnchor.MiddleLeft);
            careerOutcomes = AddLabel(Row(careerPanel, "Outcomes", 12, -81, 506, 23), "", 15, TextAnchor.MiddleLeft);
            careerStats = AddLabel(Row(careerPanel, "Confirmed statistics", 12, -112, 506, 23), "", 15, TextAnchor.MiddleLeft);
            careerPanel.gameObject.SetActive(false);
        }

        private void OpenCareer(int row)
        {
            if (!browser.OpenCareer(row)) return;
            hrPanel.gameObject.SetActive(false);
            careerPanel.gameObject.SetActive(true);
            RefreshCareer();
        }

        private void CloseCareer()
        {
            browser.CloseCareer();
            careerPanel.gameObject.SetActive(false);
            hrPanel.gameObject.SetActive(true);
            RefreshRoster();
        }

        private void RefreshCareer()
        {
            var view = browser.Career;
            if (ReferenceEquals(view, drawnCareer)) return;
            drawnCareer = view;
            careerName.text = view.Alias ?? "";
            careerOutcomes.text = "";
            careerStats.text = "";
            var totals = view.Totals;
            if (totals == null)
            {
                careerStatus.text = view.Phase == PersonnelCareerPhase.Failed ? "Career could not be loaded" : "Loading career…";
                return;
            }
            if (totals.Assigned == 0)
            {
                careerStatus.text = "No recorded deployments";
                return;
            }

            var format = CultureInfo.CurrentCulture;
            careerStatus.text = string.Format(format, "{0:N0} assigned · {1:N0} with verified outcomes", totals.Assigned, totals.Finalized);
            careerOutcomes.text = string.Format(format, "{0:N0} extracted · {1:N0} died · {2:N0} abandoned · {3:N0} other",
                totals.Extracted, totals.Casualties, totals.Abandoned, totals.Other);
            string kills = totals.DeploymentsWithKnownKills == 0 ? "Unknown" : totals.KnownKills.ToString("N0", format);
            string turns = totals.LongestKnownTurns?.ToString("N0", format) ?? "Unknown";
            careerStats.text = "Recorded kills " + kills + " · Longest survival " + turns + (totals.LongestKnownTurns.HasValue ? " turns" : "");
        }
    }
}
