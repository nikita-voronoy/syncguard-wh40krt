using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Xml;

namespace SyncGuard.Setup
{
    /// <summary>
    /// One previous installation, usable without loading the new DLL. The backup is inside the
    /// mod folder (UMM scans only the top-level mod folders). Never copy game saves, logs or caches.
    /// </summary>
    public static class UpdateBackup
    {
        private const string Folder = "PreviousVersion";
        private const string Settings = "Settings.xml";
        private const string Checksums = "SHA256SUMS";
        private const string Package = "SyncGuard.update";

        public static string? VersionAt(string dir)
        {
            return InstallerCore.InstalledVersion(Path.Combine(dir, Folder));
        }

        /// <summary>Save a recovery copy before replacing the live files. The caller has verified the incoming build.</summary>
        public static void Install(string dir, string expectedVersion, IList<KeyValuePair<string, byte[]>> incoming, bool pin)
        {
            if (InstallerCore.InstalledVersion(dir) != expectedVersion)
            {
                throw new IOException("SyncGuard was changed by another installer.");
            }

            var previous = ReadFiles(dir, backup: false);
            var files = new List<KeyValuePair<string, byte[]>>(incoming);
            if (pin)
            {
                // Include settings in the same file swap so even a build predating the lock
                // cannot immediately accept a newer version from a lobby.
                files.Add(previous.Find(file => file.Key == Settings));
            }

            string backup = Path.Combine(dir, Folder);
            string staged = backup + ".new";
            string older = backup + ".old";
            Clean(staged);
            Clean(older);
            try
            {
                Directory.CreateDirectory(staged);
                foreach (var file in previous)
                {
                    File.WriteAllBytes(Path.Combine(staged, file.Key), file.Value);
                }

                File.WriteAllText(Path.Combine(staged, Checksums), Hashes(previous));
                if (Directory.Exists(backup))
                {
                    Directory.Move(backup, older);
                }

                try
                {
                    Directory.Move(staged, backup);
                    InstallerCore.Install(dir, files);
                }
                catch
                {
                    if (Directory.Exists(older))
                    {
                        if (Directory.Exists(backup))
                        {
                            Directory.Move(backup, staged);
                        }
                        Directory.Move(older, backup);
                    }
                    throw;
                }
            }
            finally
            {
                TryClean(staged);
            }
            TryClean(older);
        }

        public static List<KeyValuePair<string, byte[]>> Read(string dir)
        {
            string backup = Path.Combine(dir, Folder);
            var files = ReadFiles(backup, backup: true);
            if (File.ReadAllText(Path.Combine(backup, Checksums)) != Hashes(files))
            {
                throw new InvalidDataException("The SyncGuard backup is incomplete or corrupt.");
            }

            return files;
        }

        private static List<KeyValuePair<string, byte[]>> ReadFiles(string path, bool backup)
        {
            var files = new List<KeyValuePair<string, byte[]>>();
            foreach (string name in InstallerCore.PayloadFiles)
            {
                string file = Path.Combine(path, name);
                if (name != "SyncGuard.pdb" || File.Exists(file))
                {
                    files.Add(new KeyValuePair<string, byte[]>(name, File.ReadAllBytes(file)));
                }
            }

            string update = Path.Combine(path, Package);
            if (File.Exists(update))
            {
                files.Add(new KeyValuePair<string, byte[]>(Package, File.ReadAllBytes(update)));
            }

            string settings = Path.Combine(path, Settings);
            files.Add(new KeyValuePair<string, byte[]>(Settings, backup ? File.ReadAllBytes(settings) : PinnedSettings(settings)));
            return files;
        }

        private static byte[] PinnedSettings(string path)
        {
            var doc = new XmlDocument { XmlResolver = null };
            if (File.Exists(path))
            {
                using (var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
                {
                    doc.Load(reader);
                }
            }
            else
            {
                doc.LoadXml("<Settings/>");
            }

            XmlElement root = doc.DocumentElement ?? throw new InvalidDataException("Missing SyncGuard settings.");
            if (root.Name != "Settings")
            {
                throw new InvalidDataException("Unrecognized SyncGuard settings.");
            }

            foreach (string name in new[] { "LockVersion", "AcceptUpdates" })
            {
                XmlElement element = root[name] ?? doc.CreateElement(name);
                element.InnerText = name == "LockVersion" ? "true" : "false";
                if (element.ParentNode == null)
                {
                    root.AppendChild(element);
                }
            }

            using (var stream = new MemoryStream())
            {
                doc.Save(stream);
                return stream.ToArray();
            }
        }

        // Checks for storage errors in local backups. Downloaded builds must pass the author's signature check.
        private static string Hashes(List<KeyValuePair<string, byte[]>> files)
        {
            var result = new StringBuilder();
            using (SHA256 hash = SHA256.Create())
            {
                foreach (var file in files)
                {
                    string digest = BitConverter.ToString(hash.ComputeHash(file.Value)).Replace("-", "").ToLowerInvariant();
                    result.Append(digest).Append("  ").Append(file.Key).Append('\n');
                }
            }
            return result.ToString();
        }

        public static void Remove(string dir)
        {
            string path = Path.Combine(dir, Folder);
            TryClean(path);
            TryClean(path + ".new");
            TryClean(path + ".old");
        }

        private static void TryClean(string path)
        {
            try
            {
                Clean(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Cleanup is best effort. A locked backup may be removed on a later run.
            }
        }

        // Even if a player put unrelated files here, never recursively delete them.
        private static void Clean(string path)
        {
            if (!Directory.Exists(path))
            {
                return;
            }

            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("A backup folder cannot be a link.");
            }

            foreach (string name in InstallerCore.PayloadFiles)
            {
                File.Delete(Path.Combine(path, name));
            }
            File.Delete(Path.Combine(path, Package));
            File.Delete(Path.Combine(path, Settings));
            File.Delete(Path.Combine(path, Checksums));
            Directory.Delete(path);
        }
    }
}
