using System;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperstars;
using CircuitSuperstars.ScenarioSetupUi;
using FireUI.Localization;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        // Native human selection, AI padding and team assignment all consume this pattern.
        private const string UnsupportedCarTag = "cse-no-circuit-ai";
        private static readonly HashSet<string> UnsupportedCars = new HashSet<string>(StringComparer.Ordinal)
        {
            "4x4-agitator", "60s-gp-osprey-winged", "80s-gp-hornet", "eurotruck-camione",
            "gt-hyper", "sprint-car-tubular", "stock-car", "superlights-feather",
            "trans-am-generic", "top-gear-vehicle-nugget", "top-gear-vehicle-pickup"
        };
        private static TagDescriptor unsupportedCarMarker;

        private static void RegisterCarMarker()
        {
            if (!unsupportedCarMarker)
            {
                unsupportedCarMarker = ScriptableObject.CreateInstance<TagDescriptor>();
                unsupportedCarMarker.name = UnsupportedCarTag;
                unsupportedCarMarker.hideFlags = HideFlags.HideAndDontSave;
            }
            foreach (var v in VehicleDescriptors.All)
                if (v && UnsupportedCars.Contains(v.name) && !(v.tags?.Contains(unsupportedCarMarker) ?? false))
                    v.tags = (v.tags ?? Array.Empty<TagDescriptor>()).Concat(new[]{unsupportedCarMarker}).ToArray();
        }

        private static TagPattern SupportedCars(TagPattern pattern)
        {
            RegisterCarMarker();
            if (pattern.disallowedTags?.Contains(UnsupportedCarTag) != true)
                pattern.disallowedTags = (pattern.disallowedTags ?? Array.Empty<string>()).Concat(new[]{UnsupportedCarTag}).ToArray();
            return pattern;
        }

        private static bool OnlineDesigner(NormalRaceScenarioDesigner d) =>
            instance != null && (instance.onlineAttached || instance.privateNativeDesigner == d);

        private static bool NeedsSupportedCars(bool online, int grid, int humans, IEnumerable<string> tracks) =>
            online || (grid > humans && tracks != null && tracks.Any(id => id != null && id.StartsWith("cse.", StringComparison.Ordinal)));

        private static bool SupportedClass(string tag) => string.IsNullOrEmpty(tag) ||
            VehicleDescriptors.All.Any(v => v && !UnsupportedCars.Contains(v.name) && v.TagsMatch(TagPattern.Require(tag)));

        private static void BindOnlineCars(NormalRaceScenarioDesigner d)
        {
            if (!OnlineDesigner(d)) return;
            var cfg = d.configuration;
            var classes = VehicleClassTagConfig.Instance.vehicleClassTags.Where(t => t && SupportedClass(t.name)).ToArray();
            int index = Array.FindIndex(classes,t => t.name == cfg.vehicleClassTagId);
            if (index < 0) d.configuration.vehicleClassTagId = null;
            d.vehicleClassChooser.SetChoices(classes.Length + 2,
                cfg.aiCopiesHumanVehicleChoice ? classes.Length + 1 : index < 0 ? classes.Length : index,
                i => {
                    d.configuration.vehicleClassTagId = i < classes.Length ? classes[i].name : null;
                    d.configuration.aiCopiesHumanVehicleChoice = i == classes.Length + 1;
                },
                i => i < classes.Length ? classes[i].displayName :
                    i == classes.Length ? GeneralLoc.Instance.any : GeneralLoc.Instance.dynamicVehicleClass);
        }

        private static bool AllowCircuitClass(NormalRaceScenarioDesigner d)
        {
            if (SupportedClass(d.configuration.vehicleClassTagId)) return true;
            var panels = NativeTrackPanels.GetValue(d) as TrackAndRouteSelectionPanel[];
            if (!NeedsSupportedCars(OnlineDesigner(d), d.configuration.numRacersToPadTo,
                ConnectedClient.CalcTotalNumPlayers(), panels?.Select(p => p?.Track?.name))) return true;
            teamNotice = "This class has no AI for custom circuits. Choose a different class or a stock circuit.";
            teamNoticeUntil = Time.realtimeSinceStartup + 8f;
            d.innerStack.TryPopElement();
            return false;
        }

        private static void CheckOnlineCars(RaceScenario scenario)
        {
            RegisterCarMarker();
            // A pre-beta save is still usable if its class already excludes every unsupported car.
            var choices = VehicleDescriptors.All.Where(v => v && v.TagsMatch(scenario.vehicleTagPattern)).ToArray();
            if (choices.Length == 0 || choices.Any(v => UnsupportedCars.Contains(v.name)))
                throw new InvalidOperationException("Choose a supported car class and recreate this online race setup.");
        }
    }
}
