using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;
using DisposablePersonnel.Presentation;
using DisposablePersonnel.Providers;
using MGSC;
using UnityEngine;
using UnityEngine.UI;
using Debug = UnityEngine.Debug;

namespace DisposablePersonnel.Mod
{
    // Experimental native HUD label, never changes the Mercenary, clone template,
    // localization database, stats or game save. Bind only the actual active player.
    internal sealed class NativeOperativeBinding : MonoBehaviour
    {
        private State state;
        private Player player;
        private Mercenary originalMercenary;
        private string roleId;
        private RaidIdentityMarker marker;
        private TwitchMissionScope scope;
        private TwitchConnectionPanel panel;
        private string speechOwner;
        private NativeSpeechBubble bubble;
        private float nextSpeechHeartbeat;
        private Task<DeploymentRecord> resolving;
        private CancellationTokenSource stop;
        private DeploymentRecord assignment;
        private GameObject labelRoot;
        private Text label;
        private float nextConsentCheck;
        private bool allowed, invalidated;

        private static bool Enabled => NativeRaidMarkerTransport.Enabled &&
            Environment.GetEnvironmentVariable("DISPOSABLE_PERSONNEL_OPERATIVE_ALIAS") == "1";

        private static string RoleId(string profile)
        {
            if (string.IsNullOrEmpty(profile) || profile.Length > 122 ||
                profile.EndsWith("_boss", StringComparison.OrdinalIgnoreCase)) return null;
            foreach (char c in profile)
                if (!(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' ||
                      c >= '0' && c <= '9' || c == '_' || c == '-' || c == '.')) return null;
            return "clone." + profile;
        }

        // Use the installed native profile collection and exact profile IDs.
        // A role preference never unlocks or creates that mercenary in a campaign.
        internal static ServiceRoleCatalog CreateRoleCatalog()
        {
            var crew = new ServiceRole(ServiceRole.CrewId, "Crew", ServiceBranch.Crew, true, true, false);
            if (!Enabled) return new ServiceRoleCatalog(new[] { crew });
            try
            {
                var roles = new List<ServiceRole> { crew };
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (string profile in Data.MercenaryProfiles.Ids)
                {
                    string role = RoleId(profile);
                    if (role == null || !seen.Add(role) || Data.MercenaryProfiles.GetRecord(profile) == null) continue;
                    if (roles.Count >= 257) return new ServiceRoleCatalog(new[] { crew });
                    roles.Add(new ServiceRole(role, profile, ServiceBranch.Clone, true, false, true));
                }
                return new ServiceRoleCatalog(roles);
            }
            catch (Exception) { return new ServiceRoleCatalog(new[] { crew }); }
        }

        internal static bool HasCloneRoles(ServiceRoleCatalog roles)
        {
            if (!Enabled || roles == null) return false;
            foreach (var role in roles.Roles)
                if (role.Branch == ServiceBranch.Clone && role.Available && role.TacticalSupported) return true;
            return false;
        }

        internal static void Start(NativeDungeonEntry entry, State state, TwitchConnectionPanel panel, ServiceRoleCatalog roles)
        {
            if (!HasCloneRoles(roles) || panel == null || state == null) return;
            if (entry != NativeDungeonEntry.ManualRaidLaunch && entry != NativeDungeonEntry.SaveLoad &&
                entry != NativeDungeonEntry.FloorTransition) return;
            NativeOperativeBinding binding = null;
            try
            {
                var marker = NativeRaidMarkerTransport.CurrentMarker(state);
                var game = state.Get<DungeonGameMode>();
                var player = state.Get<Creatures>()?.Player;
                string role = player == null ? null : RoleId(player.Mercenary?.ProfileId);
                var definition = roles.Find(role);
                if (marker == null || game == null || game.GetComponent<NativeOperativeBinding>() != null ||
                    definition == null || !definition.TacticalSupported || !ActualPlayer(state, player, role)) return;
                var scope = panel.CreateMissionScope(roles);
                if (scope == null) return;
                binding = game.gameObject.AddComponent<NativeOperativeBinding>();
                binding.Initialize(state, player, role, marker, scope, panel,
                    entry == NativeDungeonEntry.ManualRaidLaunch ? MissionEntryKind.Fresh : MissionEntryKind.Resume);
            }
            catch (Exception)
            {
                if (binding != null) Destroy(binding);
                Debug.LogWarning("[Disposable Personnel] Operative label unavailable.");
            }
        }

        private static bool ActualPlayer(State state, Player player, string role, bool requireAlive = true)
        {
            return state != null && player != null && ReferenceEquals(state.Get<Creatures>()?.Player, player) &&
                player.Mercenary != null && ReferenceEquals(player.Mercenary, state.Get<Mercenaries>()?.MercenaryInRaid) &&
                !player.MutatedQuasimorph && !player.ChangedMercenary && (!requireAlive || player.CreatureData.Health.Alive) &&
                StringComparer.Ordinal.Equals(role, RoleId(player.Mercenary.ProfileId));
        }

        // Capture only the already committed assignment for this exact actor.
        // Dead players can still produce a terminal result after their label hides.
        internal bool TryCaptureResult(State current, out TwitchMissionScope receiptScope, out DeploymentRecord receipt)
        {
            receiptScope = null; receipt = null;
            if (invalidated || stop == null || scope == null || !ReferenceEquals(state, current) ||
                !ReferenceEquals(marker, NativeRaidMarkerTransport.CurrentMarker(current)) ||
                !ActualPlayer(current, player, roleId, false) || !ReferenceEquals(originalMercenary, player.Mercenary)) return false;
            var committed = assignment;
            if (committed == null && resolving?.Status == TaskStatus.RanToCompletion) committed = resolving.Result;
            if (committed == null || committed.Key.SaveLineageId != marker.CampaignId.ToString("N") ||
                committed.Key.NativeMissionId != marker.RaidId.ToString("N") || committed.RoleId != roleId ||
                !scope.CanPresent(committed)) return false;
            receiptScope = scope; receipt = committed;
            return true;
        }

