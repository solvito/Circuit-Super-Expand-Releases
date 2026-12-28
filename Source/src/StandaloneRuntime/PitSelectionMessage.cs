using Mirror;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal struct PitSelection : NetworkMessage
    {
        internal uint Race, Car, Visit;
        internal byte Plan, Phase;
        internal const byte Released = 254, Edit = 255;

        internal static PitSelection Snapshot(uint race, uint car, PitService stop) =>
            new PitSelection { Race = race, Car = car, Visit = stop.Visit,
                Plan = stop.LockedPlan.Encode(), Phase = stop.Locked ? (byte)stop.Stage : Released };

        internal static void RegisterCodec()
        {
            Writer<PitSelection>.write = (w, m) => {
                w.WriteUInt32(m.Race); w.WriteUInt32(m.Car); w.WriteUInt32(m.Visit);
                w.WriteByte(m.Plan); w.WriteByte(m.Phase);
            };
            Reader<PitSelection>.read = r => new PitSelection {
                Race = r.ReadUInt32(), Car = r.ReadUInt32(), Visit = r.ReadUInt32(),
                Plan = r.ReadByte(), Phase = r.ReadByte()
            };
        }
    }
}
