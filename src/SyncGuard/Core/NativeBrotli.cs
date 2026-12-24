using System;
using System.IO;
using System.Runtime.InteropServices;
using SyncGuard.Logic;

namespace SyncGuard.Core
{
    /// <summary>
    /// Brotli from the game's own runtime.
    ///
    /// The Mono runtime the game runs on (mono-2.0-bdwgc.dll) carries a Brotli coder and exports
    /// it; the game itself never uses it. It packs a save to a little over half of what deflate,
    /// the game's choice, makes of it, in a second or two. Calling it needs no file of this mod's
    /// own: the library is already loaded, being the runtime.
    ///
    /// Whether it is really there is found out once, by packing and unpacking a few bytes. If it
    /// is not (another game version, another runtime), the mod says so and uses deflate.
    /// </summary>
    internal sealed class NativeBrotli : ISaveCodec
    {
        public const byte CodecId = 2;

        private const string WindowsLibrary = "mono-2.0-bdwgc";
        private const string UnixLibrary = "libmonobdwgc-2.0";

        // 9 of 11: the last two steps cost many times the time for a few percent.
        private const int Quality = 9;

        // The largest window the plain format allows, 16 MB: longer than any one file of a save.
        private const int Window = 24;

        private const int MaxManagedArray = 0x7FFFFFC7;

        private static readonly byte[] Nothing = new byte[1];
        private readonly bool _unix;

        private NativeBrotli(bool unix)
        {
            _unix = unix;
        }

        public byte Id => CodecId;

        /// <summary>Null if the runtime has no working Brotli.</summary>
        public static NativeBrotli? TryCreate(out string? problem)
        {
            problem = null;
            NativeBrotli? codec = ProbeLibrary(unix: false, out string? winProblem) ?? ProbeLibrary(unix: true, out _);
            if (codec == null)
            {
                problem = winProblem ?? "Brotli runtime symbols not found";
            }

            return codec;
        }

        private static NativeBrotli? ProbeLibrary(bool unix, out string? problem)
        {
            problem = null;
            try
            {
                var codec = new NativeBrotli(unix);
                var sample = new byte[4096];
                for (int i = 0; i < sample.Length; i++)
                {
                    sample[i] = (byte)(i * 7 % 61);
                }

                byte[] packed = codec.Pack(sample, 0, sample.Length);
                byte[] back = codec.Unpack(packed, 0, packed.Length, sample.Length);
                if (packed.Length >= sample.Length || !SaveFormat.Same(sample, back))
                {
                    problem = "it does not give back what was put in";
                    return null;
                }

                byte[] empty = codec.Pack(sample, 0, 0);
                if (codec.Unpack(empty, 0, empty.Length, 0).Length != 0)
                {
                    problem = "it does not handle an empty file";
                    return null;
                }

                return codec;
            }
            catch (Exception e)
            {
                problem = e.GetType().Name + ": " + e.Message;
                return null;
            }
        }

        public byte[] Pack(byte[] data, int offset, int count)
        {
            if (data == null || offset < 0 || count < 0 || offset > data.Length - count || count > SaveFormat.MaxEntryBytes)
            {
                throw new InvalidDataException("input range is out of bounds or exceeds maximum entry size");
            }

            ulong room = (_unix ? UnixMaxCompressedSize((UIntPtr)(ulong)count) : WinMaxCompressedSize((UIntPtr)(ulong)count)).ToUInt64();
            if (room == 0 || room > MaxManagedArray)
            {
                ulong fallback = (ulong)count + (ulong)(count >> 2) + 1024;
                if (fallback > MaxManagedArray)
                {
                    throw new InvalidDataException("input is too large to compress");
                }

                room = fallback;
            }

            var output = new byte[(int)room];
            byte[] source = count == 0 ? Nothing : data;
            GCHandle input = GCHandle.Alloc(source, GCHandleType.Pinned);
            GCHandle result = GCHandle.Alloc(output, GCHandleType.Pinned);
            try
            {
                UIntPtr size = (UIntPtr)room;
                IntPtr srcPtr = Marshal.UnsafeAddrOfPinnedArrayElement(source, count == 0 ? 0 : offset);
                int ok = _unix
                    ? UnixCompress(Quality, Window, 0, (UIntPtr)(ulong)count, srcPtr, ref size, result.AddrOfPinnedObject())
                    : WinCompress(Quality, Window, 0, (UIntPtr)(ulong)count, srcPtr, ref size, result.AddrOfPinnedObject());
                if (ok == 0 || size.ToUInt64() > room)
                {
                    throw new InvalidDataException("the Brotli coder refused the data");
                }

                Array.Resize(ref output, (int)size.ToUInt64());
                return output;
            }
            finally
            {
                input.Free();
                result.Free();
            }
        }

