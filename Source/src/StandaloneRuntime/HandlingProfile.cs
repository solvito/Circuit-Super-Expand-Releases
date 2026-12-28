using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CircuitSuperExpand.StandaloneRuntime
{
    /// <summary>Shared, execution-independent profile algebra. Zero always returns the native baseline.</summary>
    public sealed class HandlingField
    {
        public string key, label, group, component, path, mode, description;
        public double minPercent, maxPercent;
        public double? minValue, maxValue, reference, vanilla;

        public double Resolve(double original, double global, double car)
        {
            if (global == 0 && car == 0) return original;
            double factor = (1 + global / 100) * (1 + car / 100);
            double value = mode == "loss" ? 1 - (1 - original) * factor
                : mode == "offset" ? original + (reference ?? 1) * (global + car) / 100
                : original * factor;
            if (minValue.HasValue) value = Math.Max(minValue.Value, value);
            if (maxValue.HasValue) value = Math.Min(maxValue.Value, value);
            if (double.IsNaN(value) || double.IsInfinity(value) || Math.Abs(value) > float.MaxValue)
                throw new InvalidDataException("Handling result is not a finite float: " + key);
            return value;
        }
    }

    public sealed class HandlingProfile
    {
        private sealed class Schema { public int schemaVersion { get; set; } public HandlingField[] fields { get; set; } }
        private static readonly Lazy<Dictionary<string, HandlingField>> definitions =
            new Lazy<Dictionary<string, HandlingField>>(ReadFields);
        private static readonly Regex CarId = new Regex(@"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,127}\z");
        public readonly Dictionary<string, double> Global = new Dictionary<string, double>(StringComparer.Ordinal);
        public readonly Dictionary<string, Dictionary<string, double>> Cars =
            new Dictionary<string, Dictionary<string, double>>(StringComparer.Ordinal);
        public static IReadOnlyDictionary<string, HandlingField> Fields { get { return definitions.Value; } }
        public bool HasChanges { get { return Global.Values.Any(v => v != 0) || Cars.Values.Any(c => c.Values.Any(v => v != 0)); } }

        private static Dictionary<string, HandlingField> ReadFields()
        {
            using (var stream = typeof(HandlingProfile).Assembly.GetManifestResourceStream("CircuitSuperExpand.HandlingFields.json"))
            {
                if (stream == null) throw new InvalidDataException("The handling field contract is missing.");
                using (var reader = new StreamReader(stream))
                {
                    var schema = JsonConvert.DeserializeObject<Schema>(reader.ReadToEnd());
                    if (schema == null || schema.schemaVersion != 1 || schema.fields == null || schema.fields.Length == 0)
                        throw new InvalidDataException("Invalid handling field contract.");
                    return schema.fields.ToDictionary(f => f.key, StringComparer.Ordinal);
                }
            }
        }

        public static HandlingProfile Parse(string json)
        {
            var profile = new HandlingProfile();
            if (string.IsNullOrEmpty(json)) return profile;
            if (json.Length > 1024 * 1024) throw new InvalidDataException("Handling profile is too large.");
            var root = JObject.Parse(json, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            if (root.Properties().Any(p => p.Name != "schemaVersion" && p.Name != "global" && p.Name != "cars")
                || root["schemaVersion"] == null || root["schemaVersion"].Type != JTokenType.Integer
                || root["schemaVersion"].Value<int>() != 1)
                throw new InvalidDataException("Unsupported handling profile contract.");
            ReadAdjustments(root["global"], profile.Global);
            var cars = root["cars"] as JObject;
            if (cars == null && root["cars"] != null) throw new InvalidDataException("Handling cars must be an object.");
            if (cars != null)
                foreach (var item in cars.Properties())
                {
                    if (!CarId.IsMatch(item.Name)) throw new InvalidDataException("Invalid handling car ID.");
                    var values = new Dictionary<string, double>(StringComparer.Ordinal);
                    ReadAdjustments(item.Value, values);
                    profile.Cars.Add(item.Name, values);
                }
            return profile;
        }

        private static void ReadAdjustments(JToken token, Dictionary<string, double> destination)
        {
            if (token == null) return;
            var obj = token as JObject;
            if (obj == null) throw new InvalidDataException("Handling adjustments must be an object.");
            foreach (var property in obj.Properties())
            {
                HandlingField field;
                if (!definitions.Value.TryGetValue(property.Name, out field))
                    throw new InvalidDataException("Unknown handling control: " + property.Name);
                if (property.Value.Type != JTokenType.Integer && property.Value.Type != JTokenType.Float)
                    throw new InvalidDataException("Handling percentages must be numbers: " + property.Name);
                double value = property.Value.Value<double>();
                if (double.IsNaN(value) || double.IsInfinity(value) || value < field.minPercent || value > field.maxPercent)
                    throw new InvalidDataException("Handling percentage is outside its range: " + property.Name);
                destination.Add(property.Name, value);
            }
        }

        public double GlobalDelta(string key) { double value; return Global.TryGetValue(key, out value) ? value : 0; }
        public double CarDelta(string car, string key)
        {
            Dictionary<string, double> values; double value;
            return Cars.TryGetValue(car, out values) && values.TryGetValue(key, out value) ? value : 0;
        }
        public double Resolve(string car, string key, double baseline)
        { return definitions.Value[key].Resolve(baseline, GlobalDelta(key), CarDelta(car, key)); }
    }
}
