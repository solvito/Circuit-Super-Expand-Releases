using System;
using System.IO;
using System.Linq;
using System.Text;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal static class RacerNamePreference
    {
        internal const string FileName = "racer-name.txt";
        internal const string InvalidName = "Enter a valid racer name (1–25 characters).";
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        internal static string Normalize(string value)
        {
            string name = value?.Trim();
            // The native no-name sentinel renders as Player 1 instead of a name.
            if (string.IsNullOrEmpty(name) || name.Length > 25 || name == "-3"
                || value.Any(c => char.IsControl(c) || c == '\u2028' || c == '\u2029' || c == '<' || c == '>'))
                throw new ArgumentException(InvalidName);
            // Reject unpaired UTF-16 surrogates before writing or sending the name.
            Utf8.GetByteCount(name);
            return name;
        }

        internal static string Load(string path, string fallback)
        { return File.Exists(path) ? Normalize(File.ReadAllText(path, Utf8)) : fallback; }

        internal static void Save(string path, string name)
        {
            Write(path, Normalize(name));
        }

        internal static string TeamName(string value)
        {
            string name = value?.Trim() ?? "";
            if (name.Length > 0 && !ChampionshipTeams.ValidName(name))
                throw new ArgumentException("Use up to 32 letters, numbers, spaces or hyphens.");
            return name;
        }

        internal static string LoadTeam(string path) =>
            File.Exists(path) ? TeamName(File.ReadAllText(path, Utf8)) : "";

        internal static void SaveTeam(string path, string name) => Write(path, TeamName(name));

        private static void Write(string path, string name)
        {
            byte[] bytes = Utf8.GetBytes(name);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
}
