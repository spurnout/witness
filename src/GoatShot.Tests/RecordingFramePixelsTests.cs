using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using GoatShot.App.Services;

namespace GoatShot.Tests;

[TestClass]
public sealed class RecordingFramePixelsTests
{
    [TestMethod]
    [DataRow(1, 1)]
    [DataRow(-1, 1)]
    [DataRow(1, -1)]
    public void CopyOpaque_HandlesPaddingSignedStrideAndVectorTail(int sourceDirection, int targetDirection)
    {
        const int width = 19, stride = 22, height = 3;
        int[] input = Enumerable.Range(1, stride * height).Select(i => i * 12345).ToArray();
        int[] output = new int[input.Length];
        var source = GCHandle.Alloc(input, GCHandleType.Pinned);
        var target = GCHandle.Alloc(output, GCHandleType.Pinned);
        try
        {
            int lastRow = (height - 1) * stride * 4;
            RecordingFramePixels.CopyOpaque(
                source.AddrOfPinnedObject() + (sourceDirection < 0 ? lastRow : 0), sourceDirection * stride * 4,
                target.AddrOfPinnedObject() + (targetDirection < 0 ? lastRow : 0), targetDirection * stride * 4,
                width, height);
        }
        finally
        {
            target.Free();
            source.Free();
        }

        for (int y = 0; y < height; y++)
        {
            int sourceY = sourceDirection == targetDirection ? y : height - 1 - y;
            for (int x = 0; x < stride; x++)
            {
                var expected = x < width ? input[sourceY * stride + x] | unchecked((int)0xff000000) : 0;
                Assert.AreEqual(expected, output[y * stride + x]);
            }
        }
    }

    [TestMethod]
    public void CopyOpaque_RejectsShortRowsBeforeAccessingBuffers()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            RecordingFramePixels.CopyOpaque(IntPtr.Zero, 12, IntPtr.Zero, 16, 4, 2));
    }

    [TestMethod]
    public void Halve_AveragesAllFourPixelsIncludingNonVectorTail()
    {
        using var source = new Bitmap(22, 6, PixelFormat.Format32bppArgb);
        using var output = new Bitmap(11, 3, PixelFormat.Format32bppArgb);
        for (int y = 0; y < source.Height; y++)
            for (int x = 0; x < source.Width; x++)
                source.SetPixel(x, y, Color.FromArgb(x * 10, y * 20, (x + y) * 8));

        RecordingFramePixels.Halve(source, output);
        for (int y = 0; y < output.Height; y++)
            for (int x = 0; x < output.Width; x++)
                Assert.AreEqual(Color.FromArgb(20 * x + 5, 40 * y + 10, 16 * (x + y) + 8).ToArgb(),
                    output.GetPixel(x, y).ToArgb());
    }
}
