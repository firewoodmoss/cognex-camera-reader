using System.Buffers.Binary;

namespace CameraReader;

internal sealed class CameraFrame
{
    private readonly byte[] bmp;
    private readonly int pixelOffset;
    private readonly int stride;
    private readonly bool topDown;

    private CameraFrame(byte[] bmp, int width, int height, int pixelOffset, int stride, bool topDown)
    {
        this.bmp = bmp;
        this.pixelOffset = pixelOffset;
        this.stride = stride;
        this.topDown = topDown;
        Width = width;
        Height = height;
    }

    public int Width { get; }
    public int Height { get; }

    public static CameraFrame FromBmp(byte[] bmp)
    {
        if (bmp.Length < 54 || !bmp.AsSpan(0, 2).SequenceEqual("BM"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(bmp.AsSpan(14)) < 40 ||
            BinaryPrimitives.ReadUInt16LittleEndian(bmp.AsSpan(26)) != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(bmp.AsSpan(28)) != 24 ||
            BinaryPrimitives.ReadUInt32LittleEndian(bmp.AsSpan(30)) != 0)
            throw new InvalidDataException("数字增益与虚拟相机需要 24 位未压缩彩色 BMP。");

        int offset = BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(10));
        int width = BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(18));
        int signedHeight = BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(22));
        if (width is < 1 or > 4096 || signedHeight is < -4096 or 0 or > 4096 || offset < 54)
            throw new InvalidDataException("BMP 图像尺寸或像素偏移无效。");

        int height = Math.Abs(signedHeight);
        int stride = (width * 3 + 3) & ~3;
        if ((long)offset + (long)height * stride > bmp.Length)
            throw new InvalidDataException("BMP 图像像素数据不完整。");
        return new CameraFrame(bmp, width, height, offset, stride, signedHeight < 0);
    }

    public byte[] GetBmp(decimal gain)
    {
        if (gain == 1)
            return bmp;

        byte[] adjusted = (byte[])bmp.Clone();
        byte[] lookup = GainTable(gain);
        for (int y = 0; y < Height; y++)
        {
            Span<byte> row = adjusted.AsSpan(pixelOffset + y * stride, Width * 3);
            for (int x = 0; x < row.Length; x++)
                row[x] = lookup[row[x]];
        }
        return adjusted;
    }

    public byte[] GetRgb(decimal gain)
    {
        byte[] rgb = new byte[Width * Height * 3];
        byte[] lookup = GainTable(gain);
        for (int y = 0; y < Height; y++)
        {
            int sourceRow = topDown ? y : Height - 1 - y;
            ReadOnlySpan<byte> source = bmp.AsSpan(pixelOffset + sourceRow * stride, Width * 3);
            Span<byte> target = rgb.AsSpan(y * Width * 3, Width * 3);
            for (int x = 0; x < target.Length; x += 3)
            {
                target[x] = lookup[source[x + 2]];
                target[x + 1] = lookup[source[x + 1]];
                target[x + 2] = lookup[source[x]];
            }
        }
        return rgb;
    }

    private static byte[] GainTable(decimal gain)
    {
        byte[] lookup = new byte[256];
        for (int value = 0; value < lookup.Length; value++)
            lookup[value] = (byte)Math.Clamp(decimal.Round(value * gain, MidpointRounding.AwayFromZero), 0, 255);
        return lookup;
    }
}
