using System;
using System.Threading;

internal static class JpegDataUrl
{
    const string Prefix = "data:image/jpeg;base64,";
    const int MaxScratchChars = 1024 * 1024;
    static char[] scratch;
    static int borrowed;

    // Callers own the JPEG buffer. Only the completed string leaves this method.
    internal static string Create(byte[] jpeg, int length)
    {
        if (jpeg == null) throw new ArgumentNullException(nameof(jpeg));
        if ((uint)length > (uint)jpeg.Length) throw new ArgumentOutOfRangeException(nameof(length));
        int chars = checked(Prefix.Length + (length + 2) / 3 * 4);
        if (chars > MaxScratchChars || Interlocked.CompareExchange(ref borrowed, 1, 0) != 0)
            return Prefix + Convert.ToBase64String(jpeg, 0, length);

        char[] buffer = null;
        try
        {
            if (scratch == null || scratch.Length < chars)
                scratch = new char[Math.Min(MaxScratchChars, Math.Max(chars, (scratch?.Length ?? 2048) * 2))];
            buffer = scratch;
            Prefix.CopyTo(0, buffer, 0, Prefix.Length);
            Convert.ToBase64CharArray(jpeg, 0, length, buffer, Prefix.Length);
            return new string(buffer, 0, chars);
        }
        finally
        {
            if (buffer != null)
                Array.Clear(buffer, 0, chars);
            Volatile.Write(ref borrowed, 0);
        }
    }
}
