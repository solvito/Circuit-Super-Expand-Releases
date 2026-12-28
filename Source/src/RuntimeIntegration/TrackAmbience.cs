using System;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperExpand.TrackFormat;
using FMOD;
using FMODUnity;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    internal sealed class TrackAmbience
    {
        private const string Environment = "event:/Environment/";
        private const string Crowd = "Crowds/Grandstand Crowd Sample";
        // The stock Copperwood pit loop plays prerecorded mechanical ambience even during solo laps.
        private const string PitCrowd = "Sugar Hill/Crowd Small";
        private const string WoodlandWind = "Copperwood/2D Layered Wind";
        private const string OpenWind = "Rennvoort/2D Layered Wind Strong";
        private const string TownWind = "Sugar Hill/2D Layered Wind";
        private const string Town = "Magdalena/Distant Town";
        private const string CoastalBirds = "Copperwood/Coastal Birds";
        private static readonly string[] DirtOvalLoops = { Crowd, "Copperwood/Forest Trees in Wind", TownWind, "Copperwood/Ocean Waves" };

        private readonly StudioEventEmitter[] inherited;
        private readonly List<(StudioEventEmitter Emitter, bool WasActive)> paused = new List<(StudioEventEmitter, bool)>();

        private TrackAmbience(StudioEventEmitter[] inherited) { this.inherited = inherited; }

        internal static TrackAmbience Build(Transform trackRoot, TrackData data, string circuitId,
            IEnumerable<PrimitivePlacement> stands, IEnumerable<StudioEventEmitter> stockEmitters)
        {
            if (!RuntimeManager.IsInitialized) return null;

            var (bed, landmark) = Soundscape(circuitId);
            var crowdCenters = CrowdCenters(stands);
            var pit = data.raceFeatures?.pitLane;
            var stalls = pit != null && pit.enabled ? pit.stalls : null;
            var paths = DirtOvalLoops.Append(bed);
            if (landmark != null) paths = paths.Append(landmark);
            if (stalls?.Length > 0) paths = paths.Append(PitCrowd);
            var references = new Dictionary<string, EventReference>(StringComparer.Ordinal);
            try
            {
                foreach (var path in paths.Distinct())
                {
                    var description = RuntimeManager.GetEventDescription(Environment + path);
                    if (description.getID(out var id) != RESULT.OK || id.IsNull)
                        throw new EventNotFoundException(Environment + path);
                    references.Add(path, new EventReference { Guid = id });
                }
            }
            catch (EventNotFoundException error)
            {
                FeatureLog.Source.LogWarning("Custom track ambience kept the stock emitters. " + error.Message);
                return null;
            }

            var stockIds = new HashSet<GUID>(DirtOvalLoops.Select(path => references[path].Guid));
            var result = new TrackAmbience(stockEmitters.Where(e => e != null && stockIds.Contains(e.EventReference.Guid)).ToArray());
            var root = new GameObject("Custom circuit ambience");
            root.transform.SetParent(trackRoot, false);
            AddEmitter(root.transform, bed, references[bed], Vector3.zero);
            if (landmark != null)
                AddEmitter(root.transform, landmark, references[landmark], LandmarkPosition(data, landmark));
            foreach (var center in crowdCenters)
            {
                var emitter = AddEmitter(root.transform, Crowd, references[Crowd], center + Vector3.up);
                emitter.Params = new[] { new ParamRef { Name = "Crowd Size", Value = 1f } };
            }
            if (stalls?.Length > 0)
            {
                var positions = stalls.Select(s => Position(s.position)).ToArray();
                var center = Average(positions);
                var emitter = AddEmitter(root.transform, PitCrowd, references[PitCrowd], center + 1.5f * Vector3.up);
                emitter.OverrideAttenuation = true;
                emitter.OverrideMinDistance = 5f;
                emitter.OverrideMaxDistance = Mathf.Clamp(positions.Max(p => Vector3.Distance(p, center)) + 15f, 35f, 80f);
            }
            return result;
        }

        internal void PauseInherited()
        {
            foreach (var emitter in inherited)
            {
                if (emitter == null || !emitter.enabled) continue;
                paused.Add((emitter, emitter.IsActive));
                emitter.Stop();
                emitter.enabled = false;
            }
        }

        internal void RestoreInherited()
        {
            foreach (var (emitter, wasActive) in paused)
            {
                if (emitter == null) continue;
                emitter.enabled = true;
                if (wasActive && !emitter.IsActive) emitter.Play();
            }
            paused.Clear();
        }

        private static StudioEventEmitter AddEmitter(Transform parent, string name, EventReference sound, Vector3 position)
        {
            var node = new GameObject("Ambience - " + name);
            node.transform.SetParent(parent, false);
            node.transform.localPosition = position;
            var emitter = node.AddComponent<StudioEventEmitter>();
            emitter.EventReference = sound;
            emitter.PlayEvent = EmitterGameEvent.ObjectEnable;
            emitter.StopEvent = EmitterGameEvent.ObjectDisable;
            emitter.AllowFadeout = false;
            return emitter;
        }

        private static (string Bed, string Landmark) Soundscape(string id)
        {
            if (AutumnGroundLayout.UsesStyle(id))
                return ("Buffalo Raceway/2D Autumn Wind", "Buffalo Raceway/Autumn Leaves");
            switch (id)
            {
                case "cse.monaco": return (TownWind, CoastalBirds);
                case "cse.barcelona":
                case "cse.phillip-island":
                case "cse.zandvoort": return (OpenWind, CoastalBirds);
                case "cse.silverstone": return (OpenWind, null);
                case "cse.indianapolis-road": return (TownWind, "Sugar Hill/City Birds");
                case "cse.jmg-faenza": return ("Magdalena/2D Layered Wind 2", Town);
                case "cse.interlagos": return ("Magdalena/2D Layered Wind 2", "Magdalena/Birds Tropical");
                case "cse.road-america":
                case "cse.watkins-glen": return ("Whistle Valley/Forest Soundscape", "Rennvoort/Forest Birds 3");
                case "cse.monza-2":
                case "cse.track.20b4c410cb60":
                case "cse.hungaroring": return (WoodlandWind, "Copperwood/Forest Birds 1");
                default: return (WoodlandWind, null);
            }
        }

        private static Vector3 LandmarkPosition(TrackData data, string landmark)
        {
            // Use the far side of the lap so 3D ambience has a distinct location away from the grid and pits.
            var anchor = Position(data.centreline[data.centreline.Length / 2]);
            if (landmark == Town || landmark == CoastalBirds)
            {
                var grid = Position(data.spawns[0].position);
                var away = new Vector3(anchor.x - grid.x, 0f, anchor.z - grid.z).normalized;
                return anchor + (data.roadWidth * .5f + 16f) * away + Vector3.up;
            }

            var props = data.features?.objects ?? Array.Empty<PrimitivePlacement>();
            var nearestTree = props.Where(p => NativePropCatalog.Find(p.kind)?.category == "Trees"
                || p.kind == "native-pine" || p.kind == "native-birch" || p.kind == "tree-pine" || p.kind == "tree-birch")
                .OrderBy(p => (Position(p.position) - anchor).sqrMagnitude).FirstOrDefault();
            return (nearestTree == null ? anchor : Position(nearestTree.position)) + Vector3.up;
        }

        private static Vector3[] CrowdCenters(IEnumerable<PrimitivePlacement> stands)
        {
            var remaining = stands.Select(p => Position(p.position)).ToList();
            var groups = new List<List<Vector3>>();
            // Neighbouring stands often form one grandstand out of several exported panels.
            while (remaining.Count != 0)
            {
                var group = new List<Vector3> { remaining[remaining.Count - 1] };
                remaining.RemoveAt(remaining.Count - 1);
                for (int member = 0; member < group.Count; member++)
                for (int candidate = remaining.Count - 1; candidate >= 0; candidate--)
                {
                    if ((remaining[candidate] - group[member]).sqrMagnitude > 144f) continue;
                    group.Add(remaining[candidate]);
                    remaining.RemoveAt(candidate);
                }
                groups.Add(group);
            }
            return groups.OrderByDescending(group => group.Count).Take(12).Select(Average).ToArray();
        }

        private static Vector3 Position(Point3 point) => new Vector3(point.x, point.y, point.z);
        private static Vector3 Average(ICollection<Vector3> points) => points.Aggregate(Vector3.zero, (sum, point) => sum + point) / points.Count;
    }
}
