using ReelPrep.Core.Tools;

namespace ReelPrep.Core.Compress;

/// <summary>What this PC can encode with, found out by really encoding a moment of test picture.</summary>
/// <param name="GraphicsCard">An NVIDIA card's encoder does H.265 10-bit.</param>
/// <param name="BestTune">It also has the "ultra high quality" mode (newer cards and drivers).</param>
/// <param name="HdrOnGraphics">HDR can be turned into normal colour on the graphics card (Vulkan).</param>
public sealed record EncoderInfo(bool GraphicsCard, bool BestTune, bool HdrOnGraphics, string? CardName)
{
    public bool UsesCard(EncoderChoice choice) => choice != EncoderChoice.Processor && GraphicsCard;

    public string Describe(EncoderChoice choice) => UsesCard(choice)
        ? $"{CardName ?? "NVIDIA graphics card"}"
        : GraphicsCard ? "Processor (x265): much slower, slightly smaller files"
        : "Processor (x265) recommended: no NVIDIA encoder was found on this PC. Much slower, but the quality is just as good.";
}

public static class EncoderCheck
{
    public static async Task<EncoderInfo> DetectAsync(ToolSet tools, CancellationToken ct = default)
    {
        var ffmpeg = tools.PathOf(ToolId.Ffmpeg);
        async Task<bool> Works(params string[] args)
        {
            var r = await ProcessRunner.RunAsync(ffmpeg, ["-v", "error", "-nostdin", "-f", "lavfi", "-i", "testsrc2=s=640x360:r=24:d=0.5", .. args, "-f", "null", "-"], ct: ct);
            return r.Ok;
        }
        string[] nvenc = ["-pix_fmt", "yuv420p10le", "-c:v", "hevc_nvenc", "-preset", "p7", "-profile:v", "main10"];
        var best = Works([.. nvenc, "-tune", "uhq"]);
        var plain = Works(nvenc);
        var hdr = Works("-vf", "libplacebo=w=320:h=180:format=yuv420p10le");
        var name = CardNameAsync(ct);
        await Task.WhenAll(best, plain, hdr, name);
        return new EncoderInfo(plain.Result, best.Result, hdr.Result, plain.Result ? name.Result : null);
    }

    private static async Task<string?> CardNameAsync(CancellationToken ct)
    {
        try
        {
            var r = await ProcessRunner.RunAsync("nvidia-smi.exe", ["--query-gpu=name", "--format=csv,noheader"], ct: ct);
            return r.Ok ? r.Output.Split('\n')[0].Trim() is { Length: > 0 } n ? n : null : null;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }
}
