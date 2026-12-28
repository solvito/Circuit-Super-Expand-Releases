using System;
using System.Collections.Generic;
using CircuitSuperstars;
using Mirror;
using UnityEngine;

namespace CircuitSuperExpand.StandaloneRuntime
{
    public sealed partial class StandalonePlugin
    {
        private struct DriverHorn
        {
            internal float started, until, pitch;
            internal bool tune, released;
        }
        private readonly Dictionary<uint,DriverHorn> driverHorns = new Dictionary<uint,DriverHorn>(12);

        private void DriverHornStarted(uint car, bool tune, float pitch, bool local)
        {
            float now = Time.realtimeSinceStartup;
            // A new press replaces the previous sample on this car, even if
            // it interrupted a musical tap. A disconnected peer cannot block
            // replies indefinitely. Its lease matches remote audio playback.
            driverHorns[car] = new DriverHorn { started=now, tune=tune, pitch=pitch,
                until=local ? float.PositiveInfinity : HornHold.RemoteExpiry(now,now) };
        }

        private void DriverHornRenewed(uint car)
        {
            if (!driverHorns.TryGetValue(car,out var horn) || horn.released) return;
            horn.until = HornHold.RemoteExpiry(horn.started,Time.realtimeSinceStartup);
            driverHorns[car] = horn;
        }

        private void DriverHornReleased(uint car)
        {
            if (!driverHorns.TryGetValue(car,out var horn) || horn.released) return;
            float now = Time.realtimeSinceStartup;
            float elapsed = now - horn.started;
            horn.released = true;
            horn.until = now;
            // FinishHorn stops a hold immediately. A tap plays to the end
            // of the pitched sample, including the twin's 100 ms loop exits.
            if (elapsed < .30f)
            {
                float duration = horn.tune ? 3.58f : .39f;
                if (!horn.tune && elapsed * horn.pitch >= .2f)
                    duration += .1f * (float)Math.Floor((elapsed * horn.pitch - .1f) / .1f);
                horn.until = Math.Max(now,horn.started + duration / horn.pitch);
            }
            driverHorns[car] = horn;
        }

        private bool DriversQuiet()
        {
            float now = Time.realtimeSinceStartup;
            foreach (var pair in driverHorns)
                if (now < pair.Value.until + 1f) return false;
            return true;
        }

        // Only a local human press or an admitted driver's start message
        // enters this path. Holds, releases and AI replies are never inputs.
        private struct HeardPresses
        {
            internal int count;
            internal float previous, twoBack, threeBack, fourBack, fiveBack;
            internal int Add(float now)
            {
                int level = count >= 5 && now - fiveBack <= 5f ? 2 :
                    count >= 2 && now - twoBack <= 3f ? 1 : 0;
                fiveBack = fourBack;
                fourBack = threeBack;
                threeBack = twoBack;
                twoBack = previous;
                previous = now;
                count = Math.Min(5, count + 1);
                return level;
            }
        }

        private struct HornReply
        {
            internal RacingTeamID team;
            internal uint car;
            internal float distanceSquared;
        }

        private const float HearingRange = 35f;
        private readonly Dictionary<ulong,HeardPresses> heard = new Dictionary<ulong,HeardPresses>(144);
        private readonly HornReply[] replies = new HornReply[4];
        private int replyCount, nextReply;
        private float replyAt, quietUntil;
        private bool longReply;
        private const byte LongBlast = 5;

        private struct Burst
        {
            internal AutomobilePipeline car;
            internal float pitch, gain, due;
            internal bool remote;
            internal int remaining;
        }
        private readonly Burst[] bursts = new Burst[4];
        private int burstCount;

        private void ResetHornReplies()
        {
            heard.Clear();
            replyCount = nextReply = 0;
            longReply = false;
            Array.Clear(bursts,0,bursts.Length);
            burstCount = 0;
            quietUntil = 0;
        }

