using System;
using System.Text;
using Newtonsoft.Json;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // This whole byte array is covered by the existing room draft or start proof.
    // Keep the original Unity JSON intact so the native checksum can be verified.
    [Serializable]
    internal sealed class RaceSetupEnvelope
    {
        private const string Legacy="CSE-TEAMS-1\n", Current="CSE-RACE-2\n";
        public string nativeScenario;
        public ChampionshipTeams teamGrid;
        public DaySettings daylight;
        public bool enhancedPits;
        [JsonProperty(DefaultValueHandling=DefaultValueHandling.Ignore)]
        public bool season;
        [JsonProperty(NullValueHandling=NullValueHandling.Ignore)]
        public string resume;
        [JsonProperty(DefaultValueHandling=DefaultValueHandling.Ignore)]
        public int previewEvent;
        [JsonProperty(NullValueHandling=NullValueHandling.Ignore)]
        public SeasonLobbyRow[] board;

        internal static byte[] Pack(string native, ChampionshipTeams teams, DaySettings settings, bool enhanced = false, bool season = false, string resume = null, int previewEvent = 0, SeasonLobbyRow[] board = null)
        {
            var setup=new RaceSetupEnvelope {nativeScenario=native,teamGrid=teams,daylight=settings,enhancedPits=enhanced,season=season,resume=resume,previewEvent=previewEvent,board=board};
            return Encoding.UTF8.GetBytes(Current+JsonConvert.SerializeObject(setup));
        }

        internal static RaceSetupEnvelope Read(byte[] payload)
        {
            string text=new UTF8Encoding(false,true).GetString(payload);
            bool modern=text.StartsWith(Current,StringComparison.Ordinal);
            bool legacy=text.StartsWith(Legacy,StringComparison.Ordinal);
            var setup=modern || legacy
                ? JsonConvert.DeserializeObject<RaceSetupEnvelope>(text.Substring(modern?Current.Length:Legacy.Length))
                : new RaceSetupEnvelope {nativeScenario=text};
            if(string.IsNullOrEmpty(setup?.nativeScenario) || (legacy && setup.teamGrid==null))
                throw new FormatException("Incomplete race settings.");
            if(!modern) { setup.daylight=new DaySettings {mode=DayMode.Original}; setup.enhancedPits=false; }
            if(setup.daylight==null || !setup.daylight.Valid())
                throw new FormatException("Invalid daylight settings.");
            if (setup.resume != null && (!setup.season || !PrivateRoomTicket.IsHex(setup.resume,64)))
                throw new FormatException("Invalid online season reference.");
            if (setup.board!=null)
            {
                if (!setup.season || setup.previewEvent<1 || setup.previewEvent>=PrivateRaceSchedule.MaximumEvents)
                    throw new FormatException("Invalid standings preview.");
                SeasonLobbyRow.Validate(setup.board);
            }
            return setup;
        }
    }
}
