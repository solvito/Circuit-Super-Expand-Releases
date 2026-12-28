using CircuitSuperstars;
using Mirror;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // Reliable, cosmetic state changes only. No input/snapshot fields, clock
    // changes or physics callbacks. Never replay a toggle on its sender.
    internal struct HeadlightSwitch : NetworkMessage
    {
        internal uint Race, Car;
        internal byte Signal;

        internal static void RegisterCodec()
        {
            Writer<HeadlightSwitch>.write = (w, m) =>
            {
                w.WriteUInt32(m.Race);
                w.WriteUInt32(m.Car);
                w.WriteByte(m.Signal);
            };
            Reader<HeadlightSwitch>.read = r => new HeadlightSwitch
            {
                Race = r.ReadUInt32(), Car = r.ReadUInt32(), Signal = r.ReadByte()
            };
        }
    }

    public sealed partial class StandalonePlugin
    {
        internal static void ToggleHeadlights(RacingTeamID id)
        {
            if (instance == null || instance.vehicleLights == null || !instance.lightRace ||
                instance.lightRace != RaceManager.Instance ||
                !RacingTeamIDComponent.AutomobileRegistry.TryGetValue(id, out var car) || !car) return;
            byte signal = instance.vehicleLights.Toggle(car);
            if (IsNativePrivateSetup && NetworkClient.isConnected && !NetworkServer.active && car.netId != 0)
                NetworkClient.Send(new HeadlightSwitch { Race = instance.lightRace.netId, Car = car.netId, Signal = signal });
        }

        private void RelayHeadlights(NetworkConnection sender, HeadlightSwitch change)
        {
            if (!OwnsRaceCar(sender, change.Race, change.Car, out _)) return;
            foreach (var peer in NetworkServer.connections.Values)
                if (peer != null && peer != sender && peer.isReady && peer.isAuthenticated)
                    peer.Send(change);
        }

        private static bool OwnsRaceCar(NetworkConnection sender, uint raceId, uint carId, out RacingTeamID owner)
        {
            owner = default;
            var race = RaceManager.Instance;
            if (!IsPrivateLiveServer || !race || race.netId != raceId || carId == 0 ||
                !sender.isAuthenticated || !sender.isReady) return false;
            foreach (var client in ConnectedClient.Registry.Values)
            {
                if (!client || client.connectionToClient != sender) continue;
                foreach (var id in client.playerRacingTeamIDs)
                {
                    if (!RacingTeamIDComponent.AutomobileRegistry.TryGetValue(id, out var car) ||
                        !car || car.netId != carId) continue;
                    owner = id;
                    return true;
                }
            }
            return false;
        }

        private void ReceiveHeadlights(HeadlightSwitch change)
        {
            if (!lightRace || lightRace.netId != change.Race || vehicleLights == null) return;
            foreach (var car in RacingTeamIDComponent.AutomobileRegistry.Values)
                if (car && car.netId == change.Car)
                {
                    vehicleLights.SetRemote(car, change.Signal);
                    return;
                }
        }
    }
}
