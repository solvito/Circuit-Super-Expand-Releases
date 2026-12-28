using System;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperstars;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private OnlinePage onlinePage;
        private readonly OnlineRoomBrowser onlineBrowser = new OnlineRoomBrowser();
        private JArray onlineRooms = new JArray();
        private string onlineVersion, onlineBrowserError;
        private string[] onlineLanAddresses = new string[0];
        private readonly OnlineHostOptions hostOptions = new OnlineHostOptions();
        private int onlinePageButtons = 4, onlinePageIndex;
        private int onlineLastSeats = -1, onlineLastPage = -1;
        private JArray onlineLastRows;
        private GUIStyle onlineSingleLine;
        private static readonly Color RoomAccent = MenuPalette.Paper;

        private void ApplyLanDefault()
        {
            if (onlineLanAddresses.Length > 0 && !onlineLanAddresses.Contains(onlineLanAddress))
                onlineLanAddress = onlineLanAddresses[0];
        }

        private void OpenOnlinePage(OnlinePage page)
        {
            if (onlinePage == OnlinePage.SteamInvite) pendingSteamJoin = null;
            onlinePage = page;
            if (page == OnlinePage.Host) hostOptions.BeginHost();
            onlineSelection = page == OnlinePage.Host ? hostOptions.Network : 0;
            OnlineError = onlineBrowserError = null;
            onlineRooms = new JArray();
            onlineBrowser.Reset();
            onlineClearFocus = true;
        }

        private void ReceiveOnlineRooms(JObject result)
        {
            if ((string)result["networkMode"] != hostOptions.NetworkMode) return;
            // Never replace the IMGUI control under a pending mouse release.
            // The next nonblocking poll can retrieve the same snapshot.
            if (Input.GetMouseButton(0) || Input.GetMouseButtonUp(0)) return;
            onlineRooms = result["rooms"] as JArray ?? new JArray();
            onlineBrowserError = (string)result["error"];
            onlineBrowser.Receive(clock.Elapsed.TotalSeconds, hostOptions.Steam, (bool?)result["searching"] == true, onlineRooms.Count);
        }

        private void RoomLine(Rect rect, string text, int size, Color color, bool bold = false, bool right = false, bool center = false)
        {
            if (onlineSingleLine == null)
                onlineSingleLine = new GUIStyle(onlineBodyStyle) { wordWrap=false, richText=false, clipping=TextClipping.Clip };
            var style = onlineSingleLine;
            style.normal.textColor = style.hover.textColor = color;
            style.alignment = center ? TextAnchor.MiddleCenter : right ? TextAnchor.MiddleRight : TextAnchor.MiddleLeft;
            style.fontStyle = bold ? FontStyle.Bold : FontStyle.Normal;
            style.fontSize = size;
            var content = new GUIContent(text ?? "");
            float width = style.CalcSize(content).x;
            if (width > rect.width) style.fontSize = Mathf.Max(12, Mathf.FloorToInt(size * rect.width / width));
            GUI.Label(rect, content, style);
        }

        private void DrawOnlineHeading(bool active)
        {
            var plan = OnlineStatus?["networkPlan"] as JObject;
            bool steam = active ? (string)plan?["mode"] == "steam" : hostOptions.Steam;
            string network = steam ? "Steam Internet" : "Local LAN";
            string title = onlinePage == OnlinePage.Rooms ? "Public rooms" : "Host a race";
            if (active)
            {
                string visibility = (string)OnlineStatus?["visibility"];
                title = (onlineRoomPublic ?? (visibility == "public")) ? "Public room" :
                    (onlineRoomPublic.HasValue || visibility == "private") ? "Private room" : "Online room";
                if (roomAuthenticator?.Watch != null) title = "Watching live";
            }
            bool lobby = active && onlineAttached && roomAuthenticator?.Watch == null;
            OnlinePanel(new Rect(64,40,1152,active ? (lobby ? 146 : 86) : 580));
            PanelTitle(new Rect(84,51,1112,52),title);
            if (active ? plan != null : onlinePage == OnlinePage.Rooms)
                RoomLine(new Rect(96,51,300,52),network,17,MenuPalette.Muted);
        }

        private bool PageButton(Rect rect, string text, bool enabled = true, bool compact = false)
        {
            bool before = GUI.enabled;
            GUI.enabled = before && enabled;
            bool pressed = OnlineButton(rect,text,enabled ? onlinePageIndex++ : -1,compact:compact);
            GUI.enabled = before;
            return pressed;
        }

        private void DrawOnlinePages()
        {
            onlinePageIndex = 0;
            OnlinePage page = onlinePage;
            if (page != OnlinePage.Home) DrawOnlineHeading(false);
            if (page == OnlinePage.Host && seasonPicker) { DrawSeasonPicker(); return; }
            if (page == OnlinePage.Host) DrawHostOptions();
            else if (page == OnlinePage.Rooms) DrawPublicRooms();
            else DrawOnlineHome();
            if (page != onlinePage) return;
            if (page == OnlinePage.Rooms && context.steamExpand && PageButton(new Rect(926,55,264,42),hostOptions.Steam ? "Switch to Local LAN" : "Switch to Steam"))
            {
                hostOptions.Choose(hostOptions.Steam ? OnlineHostOptions.Lan : OnlineHostOptions.Internet);
                OpenOnlinePage(page);
            }
            onlinePageButtons = Mathf.Max(1,onlinePageIndex);
            if (onlineSelection >= onlinePageButtons) onlineSelection = 0;
        }

        private void DrawOnlineHome()
        {
            bool reconnect = (bool?)OnlineStatus?["reconnectAvailable"] == true;
            int rows = 4 + (reconnect ? 1 : 0) + (context.steamExpand ? 1 : 0);
            float top = 320 - (98 + rows*46)*.5f;
            OnlinePanel(new Rect(364,top,552,98+rows*46));
            PanelTitle(new Rect(382,top+12,516,46),"Online");
            float y = top+70;
            if (PageButton(new Rect(382,y,516,44),"Browse public rooms")) OpenOnlinePage(OnlinePage.Rooms);
            if (PageButton(new Rect(382,y+46,516,44),"Host a race")) OpenOnlinePage(OnlinePage.Host);
            if (PageButton(new Rect(382,y+92,516,44),"Join with code")) OpenOnlinePage(OnlinePage.Code);
            y += 138;
            if (reconnect)
            {
                bool steam = (string)OnlineStatus["reconnectNetwork"] == "steam";
                if (PageButton(new Rect(382,y,516,44),steam ? "Reconnect on Steam" : "Reconnect on LAN"))
                {
                    OnlineError = null;
                    QueueOnline("reconnect",new JObject { ["name"]=context.displayName, ["seats"]=LocalSeatCount() });
                }
                y += 46;
            }
            if (context.steamExpand)
            {
                if (PageButton(new Rect(382,y,516,44),hostOptions.Steam ? "Switch to Local LAN" : "Switch to Steam"))
                    hostOptions.Choose(hostOptions.Steam ? OnlineHostOptions.Lan : OnlineHostOptions.Internet);
                y += 46;
            }
            if (PageButton(new Rect(382,y,516,44),"Back")) OnlineBack();
            onlineTip = onlineSelection == 0 ? (hostOptions.Steam ? "Browse public races on Steam." :
                context.steamExpand ? "Browse public races on your local network." : "Browse local races. Launch through Steam Play for Internet races.") :
                onlineSelection == 1 ? "Choose a network and who can join your race." :
                onlineSelection == 2 ? "Join a room using the host’s invitation code." :
                onlineSelection == rows-1 ? "Return to the main menu." :
                reconnect && onlineSelection == 3 ? "Return to your last room." :
                "Change the network used to browse and host races.";
        }

        private void SelectHostOption(int option)
        {
            hostOptions.Choose(option);
            onlineSelection = option;
            onlineClearFocus = true;
            OnlineError = null;
        }

        private void HostOption(Rect rect, string label, int option)
        {
            bool enabled = GUI.enabled;
            if (option == OnlineHostOptions.Internet && !hostOptions.SteamAvailable) GUI.enabled = false;
            if (OnlineButton(rect, label, option)) SelectHostOption(option);
            GUI.enabled = enabled;
            // The short rule marks the saved choice independently of keyboard focus.
            if (option == hostOptions.Network || option == hostOptions.Visibility)
                FillOnline(new Rect(rect.x + 14, rect.yMax + 2, 40, 2), RoomAccent);
        }

        private void DrawHostOptions()
        {
            onlineTip = "Use left and right to change the network or visibility. Add local drivers on the main menu.";
            var circuits = OnlineCircuits ?? new JArray();
            if (circuits.Count != 0 && !circuits.Any(c => (string)c["trackId"] == onlineSelectedTrackId))
                onlineSelectedTrackId = (string)(circuits.FirstOrDefault(c => string.Equals((string)c["name"],
                    "Monza", StringComparison.OrdinalIgnoreCase)) ?? circuits[0])["trackId"];

            RoomLine(new Rect(94,171,206,50),"Network",19,Color.white);
            HostOption(new Rect(310,171,428,50),"Steam Internet",OnlineHostOptions.Internet);
            HostOption(new Rect(758,171,428,50),"Local LAN",OnlineHostOptions.Lan);
            RoomLine(new Rect(312,231,874,33),!hostOptions.SteamAvailable ?
                "For Internet races, launch Circuit Super Expand from Steam Play." :
                hostOptions.Steam ? "Play over the Internet with other Steam players." :
                "Only drivers on your local network can connect.",18,onlineMutedStyle.normal.textColor);

            RoomLine(new Rect(94,272,206,50),"Visibility",19,Color.white);
            HostOption(new Rect(310,272,428,50),"Private",OnlineHostOptions.PrivateRoom);
            HostOption(new Rect(758,272,428,50),"Public",OnlineHostOptions.PublicRoom);
            string visibilityHelp = hostOptions.Public
                ? (hostOptions.Steam ? "Steam players can find and join your room in Browse public rooms." :
                    "Drivers on this LAN can find and join your room in Browse public rooms.")
                : (hostOptions.Steam ? "Unlisted. Share the room code or invite a Steam friend." :
                    "Unlisted. Share the room code with drivers on this LAN.");
            RoomLine(new Rect(312,332,874,33),visibilityHelp,18,onlineMutedStyle.normal.textColor);
            onlinePageIndex = OnlineHostOptions.PublicRoom + 1;
            FillOnline(new Rect(94,377,1092,1),MenuPalette.Rule);
            if (hostOptions.Steam)
            {
                RoomLine(new Rect(94,406,1078,36),"Hosting as   " + context.displayName,22,Color.white,true);
                GUI.Label(new Rect(94,457,1078,48),"Steam connects drivers to the race server on this PC. Set up the event once the room opens.",onlineMutedStyle);
            }
            else
            {
                GUI.Label(new Rect(94,397,384,33),"This PC's LAN address",onlineBodyStyle);
                OnlineField(new Rect(94,438,306,46),"CSE private address",ref onlineLanAddress,15,onlinePageIndex++);
                if (onlineLanAddresses.Length > 1 && PageButton(new Rect(410,438,138,46),"Next adapter",compact:true))
                {
                    onlineLanAddress = onlineLanAddresses[(Array.IndexOf(onlineLanAddresses,onlineLanAddress)+1)%onlineLanAddresses.Length];
                    GUI.FocusControl(null);
                }
                GUI.Label(new Rect(574,397,202,33),"UDP port",onlineBodyStyle);
                OnlineField(new Rect(574,438,160,46),"CSE private port",ref onlineHostPort,5,onlinePageIndex++);
                RoomLine(new Rect(778,397,401,32),"Hosting as",19,Color.white);
                RoomLine(new Rect(778,434,401,43),context.displayName,22,Color.white,true);
                GUI.Label(new Rect(94,494,1090,34),hostOptions.Public ?
                    "Use your active network adapter. Public discovery also uses UDP 39779 on this LAN." :
                    "Share the code after the room opens. Use the adapter on the same network as your guests.",onlineMutedStyle);
            }
            if (PageButton(new Rect(84,555,348,46),hostOptions.Public ? "Create public room" : "Create private room",circuits.Count>0))
                OnlineHost(onlineSelectedTrackId);
            if (PageButton(new Rect(446,555,272,46),"Load saved season",circuits.Count>0)) BrowseSeasons();
            if (PageButton(new Rect(732,555,128,46),"Back")) OnlineBack();
            if (circuits.Count == 0)
                GUI.Label(new Rect(872,555,324,50),OnlineCircuits==null?"Checking circuits…":"No compatible circuits installed.",onlineMutedStyle);
            else
                RoomLine(new Rect(872,555,314,46),(hostOptions.Steam ? "Steam Internet" : "Local LAN") +
                    (hostOptions.Public ? "    /    Public" : "    /    Private"),21,RoomAccent,true,true);
        }

        private static string PublicRoomIssue(JToken row, int seats)
        {
            return OnlineRoomBrowser.JoinIssue((string)row["reason"],(int)row["players"],(int)row["capacity"],seats);
        }

        private void FollowBrowserSelection(int seats)
        {
            if (onlineLastRows == onlineRooms && onlineLastSeats == seats && onlineLastPage == onlineBrowser.Page) return;
            onlineLastRows=onlineRooms;onlineLastPage=onlineBrowser.Page;onlineLastSeats=seats;
            var actions=new List<string>{"refresh"};
            foreach(var row in onlineRooms.Skip(onlineBrowser.First).Take(OnlineRoomBrowser.RowsPerPage))
                if(PublicRoomIssue(row,seats)==null) actions.Add((string)row["id"]);
            actions.Add("host");actions.Add("back");
            if(onlineBrowser.Pages>1){actions.Add("previous");actions.Add("next");}
            if(context.steamExpand)actions.Add("network");
            onlineSelection=onlineBrowser.FollowSelection(onlineSelection,actions.ToArray());
        }

        private static int LocalSeatCount() => Mathf.Max(1,LocalPlayerManager.States.Count(p=>p.Mode==LocalPlayerMode.Joined));

        private void DrawPublicRooms()
        {
            int seats=LocalSeatCount();
            FollowBrowserSelection(seats);
            bool enabled=GUI.enabled;
            GUI.enabled=enabled&&!onlineBrowser.Searching;
            if(PageButton(new Rect(84,556,180,46),"Refresh"))
            { onlineBrowser.Refresh(); OnlineError=onlineBrowserError=null; }
            GUI.enabled=enabled;
            int count=onlineRooms.Count;
            string status = onlineBrowser.Searching ? "Searching…" : count==1 ? "1 room" : count+" rooms";
            RoomLine(new Rect(94,145,1092,36),status+"     /     "+seats+(seats==1?" local driver":" local drivers"),18,Color.white);

            RoomLine(new Rect(94,201,304,32),"HOST",17,RoomAccent,true);
            RoomLine(new Rect(414,201,128,32),"DRIVERS",17,RoomAccent,true);
            RoomLine(new Rect(552,201,406,32),"EXPAND VERSION",17,RoomAccent,true);
            RoomLine(new Rect(993,201,197,32),"AVAILABILITY",17,RoomAccent,true);
            FillOnline(new Rect(82,235,1116,1.5f),MenuPalette.Rule);
            int first=onlineBrowser.First;
            for(int i=first;i<Math.Min(count,first+OnlineRoomBrowser.RowsPerPage);i++)
            {
                JToken row=onlineRooms[i];
                int players=(int)row["players"],capacity=(int)row["capacity"];
                string issue=PublicRoomIssue(row,seats);
                bool racing=(string)row["phase"]=="racing";
                float y=240+(i-first)*58;
                // One selectable row across all columns, including the host name.
                int index = onlinePageIndex;
                bool pressed = issue == null && PageButton(new Rect(80,y,1120,56),"");
                bool focus = issue == null && GUI.enabled && onlineSelection == index;
                Color text = focus ? MenuPalette.Ink : Color.white;
                Color detail = focus ? MenuPalette.Ink : MenuPalette.Muted;
                RoomLine(new Rect(94,y+2,304,28),(string)row["host"],19,text);
                string eventName=(string)row["event"];
                RoomLine(new Rect(94,y+28,304,24),racing ? (eventName==null?"In progress":"Live  ·  "+eventName) :
                    eventName??"Setting up…",16,detail);
                RoomLine(new Rect(414,y+3,124,51),players+" / "+capacity,18,text);
                RoomLine(new Rect(552,y+3,415,51),(string)row["version"],17,(string)row["reason"]=="version" ?
                    MenuPalette.Warning : text);
                RoomLine(new Rect(993,y+3,195,51),issue ?? (racing ? "Watch" : "Join room"),18,
                    issue!=null ? MenuPalette.Warning : text);
                if (pressed)
                {
                    OnlineError=null;
                    QueueOnline("join-public",new JObject { ["id"]=(string)row["id"], ["seats"]=seats,
                        ["networkMode"]=hostOptions.NetworkMode, ["name"]=context.displayName });
                }
            }
            if(count==0)
            {
                bool pending=onlineBrowser.Searching;
                RoomLine(new Rect(96,300,1030,46),pending?"Looking for public rooms…":
                    onlineBrowserError!=null?"Search unavailable":"No public rooms yet",26,Color.white,true);
                GUI.Label(new Rect(96,363,1030,72),pending?"You can go back while the search runs.":
                    onlineBrowserError!=null?"Refresh to try again, or go back to join by code.":
                    "Host a public race or use Join with code for an unlisted room.",onlineMutedStyle);
            }
            if(PageButton(new Rect(279,556,231,46),"Host a race")) OpenOnlinePage(OnlinePage.Host);
            if(PageButton(new Rect(526,556,146,46),"Back")) OnlineBack();
            if (onlineBrowser.Pages>1)
            {
                if(PageButton(new Rect(800,556,140,46),"Previous",compact:true)) onlineBrowser.Move(-1);
                RoomLine(new Rect(965,556,97,46),(onlineBrowser.Page+1)+" / "+onlineBrowser.Pages,18,Color.white);
                if(PageButton(new Rect(1076,556,120,46),"Next",compact:true)) onlineBrowser.Move(1);
            }
            onlineTip = onlineRooms.Any(r=>(string)r["reason"]=="content") ?
                "Check that your game version, circuits and handling settings match the host’s." :
                onlineRooms.Any(r=>(string)r["phase"]=="racing") ?
                "Follow cars live, take over an available AI car or join the next grid." :
                "Select a room to join. Add local drivers on the main menu.";
        }
    }
}
