using System;
using CircuitSuperstars;
using CircuitSuperstars.TrackData;
using UnityEngine;
using UnityEngine.Rendering;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private RaceManager daylightRace;
        private RaceDaylightView daylightView;
        private bool measureLightTransition;
        private DaySettings roomDay;
        private ulong roomDayFront,roomDayBack;

        private void UpdateDaylight()
        {
            bool gridTest = IsOriginalGridProbe && context.mode == "admission-client";
            if (!dayMenuInstalled && !gridTest) return;
            var race=RaceManager.Instance;
            if (!race || !ReferenceEquals(daylightRace,race))
            {
                daylightView?.Restore();
                daylightView=null;
                daylightRace=null;
            }
            if(!race || race.EndCondition==null) return;
            try
            {
                if(ReferenceEquals(daylightRace,null))
                {
                    var state=GameStateManager.Instance;
                    var scenario=state?.ChosenRaceScenario;
                    if(scenario==null) return;
                    var settings=gridTest ? new DaySettings {mode=DayMode.Night} : localDay;
                    // An interactive local lighting test must not rewrite the driver's time settings.
                    bool localTest=context.mode=="local" && context.profileId=="ai-benchmark" &&
                        !onlineAttached && !context.privateNativeSetup;
                    string transition=localTest?Environment.GetEnvironmentVariable("CSE_TEST_LIGHT_TRANSITION"):null;
                    measureLightTransition=transition=="sunset" || transition=="sunrise";
                    if(localTest && Environment.GetEnvironmentVariable("CSE_TEST_FULL_NIGHT")=="1")
                        settings=new DaySettings {mode=DayMode.Night};
                    if(measureLightTransition)
                        settings=DaySettings.Preview(transition=="sunrise");
                    if(transition=="sundown60")
                    {
                        settings=new DaySettings {mode=DayMode.Cycle,speed=60,latest=DaySettings.NextNoon};
                        settings.SelectStart(DayStart.Sundown);
                        measureLightTransition=true;
                    }
                    if(localTest && Environment.GetEnvironmentVariable("CSE_TEST_FIXED_NOON")=="1")
                    {
                        settings=new DaySettings {mode=DayMode.Fixed,start=720,specificTime=true};
                        measureLightTransition=false;
                    }
                    if(onlineAttached || context.privateNativeSetup)
                    {
                        if(roomDay==null || roomDayFront!=scenario.id.front || roomDayBack!=scenario.id.back) return;
                        settings=roomDay;
                    }
                    daylightRace=race;
                    if(settings.mode==DayMode.Original) return;
                    int laps=(race.EndCondition as LapRaceEndCondition)?.TotalLaps ?? 0;
                    float seconds=(race.EndCondition as TimedEndCondition)?.DurationSeconds ?? 0;
                    ulong bits=scenario.id.front^scenario.id.back;
                    uint seed=unchecked((uint)(bits^(bits>>32)));
                    if(!onlineAttached && !context.privateNativeSetup &&
                        scenario.statsAndRewardsMode==RaceScenarioStatsAndRewardsMode.GrandPrix)
                        seed^=grandPrixDaySeed;
                    var plan=settings.Resolve(seed,state.IndexInRaceScenario,laps,seconds);
                    daylightView=new RaceDaylightView(plan,laps,seconds,state.ActiveTrackDescriptorID);
                    Logger.LogInfo("Daylight: "+state.ActiveTrackDescriptorID+" round "+state.IndexInRaceScenario+
                        " / "+settings.mode+" / "+DayTime(plan.Start)+" to "+DayTime(plan.End)+
                        " / speed "+plan.Rate+" / sun="+daylightView.HasSun);
                }
                daylightView?.Tick(race);
            }
            catch(Exception e)
            {
                daylightRace=race;
                daylightView?.Restore();
                daylightView=null;
                Logger.LogWarning("Daylight unavailable for this race: "+e.Message);
            }
        }

        private void ReleaseDaylight()
        {
            ReleaseVehicleLights();
            daylightView?.Restore();
            daylightView=null;
            daylightRace=null;
            CloseDayMenu();
        }
    }

    // Presentation only. Cache the scene's sun, grade and exterior materials once.
    // No camera changes, shadow-map resizing, reflection capture or GI rebuild.
    internal sealed class RaceDaylightView
    {
        private readonly DayPlan plan;
        private readonly string track;
        private readonly int laps;
        private readonly float duration;
        private readonly Light sun;
        private readonly Material horizon,exterior;
        private readonly Color exteriorDay;
        private float exteriorFade;
        private readonly bool litPainting;
        private readonly Color sunColor,sky,equator,ground,fog,panorama;
        private readonly Quaternion rotation;
        private readonly float intensity,strength,ambient,reflection;
        private readonly AmbientMode ambientMode;
        private readonly int scene;
        private float lastMinutes=-1,progress,nextSample,lastSeconds;
        private bool ran;
        internal bool HasSun => sun!=null;
        internal float Minutes => lastMinutes;

        internal RaceDaylightView(DayPlan plan,int laps,float duration,string track)
        {
            this.track=track;
            this.plan=plan;
            this.laps=laps;
            this.duration=duration;
            scene=UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle;
            sun=RenderSettings.sun;
            if (!sun || !sun.isActiveAndEnabled || sun.type!=LightType.Directional)
            {
                sun=null;
                foreach(var light in UnityEngine.Object.FindObjectsOfType<Light>())
                    if(light.isActiveAndEnabled && light.type==LightType.Directional &&
                        (!sun || light.intensity>sun.intensity)) sun=light;
            }
            if(sun)
            {
                sunColor=sun.color; intensity=sun.intensity; strength=sun.shadowStrength;
                rotation=sun.transform.rotation;
            }
            var dome=GameObject.Find("Distant landscape and cloudy sky");
            if(dome) horizon=dome.GetComponent<MeshRenderer>()?.sharedMaterial;
            if(horizon)
            {
                panorama=horizon.GetColor("_BaseColor");
                litPainting=horizon.GetTag("CSEPaintedSky", false, "")=="Lit";
                // Unpainted circuits can share this renderer's material with the road apron.
                var field=dome.transform.parent?.Find("Distant grass continuation");
                var paint=field ? field.GetComponent<MeshRenderer>()?.sharedMaterial : null;
                if(paint && paint.GetTag("CSEMiddleDistance", false, "")=="Exterior")
                {
                    exterior=paint;
                    exteriorDay=paint.GetColor("_BaseColor");
                }
            }
            ambientMode=RenderSettings.ambientMode;
            sky=RenderSettings.ambientSkyColor;
            equator=RenderSettings.ambientEquatorColor;
            ground=RenderSettings.ambientGroundColor;
            ambient=RenderSettings.ambientIntensity;
            reflection=RenderSettings.reflectionIntensity;
            fog=RenderSettings.fogColor;
        }

        internal void Restore()
        {
            Shader.SetGlobalFloat("_CSETrackLightPower",0);
            if(sun)
            {
                sun.transform.rotation=rotation;
                sun.color=sunColor;
                sun.intensity=intensity;
                sun.shadowStrength=strength;
            }
            if(horizon) horizon.SetColor("_BaseColor",panorama);
            if(exterior) exterior.SetColor("_BaseColor",exteriorDay);
            exteriorFade=0;
            if(UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle!=scene) return;
            RenderSettings.ambientSkyColor=sky;
            RenderSettings.ambientEquatorColor=equator;
            RenderSettings.ambientGroundColor=ground;
            RenderSettings.ambientIntensity=ambient;
            RenderSettings.reflectionIntensity=reflection;
            RenderSettings.fogColor=fog;
        }

        internal void Tick(RaceManager race)
        {
            if(!plan.ByProgress && plan.Rate==0 && lastMinutes>=0) return;
            var stage=race.LocalStageId;
            if(stage==RaceStageID.Replay) return;
            if(stage==RaceStageID.Countdown || stage==RaceStageID.RaceOpening)
            {
                if(ran) { progress=0; lastSeconds=0; nextSample=0; ran=false; }
            }
            else if(stage==RaceStageID.Racing || stage==RaceStageID.RaceFinalizing)
            {
                float seconds=race.TimeSinceRaceStart;
                if(seconds<nextSample && seconds>=lastSeconds-.5f) return;
                if(seconds<lastSeconds-.5f) progress=0;
                nextSample=seconds+.05f;
                ran=true;
                lastSeconds=seconds;
                if(plan.ByProgress)
                {
                    float fraction=duration>0 ? seconds/duration : LeaderFraction();
                    if(!float.IsNaN(fraction)) progress=Mathf.Clamp01(Mathf.Max(progress,fraction));
                }
            }
            float minutes=plan.Minutes(lastSeconds,progress);
            if(Mathf.Abs(minutes-lastMinutes)<.025f) return;
            lastMinutes=minutes;
            Grade(minutes);
        }

        private float LeaderFraction()
        {
            var p=RacerProgressManager.Instance;
            var gates=DynamicTrackData.Checkpoints;
            if(!p || laps<=0 || gates==null || gates.Length==0) return 0;
            int count=Math.Min(p.lapAdjustedCheckpoints.Count,p.timesOnProgressPath.Count);
            float best=0;
            for(int i=0;i<count;i++)
            {
                int index=p.lapAdjustedCheckpoints[i];
                if(index<0) continue;
                var last=gates[index%gates.Length];
                var next=gates[(index%gates.Length+1)%gates.Length];
                if(last==null || next==null || gates[0]==null) continue;
                float lap=DayPlan.Laps(index,gates.Length,gates[0].TimeOnProgressPath,
                    last.TimeOnProgressPath,next.TimeOnProgressPath,p.timesOnProgressPath[i].clampedTime);
                best=Mathf.Max(best,lap);
            }
            return best/laps;
        }

        // The noon scene is the art reference. Move relative to the authored azimuth,
        // independent of camera yaw. Keep a floor on elevation and indirect light.
        private void Grade(float minute)
        {
            float hour=minute%1440f/60f;
            float night=DayPlan.FloodlightPower(minute);
            float environment=DayPlan.EnvironmentFade(track,night);
            Shader.SetGlobalFloat("_CSETrackLightPower",night);
            float morning=1-Mathf.SmoothStep(0,1,Mathf.InverseLerp(6,11,hour));
            float evening=Mathf.SmoothStep(0,1,Mathf.InverseLerp(14,19,hour));
            float blue=Mathf.SmoothStep(0,1,Mathf.InverseLerp(19,20,hour));
            float low=morning+evening;
            Color direct=Color.Lerp(Color.white,new Color(1,.79f,.61f),morning);
            direct=Color.Lerp(direct,new Color(1,.68f,.42f),evening);
            direct=Color.Lerp(direct,new Color(.76f,.76f,1),blue);
            Color fill=Color.Lerp(Color.white,new Color(.89f,.89f,1),low);
            fill=Color.Lerp(fill,new Color(.72f,.76f,.98f),blue);
            Color haze=Color.Lerp(Color.white,new Color(1.14f,.89f,.79f),morning);
            haze=Color.Lerp(haze,new Color(1.22f,.78f,.60f),evening);
            haze=Color.Lerp(haze,new Color(.63f,.57f,.85f),blue);
            // A cool, high moon keeps cars readable between pools of warm light.
            // Both ends of the clock converge on the same grade before midnight.
            direct=Color.Lerp(direct,new Color(.58f,.71f,1f),night);
            fill=Color.Lerp(fill,new Color(.033f,.055f,.105f),environment);
            haze=Color.Lerp(haze,new Color(.024f,.045f,.12f),environment);
            if(sun)
            {
                float swing=hour<12 ? (hour-12)/6 : (hour-12)/8;
                var angles=rotation.eulerAngles;
                float noon=Mathf.DeltaAngle(0,angles.x);
                float altitude=Mathf.Lerp(noon,21,low);
                altitude=Mathf.Lerp(altitude,15,blue);
                sun.transform.rotation=Quaternion.Euler(Mathf.Lerp(altitude,52,night),
                    angles.y+Mathf.Lerp(82*swing,0,night),angles.z);
                sun.color=sunColor*direct;
                sun.intensity=intensity*Mathf.Lerp(1-.22f*low-.37f*blue,DayPlan.NightKey(track),night);
                sun.shadowStrength=strength*Mathf.Lerp(1-.21f*low-.38f*blue,.24f,night);
            }
            // Publish the current key light alongside the lamp fade. This
            // avoids reading a previous camera's URP globals at the night grid.
            Color key=sun ? sun.color : Color.black;
            if(QualitySettings.activeColorSpace==ColorSpace.Linear) key=key.linear;
            Shader.SetGlobalVector("_CSETrackKeyLight",key*(sun?sun.intensity:0f));
            RenderSettings.reflectionIntensity=reflection*Mathf.Lerp(1,.11f,environment);
            if(ambientMode==AmbientMode.Skybox) RenderSettings.ambientIntensity=ambient*Mathf.Lerp(1-.10f*low-.14f*blue,.043f,environment);
            else
            {
                RenderSettings.ambientSkyColor=sky*fill;
                if(ambientMode==AmbientMode.Trilight)
                {
                    RenderSettings.ambientEquatorColor=equator*haze;
                    RenderSettings.ambientGroundColor=ground*fill;
                }
            }
            if(RenderSettings.fog) RenderSettings.fogColor=fog*haze;
            // A lit painting already receives the changing sun and moon. Avoid
            // applying the full night darkening a second time to the distant sky.
            if(horizon)
            {
                var tint=litPainting ? Color.Lerp(haze,new Color(.63f,.77f,1.05f),environment) : haze;
                horizon.SetColor("_BaseColor",panorama*tint);
            }
            // This single-colour mesh receives moonlight but sits beyond the floodlit
            // apron. Fade it with the sky even on circuits without any lamp banks.
            if(exterior && exteriorFade!=environment)
            {
                var tint=Color.Lerp(Color.white,new Color(.31f,.42f,.67f),environment);
                exterior.SetColor("_BaseColor",exteriorDay*tint);
                exteriorFade=environment;
            }
        }
    }
}
