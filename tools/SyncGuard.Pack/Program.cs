using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using SyncGuard.Core;
using SyncGuard.Logic;

namespace SyncGuard.Pack
{
    /// <summary>
    /// The signing side of the mod's updates. The private key never leaves the machine that builds
    /// the mod; the public half is compiled into the mod, which accepts a new version from another
    /// player only if it is signed with that key.
    /// </summary>
    internal static class Program
    {
        private const int KeyBits = 3072;

        private static int Main(string[] args)
        {
            try
            {
                if (args.Length == 3 && args[0] == "keygen")
                {
                    return KeyGen(args[1], args[2]);
                }

                if (args.Length == 7 && args[0] == "pack")
                {
                    return Pack(args[1], args[2], args[3], new[] { args[4], args[5], args[6] });
                }

                if (args.Length == 4 && args[0] == "sign")
                {
                    return Release(args[1], args[2], args[3]);
                }

                if (args.Length == 3 && args[0] == "assemble")
                {
                    return Release(args[1], args[2], null);
                }

                if (args.Length == 5 && args[0] == "verify")
                {
                    return Inspection.Verify(Path.GetFullPath(args[1]), args[2], args[3], args[4]);
                }

                if (args.Length == 3 && args[0] == "check")
                {
                    return CheckPackage(args[1], args[2]);
                }

                Console.Error.WriteLine("usage: verify <root> <version> <revision|-> <payload|signed|installer|signed-installer|nexus> | keygen <private key> <public key .cs> | pack <private key> <version> <output> <dll> <pdb> <Info.json> | check <package> <public key .cs> | sign <mod folder> <signature> <private key> | assemble <mod folder> <signature>");
                return 2;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("SyncGuard.Pack: " + e.Message);
                return 1;
            }
        }

        private static int KeyGen(string privatePath, string publicCsPath)
        {
            if (File.Exists(privatePath))
            {
                // A new key would cut every installed copy off from updates signed with it.
                Console.Error.WriteLine("A key already exists at " + privatePath + "; it is left alone.");
                return 1;
            }

            using (RSA rsa = RSA.Create(KeyBits))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(privatePath))!);
                File.WriteAllText(privatePath, rsa.ExportPkcs8PrivateKeyPem() + "\n");
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(privatePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }

