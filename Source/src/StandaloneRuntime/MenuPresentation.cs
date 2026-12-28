using System;
using System.Linq;
using TMPro;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // IMGUI surfaces follow the Free Play panel, selector and bottom legend.
    // Native FireUI pages keep their own materials, fonts and input ownership.
    internal static class MenuPalette
    {
        internal static readonly Color Panel = new Color(.025f,.022f,.085f,.74f);
        internal static readonly Color Footer = new Color(.13f,.115f,.215f,.91f);
        internal static readonly Color Paper = new Color(.945f,.945f,.945f);
        internal static readonly Color Ink = new Color(.13f,.13f,.15f);
        internal static readonly Color Muted = new Color(.84f,.83f,.89f);
        internal static readonly Color Shade = new Color(.015f,.012f,.06f,.38f);
        internal static readonly Color Rule = new Color(1,1,1,.86f);
        internal static readonly Color Warning = new Color(1,.78f,.64f);
    }

    public sealed partial class StandalonePlugin
    {
        private GUISkin menuSkin;
        private Font menuFallback;
        private GUIStyle keyStyle, selectedKeyStyle;
        private string onlineTip;

        private Font FindMenuFont()
        {
            // A TMP atlas alone isn't a Font that IMGUI can render.
            var fonts = Resources.FindObjectsOfTypeAll<Font>();
            var medium = fonts.FirstOrDefault(f => f.name.StartsWith("Montserrat-Medium", StringComparison.OrdinalIgnoreCase));
            if (medium) return medium;
            foreach (var asset in Resources.FindObjectsOfTypeAll<TMP_FontAsset>())
                if (asset.name.StartsWith("Montserrat-Medium", StringComparison.OrdinalIgnoreCase) && asset.sourceFontFile)
                    return asset.sourceFontFile;
            var face = fonts.FirstOrDefault(f => f.name.StartsWith("Montserrat", StringComparison.OrdinalIgnoreCase)
                && f.name.IndexOf("Black", StringComparison.OrdinalIgnoreCase)<0 && f.name.IndexOf("Italic", StringComparison.OrdinalIgnoreCase)<0);
            if (face) return face;
            if (!menuFallback)
                menuFallback = Font.CreateDynamicFontFromOSFont(new[] { "Montserrat", "Segoe UI", "Arial" }, 18);
            return menuFallback;
        }

        private static void SetSurface(GUIStyle style, Texture2D texture, Color text)
        {
            foreach (var state in new[] { style.normal, style.hover, style.focused, style.active })
            {
                state.background = texture;
                state.textColor = text;
            }
        }

        private void PrepareOnlineStyles()
        {
            if (menuSkin && onlineFont && onlineSelectedStyle.normal.background && onlineCodeStyle.normal.background
                && menuSkin.verticalScrollbarThumb.normal.background) return;
            ReleaseOnlineTextures();
            onlineSingleLine = null;
            onlineFont = FindMenuFont();
            onlineHeadingStyle = OnlineLabel(22, Color.white, true);
            onlineHeadingStyle.alignment = TextAnchor.MiddleCenter;
            onlineBodyStyle = OnlineLabel(19, Color.white);
            onlineMutedStyle = OnlineLabel(17, MenuPalette.Muted);


            var paper = OnlineRoundedTexture(MenuPalette.Paper);
            var field = OnlineRoundedTexture(new Color(1,1,1,.13f));
            // Explicit focus keeps a parked mouse from painting a second selection.
            onlineButtonStyle = OnlineLabel(19, Color.white);
            onlineButtonStyle.wordWrap = false;
            onlineButtonStyle.padding = new RectOffset(14,14,0,0);
            onlineButtonStyle.border = new RectOffset(7,7,7,7);
            onlineSelectedStyle = new GUIStyle(onlineButtonStyle);
            SetSurface(onlineSelectedStyle, paper, MenuPalette.Ink);
            onlineCompactButtonStyle = new GUIStyle(onlineButtonStyle) { fontSize=17, padding=new RectOffset(9,9,0,0) };
            onlineCompactSelectedStyle = new GUIStyle(onlineSelectedStyle) { fontSize=17, padding=new RectOffset(9,9,0,0) };
            keyStyle = new GUIStyle(onlineCompactButtonStyle) { alignment=TextAnchor.MiddleCenter };
            SetSurface(keyStyle,field,Color.white);
            selectedKeyStyle = new GUIStyle(onlineCompactSelectedStyle) { alignment=TextAnchor.MiddleCenter };
            onlineCodeStyle = new GUIStyle(GUI.skin.textArea) {
                font=onlineFont, fontSize=18, richText=false, wordWrap=true, clipping=TextClipping.Clip,
                padding=new RectOffset(12,12,9,9), border=new RectOffset(7,7,7,7) };
            SetSurface(onlineCodeStyle,field,Color.white);

            // Scope all scrollbar parts to this menu. Never restyle the game's skin.
            menuSkin = Instantiate(GUI.skin);
            menuSkin.hideFlags = HideFlags.HideAndDontSave;
            var rail = new GUIStyle { name="verticalScrollbar", fixedWidth=14, border=new RectOffset(6,6,6,6), margin=new RectOffset(4,0,0,0) };
            SetSurface(rail,field,Color.white);
            var thumb = new GUIStyle(rail) { name="verticalScrollbarThumb", margin=new RectOffset() };
            SetSurface(thumb,paper,Color.white);
            menuSkin.verticalScrollbar = rail;
            menuSkin.verticalScrollbarThumb = thumb;
            menuSkin.verticalScrollbarUpButton = new GUIStyle { name="verticalScrollbarUpButton" };
            menuSkin.verticalScrollbarDownButton = new GUIStyle { name="verticalScrollbarDownButton" };
        }

        private GUIStyle OnlineLabel(int size, Color color, bool bold=false)
        {
            var style = new GUIStyle {
                font=onlineFont, fontSize=size, alignment=TextAnchor.MiddleLeft, richText=false,
                clipping=TextClipping.Clip, wordWrap=true, fontStyle=bold ? FontStyle.Bold : FontStyle.Normal };
            SetSurface(style,null,color);
            return style;
        }

        private Texture2D OnlineRoundedTexture(Color fill)
        {
            var texture = OwnOnlineTexture(16,16);
            texture.wrapMode = TextureWrapMode.Clamp;
            for (int y=0; y<16; y++)
            for (int x=0; x<16; x++)
            {
                float dx = Mathf.Max(0,Mathf.Abs(x-7.5f)-2);
                float dy = Mathf.Max(0,Mathf.Abs(y-7.5f)-2);
                var pixel = fill;
                pixel.a *= Mathf.Clamp01(6.5f-Mathf.Sqrt(dx*dx+dy*dy));
                texture.SetPixel(x,y,pixel);
            }
            texture.Apply();
            return texture;
        }

        private static void OnlinePanel(Rect rect)
        {
            if (Event.current.type == EventType.Repaint)
                GUI.DrawTexture(rect,Texture2D.whiteTexture,ScaleMode.StretchToFill,true,0,MenuPalette.Panel,0,18);
        }

        private void PanelTitle(Rect rect, string title)
        {
            GUI.Label(rect,title.ToUpperInvariant(),onlineHeadingStyle);
            FillOnline(new Rect(rect.x,rect.yMax,rect.width,1.5f),MenuPalette.Rule);
        }

        private void MenuLegend(float x, string key, string action, bool pad)
        {
            float width = pad ? 26 : 52;
            GUI.DrawTexture(new Rect(x,8,width,24),Texture2D.whiteTexture,ScaleMode.StretchToFill,true,0,MenuPalette.Paper,0,pad?12:5);
            RoomLine(new Rect(x,8,width,24),key,14,MenuPalette.Ink,true,center:true);
            RoomLine(new Rect(x+width+8,4,102,32),action,17,Color.white);
        }

        private void DrawMenuFooter(string tip, bool warning=false, string confirm="Confirm")
        {
            float width = Screen.width / GUI.matrix.m00, height = Screen.height / GUI.matrix.m11;
            float bottom = (720+height)*.5f;
            float y = bottom-82;
            FillOnline(new Rect(640-width*.5f,y,width,82),MenuPalette.Footer);
            FillOnline(new Rect(640-width*.5f,y+41,width,1.5f),MenuPalette.Rule);
            RoomLine(new Rect(30,y,1220,41),tip,17,warning ? MenuPalette.Warning : Color.white,center:true);
            bool pad = MenuPlayer?.controllers.GetLastActiveController()?.type == Rewired.ControllerType.Joystick;
            GUI.BeginGroup(new Rect(0,bottom-40,1280,40));
            MenuLegend(24,pad?"A":"Enter",confirm,pad);
            MenuLegend(192,pad?"B":"Esc","Back",pad);
            RoomLine(new Rect(835,4,421,32),onlineVersion,16,Color.white,right:true);
            GUI.EndGroup();
        }
    }
}
