using System;
using System.Globalization;
using DisposablePersonnel.Presentation;
using MGSC;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace DisposablePersonnel.Mod
{
    internal sealed class OfflinePersonnelOptions : MonoBehaviour
    {
        private static readonly Color BackgroundColor = new Color32(27, 33, 30, 255);
        private static readonly Color TrackColor = new Color32(54, 64, 58, 255);
        private static readonly Color ProgressColor = new Color32(151, 196, 147, 255);
        private const string SourceLabel = "Local app data / DisposablePersonnel / offline-names.txt";

        private GameSettingsScreen settings;
        private OfflineImportPanel import;
        private RectTransform root, panel, fill;
        private Text status, count, totals, pauseLabel;
        private Button start, pause, cancel;
        private OfflineImportView drawn;
        private Font font;

        internal void Initialize(GameSettingsScreen screen, OfflineImportPanel owner)
        {
            settings = screen;
            import = owner;
            font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            if (font == null) throw new InvalidOperationException();

            root = AddRect(transform, "Disposable Personnel");
            root.anchorMin = Vector2.zero;
            root.anchorMax = Vector2.one;
            root.offsetMin = Vector2.zero;
            root.offsetMax = Vector2.zero;
            var canvas = root.gameObject.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.overrideSorting = true;
            canvas.sortingOrder = 200;
            root.gameObject.AddComponent<GraphicRaycaster>();

            var tab = Corner(root, "Disposable Personnel", -20, -20, 204, 34);
            AddButton(tab, "Disposable Personnel", Toggle, out _);
            panel = Corner(root, "Offline names", -20, -62, 434, 226);
            panel.gameObject.AddComponent<Image>().color = BackgroundColor;
            AddLabel(Row(panel, "Title", 12, -12, 410, 22), "Offline names", 17, TextAnchor.MiddleLeft);
            AddLabel(Row(panel, "Name file location", 12, -37, 410, 21), SourceLabel, 14, TextAnchor.MiddleLeft);
            status = AddLabel(Row(panel, "Import status", 12, -65, 410, 21), "", 15, TextAnchor.MiddleLeft);
            count = AddLabel(Row(panel, "Progress count", 12, -89, 410, 20), "", 14, TextAnchor.MiddleLeft);
            var track = Row(panel, "Progress track", 12, -117, 410, 8);
            var trackGraphic = track.gameObject.AddComponent<Image>();
            trackGraphic.color = TrackColor;
            trackGraphic.raycastTarget = false;
            fill = AddRect(track, "Progress fill");
            SetFill(0, 0);
            var fillGraphic = fill.gameObject.AddComponent<Image>();
            fillGraphic.color = ProgressColor;
            fillGraphic.raycastTarget = false;
            totals = AddLabel(Row(panel, "Import outcomes", 12, -141, 410, 20), "", 14, TextAnchor.MiddleLeft);

            start = AddButton(Row(panel, "Import", 12, -182, 125, 32), "Import", StartImport, out _);
            pause = AddButton(Row(panel, "Pause or resume", 145, -182, 132, 32), "Pause", TogglePause, out pauseLabel);
            cancel = AddButton(Row(panel, "Cancel", 285, -182, 137, 32), "Cancel", import.Cancel, out _);
            panel.gameObject.SetActive(false);
        }

        private void StartImport() => import.TryStart();

        private void TogglePause()
        {
            if (import.View.CanResume) import.Resume();
            else import.Pause();
        }

        private void Toggle()
        {
            panel.gameObject.SetActive(!panel.gameObject.activeSelf);
            if (panel.gameObject.activeSelf) Refresh();
        }

        private void Update()
        {
            if (root == null) return;
            bool visible = settings.IsViewActive;
            if (visible != root.gameObject.activeSelf) root.gameObject.SetActive(visible);
            if (!visible)
            {
                if (panel.gameObject.activeSelf) panel.gameObject.SetActive(false);
                return;
            }
            if (panel.gameObject.activeSelf) Refresh();
        }

        private void OnDisable()
        {
            if (root != null) root.gameObject.SetActive(false);
            if (panel != null) panel.gameObject.SetActive(false);
        }

        private void OnDestroy()
        {
            if (root != null) Destroy(root.gameObject);
        }

        private void Refresh()
        {
            var view = import.View;
            if (!ReferenceEquals(view, drawn))
            {
                drawn = view;
                start.interactable = view.CanStart;
                pause.interactable = view.CanPause || view.CanResume;
                cancel.interactable = view.CanCancel;
                pauseLabel.text = view.CanResume ? "Resume" : "Pause";
                status.text = view.Label ?? "";
                count.text = view.Counter ?? "";
                var registration = view.Status?.Registration;
                totals.text = registration == null ? "" : string.Format(CultureInfo.CurrentCulture,
                    "{0:N0} new · {1:N0} updated · {2:N0} unchanged · {3:N0} rejected",
                    registration.Created, registration.Updated, registration.Unchanged,
                    registration.Rejected + view.Status.AdmissionRejected);
                SetFill(0, (float)(view.Fraction ?? 0));
            }
            if (view.IsIndeterminate)
            {
                float position = Mathf.PingPong(Time.unscaledTime * 0.75f, 0.8f);
                SetFill(position, position + 0.2f);
            }
        }

        private void SetFill(float startPosition, float endPosition)
        {
            fill.anchorMin = new Vector2(startPosition, 0);
            fill.anchorMax = new Vector2(endPosition, 1);
            fill.offsetMin = Vector2.zero;
            fill.offsetMax = Vector2.zero;
        }

        private Button AddButton(RectTransform element, string caption, UnityAction click, out Text label)
        {
            var image = element.gameObject.AddComponent<Image>();
            image.color = TrackColor;
            var button = element.gameObject.AddComponent<Button>();
            button.targetGraphic = image;
            button.onClick.AddListener(click);
            var text = AddRect(element, "Label");
            text.anchorMax = Vector2.one;
            text.anchorMin = Vector2.zero;
            text.offsetMin = Vector2.zero;
            text.offsetMax = Vector2.zero;
            label = AddLabel(text, caption, 15, TextAnchor.MiddleCenter);
            return button;
        }

        private Text AddLabel(RectTransform rect, string value, int size, TextAnchor alignment)
        {
            var label = rect.gameObject.AddComponent<Text>();
            label.font = font;
            label.text = value;
            label.fontSize = size;
            label.alignment = alignment;
            label.color = Color.white;
            label.raycastTarget = false;
            return label;
        }

        private static RectTransform Row(Transform parent, string name, float x, float y, float width, float height)
            => Position(parent, name, new Vector2(0, 1), x, y, width, height);

        private static RectTransform Corner(Transform parent, string name, float x, float y, float width, float height)
            => Position(parent, name, Vector2.one, x, y, width, height);

        private static RectTransform Position(Transform parent, string name, Vector2 anchor,
            float x, float y, float width, float height)
        {
            var rect = AddRect(parent, name);
            rect.anchorMin = anchor;
            rect.anchorMax = anchor;
            rect.pivot = anchor;
            rect.anchoredPosition = new Vector2(x, y);
            rect.sizeDelta = new Vector2(width, height);
            return rect;
        }

        private static RectTransform AddRect(Transform parent, string name)
        {
            var rect = (RectTransform)new GameObject(name, typeof(RectTransform)).transform;
            rect.SetParent(parent, false);
            return rect;
        }
    }
}
