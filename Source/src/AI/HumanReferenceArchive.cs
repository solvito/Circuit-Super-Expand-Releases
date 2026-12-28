using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using CircuitSuperExpand.TrackFormat;
using Newtonsoft.Json.Linq;

namespace CircuitSuperExpand.AI
{
    internal static class HumanReferenceArchive
    {
        internal sealed class ReferenceFile{internal string Path;internal float Seconds;}
        internal static string Identity(string track,int path,string car,string revision,string handling,string setup)
        {
            string key=track+"|"+path+"|"+car+"|"+revision+"|"+handling+"|"+setup;
            using(var sha=SHA256.Create())return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(key))).Replace("-","").ToLowerInvariant();
        }
        internal static ReferenceFile[] Files(string root,string track,int path,string car,string content,string layout,string handling,string setup)
        {
            var revisions=new[]{content}.Concat(TrackLayoutIdentity.CompatibleLayouts(track,layout).Select(v=>"layout-v1:"+v)).Concat(TrackLayoutIdentity.LegacyContents(track,layout)).Distinct();
            var files=new List<ReferenceFile>();
            foreach(string revision in revisions)
            {
                string folder=Path.Combine(root,Identity(track,path,car,revision,handling,setup));
                string index=Path.Combine(folder,"index.json");if(!File.Exists(index))continue;
                foreach(var row in (JArray)JObject.Parse(File.ReadAllText(index))["laps"])
                {
                    Guid id;if((string)row["status"]!="quick"||!Guid.TryParseExact((string)row["id"],"N",out id))continue;
                    files.Add(new ReferenceFile{Path=Path.Combine(folder,id.ToString("N")+".json"),Seconds=(float)row["seconds"]});
                }
            }
            return files.OrderBy(f=>f.Seconds).ToArray();
        }
    }
}
