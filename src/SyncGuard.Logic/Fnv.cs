namespace SyncGuard.Logic
{
    /// <summary>
    /// Stable 64-bit FNV-1a over UTF-16 code units.
    /// Anything that crosses the wire or is compared between two machines must be
    /// hashed with this, never with <c>string.GetHashCode</c> (not stable across runtimes).
    /// </summary>
    public static class Fnv
    {
        private const ulong Offset = 14695981039346656037UL;
        private const ulong Prime = 1099511628211UL;

        public static ulong Hash64(string text)
        {
            ulong hash = Offset;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                hash = (hash ^ (byte)(c & 0xFF)) * Prime;
                hash = (hash ^ (byte)(c >> 8)) * Prime;
            }

            return hash;
        }

        public static ulong Hash64(byte[] data, int offset, int count)
        {
            ulong hash = Offset;
            for (int i = 0; i < count; i++)
            {
                hash = (hash ^ data[offset + i]) * Prime;
            }

            return hash;
        }
    }
}
