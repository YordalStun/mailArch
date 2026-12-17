using System.Reflection;
using System.Runtime.InteropServices;

namespace MailArch.Core.Storage;

/// <summary>
/// Lossless JPEG recompression with libjxl, the JPEG XL reference library (BSD-3-Clause, native
/// binaries from the JxlNet package). A JPEG's compressed data is re-encoded more tightly, about
/// 20% smaller, together with everything needed to rebuild the original file byte for byte; it
/// is not re-encoded as an image, so nothing about the picture changes. Callers still check every
/// rebuild against the original before keeping the smaller copy.
/// Only libjxl's documented C API is used (encode.h / decode.h).
/// </summary>
public static class JpegXl
{
    private const string Lib = "jxl";
    private static readonly Lazy<bool> Loaded = new(TryLoad);

    static JpegXl()
    {
        NativeLibrary.SetDllImportResolver(typeof(JpegXl).Assembly, Resolve);
    }

    /// <summary>True when the library is present and works on this machine.</summary>
    public static bool IsAvailable => Loaded.Value;

    /// <summary>Returns the JPEG XL form of a JPEG, or null if libjxl cannot represent it losslessly.</summary>
    public static byte[]? Encode(byte[] jpeg, int effort = 7)
    {
        if (!IsAvailable || !LooksLikeJpeg(jpeg)) return null;
        var enc = JxlEncoderCreate(IntPtr.Zero);
        if (enc == IntPtr.Zero) return null;
        var pin = GCHandle.Alloc(jpeg, GCHandleType.Pinned);
        try
        {
            if (JxlEncoderStoreJPEGMetadata(enc, 1) != 0) return null;
            var settings = JxlEncoderFrameSettingsCreate(enc, IntPtr.Zero);
            JxlEncoderFrameSettingsSetOption(settings, 0 /* EFFORT */, effort);
            if (JxlEncoderAddJPEGFrame(settings, pin.AddrOfPinnedObject(), (nuint)jpeg.Length) != 0) return null;
            JxlEncoderCloseInput(enc);

            var output = new byte[Math.Max(4096, jpeg.Length / 2)];
            nuint used = 0;
            while (true)
            {
                var outPin = GCHandle.Alloc(output, GCHandleType.Pinned);
                int status;
                try
                {
                    var next = outPin.AddrOfPinnedObject() + (nint)used;
                    var avail = (nuint)output.Length - used;
                    var start = avail;
                    status = JxlEncoderProcessOutput(enc, ref next, ref avail);
                    used += start - avail;
                }
                finally { outPin.Free(); }
                if (status == 0) break;                 // JXL_ENC_SUCCESS
                if (status != 2) return null;            // not JXL_ENC_NEED_MORE_OUTPUT: an error
                Array.Resize(ref output, output.Length * 2);
            }
            return output.AsSpan(0, (int)used).ToArray();
        }
        finally
        {
            pin.Free();
            JxlEncoderDestroy(enc);
        }
    }

