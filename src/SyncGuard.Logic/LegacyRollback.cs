using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace SyncGuard.Logic
{
    /// <summary>
    /// The last build before the version picker had no signed asset. Only this exact ZIP, checked
    /// against the three files from tag v0.7.0, can be picked for a manual rollback. Never an upgrade.
    /// </summary>
    internal static class LegacyRollback
    {
        public const string Version = "0.7.0";
        public const string Name = "SyncGuard-0.7.0.zip";
        public const int Size = 254198;
        private const string Digest = "218e89303f447a5ca25ea2f105b4703c05d1318c466fe99db7434c06a81f0e94";

        public static List<KeyValuePair<string, byte[]>> Read(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create())
            {
                if (bytes.Length != Size || !string.Equals(BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", ""),
                    Digest, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("Not the official v0.7.0 archive.");
                }
            }

            var files = new List<KeyValuePair<string, byte[]>>();
            using (var zip = new ZipArchive(new MemoryStream(bytes, false), ZipArchiveMode.Read))
            {
                foreach (string name in UpdatePackage.Files)
                {
                    ZipArchiveEntry entry = zip.GetEntry("SyncGuard/" + name) ?? throw new InvalidDataException(name);
                    using (Stream input = entry.Open())
                    using (var output = new MemoryStream())
                    {
                        input.CopyTo(output);
                        files.Add(new KeyValuePair<string, byte[]>(name, output.ToArray()));
                    }
                }
            }
            return files;
        }
    }
}
