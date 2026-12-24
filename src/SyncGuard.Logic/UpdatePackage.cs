using System;
using System.Collections.Generic;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace SyncGuard.Logic
{
    /// <summary>The public half of the key that update packages are signed with.</summary>
    public sealed class RsaPublicKey
    {
        public RsaPublicKey(byte[] modulus, byte[] exponent)
        {
            Modulus = modulus;
            Exponent = exponent;
        }

        /// <summary>Big-endian, as RSA parameters are written.</summary>
        public byte[] Modulus { get; }

        public byte[] Exponent { get; }

        public static RsaPublicKey FromBase64(string modulus, string exponent)
        {
            return new RsaPublicKey(Convert.FromBase64String(modulus), Convert.FromBase64String(exponent));
        }
    }

    /// <summary>
    /// Checks an RSA signature (PKCS #1 v1.5 over SHA-256) with nothing but big-number arithmetic,
    /// so that it behaves the same on every runtime the mod and its tools run on.
    ///
    /// The check builds the one block a valid signature must decrypt to and compares the whole
    /// block. It never parses what came out of the signature, which is where lenient checks
    /// have let forged signatures through.
    /// </summary>
    public static class RsaSignature
    {
        /// <summary>Keys shorter than this are not accepted at all.</summary>
        public const int MinKeyBytes = 256;

        // DER prefix of a DigestInfo for SHA-256 (RFC 8017, section 9.2, note 1).
        private static readonly byte[] Sha256Prefix =
        {
            0x30, 0x31, 0x30, 0x0d, 0x06, 0x09, 0x60, 0x86, 0x48, 0x01, 0x65, 0x03, 0x04, 0x02, 0x01, 0x05, 0x00, 0x04, 0x20,
        };

        public static bool Verify(byte[]? data, byte[]? signature, RsaPublicKey? key)
        {
            if (data == null || signature == null || key == null)
            {
                return false;
            }

            byte[] modulus = TrimLeadingZeros(key.Modulus);
            int size = modulus.Length;
            if (size < MinKeyBytes || signature.Length != size)
            {
                return false;
            }

            BigInteger n = Unsigned(modulus);
            BigInteger s = Unsigned(signature);
            BigInteger e = Unsigned(key.Exponent);
            if (s >= n || e < 3)
            {
                return false;
            }

            byte[] block = FixedLength(BigInteger.ModPow(s, e, n), size);
            byte[] hash;
            using (SHA256 sha = SHA256.Create())
            {
                hash = sha.ComputeHash(data);
            }

            // 00 01 FF .. FF 00 <DigestInfo> <hash>
            var expected = new byte[size];
            int tail = Sha256Prefix.Length + hash.Length;
            expected[1] = 0x01;
            for (int i = 2; i < size - tail - 1; i++)
            {
                expected[i] = 0xFF;
            }

            Buffer.BlockCopy(Sha256Prefix, 0, expected, size - tail, Sha256Prefix.Length);
            Buffer.BlockCopy(hash, 0, expected, size - hash.Length, hash.Length);

            int difference = 0;
            for (int i = 0; i < size; i++)
            {
                difference |= block[i] ^ expected[i];
            }

            return difference == 0;
        }

        private static byte[] TrimLeadingZeros(byte[] value)
        {
            int start = 0;
            while (start < value.Length - 1 && value[start] == 0)
            {
                start++;
            }

            if (start == 0)
            {
                return value;
            }

            var trimmed = new byte[value.Length - start];
            Buffer.BlockCopy(value, start, trimmed, 0, trimmed.Length);
            return trimmed;
        }

        // BigInteger reads little-endian two's complement; a zero on top keeps the number positive.
        private static BigInteger Unsigned(byte[] bigEndian)
        {
            var little = new byte[bigEndian.Length + 1];
            for (int i = 0; i < bigEndian.Length; i++)
            {
                little[i] = bigEndian[bigEndian.Length - 1 - i];
            }

            return new BigInteger(little);
        }

        private static byte[] FixedLength(BigInteger value, int size)
        {
            byte[] little = value.ToByteArray();
            var big = new byte[size];
            for (int i = 0; i < little.Length && i < size; i++)
            {
                big[size - 1 - i] = little[i];
            }

            return big;
        }
    }

    /// <summary>
    /// A new version of the mod as one signed file, small enough to hand from player to player
    /// over the game's own connection.
    ///
    /// Layout: "SGUP1", the signature (length, bytes), then the body the signature covers:
    /// the version (length, UTF-8), the number of files, and each file (name, length, bytes).
    /// All lengths are 32-bit little-endian.
    ///
    /// A package is taken apart only after its signature has been checked against the key built
    /// into the mod, and only if it holds exactly the files the mod consists of. Who delivered
    /// it does not matter: without the private key nobody can make one.
    /// </summary>
    public sealed class UpdatePackage
    {
        public const string FileName = "SyncGuard.update";

        /// <summary>No package is larger than this; nothing larger is even looked at.</summary>
        public const int MaxBytes = 4 * 1024 * 1024;

        private static readonly byte[] Magic = { (byte)'S', (byte)'G', (byte)'U', (byte)'P', (byte)'1' };

        /// <summary>The files a package may hold, and must: the mod itself, its symbols, its manifest.</summary>
        public static readonly string[] Files = { "SyncGuard.dll", "SyncGuard.pdb", "Info.json" };

        private UpdatePackage(string version, List<KeyValuePair<string, byte[]>> content)
        {
            Version = version;
            Content = content;
        }

        public string Version { get; }

        public List<KeyValuePair<string, byte[]>> Content { get; }

        /// <summary>The part of a package that gets signed.</summary>
        public static byte[] Body(string version, IList<KeyValuePair<string, byte[]>> files)
        {
            var body = new List<byte>();
            AppendBlock(body, Encoding.UTF8.GetBytes(version));
            AppendInt(body, files.Count);
            foreach (KeyValuePair<string, byte[]> file in files)
            {
                AppendBlock(body, Encoding.UTF8.GetBytes(file.Key));
                AppendBlock(body, file.Value);
            }

            return body.ToArray();
        }

        public static byte[] Assemble(byte[] body, byte[] signature)
        {
            var package = new List<byte>(Magic.Length + 8 + signature.Length + body.Length);
            package.AddRange(Magic);
            AppendBlock(package, signature);
            package.AddRange(body);
            return package.ToArray();
        }

        /// <summary>
        /// Checks a package and takes it apart. Returns null, with the reason, if it is not a package,
        /// is not signed with the given key, or holds anything but the mod's own files.
        /// </summary>
        public static UpdatePackage? Open(byte[]? package, RsaPublicKey key, out string problem)
        {
            problem = string.Empty;
            if (package == null || package.Length < Magic.Length + 8 || package.Length > MaxBytes)
            {
                problem = "not an update package (wrong size)";
                return null;
            }

            for (int i = 0; i < Magic.Length; i++)
            {
                if (package[i] != Magic[i])
                {
                    problem = "not an update package";
                    return null;
                }
            }

            int position = Magic.Length;
            byte[]? signature = ReadBlock(package, ref position);
            if (signature == null)
            {
                problem = "the package is cut short";
                return null;
            }

            var body = new byte[package.Length - position];
            Buffer.BlockCopy(package, position, body, 0, body.Length);
            if (!RsaSignature.Verify(body, signature, key))
            {
                problem = "the signature is not the mod author's";
                return null;
            }

            // Signed by the right key: from here on a malformed body is the signer's mistake, not an attack,
            // but it is still refused.
            int at = 0;
            byte[]? version = ReadBlock(body, ref at);
            if (version == null || !TryReadInt(body, ref at, out int count) || count != Files.Length)
            {
                problem = "the package does not hold the mod's files";
                return null;
            }

            var content = new List<KeyValuePair<string, byte[]>>();
            for (int i = 0; i < count; i++)
            {
                byte[]? name = ReadBlock(body, ref at);
                byte[]? data = ReadBlock(body, ref at);
                if (name == null || data == null || Encoding.UTF8.GetString(name) != Files[i])
                {
                    problem = "the package does not hold the mod's files";
                    return null;
                }

                content.Add(new KeyValuePair<string, byte[]>(Files[i], data));
            }

            if (at != body.Length)
            {
                problem = "the package holds more than the mod's files";
                return null;
            }

            string text = Encoding.UTF8.GetString(version);
            if (!System.Version.TryParse(text, out _))
            {
                problem = "the package has no readable version";
                return null;
            }

            return new UpdatePackage(text, content);
        }

        /// <summary>True only if both are versions and the first is the higher one.</summary>
        public static bool IsNewer(string? candidate, string? current)
        {
            return System.Version.TryParse(candidate, out Version? a) && System.Version.TryParse(current, out Version? b)
                && a != null && b != null && a > b;
        }

        private static void AppendInt(List<byte> target, int value)
        {
            target.Add((byte)value);
            target.Add((byte)(value >> 8));
            target.Add((byte)(value >> 16));
            target.Add((byte)(value >> 24));
        }

        private static void AppendBlock(List<byte> target, byte[] block)
        {
            AppendInt(target, block.Length);
            target.AddRange(block);
        }

        private static bool TryReadInt(byte[] source, ref int position, out int value)
        {
            value = 0;
            if (position < 0 || position > source.Length - 4)
            {
                return false;
            }

            value = source[position] | (source[position + 1] << 8) | (source[position + 2] << 16) | (source[position + 3] << 24);
            position += 4;
            return true;
        }

        private static byte[]? ReadBlock(byte[] source, ref int position)
        {
            if (!TryReadInt(source, ref position, out int length) || length < 0 || length > source.Length - position)
            {
                return null;
            }

            var block = new byte[length];
            Buffer.BlockCopy(source, position, block, 0, length);
            position += length;
            return block;
        }
    }
}
