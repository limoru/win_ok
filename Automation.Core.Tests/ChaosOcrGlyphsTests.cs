using Automation.Core.Configuration;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks;
using Kes.Tasks.Configuration;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>实机 2026-12-29：简中服 OCR 吐出的繁体字形（「主廚的御用助手」「劍」「裝」）换回简体后再匹配。</summary>
public sealed class ChaosOcrGlyphsTests
{
    [Theory]
    [InlineData("主廚的御用助手", "主厨的御用助手")]
    [InlineData("2劍华明", "2剑华明")]
    [InlineData("獲得裝備[森林回声]", "获得装备[森林回声]")]
    [InlineData("採集", "采集")]
    public void TraditionalOnlyGlyphsBecomeSimplified(string ocr, string expected)
        => Assert.Equal(expected, ChaosOcrGlyphs.ToSimplified(ocr));

    [Theory]
    [InlineData("乾坤")]
    [InlineData("著作")]
    [InlineData("主厨的御用助手")]
    [InlineData("1740/2849")]
    public void ValidSimplifiedTextIsNeverChanged(string text)
        => Assert.Equal(text, ChaosOcrGlyphs.ToSimplified(text));

    [Theory]
    [InlineData("简体中文", "主厨的御用助手")]
    [InlineData("繁体中文", "主廚的御用助手")]
    public void OnlyTheSimplifiedServerIsNormalised(string language, string expected)
    {
        var line = new OcrTextLine("主廚的御用助手", 0.99, new OcrTextRegion(10, 10, 100, 30));
        var result = ChaosOcrGlyphs.NormalizeForGame(CreateContext(language), new OcrFrameResult(line.Text, 0.99, [line]));

        Assert.Equal(expected, Assert.Single(result.Lines).Text);
        Assert.Equal(expected, result.Text);
    }

    private static TaskContext CreateContext(string language)
        => new(
            "ocr-glyphs-test",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            new NoFrames(),
            new NoInput(),
            taskConfig: new Dictionary<string, object> { ["游戏语言"] = language },
            taskConfigSchema: ChaosModeConfigSchema.Instance);

    private sealed class NoFrames : IFrameSource
    {
        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<FrameLease> WaitNextAsync(long afterSequence, TimeSpan timeout, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class NoInput : IInputSink
    {
        public ValueTask ClickAsync(RelativePoint point, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask SwipeAsync(RelativePoint from, RelativePoint to, TimeSpan duration, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask KeyAsync(InputKey key, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask TextAsync(string text, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
