// CodeWalker.AI/Services/RpfKeyInitializer.cs
using CodeWalker.GameFiles;
using System;
using System.IO;

namespace CodeWalker.AI.Services
{
    /// <summary>
    /// Thread-safe loader for GTA V AES/NG decryption keys used by CodeWalker.Core.
    /// Mirrors CodeWalker.CLI KeyLoader resolution order without duplicating key material.
    /// </summary>
    public static class RpfKeyInitializer
    {
        private static readonly object Sync = new object();
        private static string loadedSignature;
        private static string loadedSource;

        public static bool AreKeysLoaded =>
            GTA5Keys.PC_AES_KEY != null &&
            GTA5Keys.PC_NG_KEYS != null &&
            GTA5Keys.PC_NG_DECRYPT_TABLES != null;

        public static string LoadedSource => loadedSource;

        public static bool EnsureLoaded(string gtaPath, bool isGen9, out string source, out string error)
        {
            lock (Sync)
            {
                var sig = (gtaPath?.Trim() ?? string.Empty) + "|" + (isGen9 ? "1" : "0");
                if (AreKeysLoaded && string.Equals(loadedSignature, sig, StringComparison.OrdinalIgnoreCase))
                {
                    source = loadedSource ?? "cached";
                    error = null;
                    return true;
                }

                if (TryLoadInternal(gtaPath, isGen9, out source, out error))
                {
                    loadedSignature = sig;
                    loadedSource = source;
                    return true;
                }

                return false;
            }
        }

        private static bool TryLoadInternal(string gtaPath, bool isGen9, out string source, out string error)
        {
            source = null;
            error = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(gtaPath) && Directory.Exists(gtaPath))
                {
                    var hasLegacy = File.Exists(Path.Combine(gtaPath, "GTA5.exe"));
                    var hasEnhanced = File.Exists(Path.Combine(gtaPath, "GTA5_Enhanced.exe"));
                    if (hasLegacy || hasEnhanced)
                    {
                        var effectiveGen9 = isGen9 || (hasEnhanced && !hasLegacy);
                        GTA5Keys.LoadFromPath(gtaPath, effectiveGen9, null);
                        RpfManager.IsGen9 = effectiveGen9;
                        source = "gta:" + gtaPath;
                        return AreKeysLoaded;
                    }
                }

                var bundledDir = FindBundledKeysDirectory();
                if (bundledDir != null && TryLoadFromBundledDatFiles(bundledDir))
                {
                    source = "bundled-dat:" + bundledDir;
                    return true;
                }

                var aesKeyPath = FindBundledAesKey();
                if (aesKeyPath != null)
                {
                    var b64 = Convert.ToBase64String(File.ReadAllBytes(aesKeyPath));
                    GTA5Keys.LoadFromPath(string.Empty, false, b64);
                    source = "bundled-aes:" + aesKeyPath;
                    return AreKeysLoaded;
                }

                error = "GTA V decryption keys not found (OPEN archives still work without keys).";
                return false;
            }
            catch (Exception ex)
            {
                error = "Failed to load GTA V keys: " + ex.Message;
                return false;
            }
        }

        private static string FindBundledKeysDirectory()
        {
            var relatives = new[]
            {
                "Keys",
                "keys",
                Path.Combine("onyx-rpf-utility", "keys"),
                Path.Combine("PortableAssets", "gta-v-archive-fix-main", "Cryptokeys"),
                Path.Combine("PortableAssets", "onyx-rpf-utility", "keys"),
                Path.Combine("CODEWALKER-main", "PortableAssets", "gta-v-archive-fix-main", "Cryptokeys"),
                Path.Combine("CODEWALKER-main", "PortableAssets", "onyx-rpf-utility", "keys")
            };

            for (var cursor = new DirectoryInfo(AppContext.BaseDirectory); cursor != null; cursor = cursor.Parent)
            {
                foreach (var rel in relatives)
                {
                    var dir = Path.Combine(cursor.FullName, rel);
                    if (File.Exists(Path.Combine(dir, "gtav_aes_key.dat")) &&
                        File.Exists(Path.Combine(dir, "gtav_ng_key.dat")) &&
                        File.Exists(Path.Combine(dir, "gtav_ng_decrypt_tables.dat")) &&
                        File.Exists(Path.Combine(dir, "gtav_hash_lut.dat")))
                    {
                        return dir;
                    }
                }
            }
            return null;
        }

        private static bool TryLoadFromBundledDatFiles(string directory)
        {
            var aes = File.ReadAllBytes(Path.Combine(directory, "gtav_aes_key.dat"));
            if (aes.Length != 32) return false;

            var b64 = Convert.ToBase64String(aes);
            GTA5Keys.LoadFromPath(string.Empty, false, b64);
            return AreKeysLoaded;
        }

        private static string FindBundledAesKey()
        {
            var relatives = new[]
            {
                Path.Combine("Keys", "gtav_aes_key.dat"),
                Path.Combine("keys", "gtav_aes_key.dat"),
                Path.Combine("onyx-rpf-utility", "keys", "gtav_aes_key.dat"),
                Path.Combine("PortableAssets", "gta-v-archive-fix-main", "Cryptokeys", "gtav_aes_key.dat"),
                Path.Combine("PortableAssets", "onyx-rpf-utility", "keys", "gtav_aes_key.dat"),
                Path.Combine("CODEWALKER-main", "PortableAssets", "gta-v-archive-fix-main", "Cryptokeys", "gtav_aes_key.dat")
            };

            for (var cursor = new DirectoryInfo(AppContext.BaseDirectory); cursor != null; cursor = cursor.Parent)
            {
                foreach (var rel in relatives)
                {
                    var candidate = Path.Combine(cursor.FullName, rel);
                    if (File.Exists(candidate)) return candidate;
                }
            }
            return null;
        }
    }
}
