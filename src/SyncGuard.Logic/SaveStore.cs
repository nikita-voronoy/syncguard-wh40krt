using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;

namespace SyncGuard.Logic
{
    /// <summary>
    /// The saves a machine keeps so that the next one can travel as a difference, in a folder of the
    /// mod's own. The game never touches these files, and they are not saves it could load: each is
    /// a list of a save's files, packed one by one.
    ///
    /// Two sorts are kept apart, each with its own limit so that one cannot push the other out:
    /// saves that travelled between players (sent or received here), and saves of this machine's own
    /// that the mod has read. A file is named after the id of what it holds.
    ///
    /// A save that falls out of its limit is not deleted at once. It is set aside: no longer named
    /// to other machines, but still there for a package to be rebuilt from, and deleted ten minutes
    /// later. Another machine may have prepared a package a moment ago, counting on what this one
    /// told it before; what was told must stay true for a while after it stops being said.
    /// </summary>
    public sealed class SaveStore
    {
        /// <summary>Each takes five to nine megabytes on disk.</summary>
        private const int KeepTravelled = 3;

        private const int KeepOwn = 2;

        private const string Travelled = ".sgb";
        private const string Own = ".sgo";
        private const string SetAside = ".old";

        /// <summary>How long a save that fell out of its limit is still kept for rebuilding.</summary>
        public static readonly TimeSpan Grace = TimeSpan.FromMinutes(10);

        private readonly string _folder;
        private readonly object _gate = new object();
        private int _version;

        public SaveStore(string folder)
        {
            _folder = folder;
        }

        /// <summary>Changes whenever the set of stored saves does; other machines are told again when it has.</summary>
        public int Version => Volatile.Read(ref _version);

        /// <summary>Ids of what is stored: the saves that travelled first, most recently used first in each sort.</summary>
        public List<byte[]> Ids()
        {
            var ids = new List<byte[]>();
            lock (_gate)
            {
                foreach (string sort in new[] { Travelled, Own })
                {
                    foreach (FileInfo file in Files(sort))
                    {
                        byte[]? id = IdOf(file.Name);
                        if (id != null && !Contains(ids, id))
                        {
                            ids.Add(id);
                        }
                    }
                }
            }

            return ids;
        }

        public bool Has(byte[] id)
        {
            lock (_gate)
            {
                return File.Exists(PathOf(id, Travelled)) || File.Exists(PathOf(id, Own));
            }
        }

        /// <summary>Null if there is no such stored save or its file cannot be read; a file that cannot be read is removed.</summary>
        public SaveBase? Open(byte[] id)
        {
            lock (_gate)
            {
                return OpenFile(PathOf(id, Travelled), id) ?? OpenFile(PathOf(id, Own), id);
            }
        }

        /// <summary>Everything that is stored and can be read, in the order of <see cref="Ids"/>: what other machines are told about.</summary>
        public List<SaveBase> OpenAll()
        {
            var all = new List<SaveBase>();
            foreach (byte[] id in Ids())
            {
                SaveBase? stored = Open(id);
                if (stored != null)
                {
                    all.Add(stored);
                }
            }

            return all;
        }

        /// <summary>The same and, after it, what has been set aside: everything a package may be rebuilt from.</summary>
        public List<SaveBase> OpenAllForRebuilding()
        {
            List<SaveBase> all = OpenAll();
            lock (_gate)
            {
                foreach (string sort in new[] { Travelled, Own })
                {
                    foreach (FileInfo file in Files(sort + SetAside))
                    {
                        byte[]? id = IdOf(Path.GetFileNameWithoutExtension(file.Name));
                        SaveBase? stored = id != null ? OpenFile(file.FullName, id) : null;
                        if (stored != null)
                        {
                            all.Add(stored);
                        }
                    }
                }
            }

            return all;
        }

        /// <summary>Keeps a save that travelled between players.</summary>
        public void Save(byte[] id, byte[] file)
        {
            Put(id, file, Travelled, KeepTravelled);
        }

        /// <summary>Keeps a save of this machine's own.</summary>
        public void SaveOwn(byte[] id, byte[] file)
        {
            Put(id, file, Own, KeepOwn);
        }

        /// <summary>Drops everything. What is kept here is only ever a shortcut; without it saves travel whole.</summary>
        public void Clear()
        {
            lock (_gate)
            {
                foreach (string sort in new[] { Travelled, Own, Travelled + SetAside, Own + SetAside })
                {
                    foreach (FileInfo file in Files(sort))
                    {
                        Remove(file.FullName);
                    }
                }

                Interlocked.Increment(ref _version);
            }
        }

        private void Put(byte[] id, byte[] file, string sort, int keep)
        {
            lock (_gate)
            {
                Directory.CreateDirectory(_folder);
                string path = PathOf(id, sort);
                if (File.Exists(path))
                {
                    // Used again: it moves to the front.
                    File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                }
                else
                {
                    string partial = path + ".part";
                    File.WriteAllBytes(partial, file);
                    File.Move(partial, path);
                }

                // It is in use again, whatever was set aside under its name.
                Remove(path + SetAside);

                List<FileInfo> files = Files(sort);
                for (int i = keep; i < files.Count; i++)
                {
                    try
                    {
                        string aside = files[i].FullName + SetAside;
                        Remove(aside);
                        File.Move(files[i].FullName, aside);
                        File.SetLastWriteTimeUtc(aside, DateTime.UtcNow);
                    }
                    catch (Exception)
                    {
                        Remove(files[i].FullName);
                    }
                }

                // And what was set aside long enough ago goes for good.
                foreach (string old in new[] { Travelled + SetAside, Own + SetAside })
                {
                    foreach (FileInfo aside in Files(old))
                    {
                        if (DateTime.UtcNow - aside.LastWriteTimeUtc > Grace)
                        {
                            Remove(aside.FullName);
                        }
                    }
                }

                Interlocked.Increment(ref _version);
            }
        }

        private SaveBase? OpenFile(string path, byte[] id)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return null;
                }

                SaveBase stored = SaveBase.Open(File.ReadAllBytes(path));
                if (!SaveFormat.Same(stored.Id, id))
                {
                    throw new InvalidDataException("the file holds another save than its name says");
                }

                return stored;
            }
            catch (Exception)
            {
                Remove(path);
                Interlocked.Increment(ref _version);
                return null;
            }
        }

        private string PathOf(byte[] id, string sort)
        {
            return Path.Combine(_folder, SaveFormat.Hex(id) + sort);
        }

        private List<FileInfo> Files(string sort)
        {
            var files = new List<FileInfo>();
            if (!Directory.Exists(_folder))
            {
                return files;
            }

            foreach (string path in Directory.GetFiles(_folder, "*" + sort))
            {
                files.Add(new FileInfo(path));
            }

            files.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
            return files;
        }

        private static bool Contains(List<byte[]> ids, byte[] id)
        {
            foreach (byte[] other in ids)
            {
                if (SaveFormat.Same(other, id))
                {
                    return true;
                }
            }

            return false;
        }

        private static byte[]? IdOf(string fileName)
        {
            string name = Path.GetFileNameWithoutExtension(fileName);
            if (name.Length != 64)
            {
                return null;
            }

            var id = new byte[32];
            for (int i = 0; i < 32; i++)
            {
                if (!byte.TryParse(name.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out id[i]))
                {
                    return null;
                }
            }

            return id;
        }

        private static void Remove(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception)
            {
                // It stays, unused: nothing is ever read from a file whose content does not match its id.
            }
        }
    }
}
