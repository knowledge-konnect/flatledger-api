using System.Text.RegularExpressions;

namespace SocietyLedger.Domain.Constants
{
    public static class MobileNumber
    {
        /// <summary>Removes spaces, dashes and the +91 or 0 in front. Returns null when nothing is entered.</summary>
        public static string? Clean(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            var number = Regex.Replace(value, @"[\s\-()]", "");
            return Regex.Replace(number, @"^(\+91|91|0)(?=\d{10}$)", "");
        }
    }
}
