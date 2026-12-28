using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal enum DrivingCameraMode { Original, Chase, FirstPerson }

    // Keep this setting with the private profile. Unity PlayerPrefs writes to
    // the Windows registry, which is unavailable in some supported launches.
    internal sealed class DrivingCameraPreferenceStore
    {
        internal const int PlayerCount = 4;
        internal readonly string FilePath;
        internal DrivingCameraPreferenceStore(string profileDirectory)
        { FilePath = Path.Combine(Path.GetFullPath(profileDirectory), "camera-settings.json"); }

        internal DrivingCameraMode[] LoadModes()
        {
            RejectLinks(FilePath);
            var modes = new DrivingCameraMode[PlayerCount];
            if (!File.Exists(FilePath)) return modes;
            var value = JObject.Parse(File.ReadAllText(FilePath), new JsonLoadSettings {
                DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            if (value["schemaVersion"]?.Type != JTokenType.Integer) throw InvalidFormat();
            switch ((int)value["schemaVersion"])
            {
                case 1:
                    modes[0] = ReadMode(value["camera"]);
                    if (modes[0] == DrivingCameraMode.FirstPerson) throw InvalidFormat();
                    break;
                case 2:
                    if (!(value["players"] is JArray players) || players.Count != PlayerCount) throw InvalidFormat();
                    for (int i = 0; i < modes.Length; i++) modes[i] = ReadMode(players[i]);
                    break;
                default:
                    throw InvalidFormat();
            }
            return modes;
        }

        private static DrivingCameraMode ReadMode(JToken token)
        {
            if (token?.Type != JTokenType.String) throw InvalidFormat();
            switch ((string)token)
            {
                case "Original": return DrivingCameraMode.Original;
                case "Chase": return DrivingCameraMode.Chase;
                case "FirstPerson": return DrivingCameraMode.FirstPerson;
                default: throw InvalidFormat();
            }
        }

        private static InvalidDataException InvalidFormat() => new InvalidDataException("Unrecognized camera preference format.");

        internal void SaveModes(DrivingCameraMode[] modes)
        {
            if (modes == null || modes.Length != PlayerCount) throw InvalidFormat();
            var players = new JArray();
            foreach (var mode in modes)
            {
                if (!Enum.IsDefined(typeof(DrivingCameraMode), mode)) throw InvalidFormat();
                players.Add(mode.ToString());
            }
            RejectLinks(FilePath);
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            string temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var value = new JObject { ["schemaVersion"] = 2, ["players"] = players };
            byte[] bytes = new UTF8Encoding(false).GetBytes(value.ToString(Formatting.Indented) + Environment.NewLine);
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
                if (File.Exists(FilePath)) File.Replace(temporary, FilePath, null);
                else File.Move(temporary, FilePath);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        private static void RejectLinks(string path)
        {
            for (string current = path; current != null; current = Path.GetDirectoryName(current))
                if ((File.Exists(current) || Directory.Exists(current))
                    && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Camera preference path contains a filesystem link.");
        }
    }
}
