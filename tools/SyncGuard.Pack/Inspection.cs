using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using SyncGuard.Core;
using SyncGuard.Logic;

namespace SyncGuard.Pack
{
    // Read managed binaries as data. Never load or execute the candidate or its installer.
    internal static class Inspection
    {
        public static int Verify(string root, string version, string revision, string mode)
        {
            bool signed = mode is "signed" or "signed-installer";
            Require(signed || mode is "payload" or "installer", "unknown verification mode");
            string dist = Path.Combine(root, "dist");
            string mod = Path.Combine(dist, "SyncGuard");
            var files = UpdatePackage.Files.ToDictionary(name => name, name => File.ReadAllBytes(Path.Combine(mod, name)));
            using var manifest = JsonDocument.Parse(files["Info.json"]);
            Require(manifest.RootElement.GetProperty("Id").GetString() == "SyncGuard"
                && manifest.RootElement.GetProperty("Version").GetString() == version, "wrong manifest");
            using var dll = new PEReader(new MemoryStream(files["SyncGuard.dll"]));
            CheckAssembly(dll, "SyncGuard", version);
            CheckSymbols(dll, files["SyncGuard.pdb"], root, version, revision);
            if (revision != "-")
            {
                CheckResources(dll, root, "src/SyncGuard", new Dictionary<string, byte[]>());
            }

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

        private static void CheckSymbols(PEReader file, byte[] symbols, string root, string version, string revision)
        {
            var cv = file.ReadDebugDirectory().Single(entry => entry.Type == DebugDirectoryEntryType.CodeView);
            using var provider = MetadataReaderProvider.FromPortablePdbStream(new MemoryStream(symbols));
            var pdb = provider.GetMetadataReader();
            var id = new BlobContentId(pdb.DebugMetadataHeader!.Id);
            Require(file.ReadCodeViewDebugDirectoryData(cv).Guid == id.Guid && cv.Stamp == id.Stamp,
                "PDB does not belong to this DLL");
            if (revision == "-")
            {
                return; // PR packaging may use the last tracked development build.
            }

            var md = file.GetMetadataReader();
            var attribute = md.GetAssemblyDefinition().GetCustomAttributes().Select(h => md.GetCustomAttribute(h))
                .Single(a => a.Constructor.Kind == HandleKind.MemberReference
                    && md.GetMemberReference((MemberReferenceHandle)a.Constructor).Parent is { Kind: HandleKind.TypeReference } parent
                    && md.GetString(md.GetTypeReference((TypeReferenceHandle)parent).Name) == "AssemblyInformationalVersionAttribute");
            var reader = md.GetBlobReader(attribute.Value);
            Require(reader.ReadUInt16() == 1 && reader.ReadSerializedString() == version + "+" + revision,
                "DLL was built for a different source commit");

            // The release build always runs at /build, with portable symbols and SHA-256 document hashes.
            var sources = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
                .Where(path => !path.Contains("/obj/") && !path.Contains("/bin/")).ToHashSet();
            sources.Add("installer/SyncGuard.Setup/InstallerCore.cs");
            sources.Add("installer/SyncGuard.Setup/UpdateBackup.cs");
            foreach (var handle in pdb.Documents)
            {
                var document = pdb.GetDocument(handle);
                string name = pdb.GetString(document.Name);
                if (name.StartsWith("/build/src/SyncGuard/obj/", StringComparison.Ordinal))
                {
                    continue;
                }
                const string prefix = "/build/";
                Require(name.StartsWith(prefix, StringComparison.Ordinal) && sources.Remove(name.Substring(prefix.Length)),
                    "unexpected PDB source: " + name);
                byte[] hash = SHA256.HashData(File.ReadAllBytes(Path.Combine(root, name.Substring(prefix.Length))));
                Require(hash.AsSpan().SequenceEqual(pdb.GetBlobBytes(document.Hash)), "changed source: " + name);
            }
            Require(sources.Count == 0, "missing PDB sources: " + string.Join(", ", sources));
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
