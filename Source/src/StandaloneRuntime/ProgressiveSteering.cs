using System;
using System.IO;
using Newtonsoft.Json.Linq;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal enum KeyboardResponse { Aggressive, Sport, Smooth }

    internal sealed class SteeringSettings
    {
        private readonly string path;
        internal bool Progressive { get; private set; } = true;
        internal KeyboardResponse Response { get; private set; } = KeyboardResponse.Sport;
        internal bool PendingSave { get; private set; }
        internal SteeringSettings(string profile)
        {
            path = Path.Combine(Path.GetFullPath(profile), "steering-settings.json");
        }

        private void CheckPath()
        {
            for (string item = path; item != null; item = Path.GetDirectoryName(item))
                if ((File.Exists(item) || Directory.Exists(item)) && (File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Steering preference path contains a filesystem link.");
        }

        internal void Load()
        {
            CheckPath();
            if (!File.Exists(path)) return;
            var data = JObject.Parse(File.ReadAllText(path), new Newtonsoft.Json.Linq.JsonLoadSettings {
                DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            if (data["schemaVersion"]?.Type != JTokenType.Integer || (int)data["schemaVersion"] != 1
                || data["progressive"]?.Type != JTokenType.Boolean || data["keyboard"]?.Type != JTokenType.String
                || !Enum.TryParse((string)data["keyboard"], out KeyboardResponse response)
                || !Enum.IsDefined(typeof(KeyboardResponse), response) || response.ToString() != (string)data["keyboard"])
                throw new InvalidDataException("Invalid steering preference.");
            Progressive = (bool)data["progressive"];
            Response = response;
            PendingSave = false;
        }

        internal void Select(bool progressive, KeyboardResponse response)
        {
            if (!Enum.IsDefined(typeof(KeyboardResponse), response)) throw new ArgumentOutOfRangeException(nameof(response));
            // Binding a native chooser calls its callback, even without an edit.
            if (!PendingSave && progressive == Progressive && response == Response) return;
            PendingSave = true;
            Progressive = progressive;
            Response = response;
            CheckPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var data = new JObject { ["schemaVersion"] = 1, ["progressive"] = progressive, ["keyboard"] = response.ToString() };
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, data.ToString());
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
                PendingSave = false;
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }

    // One instance for each local car. Durations are in simulation milliseconds.
    internal sealed class ProgressiveSteering
    {
        private struct Timing
        {
            internal readonly float Rise, Release, Reverse;
            internal Timing(float rise, float release, float reverse)
            { Rise = rise; Release = release; Reverse = reverse; }
        }

        private static readonly Timing[] Timings = {
            new Timing(100, 50, 20), new Timing(140, 70, 40), new Timing(180, 90, 50)
        };
        // Sport samples from the Barcelona test, spaced at 20 ms. The other
        // presets traverse exactly this curve in their own rise time.
        private static readonly float[] Curve = { 0, .15f, .25f, .35f, .50f, .70f, .90f, 1 };
        private float value;

        private static float Advance(float magnitude, float fraction)
        {
            // Find the current point on the curve after a partial release or Shift hold.
            int i = 0;
            while (i < Curve.Length - 2 && magnitude > Curve[i + 1]) i++;
            float position = i + (magnitude - Curve[i]) / (Curve[i + 1] - Curve[i]) + fraction * (Curve.Length - 1);
            if (position >= Curve.Length - 1) return 1;
            i = (int)position;
            return Curve[i] + (Curve[i + 1] - Curve[i]) * (position - i);
        }

        internal float Step(KeyboardResponse response, int key, bool precision, float stick, float seconds)
        {
            if (key == 0 && Math.Abs(stick) > .001f)
            {
                value = 0;
                return Math.Max(-1f, Math.Min(1f, stick));
            }
            var timing = Timings[(int)response];
            float ms = seconds * 1000;
            float magnitude = Math.Abs(value);
            if (key == 0)
                return value = Math.Sign(value) * Math.Max(0, magnitude - ms / timing.Release);
            if (key * value < 0)
            {
                float toCentre = magnitude * timing.Reverse;
                if (ms < toCentre) return value = Math.Sign(value) * (magnitude - ms / timing.Reverse);
                ms -= toCentre;
                magnitude = 0;
            }
            return value = Math.Sign(key) * Math.Min(precision ? .4f : 1f, Advance(magnitude, ms / timing.Rise));
        }
    }
}
