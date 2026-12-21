namespace CapsWriter.Tests;

public sealed class IconAssetTests
{
    [Fact]
    public void WindowsIconContainsEveryTrayAndShellSizeWithTransparentPngFrames()
    {
        byte[] icon = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico"));
        using var reader = new BinaryReader(new MemoryStream(icon));
        Assert.Equal(0, reader.ReadUInt16());
        Assert.Equal(1, reader.ReadUInt16());
        int[] sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];
        Assert.Equal(sizes.Length, reader.ReadUInt16());
        foreach (int size in sizes)
        {
            int width = reader.ReadByte(), height = reader.ReadByte();
            Assert.Equal(size == 256 ? 0 : size, width);
            Assert.Equal(width, height);
            reader.ReadUInt16();
            Assert.Equal(1, reader.ReadUInt16());
            Assert.Equal(32, reader.ReadUInt16());
            int length = (int)reader.ReadUInt32(), offset = (int)reader.ReadUInt32();
            Assert.InRange(offset, 6 + sizes.Length * 16, icon.Length - length);
            var png = icon.AsSpan(offset, length);
            Assert.True(png[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }));
            Assert.Equal(size, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png[16..20]));
            Assert.Equal(size, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png[20..24]));
            Assert.Equal(6, png[25]);
        }
    }
}
