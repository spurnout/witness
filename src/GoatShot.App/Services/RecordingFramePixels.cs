using System.Drawing;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace GoatShot.App.Services;

internal static class RecordingFramePixels
{
    // The caller owns both locked buffers. Only expose the visible pixels of each row,
    // never the padding between rows. Scan0 is the first logical row even for negative strides.
    internal static unsafe void CopyOpaque(IntPtr source, int sourceStride, IntPtr target, int targetStride,
        int width, int height)
    {
        int bytes = checked(width * 4);
        if (width <= 0 || height <= 0 || Math.Abs(sourceStride) < bytes || Math.Abs(targetStride) < bytes)
            throw new ArgumentOutOfRangeException(nameof(width));

        var alpha = new Vector<uint>(0xff000000);
        for (int y = 0; y < height; y++)
        {
            var input = new ReadOnlySpan<uint>((byte*)source + checked(y * sourceStride), width);
            var output = new Span<uint>((byte*)target + checked(y * targetStride), width);
            int x = 0;
            for (; x <= width - Vector<uint>.Count; x += Vector<uint>.Count)
                (new Vector<uint>(input[x..]) | alpha).CopyTo(output[x..]);
            for (; x < width; x++)
                output[x] = input[x] | 0xff000000;
        }
    }

    // Exact 2:1 box filter. Average adjacent rows, then adjacent columns, in BGRA order.
    internal static void Halve(Bitmap source, Bitmap target)
    {
        if (source.Width != target.Width * 2 || source.Height != target.Height * 2)
            throw new ArgumentException("Expected an exact half-size destination.", nameof(target));
        var input = source.LockBits(new Rectangle(Point.Empty, source.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var output = target.LockBits(new Rectangle(Point.Empty, target.Size), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < output.Height; y++)
                    HalveRow(input, output, y);
            }
            finally { target.UnlockBits(output); }
        }
        finally { source.UnlockBits(input); }
    }

    private static unsafe void HalveRow(BitmapData input, BitmapData output, int y)
    {
        var top = (byte*)input.Scan0 + checked(2 * y * input.Stride);
        var bottom = top + input.Stride;
        var dest = (byte*)output.Scan0 + checked(y * output.Stride);
        int x = 0;
        if (Sse2.IsSupported)
        {
            for (; x <= output.Width - 4; x += 4)
            {
                var a = Sse2.Average(Vector128.Load(top + x * 8), Vector128.Load(bottom + x * 8));
                var b = Sse2.Average(Vector128.Load(top + x * 8 + 16), Vector128.Load(bottom + x * 8 + 16));
                var even = Sse.Shuffle(a.AsSingle(), b.AsSingle(), 0x88).AsByte();
                var odd = Sse.Shuffle(a.AsSingle(), b.AsSingle(), 0xdd).AsByte();
                Sse2.Average(even, odd).Store(dest + x * 4);
            }
        }

        for (; x < output.Width; x++)
        {
            for (int channel = 0; channel < 4; channel++)
            {
                int i = 8 * x + channel;
                int left = (top[i] + bottom[i] + 1) / 2;
                int right = (top[i + 4] + bottom[i + 4] + 1) / 2;
                dest[4 * x + channel] = (byte)((left + right + 1) / 2);
            }
        }
    }
}