                RSAParameters parameters = rsa.ExportParameters(false);
                File.WriteAllText(publicCsPath, PublicKeySource(parameters.Modulus!, parameters.Exponent!));
            }

            Console.WriteLine("Private key: " + privatePath + " (keep it on this machine only)");
            Console.WriteLine("Public key:  " + publicCsPath);
            return 0;
        }

        private static int Pack(string privatePath, string version, string output, string[] paths)
        {
            var files = new List<KeyValuePair<string, byte[]>>();
            for (int i = 0; i < UpdatePackage.Files.Length; i++)
            {
                if (Path.GetFileName(paths[i]) != UpdatePackage.Files[i])
                {
                    throw new ArgumentException("expected " + UpdatePackage.Files[i] + " but got " + paths[i]);
                }

                files.Add(new KeyValuePair<string, byte[]>(UpdatePackage.Files[i], File.ReadAllBytes(paths[i])));
            }

            byte[] body = UpdatePackage.Body(version, files);
            byte[] package;
            RsaPublicKey key;
            using (RSA rsa = RSA.Create())
            {
                rsa.ImportFromPem(File.ReadAllText(privatePath));
                package = UpdatePackage.Assemble(body, rsa.SignData(body, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
                RSAParameters parameters = rsa.ExportParameters(false);
                key = new RsaPublicKey(parameters.Modulus!, parameters.Exponent!);
            }

            // What the mod will do with it, done here first: a package that does not open must not ship.
            if (UpdatePackage.Open(package, key, out string problem) == null)
            {
                throw new InvalidOperationException("the package just made does not open: " + problem);
            }

            if (package.Length > UpdatePackage.MaxBytes)
            {
                throw new InvalidOperationException("the package is larger than the mod accepts");
            }

            File.WriteAllBytes(output, package);
            Console.WriteLine("Signed update package " + version + ": " + output + " (" + package.Length + " bytes)");
            return 0;
        }

        // The maintainer signs once, offline. CI has only the detached signature and must reproduce
        // exactly the same body after version assignment, including symbols and Info.json bytes.
        private static int Release(string directory, string signaturePath, string? privatePath)
        {
            var files = new List<KeyValuePair<string, byte[]>>();
            foreach (string name in UpdatePackage.Files)
            {
                files.Add(new KeyValuePair<string, byte[]>(name, File.ReadAllBytes(Path.Combine(directory, name))));
            }

            using var info = JsonDocument.Parse(files[2].Value);
            string version = info.RootElement.GetProperty("Version").GetString() ?? "";
            if (info.RootElement.GetProperty("Id").GetString() != "SyncGuard" || !Version.TryParse(version, out _)
                || Path.GetFileName(signaturePath) != version + ".sig")
            {
                throw new InvalidDataException("Expected a SyncGuard manifest and a matching version.sig.");
            }

            byte[] body = UpdatePackage.Body(version, files);
            byte[] signature;
            if (privatePath != null)
            {
                using RSA rsa = RSA.Create();
                rsa.ImportFromPem(File.ReadAllText(privatePath));
                signature = rsa.SignData(body, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            }
            else
            {
                signature = Convert.FromBase64String(File.ReadAllText(signaturePath));
            }

            byte[] bytes = UpdatePackage.Assemble(body, signature);
            var key = RsaPublicKey.FromBase64(UpdateKey.Modulus, UpdateKey.Exponent);
            if (UpdatePackage.Open(bytes, key, out string problem) == null)
            {
                throw new InvalidDataException("Cannot verify this release: " + problem);
            }

            if (privatePath != null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(signaturePath))!);
                File.WriteAllText(signaturePath, Convert.ToBase64String(signature) + "\n");
                Console.WriteLine("Signed the exact SyncGuard " + version + " payload.");
            }
            else
            {
                File.WriteAllBytes(Path.Combine(directory, UpdatePackage.FileName), bytes);
                Console.WriteLine("Reconstructed and verified SyncGuard.update for " + version);
            }

            return 0;
        }

        private static int CheckPackage(string packagePath, string publicCsPath)
        {
            string source = File.ReadAllText(publicCsPath);
            Match modulus = Regex.Match(source, "Modulus\\s*=\\s*\"([^\"]+)\"");
            Match exponent = Regex.Match(source, "Exponent\\s*=\\s*\"([^\"]+)\"");
            if (!modulus.Success || !exponent.Success)
            {
                throw new InvalidDataException("no public key in " + publicCsPath);
            }

            UpdatePackage? package = UpdatePackage.Open(
                File.ReadAllBytes(packagePath), RsaPublicKey.FromBase64(modulus.Groups[1].Value, exponent.Groups[1].Value), out string problem);
            if (package == null)
            {
                Console.Error.WriteLine("NOT accepted by the key in the mod: " + problem);
                return 1;
            }

            Console.WriteLine("Accepted by the key in the mod: version " + package.Version + ", " + package.Content.Count + " files");
            return 0;
        }

        private static string PublicKeySource(byte[] modulus, byte[] exponent)
        {
            return "namespace SyncGuard.Core\n{\n"
                + "    /// <summary>\n"
                + "    /// The public half of the key that update packages are signed with (RSA, " + (modulus.Length * 8) + " bits).\n"
                + "    /// Made by tools/SyncGuard.Pack keygen. The private half stays with whoever builds the mod;\n"
                + "    /// replacing this key cuts every installed copy off from updates signed with the old one.\n"
                + "    /// </summary>\n"
                + "    internal static class UpdateKey\n    {\n"
                + "        public const string Modulus = \"" + Convert.ToBase64String(modulus) + "\";\n\n"
                + "        public const string Exponent = \"" + Convert.ToBase64String(exponent) + "\";\n"
                + "    }\n}\n";
        }
    }
}
