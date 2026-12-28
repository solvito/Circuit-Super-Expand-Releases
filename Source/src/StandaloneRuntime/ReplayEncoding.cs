using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using FireCore.Json;

namespace CircuitSuperExpand.StandaloneRuntime
{
    // A finished JSON tree contains only values, strings, arrays and objects.
    // No Unity objects, Mirror pools, file handles or native settings here.
    internal sealed class ReplayEncoding
    {
        internal JsonValue Header;
        internal byte[] HeaderBytes, BodyBytes;
        internal uint Length;

        internal static ReplayEncoding Encode(List<KeyValuePair<string, JsonValue>> fields, JsonValue body)
        {
            var result = new ReplayEncoding();
            using (var bytes = new MemoryStream())
            {
                using (var writer = new StreamWriter(bytes, new UTF8Encoding(false), 8192, true))
                    JsonPrinter.Print(body, writer.Write);
                result.BodyBytes = bytes.ToArray();
            }
            // Match RecordedRace.ToFileStrings(false) including the fixed-width
            // size field. Keep the input header untouched for native fallback.
            var header = new List<KeyValuePair<string, JsonValue>>(fields);
            header.Add(new KeyValuePair<string, JsonValue>("compressed", new JsonValue(false)));
            header.Add(Size(0));
            result.Header = new JsonValue(header);
            result.Length = checked((uint)Encoding.UTF8.GetByteCount(JsonPrinter.PrintToString(result.Header)) + (uint)result.BodyBytes.Length);
            header[header.Count - 1] = Size(result.Length);
            result.Header = new JsonValue(header);
            result.HeaderBytes = Encoding.UTF8.GetBytes(JsonPrinter.PrintToString(result.Header));
            return result;
        }

        private static KeyValuePair<string, JsonValue> Size(uint length) =>
            new KeyValuePair<string, JsonValue>("bytesOnDisk", new JsonValue(length.ToString("X8", CultureInfo.InvariantCulture)));
    }
}
