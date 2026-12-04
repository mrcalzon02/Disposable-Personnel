using System;
using System.Globalization;
using DisposablePersonnel.Presentation;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace DisposablePersonnel.Mod
{
    internal sealed partial class OfflinePersonnelOptions : MonoBehaviour
    {
        private static readonly Color BackgroundColor = new Color32(27, 33, 30, 255);
        private static readonly Color TrackColor = new Color32(54, 64, 58, 255);
        private static readonly Color ProgressColor = new Color32(151, 196, 147, 255);
        private const string SourceLabel = "Local app data / DisposablePersonnel / offline-names.txt";

        private Func<bool> isVisible;
        private OfflineImportPanel import;
        private RectTransform root, panel, fill, hrPanel;
        private RosterBrowser browser, offlineBrowser;
        private ServiceRoleCatalog roles;
        private bool twitchRoster;
        private Text hrTitle, hrStatus, hrFilterLabel;
        private Text[] hrRows;
        private Button[] hrCareerButtons;
        private Button hrPrevious, hrNext;
        private InputField hrSearch;
        private HrEligibilityFilter hrFilter = HrEligibilityFilter.All;
        private RosterBrowserView hrDrawn;
        private Text status, count, totals, pauseLabel;
        private Button start, pause, cancel;
        private OfflineImportView drawn;
        private Font font;

        internal void Initialize(OfflineImportPanel owner, RosterBrowser rosterBrowser, Func<bool> isVisible,
            TwitchConnectionPanel twitch, AmbiencePreviewPanel ambience, ServiceRoleCatalog roles)
        {
            this.isVisible = isVisible ?? throw new ArgumentNullException(nameof(isVisible));
            import = owner;
            browser = offlineBrowser = rosterBrowser ?? throw new ArgumentNullException(nameof(rosterBrowser));
            this.roles = roles ?? throw new ArgumentNullException(nameof(roles));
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
            totals = AddLabel(Row(panel, "Import outcomes", 12, -137, 410, 19), "", 14, TextAnchor.MiddleLeft);

            start = AddButton(Row(panel, "Import", 12, -188, 125, 30), "Import", StartImport, out _);
            pause = AddButton(Row(panel, "Pause or resume", 145, -188, 132, 30), "Pause", TogglePause, out pauseLabel);
            cancel = AddButton(Row(panel, "Cancel", 285, -188, 137, 30), "Cancel", import.Cancel, out _);
            AddButton(Row(panel, "Personnel registry", 12, -160, 162, 22), "Personnel registry", OpenRoster, out _);
            AddButton(Row(panel, "Twitch connections", 182, -160, 112, 22), "Twitch", OpenConnections, out _);
            AddButton(Row(panel, "Ambience", 302, -160, 120, 22), "Ambience", OpenAmbience, out _);
            BuildRoster();
            BuildCareer();
            BuildConnections(twitch);
            BuildAmbience(ambience);
            panel.gameObject.SetActive(false);
        }

        private void BuildRoster()
        {
            hrPanel = Corner(root, "Human Resources", -20, -62, 530, 404);
            hrPanel.gameObject.AddComponent<Image>().color = BackgroundColor;
            hrTitle = AddLabel(Row(hrPanel,"HR title",12,-10,380,24),"Human Resources — offline roster",18,TextAnchor.MiddleLeft);
            hrTitle.supportRichText = false;
            AddButton(Row(hrPanel,"Back",408,-10,110,28),"Back",CloseRoster,out _);
            var search = Row(hrPanel,"Search",12,-45,330,30);
            var graphic=search.gameObject.AddComponent<Image>(); graphic.color=TrackColor;
            hrSearch=search.gameObject.AddComponent<InputField>();
            hrSearch.targetGraphic=graphic;hrSearch.characterLimit=64;
            var textRect=AddRect(search,"Text");
            textRect.anchorMin=Vector2.zero;textRect.anchorMax=Vector2.one;
            textRect.offsetMin=new Vector2(8,2);textRect.offsetMax=new Vector2(-8,-2);
            var inputText=AddLabel(textRect,"",15,TextAnchor.MiddleLeft);
            inputText.supportRichText=false;hrSearch.textComponent=inputText;
            hrSearch.onEndEdit.AddListener(_=>ApplyRosterFilter());
            AddButton(Row(hrPanel,"Search submit",350,-45,168,30),"Search",ApplyRosterFilter,out _);
            AddButton(Row(hrPanel,"Eligibility",12,-82,250,28),"All personnel",CycleEligibility,out hrFilterLabel);
            AddButton(Row(hrPanel,"Refresh roster",270,-82,248,28),"Refresh",()=>browser.Refresh(),out _);
            hrStatus=AddLabel(Row(hrPanel,"HR status",12,-119,506,23),"",14,TextAnchor.MiddleLeft);
            hrRows=new Text[RosterBrowser.PageSize];
            hrCareerButtons = new Button[hrRows.Length];
            for(int i=0;i<hrRows.Length;i++)
            {
                int selected = i;
                float y = -148 - i * 26;
                hrRows[i]=AddLabel(Row(hrPanel,"Personnel row "+i,12,y,414,23),"",15,TextAnchor.MiddleLeft);
                hrRows[i].supportRichText=false;
                hrRows[i].horizontalOverflow=HorizontalWrapMode.Wrap;
                hrRows[i].verticalOverflow=VerticalWrapMode.Truncate;
                hrCareerButtons[i] = AddButton(Row(hrPanel,"Career " + i,434,y,84,23),"Career",
                    () => OpenCareer(selected),out _);
                hrCareerButtons[i].gameObject.SetActive(false);
            }
            hrPrevious=AddButton(Row(hrPanel,"Previous",12,-365,245,30),"Previous",()=>browser.Previous(),out _);
            hrNext=AddButton(Row(hrPanel,"Next",265,-365,253,30),"Next",()=>browser.Next(),out _);
            hrPanel.gameObject.SetActive(false);
        }

        private void OpenRoster()
        {
            OpenSelectedRoster(offlineBrowser, false);
        }

        private void OpenTwitchRoster()
        {
            var selected = twitch.CreateRosterBrowser(roles);
            if (selected == null) return;
            OpenSelectedRoster(selected, true);
        }

        private void OpenSelectedRoster(RosterBrowser selected, bool fromTwitch)
        {
            browser = selected;
            twitchRoster = fromTwitch;
            hrTitle.text = fromTwitch ? "Human Resources — " + twitch.View.PairedAccount : "Human Resources — offline roster";
            panel.gameObject.SetActive(false);
            connectionsPanel.gameObject.SetActive(false);
            hrPanel.gameObject.SetActive(true);
            browser.Open();
            // The search control is shared; never carry a different registry's results into this view.
            browser.SetFilter(hrSearch.text, hrFilter);
            hrDrawn=null;RefreshRoster();
        }

        private void CloseRoster()
        {
            bool returnToTwitch = twitchRoster;
            HidePersonnelRegistry();
            if (returnToTwitch) { connectionsPanel.gameObject.SetActive(true); RefreshConnections(); }
            else { panel.gameObject.SetActive(true); Refresh(); }
        }

        private void HidePersonnelRegistry()
        {
            browser?.Close();
            if (twitchRoster)
            {
                browser?.Dispose();
                browser = offlineBrowser;
                twitchRoster = false;
            }
            if (hrRows != null) foreach (var row in hrRows) row.text = "";
            if (hrCareerButtons != null) foreach (var button in hrCareerButtons) button.gameObject.SetActive(false);
            if (careerName != null) careerName.text = "";
            if (careerOutcomes != null) careerOutcomes.text = "";
            if (careerStats != null) careerStats.text = "";
            if (careerStatus != null) careerStatus.text = "";
            hrDrawn = null;
            drawnCareer = null;
            if (hrPanel != null) hrPanel.gameObject.SetActive(false);
            if (careerPanel != null) careerPanel.gameObject.SetActive(false);
        }

        private void ApplyRosterFilter() => browser.SetFilter(hrSearch.text,hrFilter);

        private void CycleEligibility()
        {
            hrFilter=hrFilter==HrEligibilityFilter.All?HrEligibilityFilter.Eligible:
                hrFilter==HrEligibilityFilter.Eligible?HrEligibilityFilter.Inactive:HrEligibilityFilter.All;
            hrFilterLabel.text=hrFilter==HrEligibilityFilter.All?"All personnel":
                hrFilter==HrEligibilityFilter.Eligible?"Eligible only":"Inactive only";
            ApplyRosterFilter();
        }

        private void RefreshRoster()
        {
            var view=browser.View;
            if(ReferenceEquals(view,hrDrawn))return;
            hrDrawn=view;
            hrPrevious.interactable=view.CanPrevious;hrNext.interactable=view.CanNext;
            var page=view.Page;
            hrStatus.text=view.Phase==RosterBrowserPhase.Loading?"Opening committed registry":
                view.Phase==RosterBrowserPhase.Searching?"Searching personnel":
                view.Phase==RosterBrowserPhase.Failed?"Unable to read personnel; use Refresh":
                page==null?"":string.Format(CultureInfo.CurrentCulture,"{0:N0} matches / {1:N0} registered · {2:N0}–{3:N0}",
                    page.TotalMatches,page.TotalRegistered,page.Rows.Count==0?0:page.Offset+1,page.Offset+page.Rows.Count);
            for(int i=0;i<hrRows.Length;i++)
            {
                bool hasPerson = page != null && i < page.Rows.Count;
                hrCareerButtons[i].gameObject.SetActive(hasPerson);
                if(!hasPerson){hrRows[i].text="";continue;}
                var entry=page.Rows[i];
                hrRows[i].text=entry.Person.Alias+"   ·   "+(entry.Branch?.ToString()??"Unavailable role")+
                    "   ·   "+(entry.Person.Eligible?"Eligible":"Inactive");
            }
        }

        private void StartImport() => import.TryStart();

        private void TogglePause()
        {
            if (import.View.CanResume) import.Resume();
            else import.Pause();
        }

        private void Toggle()
        {
            if (hrPanel.gameObject.activeSelf || careerPanel.gameObject.activeSelf) { HidePersonnelRegistry(); return; }
            if (connectionsPanel.gameObject.activeSelf) { connectionsPanel.gameObject.SetActive(false); return; }
            if (ambiencePanel.gameObject.activeSelf) { HideAmbience(); return; }
            panel.gameObject.SetActive(!panel.gameObject.activeSelf);
            if (panel.gameObject.activeSelf) Refresh();
        }

        private void Update()
        {
            if (root == null) return;
            browser.Tick();
            if (twitchRoster && !browser.ScopeAvailable) CloseRoster();
            bool visible = isVisible();
            if (visible != root.gameObject.activeSelf) root.gameObject.SetActive(visible);
            if (!visible)
            {
                if (panel.gameObject.activeSelf) panel.gameObject.SetActive(false);
                if (hrPanel.gameObject.activeSelf || careerPanel.gameObject.activeSelf) HidePersonnelRegistry();
                if (connectionsPanel.gameObject.activeSelf) connectionsPanel.gameObject.SetActive(false);
                if (ambiencePanel.gameObject.activeSelf) HideAmbience();
                return;
            }
            if (panel.gameObject.activeSelf) Refresh();
            if (hrPanel.gameObject.activeSelf) RefreshRoster();
            if (careerPanel.gameObject.activeSelf) RefreshCareer();
            if (connectionsPanel.gameObject.activeSelf) RefreshConnections();
            if (ambiencePanel.gameObject.activeSelf) RefreshAmbience();
        }

        private void OnDisable()
        {
            if (root != null) root.gameObject.SetActive(false);
            if (panel != null) panel.gameObject.SetActive(false);
            HidePersonnelRegistry();
            if (connectionsPanel != null) connectionsPanel.gameObject.SetActive(false);
            if (ambiencePanel != null && ambiencePanel.gameObject.activeSelf) HideAmbience();
        }

        private void OnDestroy()
        {
            if (twitchRoster) browser?.Dispose();
            offlineBrowser?.Dispose();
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
