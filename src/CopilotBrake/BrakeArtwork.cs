using System.Drawing;
using Svg;

namespace CopilotBrake;

internal static class BrakeArtwork
{
    public static Bitmap Render(string resource, int size = 0)
    {
        using var stream = typeof(BrakeArtwork).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Missing artwork: {resource}");
        var document = SvgDocument.Open<SvgDocument>(stream);
        return size > 0 ? document.Draw(size, size) : document.Draw();
    }
}