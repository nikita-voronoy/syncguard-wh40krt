using System;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Text.Json;
using SyncGuard.Logic;

namespace SyncGuard.Pack
{
    internal static partial class Inspection
    {
        // Keep an independent list so accidentally compiling update support fails verification.
        private static readonly string[] NexusExcludedSources =
        {
            "src/SyncGuard/Net/GitHubUpdates.cs",
            "src/SyncGuard/Net/Updater.cs",
            "src/SyncGuard/Core/SettingsMenu.Updates.cs",
            "src/SyncGuard/Core/UpdateKey.cs",
            "src/SyncGuard.Logic/GitHubRelease.cs",
            "src/SyncGuard.Logic/LegacyRollback.cs",
            "src/SyncGuard.Logic/UpdatePackage.cs",
            "src/SyncGuard.Logic/UpdatePlan.cs",
        };

        private static string NexusFolder(string dist)
        {
            string parent = Path.Combine(dist, "Nexus");
            string mod = Path.Combine(parent, "SyncGuard");
            foreach (string path in new[] { dist, parent, mod })
            {
                Require(!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint), "linked Nexus folder: " + path);
            }
            var expected = UpdatePackage.Files.ToHashSet(StringComparer.Ordinal);
            foreach (FileSystemInfo entry in new DirectoryInfo(mod).EnumerateFileSystemInfos())
            {
                Require(entry is FileInfo && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint)
                    && expected.Remove(entry.Name), "unexpected Nexus entry: " + entry.Name);
            }
            Require(expected.Count == 0, "missing Nexus files: " + string.Join(", ", expected));
            return mod;
        }

        private static void CheckNexusManifest(string root, JsonElement manifest, string version)
        {
            string template = File.ReadAllText(Path.Combine(root, "src/SyncGuard/Info.nexus.json"));
            using var expected = JsonDocument.Parse(template.Replace("@VERSION@", version));
            Require(JsonElement.DeepEquals(expected.RootElement, manifest), "wrong Nexus manifest");
        }

        // Local builds may record paths relative to the checkout or absolute paths under it.
        // A release with a source revision always uses the original /build/ path check.
        private static string LocalDocument(string root, string name)
        {
            string prefix = Path.TrimEndingDirectorySeparator(root).Replace('\\', '/') + "/";
            name = name.Replace('\\', '/');
            if (name.StartsWith(prefix, StringComparison.Ordinal))
            {
                return "/build/" + name.Substring(prefix.Length);
            }
            if (name.StartsWith("./", StringComparison.Ordinal))
            {
                name = name.Substring(2);
            }
            return Path.IsPathRooted(name) ? name : "/build/" + name;
        }

        private static void CheckNexusCode(MetadataReader md)
        {
            foreach (var handle in md.TypeDefinitions)
            {
                CheckNexusType(md.GetString(md.GetTypeDefinition(handle).Name));
            }
            foreach (var handle in md.TypeReferences)
            {
                CheckNexusType(md.GetString(md.GetTypeReference(handle).Name));
            }
            foreach (var handle in md.AssemblyReferences)
            {
                string name = md.GetString(md.GetAssemblyReference(handle).Name);
                Require(name != "System.Net.Http" && !name.StartsWith("UnityEngine.UnityWebRequest", StringComparison.Ordinal),
                    "web client assembly in Nexus DLL: " + name);
            }
            // Only inspect managed string literals. Both editions embed the same translated UI text.
            for (var h = md.GetNextHandle(default(UserStringHandle)); !h.IsNil; h = md.GetNextHandle(h))
            {
                string value = md.GetUserString(h);
                Require(!value.Contains("https://", StringComparison.OrdinalIgnoreCase)
                    && !value.Contains("http://", StringComparison.OrdinalIgnoreCase)
                    && !value.Contains(UpdatePackage.FileName, StringComparison.OrdinalIgnoreCase),
                    "download address or update package in Nexus DLL");
            }
        }

        private static void CheckNexusType(string name)
        {
            Require(name is not ("GitHubUpdates" or "BoundedDownload" or "Updater" or "UpdateKey" or "GitHubRelease"
                or "LegacyRollback" or "UpdatePackage" or "UpdatePlan" or "InstallerCore" or "UpdateBackup"
                or "RsaPublicKey" or "RsaSignature" or "UnityWebRequest" or "DownloadHandler" or "DownloadHandlerScript"
                or "WebClient" or "WebRequest" or "HttpWebRequest"
                or "HttpClient" or "WWW"), "update or web client type in Nexus DLL: " + name);
        }
    }
}