        private void Initialize(State state, Player player, string role, RaidIdentityMarker marker,
            TwitchMissionScope scope, TwitchConnectionPanel panel, MissionEntryKind entry)
        {
            this.panel = panel;
            speechOwner = Guid.NewGuid().ToString("N");
            this.state = state; this.player = player; originalMercenary = player.Mercenary;
            roleId = role; this.marker = marker; this.scope = scope;
            stop = new CancellationTokenSource();
            var key = new DeploymentKey(marker.CampaignId.ToString("N"), marker.RaidId.ToString("N"));
            resolving = scope.Assignments.ResolveAsync(key, role, entry, stop.Token);
        }

        private void Update()
        {
            if (stop == null) return;
            try
            {
                if (!scope.Active || !ReferenceEquals(marker, NativeRaidMarkerTransport.CurrentMarker(state)) ||
                    !ActualPlayer(state, player, roleId, false) || !ReferenceEquals(originalMercenary, player.Mercenary))
                {
                    invalidated = true; Hide(); stop.Cancel(); enabled = false; return;
                }
                if (resolving != null && resolving.IsCompleted)
                {
                    var completed = resolving; resolving = null;
                    if (completed.Status == TaskStatus.RanToCompletion) assignment = completed.Result;
                    else { var ignored = completed.Exception; }
                    nextConsentCheck = 0;
                }
                // Keep observing the assignment task after death, but never
                // display a dead actor's label or cancel a commit solely for death.
                if (!player.CreatureData.Health.Alive) { Hide(); return; }
                if (assignment == null) return;
                if (Time.unscaledTime >= nextConsentCheck)
                {
                    allowed = scope.CanPresent(assignment);
                    nextConsentCheck = Time.unscaledTime + 0.25f;
                }
                if (!allowed) { Hide(); return; }
                var hud = MGSC.UI.Get<DungeonHudScreen>();
                if (hud == null || !hud.isActiveAndEnabled || !MGSC.UI.IsShowing<DungeonHudScreen>())
                { Hide(); return; }
                if (labelRoot == null) BuildLabel(hud);
                if (labelRoot == null) return;
                if (!labelRoot.activeSelf) labelRoot.SetActive(true);
            }
            catch (Exception) { invalidated = true; Hide(); stop.Cancel(); enabled = false; }
        }

        private void BuildLabel(DungeonHudScreen hud)
        {
            var font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            if (font == null || string.IsNullOrWhiteSpace(assignment.DisplayAlias)) return;
            labelRoot = new GameObject("Disposable Personnel Operative", typeof(RectTransform));
            var rect = (RectTransform)labelRoot.transform;
            rect.SetParent(hud.transform, false);
            rect.anchorMin = new Vector2(0.5f, 1); rect.anchorMax = rect.anchorMin;
            rect.pivot = new Vector2(0.5f, 1); rect.anchoredPosition = new Vector2(0, -20);
            rect.sizeDelta = new Vector2(340, 28);
            label = labelRoot.AddComponent<Text>();
            label.font = font; label.fontSize = 17; label.alignment = TextAnchor.MiddleCenter;
            label.color = new Color32(172, 204, 165, 255);
            label.supportRichText = false; label.raycastTarget = false;
            label.text = "Operative: " + assignment.DisplayAlias;
            var outline = labelRoot.AddComponent<Outline>();
            outline.effectColor = new Color(0, 0, 0, 0.9f);
            Debug.Log("[Disposable Personnel] Verified operative label attached.");
        }

        private void LateUpdate()
        {
            if (!NativeSpeechBubble.Enabled) return;
            try
            {
                if (stop == null || invalidated || panel == null || !panel.CanRenderSpeech || assignment == null ||
                    !allowed || !scope.Active || !ReferenceEquals(marker, NativeRaidMarkerTransport.CurrentMarker(state)) ||
                    !ActualPlayer(state, player, roleId) || !ReferenceEquals(originalMercenary, player.Mercenary) ||
                    !NativeSpeechBubble.TryPosition(state, player, out var point))
                { HideSpeech(); return; }
                if (Time.unscaledTime >= nextSpeechHeartbeat)
                {
                    if (!panel.PublishSpeech(speechOwner, scope, assignment)) { HideSpeech(); return; }
                    nextSpeechHeartbeat = Time.unscaledTime + 0.1f;
                }
                var message = panel.ReadSpeech(speechOwner);
                if (message == null || message.Target.ViewerId != assignment.ViewerId || !scope.CanPresent(assignment))
                { bubble?.Hide(); return; }
                if (bubble == null) bubble = new NativeSpeechBubble();
                bubble.Show(message, point);
            }
            catch (Exception) { HideSpeech(); }
        }

        private void HideSpeech()
        {
            panel?.HideSpeech(speechOwner);
            nextSpeechHeartbeat = 0;
            bubble?.Hide();
        }

        private void Hide()
        {
            HideSpeech();
            if (labelRoot != null) labelRoot.SetActive(false);
        }
        private void OnDisable() => Hide();
        private void OnDestroy()
        {
            Hide();
            bubble?.Dispose(); bubble = null;
            if (labelRoot != null) Destroy(labelRoot);
            if (stop == null) return;
            stop.Cancel();
            var cancellation = stop; stop = null;
            var pending = resolving; resolving = null;
            if (pending == null) cancellation.Dispose();
            else _ = pending.ContinueWith(t => { var ignored = t.Exception; cancellation.Dispose(); }, TaskScheduler.Default);
        }
    }
}
