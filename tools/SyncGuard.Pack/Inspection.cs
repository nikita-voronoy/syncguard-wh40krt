using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SyncGuard.Core;
using SyncGuard.Generator;
using SyncGuard.Logic;

namespace SyncGuard.Pack
{
    // Read managed binaries as data. Never load or execute the candidate or its installer.
    internal static partial class Inspection
    {
        public static int Verify(string root, string version, string revision, string mode)
        {
            bool signed = mode is "signed" or "signed-installer";
            bool nexus = mode == "nexus";
            Require(nexus || signed || mode is "payload" or "installer", "unknown verification mode");
            string dist = Path.Combine(root, "dist");
            string mod = nexus ? NexusFolder(dist) : Path.Combine(dist, "SyncGuard");
            var files = UpdatePackage.Files.ToDictionary(name => name, name => File.ReadAllBytes(Path.Combine(mod, name)));
            using var manifest = JsonDocument.Parse(files["Info.json"]);
            Require(manifest.RootElement.GetProperty("Id").GetString() == "SyncGuard"
                && manifest.RootElement.GetProperty("Version").GetString() == version, "wrong manifest");
            using var dll = new PEReader(new MemoryStream(files["SyncGuard.dll"]));
            CheckAssembly(dll, "SyncGuard", version);
            if (nexus)
            {
                CheckNexusManifest(root, manifest.RootElement, version);
                CheckNexusCode(dll.GetMetadataReader());
            }
            if (nexus || revision != "-")
            {
                CheckResources(dll, root, "src/SyncGuard", new Dictionary<string, byte[]>());
            }

            CheckSymbols(dll, files["SyncGuard.pdb"], root, version, revision, nexus);
            string update = Path.Combine(mod, UpdatePackage.FileName);
            Require(File.Exists(update) == signed, signed ? "missing signed update" : "unexpected update");
            if (signed)
            {
                var key = RsaPublicKey.FromBase64(UpdateKey.Modulus, UpdateKey.Exponent);
                byte[] bytes = File.ReadAllBytes(update);
                var package = UpdatePackage.Open(bytes, key, out string problem)
                    ?? throw new InvalidDataException("invalid update: " + problem);
                Require(package.Version == version, "wrong update version");
                foreach (var item in package.Content)
                {
                    Require(files[item.Key].AsSpan().SequenceEqual(item.Value), "signed file differs: " + item.Key);
                }
                files.Add(UpdatePackage.FileName, bytes);
            }

            if (mode is "installer" or "signed-installer")
            {
                using var exe = new PEReader(File.OpenRead(Path.Combine(dist, $"SyncGuard-{version}-Setup.exe")));
                CheckAssembly(exe, "SyncGuard-Setup", version);
                CheckResources(exe, root, "installer/SyncGuard.Setup",
                    files.ToDictionary(item => "payload/" + item.Key, item => item.Value));
            }
            Console.WriteLine($"Verified SyncGuard {version} ({mode}).");
            return 0;
        }

        private static void CheckAssembly(PEReader file, string name, string version)
        {
            var md = file.GetMetadataReader();
            var assembly = md.GetAssemblyDefinition();
            Require(md.GetString(assembly.Name) == name && assembly.Version == new Version(version + ".0"),
                $"expected {name} {version}, found {md.GetString(assembly.Name)} {assembly.Version}");
        }

        private static void CheckSymbols(PEReader file, byte[] symbols, string root, string version, string revision, bool nexus)
        {
            var cv = file.ReadDebugDirectory().Single(entry => entry.Type == DebugDirectoryEntryType.CodeView);
            using var provider = MetadataReaderProvider.FromPortablePdbStream(new MemoryStream(symbols));
            var pdb = provider.GetMetadataReader();
            var id = new BlobContentId(pdb.DebugMetadataHeader!.Id);
            Require(file.ReadCodeViewDebugDirectoryData(cv).Guid == id.Guid && cv.Stamp == id.Stamp,
                "PDB does not belong to this DLL");
            if (!nexus && revision == "-")
            {
                return; // PR packaging may use the last tracked development build.
            }

            var md = file.GetMetadataReader();
            var attribute = md.GetAssemblyDefinition().GetCustomAttributes().Select(h => md.GetCustomAttribute(h))
                .Single(a => a.Constructor.Kind == HandleKind.MemberReference
                    && md.GetMemberReference((MemberReferenceHandle)a.Constructor).Parent is { Kind: HandleKind.TypeReference } parent
                    && md.GetString(md.GetTypeReference((TypeReferenceHandle)parent).Name) == "AssemblyInformationalVersionAttribute");
            var reader = md.GetBlobReader(attribute.Value);
            string? info = reader.ReadUInt16() == 1 ? reader.ReadSerializedString() : null;
            Require(revision == "-"
                ? info == version || info?.StartsWith(version + "+", StringComparison.Ordinal) == true
                : info == version + "+" + revision, "DLL was built for a different source commit");

            CheckSources(pdb, root, nexus, local: revision == "-");
        }

