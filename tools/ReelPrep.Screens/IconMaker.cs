using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace ReelPrep.Screens;

/// <summary>
/// Draws the ReelPrep icon (a white film frame with sprocket holes and a play mark, on a teal tile) at every size
/// Windows uses, and packs them into a .ico. Also writes PNGs for the in-app logo.
/// </summary>
internal static class IconMaker
{
    private static readonly Color Brand = Color.Parse("#0E8388");
    private static readonly Color BrandDeep = Color.Parse("#0A6468");

    public static void Write(string assetsDir)
    {
        Directory.CreateDirectory(assetsDir);
        int[] sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];
        var pngs = new List<(int Size, byte[] Data)>();
        foreach (var size in sizes)
        {
            using var ms = new MemoryStream();
            Render(size).Save(ms);
            pngs.Add((size, ms.ToArray()));
        }
        File.WriteAllBytes(Path.Join(assetsDir, "reelprep.ico"), Ico(pngs));
        File.WriteAllBytes(Path.Join(assetsDir, "logo-64.png"), pngs.Single(p => p.Size == 64).Data);
        File.WriteAllBytes(Path.Join(assetsDir, "logo-256.png"), pngs.Single(p => p.Size == 256).Data);
        Console.WriteLine($"Icon written to {assetsDir}");
    }

    private static RenderTargetBitmap Render(int size)
    {
        var bmp = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        using var ctx = bmp.CreateDrawingContext();
        using (ctx.PushTransform(Matrix.CreateScale(size / 256.0, size / 256.0)))
        {
            var brand = new SolidColorBrush(Brand);
            ctx.DrawRectangle(new SolidColorBrush(BrandDeep), null, new RoundedRect(new Rect(8, 8, 240, 240), 54));
            ctx.DrawRectangle(brand, null, new RoundedRect(new Rect(8, 8, 240, 226), 54));

            // Film frame: a white strip with sprocket holes along both edges (fewer, bigger holes when small).
            ctx.DrawRectangle(Brushes.White, null, new RoundedRect(new Rect(44, 52, 168, 152), 16));
            int holes = size <= 24 ? 2 : size <= 48 ? 3 : 4;
            double hole = size <= 24 ? 26 : 18, gap = (152 - 24 - holes * hole) / Math.Max(1, holes - 1);
            for (int i = 0; i < holes; i++)
            {
                double y = 64 + i * (hole + gap);
                ctx.DrawRectangle(brand, null, new RoundedRect(new Rect(52, y, hole * 0.9, hole), 4));
                ctx.DrawRectangle(brand, null, new RoundedRect(new Rect(204 - hole * 0.9, y, hole * 0.9, hole), 4));
            }

            // Play mark in the middle of the frame.
            ctx.DrawGeometry(brand, null, Geometry.Parse(size <= 24 ? "M104,88 L162,128 L104,168 Z" : "M108,96 L158,128 L108,160 Z"));
        }
        return bmp;
    }

    /// <summary>An .ico holding PNG images (supported since Windows Vista).</summary>
    private static byte[] Ico(List<(int Size, byte[] Data)> images)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write((ushort)0);
        w.Write((ushort)1);
        w.Write((ushort)images.Count);
        int offset = 6 + 16 * images.Count;
        foreach (var (size, data) in images)
        {
            w.Write((byte)(size >= 256 ? 0 : size));
            w.Write((byte)(size >= 256 ? 0 : size));
            w.Write((byte)0);
            w.Write((byte)0);
            w.Write((ushort)1);
            w.Write((ushort)32);
            w.Write(data.Length);
            w.Write(offset);
            offset += data.Length;
        }
        foreach (var (_, data) in images) w.Write(data);
        return ms.ToArray();
    }
}
