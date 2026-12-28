using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace CircuitSuperExpand.AI
{
    internal sealed class MeasuredDifficultyLap
    {
        public string track {get;set;}
        public string content {get;set;}
        public string vehicle {get;set;}
        public string route {get;set;}
        public string handling {get;set;}
        public string setup {get;set;}
        public string run {get;set;}
        public int path {get;set;}
        public float seconds {get;set;}
        public float[] limits {get;set;}

        private static readonly Lazy<MeasuredDifficultyLap[]> laps=new Lazy<MeasuredDifficultyLap[]>(()=>{
            using(var stream=PublishedCircuitAiProfile.Resource("difficulty-laps.json"))
            using(var reader=new StreamReader(stream))
                return JsonConvert.DeserializeObject<MeasuredDifficultyLap[]>(reader.ReadToEnd());
        });

        internal static MeasuredDifficultyLap Find(string track,string content,int path,string vehicle,string route,string handling,string setup)
        {
            return laps.Value.FirstOrDefault(lap=>lap.track==track && lap.content==content && lap.path==path && lap.vehicle==vehicle
                && lap.route==route && lap.handling==handling && lap.setup==setup);
        }
    }
}
