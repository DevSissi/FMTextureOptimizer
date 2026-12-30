using System.IO;
using System.Runtime.InteropServices;

namespace FMTextureOptimizer.Converter;

internal static class CrunchEncoder
{
    [DllImport(FrameDecoder.CrunchLibrary, CallingConvention = CallingConvention.Cdecl)]
    private static extern int fmto_crunch_encode(byte[] rgba, int inputBytes, int width, int height, int alpha,
        int quality, out IntPtr data, out int size);

    [DllImport(FrameDecoder.CrunchLibrary, CallingConvention = CallingConvention.Cdecl)]
    private static extern void fmto_crunch_free(IntPtr data);

    internal static byte[] Compress(byte[] rgba, int length, int width, int height, bool bc1)
    {
        if (fmto_crunch_encode(rgba, length, width, height, bc1 ? 0 : 1, 160, out var data, out int size) != 1)
            throw new InvalidDataException("Crunch encoding failed.");
        try
        {
            var payload = GC.AllocateUninitializedArray<byte>(size);
            Marshal.Copy(data, payload, 0, size);
            return payload;
        }
        finally { fmto_crunch_free(data); }
    }
}
