using System;
using DisposablePersonnel.Core;
using MGSC;
using UnityEngine;
using UnityEngine.UI;

namespace DisposablePersonnel.Mod
{
    // Screen-space projection follows the actual native actor. One lazily
    // allocated bubble, no raycaster, no simulation or native name mutation.
    internal sealed class NativeSpeechBubble : IDisposable
    {
        internal static bool Enabled => NativeRaidMarkerTransport.Enabled &&
            Environment.GetEnvironmentVariable("DISPOSABLE_PERSONNEL_OPERATIVE_ALIAS") == "1" &&
            Environment.GetEnvironmentVariable("DISPOSABLE_PERSONNEL_SPEECH") == "1";
        private GameObject root;
        private RectTransform box;
        private Text text;
        private VisibleSpeechMessage shown;
        private const float Width = 292, Height = 66, Offset = 26;

        internal static bool TryPosition(State state, Player player, out Vector2 point)
        {
            point = default;
            if (Time.timeScale <= 0 || state == null || player == null || !player.isActiveAndEnabled ||
                !player.CreatureData.Health.Alive || !player.IsSeenByPlayer) return false;
            var view = player.Creature3dView;
            if (view == null || !view.isActiveAndEnabled || !view.gameObject.activeInHierarchy) return false;
            var hud = MGSC.UI.Get<DungeonHudScreen>();
            if (hud == null || !hud.isActiveAndEnabled || !MGSC.UI.IsShowing<DungeonHudScreen>() ||
                MGSC.UI.IsAnyShowing(typeof(DungeonHudScreen))) return false;
            var game = state.Get<DungeonGameMode>();
            var gameCamera = game?.GameCamera;
            if (gameCamera == null || !gameCamera.isActiveAndEnabled ||
                (gameCamera.CameraMode != CameraMode.None && gameCamera.CameraMode != CameraMode.BorderMove)) return false;
            var camera = gameCamera.Camera;
            if (camera == null || !camera.isActiveAndEnabled ||
                (camera.cullingMask & (1 << view.gameObject.layer)) == 0) return false;
            var screen = camera.WorldToScreenPoint(view.transform.position);
            if (screen.z <= 0 || float.IsNaN(screen.x) || float.IsNaN(screen.y) ||
                float.IsInfinity(screen.x) || float.IsInfinity(screen.y)) return false;
            var viewport = camera.pixelRect;
            if (!viewport.Contains(new Vector2(screen.x, screen.y)) ||
                viewport.width < Width + 12 || screen.y + Offset + Height > viewport.yMax - 6 ||
                screen.y < viewport.yMin || Screen.width < Width + 12) return false;
            point = new Vector2(Mathf.Clamp(screen.x, viewport.xMin + Width / 2 + 6, viewport.xMax - Width / 2 - 6),
                screen.y + Offset);
            return true;
        }

        internal void Show(VisibleSpeechMessage message, Vector2 point)
        {
            if (message == null || !VisibleSpeechRouter.IsSafeText(message.Text)) { Hide(); return; }
            if (root == null) Build();
            if (root == null || text == null) return;
            box.anchoredPosition = point;
            if (!ReferenceEquals(shown, message))
            {
                shown = message;
                text.text = message.Text;
            }
            if (!root.activeSelf) root.SetActive(true);
        }

        private void Build()
        {
            var font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            if (font == null) return;
            root = new GameObject("Disposable Personnel Speech", typeof(RectTransform));
            root.SetActive(false);
            var canvas = root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 150;
            var panel = new GameObject("Operative speech", typeof(RectTransform));
            box = (RectTransform)panel.transform;
            box.SetParent(root.transform, false);
            box.anchorMin = Vector2.zero; box.anchorMax = Vector2.zero;
            box.pivot = new Vector2(0.5f, 0);
            box.sizeDelta = new Vector2(Width, Height);
            var bg = panel.AddComponent<Image>();
            bg.color = new Color32(22, 29, 25, 235);
            bg.raycastTarget = false;
            var child = new GameObject("Dialogue", typeof(RectTransform));
            var rect = (RectTransform)child.transform;
            rect.SetParent(box, false);
            rect.anchorMin = Vector2.zero; rect.anchorMax = Vector2.one;
            rect.offsetMin = new Vector2(9, 5); rect.offsetMax = new Vector2(-9, -5);
            text = child.AddComponent<Text>();
            text.font = font; text.fontSize = 16; text.alignment = TextAnchor.MiddleCenter;
            text.color = new Color32(220, 236, 216, 255);
            text.supportRichText = false; text.raycastTarget = false;
            text.horizontalOverflow = HorizontalWrapMode.Wrap;
            text.verticalOverflow = VerticalWrapMode.Truncate;
        }

        internal void Hide()
        {
            shown = null;
            if (text != null && text.text.Length != 0) text.text = string.Empty;
            if (root != null && root.activeSelf) root.SetActive(false);
        }

        public void Dispose()
        {
            Hide();
            if (root != null) UnityEngine.Object.Destroy(root);
            root = null; box = null; text = null;
        }
    }
}
