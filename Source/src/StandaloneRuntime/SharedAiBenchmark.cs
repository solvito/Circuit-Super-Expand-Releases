using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
#if !CSE_SHARED_AI_CHECKS
using System.Reflection;
using System.Reflection.Emit;
using BepInEx;
using HarmonyLib;
using UnityEngine;
#endif

namespace CircuitSuperExpand.StandaloneRuntime
{
    // Data-only worker capability. It never grants a second installation or
    // access to the ordinary user's profile or writable track catalogue.
    internal static class SharedAiBenchmarkContract
    {
        internal static string Hash(byte[] bytes)
        { using(var hash=SHA256.Create())return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant(); }
        internal static bool Same(string a,string b)
        {return !string.IsNullOrEmpty(a)&&!string.IsNullOrEmpty(b)&&string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar),Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar),StringComparison.OrdinalIgnoreCase);}
        internal static bool Within(string root,string path)
        {return !string.IsNullOrEmpty(path)&&Path.GetFullPath(path).StartsWith(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);}
        internal static void NoLinks(string path)
        {
            for(var item=new FileInfo(Path.GetFullPath(path));item!=null;item=item.Directory==null?null:new FileInfo(item.Directory.FullName))
                if((File.Exists(item.FullName)||Directory.Exists(item.FullName))&&(File.GetAttributes(item.FullName)&FileAttributes.ReparsePoint)!=0)
                    throw new IOException("Shared AI worker paths cannot contain links.");
        }
        internal static JObject ReadObject(string file)
        {
            NoLinks(file);var info=new FileInfo(file);
            if(info.Length<2||info.Length>32*1024*1024)throw new InvalidDataException("Shared AI JSON size is outside its bound.");
            using(var reader=new JsonTextReader(new StringReader(File.ReadAllText(file,new UTF8Encoding(false,true)))) {MaxDepth=32,DateParseHandling=DateParseHandling.None})
            {
                var result=JObject.Load(reader,new JsonLoadSettings{DuplicatePropertyNameHandling=DuplicatePropertyNameHandling.Error});
                if(reader.Read())throw new InvalidDataException("Shared AI JSON has trailing content.");
                return result;
            }
        }
        internal static string Validate(string standaloneRoot,string batch,string job,string profile,string track,
            string snapshot,string content,string request)
        {
            if(!Regex.IsMatch(batch??"",@"\A[0-9a-f]{32}\z")||!Regex.IsMatch(job??"",@"\A[0-9a-f]{32}\z")
                ||!Regex.IsMatch(track??"",@"\Acse\.[a-z0-9][a-z0-9.-]{2,63}\z")
                ||!Regex.IsMatch(content??"",@"\A[0-9a-f]{64}\z")
                ||profile!="ai-benchmark-"+Hash(Encoding.UTF8.GetBytes(batch+job)).Substring(0,16))
                throw new InvalidDataException("Invalid shared AI batch/job/profile identity.");
            string requests=Path.GetFullPath(Path.Combine(standaloneRoot,"..","editor-ai-tests","runs"));
            if(!Within(requests,snapshot)||Path.GetFileName(snapshot)!="snapshot"
                ||!Regex.IsMatch(Path.GetFileName(Path.GetDirectoryName(snapshot)),@"\A[0-9a-f]{32}\z")
                ||!Same(request,Path.Combine(Path.GetDirectoryName(snapshot),"request.json")))
                throw new InvalidDataException("Shared AI snapshot/request is outside the frozen editor run.");
            NoLinks(snapshot);NoLinks(request);
            var entries=Directory.GetFileSystemEntries(snapshot).Select(Path.GetFileName).OrderBy(x=>x,StringComparer.Ordinal).ToArray();
            if(!entries.SequenceEqual(new[]{"manifest.json","track.json"}))throw new InvalidDataException("Shared AI snapshot must contain exactly its two package files.");
            var manifest=ReadObject(Path.Combine(snapshot,"manifest.json"));
            if((string)manifest["trackId"]!=track||(string)manifest["contentFile"]!="track.json"||(string)manifest["contentSha256"]!=content)
                throw new InvalidDataException("Shared AI snapshot manifest does not match its grant.");
            string trackFile=Path.Combine(snapshot,"track.json");ReadObject(trackFile);
            if(Hash(File.ReadAllBytes(trackFile))!=content)throw new InvalidDataException("Shared AI snapshot bytes changed.");
            var benchmark=ReadObject(request);
            if((bool?)benchmark["sharedAiBenchmark"]!=true||(string)benchmark["aiBatchId"]!=batch||(string)benchmark["aiBatchJobId"]!=job
                ||(string)benchmark["track"]!=track||(string)benchmark["trackContentSha256"]!=content
                ||(string)benchmark["requestId"]!=Path.GetFileName(Path.GetDirectoryName(snapshot))
                ||!((bool?)benchmark["followAi"]==true||(bool?)benchmark["editorPlayerRace"]==true))
                throw new InvalidDataException("Shared AI benchmark request does not match its immutable snapshot.");
            return Path.GetFullPath(snapshot);
        }
    }

    // The managed PlayerPrefs entry points (including Rewired) use one private
    // file per worker. Native graphics preferences remain a live-test boundary.
    internal sealed class SharedAiPlayerPrefsStore
    {
        private readonly string path;
        private readonly object gate=new object();
        private JObject values=new JObject();
        internal SharedAiPlayerPrefsStore(string profile)
        {
            path=Path.Combine(Path.GetFullPath(profile),"worker-playerprefs.json");
            SharedAiBenchmarkContract.NoLinks(path);
            if(File.Exists(path))
            {
                var root=SharedAiBenchmarkContract.ReadObject(path);
                if((int?)root["schemaVersion"]!=1||!(root["values"] is JObject))throw new InvalidDataException("Invalid worker preference store.");
                values=(JObject)root["values"];
            }
        }
        private JToken Read(string key,string type)
        {
            if(key==null)throw new ArgumentNullException(nameof(key));
            var item=values[key] as JObject;return item!=null&&(string)item["type"]==type?item["value"]:null;
        }
        internal int GetInt(string key,int fallback){lock(gate){var v=Read(key,"int");return v==null?fallback:(int)v;}}
        internal float GetFloat(string key,float fallback){lock(gate){var v=Read(key,"float");return v==null?fallback:(float)v;}}
        internal string GetString(string key,string fallback){lock(gate){var v=Read(key,"string");return v==null?fallback:(string)v;}}
        private void Set(string key,string type,JToken value)
        {if(key==null)throw new ArgumentNullException(nameof(key));lock(gate)values[key]=new JObject{{"type",type},{"value",value}};}
        internal void SetInt(string key,int value){Set(key,"int",value);}
        internal void SetFloat(string key,float value){if(float.IsNaN(value)||float.IsInfinity(value))throw new ArgumentException("Nonfinite preference value.");Set(key,"float",value);}
        internal void SetString(string key,string value){Set(key,"string",value??"");}
        internal bool HasKey(string key){lock(gate)return values.Property(key)!=null;}
        internal void DeleteKey(string key){lock(gate)values.Remove(key);}
        internal void DeleteAll(){lock(gate)values.RemoveAll();}
        internal void Save()
        {
            lock(gate)
            {
                SharedAiBenchmarkContract.NoLinks(path);Directory.CreateDirectory(Path.GetDirectoryName(path));
                string temporary=path+".new";SharedAiBenchmarkContract.NoLinks(temporary);
                File.WriteAllText(temporary,new JObject{{"schemaVersion",1},{"values",values.DeepClone()}}.ToString(Formatting.None),new UTF8Encoding(false));
                if(File.Exists(path))File.Replace(temporary,path,null);else File.Move(temporary,path);
            }
        }
    }