        public byte[] Unpack(byte[] packed, int offset, int count, int rawSize)
        {
            if (packed == null || offset < 0 || count <= 0 || offset > packed.Length - count || rawSize < 0 || rawSize > SaveFormat.MaxEntryBytes)
            {
                throw new InvalidDataException("packed data is empty, out of bounds, or names an invalid size");
            }

            // One byte of room even for an empty file: the coder is handed an address either way.
            var output = new byte[Math.Max(rawSize, 1)];
            GCHandle input = GCHandle.Alloc(packed, GCHandleType.Pinned);
            GCHandle result = GCHandle.Alloc(output, GCHandleType.Pinned);
            try
            {
                UIntPtr size = (UIntPtr)(ulong)rawSize;
                IntPtr srcPtr = Marshal.UnsafeAddrOfPinnedArrayElement(packed, offset);
                int outcome = _unix
                    ? UnixDecompress((UIntPtr)(ulong)count, srcPtr, ref size, result.AddrOfPinnedObject())
                    : WinDecompress((UIntPtr)(ulong)count, srcPtr, ref size, result.AddrOfPinnedObject());

                // 1 is success. Anything else, or another size than the one named, is damaged data.
                if (outcome != 1 || size.ToUInt64() != (ulong)rawSize)
                {
                    throw new InvalidDataException("packed data does not unpack to the size it claims");
                }
            }
            finally
            {
                input.Free();
                result.Free();
            }

            if (rawSize == 0)
            {
                return new byte[0];
            }

            return output;
        }

        // BROTLI_BOOL BrotliEncoderCompress(int quality, int lgwin, BrotliEncoderMode mode, size_t input_size,
        //     const uint8_t* input_buffer, size_t* encoded_size, uint8_t* encoded_buffer)
        [DllImport(WindowsLibrary, EntryPoint = "BrotliEncoderCompress", CallingConvention = CallingConvention.Cdecl)]
        private static extern int WinCompress(int quality, int lgwin, int mode, UIntPtr inputSize, IntPtr input, ref UIntPtr encodedSize, IntPtr encoded);

        [DllImport(UnixLibrary, EntryPoint = "BrotliEncoderCompress", CallingConvention = CallingConvention.Cdecl)]
        private static extern int UnixCompress(int quality, int lgwin, int mode, UIntPtr inputSize, IntPtr input, ref UIntPtr encodedSize, IntPtr encoded);

        // BrotliDecoderResult BrotliDecoderDecompress(size_t encoded_size, const uint8_t* encoded_buffer,
        //     size_t* decoded_size, uint8_t* decoded_buffer)
        [DllImport(WindowsLibrary, EntryPoint = "BrotliDecoderDecompress", CallingConvention = CallingConvention.Cdecl)]
        private static extern int WinDecompress(UIntPtr encodedSize, IntPtr encoded, ref UIntPtr decodedSize, IntPtr decoded);

        [DllImport(UnixLibrary, EntryPoint = "BrotliDecoderDecompress", CallingConvention = CallingConvention.Cdecl)]
        private static extern int UnixDecompress(UIntPtr encodedSize, IntPtr encoded, ref UIntPtr decodedSize, IntPtr decoded);

        // size_t BrotliEncoderMaxCompressedSize(size_t input_size)
        [DllImport(WindowsLibrary, EntryPoint = "BrotliEncoderMaxCompressedSize", CallingConvention = CallingConvention.Cdecl)]
        private static extern UIntPtr WinMaxCompressedSize(UIntPtr inputSize);

        [DllImport(UnixLibrary, EntryPoint = "BrotliEncoderMaxCompressedSize", CallingConvention = CallingConvention.Cdecl)]
        private static extern UIntPtr UnixMaxCompressedSize(UIntPtr inputSize);
    }
}
