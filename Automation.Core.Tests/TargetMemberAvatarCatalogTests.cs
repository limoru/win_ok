using Automation.Core.Frames;
using Kes.Tasks.Configuration;
using Xunit;

namespace Automation.Core.Tests;

public sealed class TargetMemberAvatarCatalogTests
{



    private static BgraFrame CreateSolidFrame(
        int width,
        int height,
        byte blue,
        byte green,
        byte red,
        byte alpha)
    {
        var pixels = new byte[width * height * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index] = blue;
            pixels[index + 1] = green;
            pixels[index + 2] = red;
            pixels[index + 3] = alpha;
        }

        return new BgraFrame(width, height, pixels);
    }
}