#if !CSE_SHARED_AI_CHECKS
    public sealed partial class StandalonePlugin
    {
        private static SharedAiPlayerPrefsStore workerPrefs;
        public static bool IsSharedAiBenchmark {get{return IsVerifiedPrivateRuntime&&context.sharedAiBenchmark;}}
        public static string SharedAiTrackId {get{return IsSharedAiBenchmark?context.aiTrackId:null;}}
        public static string SharedAiSnapshotDirectory {get{return IsSharedAiBenchmark?context.aiSnapshotDirectory:null;}}
        public static string SharedAiSnapshotContentSha256 {get{return IsSharedAiBenchmark?context.aiSnapshotContentSha256:null;}}
        public static string SharedAiHumanTelemetryDirectory {get{return IsSharedAiBenchmark?Path.Combine(evidence,"human-telemetry"):null;}}
        private static void ValidateSharedAiBenchmark(string root,Context candidate)
        {
            if(!candidate.sharedAiBenchmark)return;
            if(candidate.instanceId!="main"||candidate.mode!="local"||candidate.privateLive||candidate.privateOnlineMenu
                ||candidate.privateNativeSetup||candidate.privateRaceProbe||!TelemetryEnabled)
                throw new InvalidOperationException("Shared AI workers require telemetry and an exclusively local benchmark.");
            candidate.aiSnapshotDirectory=SharedAiBenchmarkContract.Validate(root,candidate.aiBatchId,candidate.aiBatchJobId,
                candidate.profileId,candidate.aiTrackId,candidate.aiSnapshotDirectory,candidate.aiSnapshotContentSha256,
                Environment.GetEnvironmentVariable("CSE_AI_BENCHMARK_REQUEST"));
            string bootstrap=Path.Combine(candidate.evidenceDirectory,"bootstrap");
            if(!Same(Paths.ConfigPath,Path.Combine(bootstrap,"config"))||!Same(Paths.CachePath,Path.Combine(bootstrap,"cache"))
                ||!Same(Paths.BepInExRootPath,bootstrap)||!Same(Paths.PluginPath,Path.Combine(Paths.GameRootPath,"BepInEx","plugins")))
                throw new InvalidOperationException("Shared AI bootstrap has not isolated config, cache and logs before plugin loading.");
            var receipt=SharedAiBenchmarkContract.ReadObject(Path.Combine(candidate.evidenceDirectory,"shared-bootstrap.json"));
            if((string)receipt["bootstrapSha256"]!=candidate.expectedAiBootstrapSha256
                ||!Regex.IsMatch(candidate.expectedAiBootstrapSha256??"",@"\A[0-9a-f]{64}\z")
                ||(string)receipt["runId"]!=candidate.runId||(int?)receipt["pid"]!=System.Diagnostics.Process.GetCurrentProcess().Id)
                throw new InvalidOperationException("Shared AI bootstrap receipt does not match this process.");
        }
        private static void InstallSharedAiBenchmark(Harmony harmony)
        {
            if(!context.sharedAiBenchmark)return;
            workerPrefs=new SharedAiPlayerPrefsStore(context.profileDirectory);
            foreach(var method in typeof(PlayerPrefs).GetMethods(BindingFlags.Public|BindingFlags.Static)
                .Where(method=>new[]{"GetInt","GetFloat","GetString","SetInt","SetFloat","SetString","HasKey","DeleteKey","DeleteAll","Save"}.Contains(method.Name)))
                harmony.Patch(method,transpiler:new HarmonyMethod(typeof(StandalonePlugin),nameof(WorkerPlayerPrefsBody)));
            File.WriteAllText(Path.Combine(evidence,"shared-ai-isolation.json"),JsonConvert.SerializeObject(new{
                schemaVersion=1,context.sharedAiBenchmark,context.aiBatchId,context.aiBatchJobId,context.profileId,context.profileDirectory,context.expectedAiBootstrapSha256,
                context.aiTrackId,context.aiSnapshotDirectory,context.aiSnapshotContentSha256,
                managedPlayerPrefs="worker-playerprefs.json",humanTelemetry=Path.Combine(evidence,"human-telemetry"),
                localHostDontListen=true,normalHumanControls=true,
                limitation="Managed PlayerPrefs are redirected; native graphics preference isolation requires live verification."
            },Formatting.Indented));
        }
        private static IEnumerable<CodeInstruction> WorkerPlayerPrefsBody(MethodBase original)
        {
            var args=original.GetParameters();
            var replacement=typeof(StandalonePlugin).GetMethod("WorkerPrefs"+original.Name,BindingFlags.Static|BindingFlags.NonPublic,
                null,args.Select(arg=>arg.ParameterType).ToArray(),null);
            if(replacement==null)throw new MissingMethodException("Unsupported PlayerPrefs overload: "+original);
            for(int i=0;i<args.Length;i++)yield return new CodeInstruction(OpCodes.Ldarg,i);
            yield return new CodeInstruction(OpCodes.Call,replacement);yield return new CodeInstruction(OpCodes.Ret);
        }
        private static int WorkerPrefsGetInt(string key){return workerPrefs.GetInt(key,0);}
        private static int WorkerPrefsGetInt(string key,int defaultValue){return workerPrefs.GetInt(key,defaultValue);}
        private static float WorkerPrefsGetFloat(string key){return workerPrefs.GetFloat(key,0);}
        private static float WorkerPrefsGetFloat(string key,float defaultValue){return workerPrefs.GetFloat(key,defaultValue);}
        private static string WorkerPrefsGetString(string key){return workerPrefs.GetString(key,"");}
        private static string WorkerPrefsGetString(string key,string defaultValue){return workerPrefs.GetString(key,defaultValue);}
        private static void WorkerPrefsSetInt(string key,int value){workerPrefs.SetInt(key,value);}
        private static void WorkerPrefsSetFloat(string key,float value){workerPrefs.SetFloat(key,value);}
        private static void WorkerPrefsSetString(string key,string value){workerPrefs.SetString(key,value);}
        private static bool WorkerPrefsHasKey(string key){return workerPrefs.HasKey(key);}
        private static void WorkerPrefsDeleteKey(string key){workerPrefs.DeleteKey(key);}
        private static void WorkerPrefsDeleteAll(){workerPrefs.DeleteAll();}
        private static void WorkerPrefsSave(){workerPrefs.Save();}
    }
#endif
}
