using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace SyncGuard.Logic.Tests
{
    /// <summary>The signed package a new version of the mod travels in from player to player.</summary>
    public static class UpdateTests
    {
        private static readonly RSA Signer = RSA.Create(3072);
        private static readonly RSA Stranger = RSA.Create(3072);

        public static void TestASignatureOfThePlatformIsAccepted()
        {
            byte[] data = Encoding.UTF8.GetBytes("the mod, version 0.7.0");
            byte[] signature = Signer.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

            Check.True(RsaSignature.Verify(data, signature, Key(Signer)), "a genuine signature");
            Check.True(!RsaSignature.Verify(Encoding.UTF8.GetBytes("the mod, version 0.7.1"), signature, Key(Signer)), "other data");
            Check.True(!RsaSignature.Verify(data, signature, Key(Stranger)), "another key");
            Check.True(!RsaSignature.Verify(data, Stranger.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), Key(Signer)), "a stranger's signature");
            Check.True(!RsaSignature.Verify(data, Signer.SignData(data, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1), Key(Signer)), "another hash");
            Check.True(!RsaSignature.Verify(data, Signer.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pss), Key(Signer)), "another padding");

            for (int i = 0; i < signature.Length; i += 37)
            {
                byte[] bent = (byte[])signature.Clone();
                bent[i] ^= 0x01;
                Check.True(!RsaSignature.Verify(data, bent, Key(Signer)), "one bit flipped at " + i);
            }

            Check.True(!RsaSignature.Verify(data, new byte[signature.Length], Key(Signer)), "all zeros");
            Check.True(!RsaSignature.Verify(data, new byte[10], Key(Signer)), "too short");
            Check.True(!RsaSignature.Verify(data, signature, null), "no key");

            using (RSA small = RSA.Create(1024))
            {
                Check.True(!RsaSignature.Verify(data, small.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), Key(small)), "a key too short to trust");
            }
        }

        public static void TestAPackageComesApartOnlyIfItIsGenuine()
        {
            byte[] package = Package("0.7.0", Signer);
            UpdatePackage? opened = UpdatePackage.Open(package, Key(Signer), out string problem);

            Check.True(opened != null, "a genuine package opens: " + problem);
            Check.Equal("0.7.0", opened!.Version, "version");
            Check.Equal(3, opened.Content.Count, "files");
            Check.Equal("SyncGuard.dll", opened.Content[0].Key, "first file");
            Check.Equal("dll bytes of 0.7.0", Encoding.UTF8.GetString(opened.Content[0].Value), "its content");

            Check.True(UpdatePackage.Open(Package("0.7.0", Stranger), Key(Signer), out problem) == null && problem.Contains("signature"), "signed by someone else");
            for (int i = 5; i < package.Length; i += 53)
            {
                byte[] bent = (byte[])package.Clone();
                bent[i] ^= 0x40;
                Check.True(UpdatePackage.Open(bent, Key(Signer), out _) == null, "one byte changed at " + i);
            }

            byte[] longer = new byte[package.Length + 1];
            Buffer.BlockCopy(package, 0, longer, 0, package.Length);
            Check.True(UpdatePackage.Open(longer, Key(Signer), out _) == null, "a byte appended");
            Check.True(UpdatePackage.Open(new byte[100], Key(Signer), out _) == null, "not a package");
            Check.True(UpdatePackage.Open(null, Key(Signer), out _) == null, "nothing");
            Check.True(UpdatePackage.Open(new byte[UpdatePackage.MaxBytes + 1], Key(Signer), out _) == null, "too large to look at");
        }

        public static void TestAGenuineSignatureOnTheWrongFilesIsStillRefused()
        {
            // Even the key's owner cannot use a package to put a file of another name into the mod folder.
            var files = new List<KeyValuePair<string, byte[]>>
            {
                new KeyValuePair<string, byte[]>("SyncGuard.dll", new byte[] { 1 }),
                new KeyValuePair<string, byte[]>("..\\..\\evil.dll", new byte[] { 2 }),
                new KeyValuePair<string, byte[]>("Info.json", new byte[] { 3 }),
            };
            byte[] body = UpdatePackage.Body("0.7.0", files);
            byte[] package = UpdatePackage.Assemble(body, Signer.SignData(body, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            Check.True(UpdatePackage.Open(package, Key(Signer), out string problem) == null && problem.Contains("files"), "another file name");

            files.RemoveAt(1);
            body = UpdatePackage.Body("0.7.0", files);
            package = UpdatePackage.Assemble(body, Signer.SignData(body, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            Check.True(UpdatePackage.Open(package, Key(Signer), out _) == null, "a file missing");

            byte[] versionless = UpdatePackage.Body("latest", Three("x"));
            package = UpdatePackage.Assemble(versionless, Signer.SignData(versionless, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            Check.True(UpdatePackage.Open(package, Key(Signer), out problem) == null && problem.Contains("version"), "no readable version");
        }

        public static void TestOnlyANewerVersionCountsAsAnUpdate()
        {
            Check.True(UpdatePackage.IsNewer("0.7.0", "0.6.4"), "newer");
            Check.True(UpdatePackage.IsNewer("0.6.10", "0.6.9"), "numbers, not text");
            Check.True(!UpdatePackage.IsNewer("0.6.4", "0.6.4"), "the same");
            Check.True(!UpdatePackage.IsNewer("0.6.3", "0.6.4"), "older: a genuine old build must not replace a newer one");
            Check.True(!UpdatePackage.IsNewer("?", "0.6.4"), "unreadable");
            Check.True(!UpdatePackage.IsNewer("0.7.0", null), "nothing to compare with");
        }

        public static void TestAPackageMakesTheWholeTripFromOneCopyToAnother()
        {
            // What the mod does with a package, end to end: split into messages, sent, put together by the
            // other copy, checked, and installed the way the installer installs.
            var files = new List<KeyValuePair<string, byte[]>>();
            var random = new Random(7);
            foreach (string name in UpdatePackage.Files)
            {
                var content = new byte[name.EndsWith(".dll", StringComparison.Ordinal) ? 200000 : 70000];
                random.NextBytes(content);
                files.Add(new KeyValuePair<string, byte[]>(name, content));
            }

            byte[] body = UpdatePackage.Body("0.7.0", files);
            byte[] package = UpdatePackage.Assemble(body, Signer.SignData(body, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

            var receiver = new FileAssembler(UpdatePackage.MaxBytes);
            ReceivedFile? arrived = null;
            List<byte[]> messages = FileCodec.Encode(0, FileKind.Update, 42, package);
            Check.True(messages.Count > 5, "a package does not fit in one message");
            foreach (byte[] message in messages)
            {
                Check.True(FileCodec.TryDecode(message, message.Length, out FilePart? part), "each message decodes");
                arrived = receiver.Add(2, part!);
            }

            Check.True(arrived != null && arrived.Kind == FileKind.Update, "the package arrives whole");
            UpdatePackage? opened = UpdatePackage.Open(arrived!.Content, Key(Signer), out string problem);
            Check.True(opened != null, "and opens: " + problem);
            Check.True(UpdatePackage.IsNewer(opened!.Version, "0.6.4"), "it is an update for a copy that runs 0.6.4");

            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "syncguard-update-" + Guid.NewGuid().ToString("N"));
            try
            {
                var toInstall = new List<KeyValuePair<string, byte[]>>(opened.Content)
                {
                    new KeyValuePair<string, byte[]>(UpdatePackage.FileName, arrived.Content),
                };
                SyncGuard.Setup.InstallerCore.Install(dir, toInstall);
                foreach (KeyValuePair<string, byte[]> file in files)
                {
                    byte[] onDisk = System.IO.File.ReadAllBytes(System.IO.Path.Combine(dir, file.Key));
                    Check.True(onDisk.Length == file.Value.Length && Convert.ToBase64String(onDisk) == Convert.ToBase64String(file.Value), file.Key + " is on disk as it was packed");
                }

                // The copy that received it can pass it on: what it kept is the same signed package.
                UpdatePackage? kept = UpdatePackage.Open(System.IO.File.ReadAllBytes(System.IO.Path.Combine(dir, UpdatePackage.FileName)), Key(Signer), out problem);
                Check.True(kept != null && kept.Version == "0.7.0", "the package itself is kept, still genuine");
            }
            finally
            {
                if (System.IO.Directory.Exists(dir))
                {
                    System.IO.Directory.Delete(dir, true);
                }
            }

            // One message of the trip replaced by a stranger: the package no longer opens.
            var tampered = new FileAssembler(UpdatePackage.MaxBytes);
            ReceivedFile? spoiled = null;
            for (int i = 0; i < messages.Count; i++)
            {
                byte[] message = (byte[])messages[i].Clone();
                if (i == 3)
                {
                    message[message.Length - 1] ^= 0xFF;
                }

                FileCodec.TryDecode(message, message.Length, out FilePart? part);
                spoiled = tampered.Add(2, part!);
            }

            Check.True(spoiled != null && UpdatePackage.Open(spoiled.Content, Key(Signer), out _) == null, "a changed message spoils the whole package");
        }

        private static byte[] Package(string version, RSA key)
        {
            byte[] body = UpdatePackage.Body(version, Three(version));
            return UpdatePackage.Assemble(body, key.SignData(body, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        }

        private static List<KeyValuePair<string, byte[]>> Three(string version)
        {
            return new List<KeyValuePair<string, byte[]>>
            {
                new KeyValuePair<string, byte[]>("SyncGuard.dll", Encoding.UTF8.GetBytes("dll bytes of " + version)),
                new KeyValuePair<string, byte[]>("SyncGuard.pdb", Encoding.UTF8.GetBytes("pdb bytes of " + version)),
                new KeyValuePair<string, byte[]>("Info.json", Encoding.UTF8.GetBytes("{ \"Version\": \"" + version + "\" }")),
            };
        }

        private static RsaPublicKey Key(RSA rsa)
        {
            RSAParameters parameters = rsa.ExportParameters(false);
            return new RsaPublicKey(parameters.Modulus!, parameters.Exponent!);
        }
    }
}
