using System;
using System.Collections.Generic;
using CircuitSuperstars;
using CircuitSuperstars.ScenarioSetupUi;
using FireUI;
using FireUI.Localization;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.UI;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private const string DayPreference="CSE.RaceDaylight.2";
        private static DaySettings localDay=DaySettings.MenuDefaults(null);
        // The catalogue reads the same draft as the time menu, including host edits on guests.
        public static int SelectionStartMinute =>
            (instance != null && !instance.TeamHost ? instance.roomDay : localDay)?.PreviewMinute ?? -1;
        // Keep the old Full night value readable in existing room packets.
        // Night + Fixed now provides the same choice without overriding the start.
        private static readonly DayMode[] ProgressionModes={DayMode.Race,DayMode.Fixed,DayMode.RealTime,DayMode.Accelerated,DayMode.Original,DayMode.Cycle};
        private static readonly string[] DayModes={"Race length","Fixed","Real time","Accelerated","Original lighting","Full night","Day / night cycle"};
        // Free Practice and Free Play can both stay loaded. Each button owns
        // its own set of labels for the native selected and pressed states.
        private readonly List<(FireUIButton button, TMPro.TMP_Text[] values)> dayButtons =
            new List<(FireUIButton, TMPro.TMP_Text[])>();
        private bool dayMenuInstalled, dayOnline, dayEdited;
        private uint grandPrixDaySeed;
        private TeamOptionsPanel dayPanel;
        private FireUIButton dayOrigin;
        private CanvasGroup dayCovered;
        private float dayAlpha;
        private bool dayPointer;
        private CursorLockMode dayLock;

        private static void InstallDaylightMenu(Harmony harmony)
        {
            try
            {
                bool current=PlayerPrefs.HasKey(DayPreference);
                var saved=JsonConvert.DeserializeObject<DaySettings>(PlayerPrefs.GetString(current?DayPreference:"CSE.RaceDaylight.1","{}"));
                localDay=current && saved!=null && saved.Valid() ? saved : DaySettings.MenuDefaults(saved);
                localDay.RestorePreset();
            }
            catch(JsonException) { localDay=DaySettings.MenuDefaults(null); }
            instance.dayMenuInstalled=true;
            harmony.CreateClassProcessor(typeof(DayPractice)).Patch();
            harmony.CreateClassProcessor(typeof(DayTrial)).Patch();
            harmony.CreateClassProcessor(typeof(DayGrandPrix)).Patch();
            harmony.CreateClassProcessor(typeof(NewGrandPrixDay)).Patch();
        }

        [HarmonyPatch(typeof(PracticeRaceScenarioDesigner),"OnEnable")]
        private static class DayPractice
        {
            private static void Postfix(PracticeRaceScenarioDesigner __instance)
            { instance.AddDayRow(null,__instance.trackAndRouteSelectionPanel.pathChooser,showValue:true); }
        }
        [HarmonyPatch(typeof(TimeTrialRaceScenarioDesignerBase),"OnEnable")]
        private static class DayTrial
        {
            private static void Postfix(TimeTrialRaceScenarioDesignerBase __instance)
            { instance.AddDayRow(null,__instance.ghostChooser); }
        }
        [HarmonyPatch(typeof(GrandPrixDifficultyButtonList),"OnPreTransitionIn")]
        private static class DayGrandPrix
        {
            private static void Postfix(GrandPrixDifficultyButtonList __instance)
            {
                var cells=__instance.GetComponentsInChildren<GrandPrixDifficultyButton>();
                if(cells.Length>0) instance.AddDayRow(null,cells[cells.Length-1]);
            }
        }

        // The same championship reuses a permanent scenario ID. Vary new runs
        // without consuming the game's random stream or changing that ID.
        [HarmonyPatch(typeof(GrandPrixRaceScenarioDesigner),nameof(GrandPrixRaceScenarioDesigner.StartFlow))]
        private static class NewGrandPrixDay
        {
            private static void Prefix()
            {
                instance.grandPrixDaySeed=unchecked((uint)Guid.NewGuid().GetHashCode());
            }
        }

        private static NormalRaceScenarioDesigner DayTemplate() =>
            FrontEndNavigator.Instance?.designNormalRaceScenario?.GetComponentInChildren<NormalRaceScenarioDesigner>(true);

        private void RefreshDayValues()
        {
            string time=RaceSetupSummary.TimeOfDay(localDay);
            foreach(var row in dayButtons)
            {
                if(!row.button || row.values==null) continue;
                foreach(var value in row.values) if(value) value.text=time;
            }
        }

        private void AddDayRow(NormalRaceScenarioDesigner normal,Component anchor,bool showValue=false)
        {
            if(!anchor) return;
            var parent=anchor.transform.parent as RectTransform;
            if(!parent) return;
            if(parent.Find("Time of Day"))
            {
                if(showValue) RefreshDayValues();
                return;
            }
            var template=normal ? normal : DayTemplate();
            if(!template || !template.overwritePresetButton) return;
            var button=Instantiate(template.overwritePresetButton,parent,false);
            button.name="Time of Day";
            button.IsAvailableSelf=true;
            button.ownsObjectToPush=false;
            button.SetObjectToPush(null);
            button.activationEvent=FireUI.InputEventType.Enter;
            foreach(var loc in button.GetComponentsInChildren<I2.Loc.Localize>(true)) loc.enabled=false;
            button.labelDisplayBinder.SetText("Time of Day");
            foreach(var text in button.GetComponentsInChildren<TMPro.TMP_Text>(true))
                text.alignment=TMPro.TextAlignmentOptions.MidlineLeft;
            var values=showValue ? AddSettingValues(button) : null;
            var layout=button.GetComponent<LayoutElement>();
            var source=anchor.GetComponent<LayoutElement>();
            var rect=(RectTransform)button.transform;
            var basis=(RectTransform)anchor.transform;
            float height=source && source.minHeight>0 ? source.minHeight : 45;
            if(layout) layout.minHeight=layout.preferredHeight=height;
            if(normal)
            {
                // Centre the expanded list just as for Team Options.
                ((RectTransform)parent.parent).anchoredPosition-=Vector2.up*(height*.5f);
            }
            else if(anchor is FireUIChooser)
            {
                var preview=parent.parent.Find("TrackPreview") ?? parent.parent.Find("Preview");
                var size=preview ? preview.GetComponent<LayoutElement>() : null;
                var group=parent.GetComponent<VerticalLayoutGroup>();
                if(size && size.preferredHeight>300) size.preferredHeight-=height+(group ? group.spacing : 0);
            }
            rect.SetSiblingIndex(basis.GetSiblingIndex()+1);
            button.OnPlayerActivateButtonStackOperation+=ActivateDay;
            var tip=button.GetComponent<SetTipOnSelected>() ?? button.gameObject.AddComponent<SetTipOnSelected>();
            tip.TipOverride=LocText.NonLocalized("Choose the starting light and how time passes during the race.");
            button.gameObject.SetActive(true);
            if (!normal) MenuRows.Attach(parent);
            dayButtons.RemoveAll(item=>!item.button);
            dayButtons.Add((button,values));
            if(showValue) RefreshDayValues();
            LayoutRebuilder.ForceRebuildLayoutImmediate((RectTransform)parent.parent);
            button.GetComponentInParent<FireUISelector>()?.RequestRebuildNeighbourLookup();
        }

        private void ActivateDay(FireUIButton button,int player,ref FireUIStackOperation operation)
        {
            operation=FireUIStackOperation.None();
            OpenDayMenu(button,player);
        }

        private void OpenDayMenu(FireUIButton button,int player)
        {
            if(TeamOwnsMenuInput || (onlineAttached && button)) return;
            var source=DayTemplate() ?? teamDesigner;
            if(!source) return;
            dayOnline=onlineAttached;
            dayEdited=false;
            dayOrigin=button;
            bool settings=button && button.transform.parent==source.numRacersToPadToChooser.transform.parent;
            dayPanel=new TeamOptionsPanel(source,settings,player,true);
            if(button)
            {
                dayCovered=settings ? button.transform.parent.parent.GetComponent<CanvasGroup>() :
                    button.transform.parent.GetComponentInParent<CanvasGroup>();
                if(dayCovered && !dayPanel.Root.transform.IsChildOf(dayCovered.transform))
                { dayAlpha=dayCovered.alpha;dayCovered.alpha=0; }
                else dayCovered=null;
            }
            dayPointer=Cursor.visible;dayLock=Cursor.lockState;
            Cursor.lockState=CursorLockMode.None;Cursor.visible=true;
            RenderDayMenu();
        }

        private void CloseDayMenu()
        {
            if(dayPanel==null) return;
            dayPanel.Close();dayPanel=null;
            if(dayCovered) dayCovered.alpha=dayAlpha;
            dayCovered=null;dayOrigin=null;
            Cursor.lockState=dayLock;Cursor.visible=dayPointer;
            teamBackFrame=Time.frameCount;
            if(dayEdited)
            {
                RefreshDayValues();
                if(dayOnline && IsPrivateNativeHost) privateLobbyDirty=true;
                PlayerPrefs.SetString(DayPreference,JsonConvert.SerializeObject(localDay));
                PlayerPrefs.Save();
            }
        }

        private bool DayMenuInput()
        {
            if(!dayMenuInstalled) return false;
            if(dayPanel!=null)
            {
                if(dayOnline ? !onlineAttached || !ShouldDrawPrivateOnlineMenu() :
                    !dayOrigin || !dayOrigin.isActiveAndEnabled) CloseDayMenu();
                else dayPanel.HandleInput(BackFromDay);
                return true;
            }
            if(teamMenuOpen || onlineAttached || dayButtons.Count==0 || daylightRace ||
                !Input.GetMouseButtonDown(0) || RaceManager.Instance || TeamOwnsMenuInput) return false;
            foreach(var row in dayButtons)
            {
                var button=row.button;
                if(!button || !button.isActiveAndEnabled || !button.IsAvailable ||
                    !RectTransformUtility.RectangleContainsScreenPoint((RectTransform)button.transform,Input.mousePosition)) continue;
                if(teamDesigner && button.transform.parent==teamDesigner.numRacersToPadToChooser.transform.parent &&
                    (teamDesigner.innerStack.IsTransitioning || teamDesigner.innerStack.StackView.Count==0 ||
                     !(teamDesigner.innerStack.StackView[teamDesigner.innerStack.StackView.Count-1] is MonoBehaviour page) ||
                     !button.transform.IsChildOf(page.transform))) continue;
                if(!VisibleDayRow(button.transform)) continue;
                var selector=button.GetComponentInParent<FireUISelector>();
                if(selector && selector.SelectedElement!=null && !ReferenceEquals(selector.SelectedElement,button))
                    SelectNativeRow(selector,button);
                button.TryConsumeInput(new InputEvent {type=FireUI.InputEventType.Enter,subtype=InputEventSubtype.Begin,playerNumber=1},out _);
                return dayPanel!=null;
            }
            return false;
        }

        private static bool VisibleDayRow(Transform node)
        {
            for(;node;node=node.parent)
            {
                var group=node.GetComponent<CanvasGroup>();
                if(group && (!group.interactable || group.alpha<.5f)) return false;
            }
            return true;
        }

        private void BackFromDay(Rewired.Player player) { teamBackPlayer=player;CloseDayMenu(); }
        private static string DayTime(int t) => t==int.MaxValue ? "Continuous" :
            (t/60%24).ToString("00")+":"+(t%60).ToString("00")+(t>=1440?" (+1)":"");
        private static int CycleTime(int value,int step,int min,int max,bool auto)
        {
            if(value==-1) return step>0?min:max;
            int next=value+30*step;
            if(next<min) return auto?-1:max;
            if(next>max) return auto?-1:min;
            return next;
        }
        private void DayRow(string caption,string value,Action<int> change,bool enabled=true)
        {
            if(!TeamHost || !enabled) {dayPanel.Add(caption,value,null);return;}
            dayPanel.Add(caption,value,direction=>{
                change(direction);
                if(localDay.finish<=Math.Max(localDay.start,localDay.earliest) || localDay.finish>localDay.latest)
                    localDay.finish=-1;
                dayEdited=true;
                RenderDayMenu();
            },true);
        }
        private void RenderDayMenu()
        {
            var d=TeamHost ? localDay : roomDay;
            dayPanel.Begin("TIME OF DAY");
            string note=null;
            if(d!=null)
            {
                bool clock=d.mode!=DayMode.Original && d.mode!=DayMode.Night;
                var choice=d.mode==DayMode.Night?DayStart.Night:d.StartChoice;
                var names=RaceSetupSummary.StartNames;
                var label=names[(int)choice];
                if(choice!=DayStart.Random && choice!=DayStart.Specific)
                    label+="  ·  "+DayTime(d.mode==DayMode.Night?0:d.start);
                DayRow("Starting time",label,s=>d.SelectStart((DayStart)(((int)choice+s+names.Length)%names.Length)),clock);
                if(choice==DayStart.Specific)
                {
                    DayRow("Hour (24h)",(d.start/60%24).ToString("00"),s=>d.AdjustClock(true,s),clock);
                    DayRow("Minute",(d.start%60).ToString("00"),s=>d.AdjustClock(false,s),clock);
                }
                DayRow("Time progression",DayModes[(int)d.mode],s=>{
                    int n=ProgressionModes.Length;
                    d.mode=ProgressionModes[(Array.IndexOf(ProgressionModes,d.mode)+s+n)%n];
                });
                if(clock)
                {
                    if(d.mode==DayMode.Race && d.start!=d.latest)
                        DayRow("Finish time",d.finish<0?"Automatic":DayTime(d.finish),
                            s=>d.finish=CycleTime(d.finish,s,d.FirstFinish,d.latest,true));
                    if(d.mode==DayMode.Accelerated || d.mode==DayMode.Cycle)
                        DayRow("Time speed",d.speed+"×",s=>{
                            int n=DaySettings.Speeds.Length;
                            d.speed=DaySettings.Speeds[(Array.IndexOf(DaySettings.Speeds,d.speed)+n+s)%n];
                        });
                    bool startWindow=d.mode==DayMode.Cycle || d.mode==DayMode.Fixed;
                    if(d.start<0)
                    {
                        DayRow("Earliest start",DayTime(d.earliest),s=>d.earliest=CycleTime(d.earliest,s,0,Math.Min(1410,d.latest-30),false));
                        if(startWindow && d.earliest<1410)
                        {
                            int last=Math.Min(1410,d.latest);
                            DayRow("Latest start",DayTime(last),s=>d.latest=CycleTime(last,s,d.earliest+30,1410,false));
                        }
                    }
                    if(!startWindow)
                        DayRow("Latest finish",DayTime(d.latest),
                            s=>d.latest=CycleTime(d.latest,s,d.FirstFinish,DaySettings.NextNoon,false));
                }
                if(d.mode==DayMode.Race) note="Follows the leader or race timer. Unlimited sessions run at 30×.";
                if(d.mode==DayMode.Original) note="Use the circuit’s original lighting.";
                if(d.mode!=DayMode.Fixed && d.mode!=DayMode.Original && d.start==d.latest)
                    note="At the latest finish time the light stays fixed.";
                if(d.mode==DayMode.Night) note="Midnight throughout the race. Circuit lights at full power.";
                if(d.mode==DayMode.Cycle) note="Time runs continuously through sunset, midnight and sunrise.";
                if(clock && d.StartChoice==DayStart.Specific)
                    note="Race starts at "+DayTime(d.start)+". "+note;
            }
            if(!TeamHost) note=d==null?"Waiting for the host’s settings.":"The host sets daylight for everyone.";
            dayPanel.Add("Done","",s=>CloseDayMenu());
            dayPanel.End(note);
        }
    }
}
