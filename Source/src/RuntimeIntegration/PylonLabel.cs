using System;
using System.Globalization;
using System.Text;

namespace CircuitSuperExpand.RuntimeIntegration
{
    internal static class PylonLabel
    {
        internal static string Abbreviate(string name, int rosterNumber)
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                try
                {
                    string text = name.Normalize(NormalizationForm.FormKD).ToUpperInvariant();
                    var code = new StringBuilder(3);
                    foreach (char c in text)
                    {
                        if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')) code.Append(c);
                        if (code.Length == 3) break;
                    }
                    if (code.Length > 0) return code.ToString();
                }
                catch (ArgumentException) { } // Malformed display text still gets a roster code.
            }
            // The sign only has Latin capitals, digits and a few punctuation glyphs.
            return "-" + rosterNumber.ToString("00", CultureInfo.InvariantCulture);
        }
    }
}