        private void HearDriverHorn(RacingTeamID driver)
        {
            float now = Time.time;
            if ((longReply && (replyCount != 0 || now < quietUntil)) || !hornRace ||
                !RacingTeamConfigurationManager.TryGetPlayingConfig(driver,out var source) || source.isAITeam ||
                !RacingTeamIDComponent.AutomobileRegistry.TryGetValue(driver,out var car) || !car) return;
            var origin = car.transform.position;
            bool canStart = now >= quietUntil && replyCount == 0;
            HornReply closest = default;
            bool escalate = false;
            foreach (var pair in RacingTeamIDComponent.AutomobileRegistry)
            {
                var other = pair.Value;
                if (!other || other == car || !other.isActiveAndEnabled) continue;
                float distance = (other.transform.position - origin).sqrMagnitude;
                if (distance > HearingRange * HearingRange ||
                    !RacingTeamConfigurationManager.TryGetPlayingConfig(pair.Key,out var config) || !config.isAITeam ||
                    !HornPitch(pair.Key, other.netId, out _)) continue;
                ulong key = ((ulong)car.netId << 32) | other.netId;
                heard.TryGetValue(key,out var history);
                int level = history.Add(now);
                heard[key] = history;
                if (level == 2 && (!escalate || distance < closest.distanceSquared))
                {
                    escalate = true;
                    closest = new HornReply { team=pair.Key, car=other.netId, distanceSquared=distance };
                }
                if (level == 0 || !canStart) continue;
                int index = replyCount;
                while (index > 0 && distance < replies[index - 1].distanceSquared)
                {
                    if (index < replies.Length) replies[index] = replies[index - 1];
                    index--;
                }
                if (index >= replies.Length) continue;
                replies[index] = new HornReply { team=pair.Key, car=other.netId, distanceSquared=distance };
                replyCount = Math.Min(replyCount + 1, replies.Length);
            }
            if (escalate)
            {
                replies[0] = closest;
                replyCount = 1;
                heard.Clear();
            }
            else if (!canStart || replyCount == 0) return;
            longReply = escalate;
            nextReply = 0;
            replyAt = now;
        }

        private void PlayDueHornReplies()
        {
            if (!hornRace || hornRace != RaceManager.Instance || (context?.privateLive == true && !IsPrivateLiveServer))
            {
                ResetHornReplies();
                return;
            }
            if (Time.time < replyAt) return;
            if (nextReply == 0) quietUntil = Time.time + 8f;
            var reply = replies[nextReply++];
            if (nextReply >= replyCount) replyCount = 0;
            replyAt = Time.time + .18f;
            if (!RacingTeamIDComponent.AutomobileRegistry.TryGetValue(reply.team,out var car) ||
                !car || !car.isActiveAndEnabled || car.netId != reply.car ||
                !RacingTeamConfigurationManager.TryGetPlayingConfig(reply.team,out var config) || !config.isAITeam ||
                !HornPitch(reply.team,reply.car,out var pitch)) return;
            // Send the selected pattern once per car. Peers play the same
            // rhythm locally without sending packets for individual notes.
            int roll = hornChoice.Next(5);
            byte pattern = longReply ? LongBlast : (byte)(roll == 0 ? 2 : roll == 4 ? 4 : 3);
            if (!IsPrivateLiveServer)
            {
                StartHornReply(car,pitch,.64f,pattern);
                return;
            }
            // Include the caller's connection. The dedicated server owns the
            // selection and timing but never runs an audio mixer for replies.
            var press = new HornPress { Race=hornRace.netId, Car=reply.car, Reply=true, Pattern=pattern };
            foreach (var peer in NetworkServer.connections.Values)
                if (peer != null && peer.isReady && peer.isAuthenticated) peer.Send(press);
        }

        private void StartHornReply(AutomobilePipeline car, float pitch, float gain, byte pattern, bool remote=false)
        {
            if (pattern == LongBlast)
            {
                Array.Clear(bursts,0,bursts.Length);
                burstCount = 0;
            }
            if (pattern < 2 || pattern > LongBlast || burstCount >= bursts.Length) return;
            // Even a server reply already in transit must wait if another
            // local horn starts before the packet arrives.
            bursts[burstCount++] = new Burst { car=car, pitch=pitch, gain=gain, remote=remote,
                due=Time.time, remaining=pattern };
        }

        private void ContinueHornBursts()
        {
            float now = Time.time;
            for (int i = burstCount-1; i >= 0; i--)
            {
                ref var burst = ref bursts[i];
                if (burst.car && burst.car.isActiveAndEnabled)
                {
                    if (now < burst.due) continue;
                    if (burst.remaining == LongBlast)
                    {
                        // 250 ms audible body plus finite 100 ms sustain loops.
                        int loops = (int)Math.Round((3f * burst.pitch - .25f) / .1f);
                        PlayHorn(burst.car,(.25f + .1f * loops) / 3f,false,burst.gain,loops,burst.remote);
                    }
                    else
                    {
                        PlayHorn(burst.car,burst.pitch,false,burst.gain,0,burst.remote);
                        burst.due = now+.47f;
                        if (--burst.remaining > 0) continue;
                    }
                }
                bursts[i] = bursts[--burstCount];
                bursts[burstCount] = default;
            }
        }
    }
}