        // Release builds run at /build and use portable symbols with SHA-256 document hashes.
        private static void CheckSources(MetadataReader pdb, string root, bool nexus, bool local)
        {
            var sources = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
                .Where(path => !path.Contains("/obj/") && !path.Contains("/bin/")).ToHashSet();
            if (nexus)
            {
                sources.ExceptWith(NexusExcludedSources);
            }
            else
            {
                sources.Add("installer/SyncGuard.Setup/InstallerCore.cs");
                sources.Add("installer/SyncGuard.Setup/UpdateBackup.cs");
            }

            var generated = GeneratedSources(root);
            string obj = nexus ? "/build/src/SyncGuard/obj/Nexus/" : "/build/src/SyncGuard/obj/";
            foreach (var handle in pdb.Documents)
            {
                var document = pdb.GetDocument(handle);
                string name = pdb.GetString(document.Name);
                if (local)
                {
                    name = LocalDocument(root, name);
                }

                byte[] hash = pdb.GetBlobBytes(document.Hash);
                if (name.StartsWith(obj, StringComparison.Ordinal))
                {
                    CheckGeneratedSource(name.Substring(obj.Length), hash, generated);
                    continue;
                }

                const string prefix = "/build/";
                Require(name.StartsWith(prefix, StringComparison.Ordinal) && sources.Remove(name.Substring(prefix.Length)),
                    "unexpected PDB source: " + name);
                byte[] bytes = File.ReadAllBytes(Path.Combine(root, name.Substring(prefix.Length)));
                Require(SHA256.HashData(bytes).AsSpan().SequenceEqual(hash), "changed source: " + name);
            }

            Require(generated.Count == 0, "missing generated sources: " + string.Join(", ", generated.Keys));
            Require(sources.Count == 0, "missing PDB sources: " + string.Join(", ", sources));
        }

        private static Dictionary<string, byte[]> GeneratedSources(string root)
        {
            const string generator = "SyncGuard.Generator/SyncGuard.Generator.CatalogGenerator/";
            var expected = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            string project = Path.Combine(root, "src/SyncGuard");
            string catalog = Path.Combine(project, "Fixes/FixCatalog.xml");
            if (!File.Exists(catalog))
            {
                // Releases before the catalog have no generator documents at all.
                return expected;
            }

            string fixes = FixCatalogSource.Render(File.ReadAllText(catalog));
            string keys = TextKeysSource.Render(File.ReadAllText(Path.Combine(project, "Localization/enGB.xml")));
            expected.Add(generator + "FixCatalog.g.cs", Encoding.UTF8.GetBytes(fixes));
            expected.Add(generator + "TextKeys.g.cs", Encoding.UTF8.GetBytes(keys));
            return expected;
        }

        private static void CheckGeneratedSource(string path, byte[] hash, Dictionary<string, byte[]> expected)
        {
            string[] parts = path.Split('/', 2);
            Require(parts.Length == 2 && parts[0] is "Debug" or "Release", "unexpected PDB configuration: " + path);
            if (parts[1] == "SyncGuard.AssemblyInfo.cs")
            {
                return;
            }

            Require(expected.Remove(parts[1], out byte[]? bytes), "unexpected generated PDB source: " + path);
            Require(SHA256.HashData(bytes!).AsSpan().SequenceEqual(hash), "changed generated source: " + path);
        }

        private static void CheckResources(PEReader file, string root, string project, Dictionary<string, byte[]> expected)
        {
            expected.Add("SyncGuard.LICENSE", File.ReadAllBytes(Path.Combine(root, "LICENSE")));
            foreach (string path in Directory.EnumerateFiles(Path.Combine(root, project, "Localization"), "*.xml"))
            {
                expected.Add("SyncGuard.Localization." + Path.GetFileName(path), File.ReadAllBytes(path));
            }
            var md = file.GetMetadataReader();
            var block = file.GetSectionData(file.PEHeaders.CorHeader!.ResourcesDirectory.RelativeVirtualAddress);
            foreach (var handle in md.ManifestResources)
            {
                var resource = md.GetManifestResource(handle);
                string name = md.GetString(resource.Name);
                Require(resource.Implementation.IsNil, "external resource: " + name);
                int offset = checked((int)resource.Offset);
                int length = BinaryPrimitives.ReadInt32LittleEndian(block.GetContent(offset, 4).AsSpan());
                Require(expected.Remove(name, out byte[]? data) && data.Length == length
                    && data.AsSpan().SequenceEqual(block.GetContent(checked(offset + 4), length).AsSpan()),
                    "unexpected or mismatched resource: " + name);
            }
            Require(expected.Count == 0, "missing resources: " + string.Join(", ", expected.Keys));
        }

        private static void Require(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidDataException(message);
            }
        }
    }
}
