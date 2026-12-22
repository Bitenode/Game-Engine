#nullable enable
using System;
using System.IO;
using System.Linq;

namespace Game_Engine.Core
{
    /// <summary>
    /// Company / product of the running game (from the build's <c>build.json</c>). Shipped games keep their
    /// per-user data in <c>%LOCALAPPDATA%\&lt;Company&gt;\&lt;Product&gt;</c> so two games never share saves or logs.
    /// </summary>
    public static class GameIdentity
    {
        public const string DefaultCompany = "DefaultCompany";
        public const string DefaultProduct = "Game";

        public static string Company { get; private set; } = DefaultCompany;
        public static string Product { get; private set; } = DefaultProduct;
        public static bool IsConfigured { get; private set; }

        public static void Set(string? company, string? product)
        {
            Company = string.IsNullOrWhiteSpace(company) ? DefaultCompany : company.Trim();
            Product = string.IsNullOrWhiteSpace(product) ? DefaultProduct : product.Trim();
            IsConfigured = true;
        }

        /// <summary><c>%LOCALAPPDATA%\&lt;Company&gt;\&lt;Product&gt;</c> with both names made file-system safe.</summary>
        public static string LocalDataRoot
            => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                SanitizeFolderName(Company, DefaultCompany), SanitizeFolderName(Product, DefaultProduct));

        public static string SavesDirectory => Path.Combine(LocalDataRoot, "Saves");
        public static string LogsDirectory => Path.Combine(LocalDataRoot, "Logs");

        public static string SanitizeFolderName(string? name, string fallback)
        {
            if (string.IsNullOrWhiteSpace(name)) return fallback;
            var invalid = Path.GetInvalidFileNameChars();
            var cleaned = new string(name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
            return cleaned.Length == 0 ? fallback : cleaned;
        }

        /// <summary>File name for the game executable: letters, digits, '-', '_' and '.'; spaces removed.</summary>
        public static string SanitizeExecutableName(string? name, string fallback = "Game")
        {
            if (string.IsNullOrWhiteSpace(name)) return fallback;
            var chars = name.Trim().Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.').ToArray();
            var cleaned = new string(chars).Trim('.');
            return cleaned.Length == 0 ? fallback : cleaned;
        }
    }
}
