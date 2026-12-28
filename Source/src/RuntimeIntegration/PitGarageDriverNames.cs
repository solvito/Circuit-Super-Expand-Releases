using System.Collections.Generic;
using System.Linq;
using CircuitSuperstars;
using UnityEngine;
using UnityEngine.Rendering;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed class PitGarageDriverNames : MonoBehaviour
    {
        private readonly Dictionary<int, TextMesh> signs = new Dictionary<int, TextMesh>();
        private readonly Dictionary<int, string> names = new Dictionary<int, string>();
        private Font font;
        private float nextRefresh;

        internal void Add(Transform garage, int stall, Vector3 anchor, int layer)
        {
            if (font == null) font = Resources.GetBuiltinResource<Font>("Arial.ttf");
            var sign = new GameObject("Pit driver name");
            sign.layer = layer;
            sign.transform.SetParent(garage, false);
            sign.transform.localPosition = anchor;
            var text = sign.AddComponent<TextMesh>();
            text.font = font;
            text.fontSize = 64;
            text.fontStyle = FontStyle.Bold;
            text.characterSize = .10f;
            text.anchor = TextAnchor.MiddleCenter;
            text.alignment = TextAlignment.Center;
            text.color = new Color(.97f, .95f, .87f);
            text.richText = false;
            text.text = "";
            var renderer = sign.GetComponent<MeshRenderer>() ?? sign.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = font.material;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            signs.Add(stall, text);
        }

        private void LateUpdate()
        {
            if (Time.unscaledTime < nextRefresh) return;
            nextRefresh = Time.unscaledTime + .5f;
            names.Clear();
            var race = RaceManager.Instance;
            if (race != null && race.gameObject.scene == gameObject.scene && race.RacerData != null)
            {
                // Native pit crews use the same zero-based start-position index.
                // Read it directly so names also appear in races with wear disabled.
                bool shared = CatalogueExperimentPlugin.UsesSharedRaceBoxes;
                bool teams = CatalogueExperimentPlugin.IsChampionship;
                foreach (var entry in race.RacerData.StartPositionIndices.OrderBy(e => CatalogueExperimentPlugin.PitSeat(e.Key, e.Value)))
                {
                    int seat = CatalogueExperimentPlugin.PitSeat(entry.Key, entry.Value);
                    if (seat >= 0) ReadName(entry.Key, shared ? RaceBalanceRules.BoxIndex(seat, teams, TrackFormat.ExpansionStartingGrid.Standard) : seat, shared);
                }
                var pits = PitManager.Instance;
                if (!shared && pits != null)
                    foreach (var entry in pits.PitCrewsByRacingTeamID)
                        if (entry.Value != null && entry.Value.gameObject.scene == gameObject.scene)
                            ReadName(entry.Key, entry.Value.pitBoxIndex);
            }
            foreach (var pair in signs)
            {
                names.TryGetValue(pair.Key, out var name);
                var text = pair.Value;
                name = name ?? "";
                if (text.text == name) continue;
                text.transform.localScale = Vector3.one;
                text.text = name;
                var size = text.GetComponent<MeshRenderer>().bounds.size;
                var width = new Vector2(size.x, size.z).magnitude;
                float shrink = Mathf.Max(width / 4.25f, size.y / .22f);
                if (shrink > 1) text.transform.localScale = Vector3.one / shrink;
            }
        }

        private void ReadName(RacingTeamID team, int stall, bool append = false)
        {
            if (!signs.ContainsKey(stall) || !RacingTeamConfigurationManager.TryGetPlayingConfig(team, out var config) ||
                config.racerName == null) return;
            var raw = config.racerName.Localize();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                var label = new string(raw.Where(c => !char.IsControl(c)).Take(64).ToArray()).Trim();
                names[stall] = append && names.TryGetValue(stall, out var first) ? first + " / " + label : label;
            }
        }
    }
}