    /// <summary>Rebuilds the original JPEG file from <see cref="Encode"/>'s output.</summary>
    public static byte[] Decode(byte[] jxl, int expectedLength)
    {
        if (!IsAvailable)
            throw new InvalidDataException("This photo is stored with JPEG XL, and the JPEG XL library (jxl) could not be loaded.");
        var dec = JxlDecoderCreate(IntPtr.Zero);
        if (dec == IntPtr.Zero) throw new InvalidDataException("The JPEG XL decoder could not start.");
        var inPin = GCHandle.Alloc(jxl, GCHandleType.Pinned);
        var output = new byte[Math.Max(expectedLength, 1024)];
        var outPin = GCHandle.Alloc(output, GCHandleType.Pinned);
        nuint used = 0;
        try
        {
            const int JpegReconstruction = 0x2000, FullImage = 0x1000;
            Check(JxlDecoderSubscribeEvents(dec, JpegReconstruction | FullImage));
            Check(JxlDecoderSetInput(dec, inPin.AddrOfPinnedObject(), (nuint)jxl.Length));
            JxlDecoderCloseInput(dec);
            var haveBuffer = false;
            while (true)
            {
                var status = JxlDecoderProcessInput(dec);
                switch (status)
                {
                    case JpegReconstruction:
                        Check(JxlDecoderSetJPEGBuffer(dec, outPin.AddrOfPinnedObject(), (nuint)output.Length));
                        haveBuffer = true;
                        break;
                    case 6: // JXL_DEC_JPEG_NEED_MORE_OUTPUT: grow the buffer and carry on
                        used = (nuint)output.Length - JxlDecoderReleaseJPEGBuffer(dec);
                        outPin.Free();
                        Array.Resize(ref output, output.Length * 2);
                        outPin = GCHandle.Alloc(output, GCHandleType.Pinned);
                        Check(JxlDecoderSetJPEGBuffer(dec, outPin.AddrOfPinnedObject() + (nint)used, (nuint)output.Length - used));
                        break;
                    case FullImage:
                        if (!haveBuffer) throw new InvalidDataException("The stored photo has no JPEG to rebuild.");
                        used = (nuint)output.Length - JxlDecoderReleaseJPEGBuffer(dec);
                        haveBuffer = false;
                        break;
                    case 0: // JXL_DEC_SUCCESS
                        return output.AsSpan(0, (int)used).ToArray();
                    case 5: // JXL_DEC_NEED_IMAGE_OUT_BUFFER: not a losslessly stored JPEG
                        throw new InvalidDataException("The stored photo has no JPEG to rebuild.");
                    default:
                        throw new InvalidDataException($"The JPEG XL decoder stopped (status {status}).");
                }
            }
        }
        finally
        {
            outPin.Free();
            inPin.Free();
            JxlDecoderDestroy(dec);
        }
    }

    public static bool LooksLikeJpeg(ReadOnlySpan<byte> b) => b.Length > 4 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF;

    private static void Check(int status)
    {
        if (status != 0) throw new InvalidDataException($"The JPEG XL decoder refused the data (status {status}).");
    }

    private static bool TryLoad()
    {
        try { return JxlEncoderVersion() > 0; }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { return false; }
    }

    /// <summary>
    /// libjxl needs brotli and jxl_cms beside it. On Linux their file names lack the version the
    /// library asks for, so load them first by path; the loader then matches them by name.
    /// </summary>
    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? path)
    {
        if (name != Lib) return IntPtr.Zero;
        foreach (var dep in new[] { "brotlicommon", "brotlidec", "brotlienc", "jxl_cms" })
            NativeLibrary.TryLoad(dep, assembly, path, out _);
        return NativeLibrary.TryLoad(Lib, assembly, path, out var h) ? h : IntPtr.Zero;
    }

    [DllImport(Lib)] private static extern uint JxlEncoderVersion();
    [DllImport(Lib)] private static extern IntPtr JxlEncoderCreate(IntPtr memoryManager);
    [DllImport(Lib)] private static extern void JxlEncoderDestroy(IntPtr enc);
    [DllImport(Lib)] private static extern int JxlEncoderStoreJPEGMetadata(IntPtr enc, int store);
    [DllImport(Lib)] private static extern IntPtr JxlEncoderFrameSettingsCreate(IntPtr enc, IntPtr source);
    [DllImport(Lib)] private static extern int JxlEncoderFrameSettingsSetOption(IntPtr settings, int option, long value);
    [DllImport(Lib)] private static extern int JxlEncoderAddJPEGFrame(IntPtr settings, IntPtr buffer, nuint size);
    [DllImport(Lib)] private static extern void JxlEncoderCloseInput(IntPtr enc);
    [DllImport(Lib)] private static extern int JxlEncoderProcessOutput(IntPtr enc, ref IntPtr nextOut, ref nuint availOut);
    [DllImport(Lib)] private static extern IntPtr JxlDecoderCreate(IntPtr memoryManager);
    [DllImport(Lib)] private static extern void JxlDecoderDestroy(IntPtr dec);
    [DllImport(Lib)] private static extern int JxlDecoderSubscribeEvents(IntPtr dec, int events);
    [DllImport(Lib)] private static extern int JxlDecoderSetInput(IntPtr dec, IntPtr data, nuint size);
    [DllImport(Lib)] private static extern void JxlDecoderCloseInput(IntPtr dec);
    [DllImport(Lib)] private static extern int JxlDecoderProcessInput(IntPtr dec);
    [DllImport(Lib)] private static extern int JxlDecoderSetJPEGBuffer(IntPtr dec, IntPtr data, nuint size);
    [DllImport(Lib)] private static extern nuint JxlDecoderReleaseJPEGBuffer(IntPtr dec);
}
