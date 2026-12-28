using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using CircuitSuperstars;
using FMOD;
using FMODUnity;
using Mirror;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal struct HornPress : NetworkMessage
    {
        internal uint Race, Car;
        internal bool Tune, Release, Renew, Reply;
        internal byte Pattern;
        internal static void RegisterCodec()
        {
            Writer<HornPress>.write = (w,m) =>
            {
                w.WriteUInt32(m.Race);
                w.WriteUInt32(m.Car);
                w.WriteByte((byte)((m.Tune ? 1 : 0) | (m.Release ? 2 : 0) | (m.Renew ? 4 : 0) | (m.Reply ? 8 : 0) | (m.Pattern << 4)));
            };
            Reader<HornPress>.read = r => {
                var press = new HornPress { Race=r.ReadUInt32(), Car=r.ReadUInt32() };
                var flags = r.ReadByte();
                press.Tune = (flags & 1) != 0;
                press.Release = (flags & 2) != 0;
                press.Renew = (flags & 4) != 0;
                press.Reply = (flags & 8) != 0;
                press.Pattern = (byte)(flags >> 4);
                return press;
            };
        }
    }

    public sealed partial class StandalonePlugin
    {
        private Sound twinHorn, musicalHorn;
        private readonly System.Random hornChoice = new System.Random();
        private struct HornVoice
        {
            internal Channel channel;
            internal AutomobilePipeline car;
            internal float gain;
            internal bool remote;
        }
        private readonly Dictionary<uint,HornVoice> hornChannels = new Dictionary<uint,HornVoice>(24);
        private float nextHornMix;
        private readonly Dictionary<uint,float> lastHonk = new Dictionary<uint,float>(24);
        private RaceManager hornRace;
        private struct HeldHorn
        {
            internal AutomobilePipeline car;
            internal HornPress press;
            internal HornHold hold;
            internal int frame;
        }
        private readonly HeldHorn[] heldHorns = new HeldHorn[4];
        private readonly List<uint> expiredHorns = new List<uint>(24);

        internal static void PrepareHorns()
        {
            if (instance == null || IsPrivateLiveServer || context == null || context.privateHeadlessClient ||
                context.aiBenchmarkMuted || !RuntimeManager.IsInitialized || instance.twinHorn.hasHandle()) return;
            try
            {
                instance.twinHorn = LoadHorn("twin");
                instance.musicalHorn = LoadHorn("cucaracha");
            }
            catch (Exception e)
            {
                instance.ReleaseHorns();
                instance.Logger.LogWarning("Horn audio unavailable: " + e.Message);
            }
        }

        internal static void EndRaceHorns()
        {
            if (instance != null && !IsPrivateLiveServer) instance.StopHorns();
        }

        private static Sound LoadHorn(string name)
        {
            using (var stream = typeof(StandalonePlugin).Assembly.GetManifestResourceStream("CircuitSuperExpand.Horns." + name + ".wav"))
            using (var buffer = new MemoryStream())
            {
                if (stream == null) throw new InvalidDataException(name);
                stream.CopyTo(buffer);
                var info = new CREATESOUNDEXINFO { cbsize = Marshal.SizeOf(typeof(CREATESOUNDEXINFO)), length = (uint)buffer.Length };
                var result = RuntimeManager.CoreSystem.createSound(buffer.ToArray(), MODE.OPENMEMORY | MODE._2D | MODE.LOOP_NORMAL, ref info, out var sound);
                if (result != RESULT.OK) throw new InvalidOperationException(result.ToString());
                // Inclusive PCM endpoints at 32 kHz. Loop only the steady
                // reeds of the twin horn; the musical horn repeats its phrase.
                if (name == "twin" && sound.setLoopPoints(3200, TIMEUNIT.PCM, 6399, TIMEUNIT.PCM) != RESULT.OK)
                {
                    sound.release();
                    throw new InvalidDataException("Cannot set horn loop points.");
                }
                return sound;
            }
        }

        private void StopHorns()
        {
            foreach (var voice in hornChannels.Values) voice.channel.stop();
            hornChannels.Clear();
            nextHornMix=0;
            Array.Clear(heldHorns, 0, heldHorns.Length);
            driverHorns.Clear();
            ResetHornReplies();
            lastHonk.Clear();
            hornRace = null;
        }

        private void ReleaseHorns()
        {
            StopHorns();
            if (twinHorn.hasHandle()) twinHorn.release();
            if (musicalHorn.hasHandle()) musicalHorn.release();
            twinHorn = musicalHorn = default;
        }

        private bool AllowHorn(RaceManager race, uint car, float interval)
        {
            if (!ReferenceEquals(hornRace,race))
            {
                StopHorns();
                hornRace = race;
            }
            float now = Time.realtimeSinceStartup;
            if (lastHonk.TryGetValue(car,out var previous) && now - previous < interval) return false;
            lastHonk[car] = now;
            return true;
        }

        internal static void HoldHorn(int seat, RacingTeamID id)
        {
            var race = RaceManager.Instance;
            if (instance == null || !race || !RacingTeamIDComponent.AutomobileRegistry.TryGetValue(id,out var car) ||
                !car || !car.isActiveAndEnabled) return;
            ref var held = ref instance.heldHorns[seat];
            if (held.car == car && ReferenceEquals(instance.hornRace,race))
            {
                held.frame = Time.frameCount;
                // Keep the seat latched after timeout until input actually ends.
                var action = held.hold.Update(Time.realtimeSinceStartup);
                if (action == HornHold.Action.Stop) instance.StopPress(held.press);
                else if (action == HornHold.Action.Renew && IsNativePrivateSetup)
                {
                    var refresh = held.press;
                    refresh.Renew = true;
                    SendHorn(refresh);
                }
                return;
            }
            if (!ReferenceEquals(held.car,null)) instance.ReleaseHeld(ref held);
            if (!HornPitch(id, car.netId, out var pitch) || !instance.AllowHorn(race, car.netId, .12f)) return;
            // Use a private RNG. Cosmetic input must never advance Unity's simulation RNG.
            bool tune = instance.hornChoice.Next(10) == 0;
            instance.DriverHornStarted(car.netId,tune,pitch,true);
            instance.PlayHorn(car, pitch, tune, 1f);
            held = new HeldHorn { car=car, frame=Time.frameCount, hold=new HornHold(Time.realtimeSinceStartup),
                press=new HornPress { Race=race.netId, Car=car.netId, Tune=tune } };
            SendHorn(held.press);
            if (context?.privateLive != true) instance.HearDriverHorn(id);
        }

        private static void SendHorn(HornPress press)
        {
            if (IsNativePrivateSetup && NetworkClient.isConnected && !NetworkServer.active && press.Car != 0)
                NetworkClient.Send(press);
        }

        // RaceUI reports held buttons in Update. Missing input in LateUpdate
        // also releases the horn on pause, controller loss or a finished race.
        private void UpdateHornReleases()
        {
            if ((replyCount > 0 || burstCount > 0) && DriversQuiet())
            {
                if (replyCount > 0) PlayDueHornReplies();
                if (burstCount > 0) ContinueHornBursts();
            }
            if (IsPrivateLiveServer) return;
            if (hornChannels.Count!=0) UpdateHornMix(Time.realtimeSinceStartup);
            if (ReferenceEquals(hornRace,null)) return;
            for (int i = 0; i < heldHorns.Length; i++)
            {
                ref var held = ref heldHorns[i];
                if (ReferenceEquals(held.car,null) || held.frame == Time.frameCount) continue;
                ReleaseHeld(ref held);
            }
            float now = Time.realtimeSinceStartup;
            expiredHorns.Clear();
            foreach (var pair in driverHorns)
                if (!pair.Value.released && now >= pair.Value.until) expiredHorns.Add(pair.Key);
            foreach (uint car in expiredHorns) FinishHorn(car);
        }

        private void ReleaseHeld(ref HeldHorn held)
        {
            if (!held.hold.stopped) StopPress(held.press);
            held = default;
        }

        private void StopPress(HornPress release)
        {
            release.Release = true;
            FinishHorn(release.Car);
            SendHorn(release);
        }

        private void FinishHorn(uint car)
        {
            DriverHornReleased(car);
            if (!hornChannels.TryGetValue(car,out var voice)) return;
            var channel=voice.channel;
            // Keep quick taps intact. A sustained tune stops on release.
            if (lastHonk.TryGetValue(car,out var start) && Time.realtimeSinceStartup - start >= .30f)
                channel.stop();
            else channel.setLoopCount(0);
        }

        private void RelayHorn(NetworkConnection sender, HornPress press)
        {
            if (press.Reply || !OwnsRaceCar(sender,press.Race,press.Car,out var owner) || !HornPitch(owner,press.Car,out var pitch) ||
                (!press.Release && !AllowHorn(RaceManager.Instance,press.Car,.08f))) return;
            if (press.Release) DriverHornReleased(press.Car);
            else if (press.Renew) DriverHornRenewed(press.Car);
            else DriverHornStarted(press.Car,press.Tune,pitch,false);
            foreach (var peer in NetworkServer.connections.Values)
                if (peer != null && peer != sender && peer.isReady && peer.isAuthenticated)
                    peer.Send(press);
            if (!press.Release && !press.Renew) HearDriverHorn(owner);
        }

        private void ReceiveHorn(HornPress press)
        {
            var race = RaceManager.Instance;
            if (!race || race.netId != press.Race || Application.isBatchMode) return;
            if (press.Release) { FinishHorn(press.Car); return; }
            foreach (var pair in RacingTeamIDComponent.AutomobileRegistry)
            {
                var car = pair.Value;
                if (!car || car.netId != press.Car || !HornPitch(pair.Key,press.Car,out var pitch)) continue;
                if (press.Reply)
                {
                    if (RacingTeamConfigurationManager.TryGetPlayingConfig(pair.Key,out var config) && config.isAITeam)
                        StartHornReply(car,pitch,.8f,press.Pattern,remote:true);
                    return;
                }
                // Late renewals cannot start a new press.
                if (press.Renew) DriverHornRenewed(press.Car);
                else if (AllowHorn(race,press.Car,.08f))
                {
                    DriverHornStarted(press.Car,press.Tune,pitch,false);
                    PlayHorn(car,pitch,press.Tune,1f,remote:true);
                }
                return;
            }
        }

        private static float EffectsGain()
        {
            // Core channels bypass Studio VCAs and the Studio master mute.
            if (!RuntimeManager.IsInitialized || RuntimeManager.StudioSystem.getBus("bus:/",out var master)!=RESULT.OK ||
                master.getMute(out var muted)!=RESULT.OK || master.getVolume(out var volume,out _)!=RESULT.OK) return 0;
            return DrivingAccessories.HornMix(volume,AppSettings.SFXVolumeIndex.Value,muted);
        }

        private static float DistanceGain(AutomobilePipeline car)
        {
            float distance=60f;
            foreach (var player in LocalPlayerManager.States)
                if (player?.Mode == LocalPlayerMode.Joined &&
                    RacingTeamIDComponent.AutomobileRegistry.TryGetValue(player.RacingTeamID,out var local) && local)
                    distance=Mathf.Min(distance,Vector3.Distance(car.transform.position,local.transform.position));
            return DrivingAccessories.HornDistanceGain(distance);
        }

        private void UpdateHornMix(float now)
        {
            if (now<nextHornMix) return;
            nextHornMix=now+.05f;
            float mix=EffectsGain();
            expiredHorns.Clear();
            foreach (var pair in hornChannels)
            {
                var voice=pair.Value;
                if (!voice.car || voice.channel.isPlaying(out bool playing)!=RESULT.OK || !playing ||
                    voice.channel.setVolume(mix*voice.gain*(voice.remote?DistanceGain(voice.car):1f))!=RESULT.OK)
                {
                    voice.channel.stop();
                    expiredHorns.Add(pair.Key);
                }
            }
            foreach (uint id in expiredHorns) hornChannels.Remove(id);
        }

        private void PlayHorn(AutomobilePipeline car, float pitch, bool tune, float gain, int loops = -1, bool remote=false)
        {
            var sound = tune ? musicalHorn : twinHorn;
            if (!sound.hasHandle() || !RuntimeManager.IsInitialized) return;
            float level=gain*EffectsGain()*(remote?DistanceGain(car):1f);
            if (hornChannels.TryGetValue(car.netId,out var previous)) previous.channel.stop();
            if (level<=0 && loops>=0) return;
            if (RuntimeManager.CoreSystem.playSound(sound,default(ChannelGroup),true,out var channel) != RESULT.OK) return;
            if (channel.setLoopCount(loops) != RESULT.OK || channel.setPitch(pitch) != RESULT.OK ||
                channel.setVolume(level) != RESULT.OK || channel.setPaused(false) != RESULT.OK)
            {
                channel.stop();
                return;
            }
            hornChannels[car.netId] = new HornVoice {channel=channel,car=car,gain=gain,remote=remote};
        }

        private static bool HornPitch(RacingTeamID id, uint car, out float pitch)
        {
            pitch = 0;
            if (!RacingTeamConfigurationManager.TryGetPlayingConfig(id,out var config)) return false;
            switch (config.vehicleDescriptorID)
            {
                case "gt-panther": pitch=1f; break;
                case "gt-hyper": pitch=1.04f; break;
                case "prototype-conquest": pitch=.97f; break;
                case "eurotruck-geiger": pitch=.71f; break;
                case "eurotruck-camione": pitch=.76f; break;
                case "4x4-agitator": pitch=.85f; break;
                case "50s-gt-brusso": pitch=1.08f; break;
                case "bambino-cup-bambino": pitch=1.18f; break;
                case "rally-vost": pitch=1.06f; break;
                case "stock-car": pitch=.92f; break;
                case "superlights-feather": pitch=1.13f; break;
                case "touring-road-rebel": pitch=1.02f; break;
                case "trans-am-generic": pitch=.94f; break;
                case "top-gear-vehicle-nugget": pitch=1.15f; break;
                case "top-gear-vehicle-pickup": pitch=.89f; break;
                default: return false;
            }
            // Same small per-car variation on every client, including identical models.
            pitch *= 1f + ((int)(car * 17u % 41u) - 20) * .001f;
            return true;
        }
    }
}
