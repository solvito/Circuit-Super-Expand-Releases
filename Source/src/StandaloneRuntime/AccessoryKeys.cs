using CircuitSuperstars;
using FireUI;
using FireUI.Localization;
using Rewired;
using TMPro;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // One shared physical keyboard, separate shortcuts for each joined seat.
    internal sealed class AccessoryKeys : MonoBehaviour
    {
        private const int Seats = 4, Actions = 4;
        private static readonly KeyCode[] Defaults = {
            KeyCode.C, KeyCode.L, KeyCode.H, KeyCode.Keypad4,
            KeyCode.Alpha1, KeyCode.Alpha2, KeyCode.Alpha3, 0,
            KeyCode.Alpha4, KeyCode.Alpha5, KeyCode.Alpha6, 0,
            KeyCode.Alpha7, KeyCode.Alpha8, KeyCode.Alpha9, 0
        };
        private static readonly string[] Names = { "Camera", "Headlights", "Horn", "PitLeft" };
        private static readonly KeyCode[] Keys = (KeyCode[])Defaults.Clone();
        internal static KeyCode Camera(int seat) => Keys[seat * Actions];
        internal static KeyCode Lights(int seat) => Keys[seat * Actions + 1];
        internal static KeyCode Horn(int seat) => Keys[seat * Actions + 2];
        internal static bool ProfileShortcut(Player owner)
        {
            if (Input.GetKeyDown(KeyCode.F2)) return true;
            if (owner==null) return false;
            foreach (var stick in owner.controllers.Joysticks)
                if (stick.GetTemplate<IGamepadTemplate>()?.leftStick?.press?.justPressed==true) return true;
            return false;
        }
        internal static bool Pit(int seat)
        {
            var key = Keys[seat * Actions + 3];
            return key != KeyCode.None && Input.GetKey(key);
        }
        private TextBinder[] caps;
        private TMP_Text[] captions;
        private int seat, pending = -1;

        // Keep the original Player 1 preferences intact.
        private static string Pref(int i) => "CSE.Key." + Names[i % Actions] +
            (i < Actions ? "" : ".P" + (i / Actions + 1));

        private static bool Available(KeyCode key, int slot)
        {
            if (!(key >= KeyCode.A && key <= KeyCode.Z || key >= KeyCode.Alpha0 && key <= KeyCode.Alpha9)
                && !(key >= KeyCode.Keypad0 && key <= KeyCode.Keypad9)
                || key == KeyCode.A || key == KeyCode.D) return false;
            for (int i = 0; i < Keys.Length; i++)
                if (i != slot && key == Keys[i]) return false;
            foreach (var player in ControllerAssignments.RewiredPlayers)
            {
                if (player == null || !player.controllers.hasKeyboard) continue;
                foreach (ControllerMap map in player.controllers.maps.GetMaps(player.controllers.Keyboard))
                    if (!SteeringFeature.FreeKey(map, key)) return false;
            }
            return true;
        }

        internal static void Load()
        {
            System.Array.Clear(Keys, 0, Keys.Length);
            // Reserve saved choices first, then defaults, then unoccupied keys.
            for (int i = 0; i < Keys.Length; i++)
            {
                var key = (KeyCode)PlayerPrefs.GetInt(Pref(i), 0);
                if (Available(key, i)) Keys[i] = key;
            }
            for (int i = 0; i < Keys.Length; i++)
                if (Keys[i] == KeyCode.None && Available(Defaults[i], i)) Keys[i] = Defaults[i];
            for (int i = 0; i < Keys.Length; i++)
            {
                if (Keys[i] != KeyCode.None || i % Actions >= 3) continue;
                for (var key = KeyCode.A; key <= KeyCode.Z; key++)
                    if (Available(key, i)) { Keys[i] = key; break; }
                if (Keys[i] != KeyCode.None) continue;
                for (var key = KeyCode.Alpha0; key <= KeyCode.Alpha9; key++)
                    if (Available(key, i)) { Keys[i] = key; break; }
            }
        }

        internal void Bind(TextBinder[] keycaps, TMP_Text[] labels)
        {
            caps = keycaps;
            captions = labels;
            Refresh();
        }

        private void Refresh()
        {
            for (int action = 0; action < 3; action++)
            {
                var key = Keys[seat * Actions + action];
                caps[action].SetText(key == KeyCode.None ? "-" : Keyboard.GetKeyName(key));
                captions[action].text = pending == action ? "Press a letter or number" :
                    "P" + (seat + 1) + " " + Names[action] + (action == 1 ? " On/Off" : "") + " (F" + (5 + action) + ")" +
                    (action == 0 ? "   F4: Next player" : "");
            }
            var pitKey = Keys[seat * Actions + 3];
            caps[3].SetText(pitKey == KeyCode.None ? "-" : Keyboard.GetKeyName(pitKey));
            captions[3].text = pending == 3 ? "Pit order" +
                (DrivingAccessories.CanClear(seat,pending) ? " · Key or Del to clear" : " · Press key") :
                "P" + (seat + 1) + " Pit order (F10)";
        }

        private void OnEnable() { pending = -1; if (caps != null) Refresh(); }

        private void Update()
        {
            if (!Input.anyKeyDown || !ReInput.isReady || caps == null) return;
            if (Input.GetKeyDown(KeyCode.F4))
            {
                seat = (seat + 1) % Seats;
                pending = -1;
                Refresh();
                return;
            }
            for (int action = 0; action < Actions; action++)
                if ((action < 3 || StandalonePlugin.EnhancedPits) && Input.GetKeyDown(action == 3 ? KeyCode.F10 : (KeyCode)((int)KeyCode.F5 + action)))
                {
                    pending = pending == action ? -1 : action;
                    Refresh();
                    return;
                }
            if (pending < 0) return;
            if (DrivingAccessories.CanClear(seat,pending) && Input.GetKeyDown(KeyCode.Delete))
            {
                int slot=seat*Actions+pending;
                Keys[slot]=KeyCode.None;
                PlayerPrefs.DeleteKey(Pref(slot));
                PlayerPrefs.Save();
                pending=-1;
                Refresh();
                return;
            }
            for (var key = KeyCode.Keypad0; key <= KeyCode.Keypad9; key++)
                if (Input.GetKeyDown(key)) { Assign(key); return; }
            for (var key = KeyCode.A; key <= KeyCode.Z; key++)
                if (Input.GetKeyDown(key)) { Assign(key); return; }
            for (var key = KeyCode.Alpha0; key <= KeyCode.Alpha9; key++)
                if (Input.GetKeyDown(key)) { Assign(key); return; }
        }

        private void Assign(KeyCode key)
        {
            int slot = seat * Actions + pending;
            if (!Available(key, slot))
            {
                captions[System.Math.Min(pending, 3)].text = "In use. Try another key";
                return;
            }
            Keys[slot] = key;
            PlayerPrefs.SetInt(Pref(slot), (int)key);
            PlayerPrefs.Save();
            pending = -1;
            Refresh();
        }
    }
}
