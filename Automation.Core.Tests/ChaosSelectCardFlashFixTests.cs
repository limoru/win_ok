using Automation.Core.Configuration;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks;
using Kes.Tasks.Configuration;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// 批次 W1（实机 2026-12-28 23:10 → 12-29 00:16）：选卡页 / 闪光页卡顿修复。
/// 1. 新选卡页不继承旧页面的“已选中、待确认”，认得「赋予闪光」等提交按钮，按钮灰时不点；
/// 2. TargetScroll 在卡牌列表的滚动点滚，连续 2 次滚动无效就停；冥想后的待冥想卡窗口不被选卡页的帧耗尽；
/// 3. 卡牌列表一次滚 9 格 / 安卓拖 0.5（另见 ChaosCardFlowParityTests 里改过的断言）；
/// 4. 闪光效果页、休息页的点击豁免画面变化校验；
/// 5. 选卡页不被装备路由认领；
/// 6. 复制卡牌选择页的帧龄判断（稳定模式不看、快速模式 2 秒）。
/// 坐标都是 1600×900 画面上的相对坐标。
/// </summary>
public sealed class ChaosSelectCardFlashFixTests
{
    private const int Width = 1600;
    private const int Height = 900;
    private const string GrantFlashPrompt = "请选择1张要赋予闪光的卡牌。";
    private const string ReflashPrompt = "请选择1张要重新闪光的卡牌。";
    private const string CopyPrompt = "请选择1张要复制的卡牌。";

    // ------------------------------------------------------------------ 1. 选卡页会话与提交按钮

    [Fact]
    public async Task PendingConfirmFromAnotherSelectPageIsNotCarriedIntoTheNewPage()
    {
        // 实机 23:30:58 复制页选完卡置上了待确认，复制按钮被 copy 路由点掉；23:32:08 冥想后的「赋予闪光」页
        // 第一帧就打印「卡牌闪光已选中，等待确认按钮（1/2 帧）」，下一帧点了灰色按钮。
        var (frame, matcher, lines) = GrantFlashPage(greyButton: true);
        var harness = new Harness(frame, matcher, Config(("闪光卡牌列表", new[] { "剑雨" })), Ocr([.. lines]));
        harness.State.PendingCardSelectionConfirm = true;
        harness.State.PendingCardSelectionConfirmPrompt = CopyPrompt;
        harness.State.PendingCardSelectionConfirmFrameSequence = long.MaxValue / 2;
        harness.State.CardSelectPhase = CardSelectPhase.Done;
        harness.State.CardSelectAction = "复制";
        harness.State.CardSelectCount = 1;
        harness.State.CardSelectSelected = 1;
        harness.State.CardSelectFrameSequence = long.MaxValue / 2;

        Assert.True(await harness.RunAsync());

        Assert.True(harness.Logged("留下的待确认状态不属于当前页面"));
        Assert.False(harness.Logged("卡牌闪光已选中，等待确认按钮"));
        // 不点底部提交按钮，按新页面从头选卡：点中配置的卡。
        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.3405, 0.223);
        Assert.True(harness.State.PendingCardSelectionConfirm);
        Assert.Equal(GrantFlashPrompt, harness.State.PendingCardSelectionConfirmPrompt);
    }

    [Fact]
    public async Task PendingConfirmWithTheSamePromptButSeenLongAgoIsANewPage()
    {
        var (frame, matcher, lines) = GrantFlashPage(greyButton: true);
        var harness = new Harness(frame, matcher, Config(("闪光卡牌列表", new[] { "剑雨" })), Ocr([.. lines]));
        harness.State.PendingCardSelectionConfirm = true;
        harness.State.PendingCardSelectionConfirmPrompt = GrantFlashPrompt;
        // 隔了远超 30 帧（选卡会话的过期规则）。
        harness.State.PendingCardSelectionConfirmFrameSequence = 1;

        Assert.True(await harness.RunAsync());

        Assert.True(harness.Logged("留下的待确认状态不属于当前页面"));
        AssertPoint(Assert.Single(harness.Input.Clicks), 0.3405, 0.223);
    }

    [Theory]
    [InlineData(CopyPrompt, 1000, 1001, false)]
    [InlineData(GrantFlashPrompt, 1000, 1001, true)]
    [InlineData("请选择1张要赋予闪光的卡牌", 1000, 1001, true)]
    [InlineData(GrantFlashPrompt, 1000, 1031, false)]
    [InlineData("", 1000, 1001, false)]
    public void SameCardSelectionPageNeedsTheSamePromptAndARecentFrame(
        string pendingPrompt,
        long pendingFrame,
        long currentFrame,
        bool expected)
        => Assert.Equal(
            expected,
            ChaosModeTask.IsSameCardSelectionPage(pendingPrompt, pendingFrame, GrantFlashPrompt, currentFrame));

    [Fact]
    public async Task ActiveGrantFlashButtonIsRecognizedAsTheSubmitButton()
    {
        // 截图：右下角是「取消」「赋予闪光」，没有「确认」。按钮已激活（选中了卡）时点它。
        var (frame, matcher, lines) = GrantFlashPage(greyButton: false);
        var harness = new Harness(frame, matcher, Config(("闪光卡牌列表", new[] { "剑雨" })), Ocr([.. lines]));
        harness.State.PendingCardSelectionConfirm = true;
        harness.State.PendingCardSelectionConfirmPrompt = GrantFlashPrompt;
        harness.State.PendingCardSelectionConfirmFrameSequence = long.MaxValue / 2;

        Assert.True(await harness.RunAsync());

        Assert.True(harness.Logged("卡牌闪光已选好，点击「赋予闪光」提交选择"));
        Assert.False(harness.Logged("未识别到确认按钮"));
        // 底部提交按钮统一点稳定热点 (0.921, 0.931)，落在「赋予闪光」按钮上（截图里按钮 x 0.814–0.986）。
        AssertPoint(Assert.Single(harness.Input.Clicks), 0.921, 0.931);
        Assert.False(harness.State.PendingCardSelectionConfirm);
    }

    [Fact]
    public async Task GreyGrantFlashButtonIsNeverClickedAndSelectionResumes()
    {
        var (frame, matcher, lines) = GrantFlashPage(greyButton: true);
        var harness = new Harness(frame, matcher, Config(("闪光卡牌列表", new[] { "剑雨" })), Ocr([.. lines]));
        harness.State.PendingCardSelectionConfirm = true;
        harness.State.PendingCardSelectionConfirmPrompt = GrantFlashPrompt;
        harness.State.PendingCardSelectionConfirmFrameSequence = long.MaxValue / 2;

        // 第 1 帧：按钮是灰的，不点，等选中生效。
        Assert.True(await harness.RunAsync());
        Assert.Empty(harness.Input.Clicks);
        Assert.True(harness.Logged("底部「赋予闪光」按钮是灰的（未激活"));
        Assert.True(harness.State.PendingCardSelectionConfirm);

        // 第 2 帧：还是灰的 → 回到选卡步骤，点卡；始终没点灰色按钮 / 固定热点。
        Assert.True(await harness.RunAsync());
        Assert.True(harness.Logged("连续 2 帧是灰的，说明卡牌没有选中，不点它，回到选卡步骤"));
        AssertPoint(Assert.Single(harness.Input.Clicks), 0.3405, 0.223);
        Assert.DoesNotContain(harness.Input.Clicks, click => Near(click, 0.921, 0.931));
        Assert.False(harness.Logged("固定热点兜底"));
        Assert.True(harness.State.PendingCardSelectionConfirm);
    }

    [Theory]
    [InlineData("闪光", "赋予闪光", true)]
    [InlineData("闪光", "重新闪光", true)]
    [InlineData("闪光", "闪光", true)]
    [InlineData("灵光", "赋予闪光", true)]
    [InlineData("复制", "复制", true)]
    [InlineData("移除", "移除", true)]
    [InlineData("闪光", "取消", false)]
    [InlineData("复制", "赋予闪光", false)]
    [InlineData("闪光", "赋予闪光并离开", false)]
    public void SubmitButtonIsTheActionWordInTheBottomRightButtonRow(string action, string buttonText, bool found)
    {
        var lines = new[]
        {
            LineRel("取消", 0.770, 0.929, width: 72, height: 42),
            LineRel(buttonText, 0.934, 0.930, width: 130, height: 42),
            // 卡面上的同名文字（不在底部按钮区）不算。
            LineRel("闪光", 0.40, 0.30)
        };

        var button = ChaosModeTask.FindSelectCardSubmitButton(lines, Width, Height, ChaosModeTask.SelectCardSubmitWords(action));

        if (found)
        {
            Assert.NotNull(button);
            Assert.Equal(buttonText, button.Text);
        }
        else
        {
            Assert.Null(button);
        }
    }

    // ------------------------------------------------------------------ 2. TargetScroll 空转 / 冥想窗口

    [Fact]
    public async Task TargetScrollUsesTheCardListPointAndStopsAfterTwoIneffectiveScrolls()
    {
        // 实机 00:00 / 00:05：「重新闪光」页 TargetScroll 在 (0.144, 0.384) 滚了 16 次，画面纹丝不动（mae≈0）。
        var frame = CreateFrame();
        PaintScrollbarThumb(frame);
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine> { Prompt(ReflashPrompt), LineRel("取消", 0.770, 0.929) };
        DeckCard(matcher, lines, "skill_in_deck", 0.30, 0.25, "剑雨", "技能");
        var harness = new Harness(frame, matcher, Config(("闪光卡牌列表", new[] { "剑雨" })), Ocr([.. lines]));
        harness.State.SaveTargetMember = true;

        Assert.True(await harness.RunAsync());
        Assert.True(await harness.RunAsync());
        Assert.Empty(harness.Input.Clicks);
        Assert.Equal(2, harness.Input.Scrolls.Count);
        Assert.All(harness.Input.Scrolls, scroll =>
        {
            AssertPoint(scroll.Point, 0.251, 0.735);
            // 批次 W5（用户 2026-12-29「先滚动6格」）：找目标主战员一次 6 格；卡牌列表翻页仍是 9 格。
            Assert.Equal(-6, scroll.Notches);
        });

        // 第 3 帧：两次滚动后画面都没变 → 停止 TargetScroll，按当前画面选卡，不再滚。
        Assert.True(await harness.RunAsync());
        Assert.True(harness.Logged("连续 2 次滚动后画面基本没变"));
        Assert.True(harness.Logged("滚动无效，按当前画面继续选卡"));
        Assert.Equal(2, harness.Input.Scrolls.Count);
        AssertPoint(Assert.Single(harness.Input.Clicks), 0.3405, 0.223);
    }

    [Fact]
    public async Task TargetScrollKeepsScrollingWhileTheScreenMoves()
    {
        var harness = new Harness(
            new ScriptedFrames(index => MovingFrame(index)),
            ReflashMatcherAndLines(out var lines),
            Config(("闪光卡牌列表", new[] { "剑雨" })),
            Ocr([.. lines]));
        harness.State.SaveTargetMember = true;

        for (var run = 0; run < 4; run++)
        {
            Assert.True(await harness.RunAsync());
        }

        Assert.Equal(4, harness.Input.Scrolls.Count);
        Assert.Equal(0, harness.State.CardSelectTargetIneffectiveScrolls);
        Assert.False(harness.Logged("滚动无效"));
    }

    [Fact]
    public async Task AndroidTargetScrollSwipesFromTheCardListPoint()
    {
        var frame = CreateFrame();
        PaintScrollbarThumb(frame);
        var harness = new Harness(
            new ScriptedFrames(_ => frame),
            ReflashMatcherAndLines(out var lines),
            Config(("闪光卡牌列表", new[] { "剑雨" })),
            UiProfile.AndroidMobile,
            Ocr([.. lines]));
        harness.State.SaveTargetMember = true;

        Assert.True(await harness.RunAsync());

        Assert.Empty(harness.Input.Scrolls);
        var swipe = Assert.Single(harness.Input.Swipes);
        AssertPoint(swipe.From, 0.251, 0.735);
        // 批次 W5：滚轮 3 → 6 格，找目标主战员的拖动距离按比例从 (0.675 − 0.092) / 4 = 0.14575 放大到 / 2 = 0.2915。
        AssertPoint(swipe.To, 0.251, 0.735 - 0.2915);
    }

    [Fact]
    public async Task MeditationTargetWindowIsNotUsedUpByCardSelectFrames()
    {
        // 冥想后 6 帧进入选卡页；TargetScroll 每次隔 6 帧（滚动后动作门压掉的帧），第 4 个选卡帧
        // 距冥想已 24 帧（> 12），待冥想卡这时才滚进画面，仍要优先选它；闪光卡牌列表里没有这张卡。
        var matcher = new RegionFeatureMatcher();
        var firstPages = new List<OcrTextLine> { Prompt(GrantFlashPrompt), LineRel("取消", 0.770, 0.929) };
        DeckCard(matcher, firstPages, "skill_in_deck", 0.30, 0.25, "水之伞", "技能");
        var scrolledPage = new List<OcrTextLine> { Prompt(GrantFlashPrompt), LineRel("取消", 0.770, 0.929) };
        DeckCard(new RegionFeatureMatcher(), scrolledPage, "skill_in_deck", 0.30, 0.25, "剑雨", "技能");
        var frames = new ScriptedFrames(index => MovingFrame(index)) { NextSequence = 2000, Step = 6 };
        var harness = new Harness(
            frames,
            matcher,
            Config(("闪光卡牌列表", new[] { "水之伞" })),
            Ocr([.. firstPages]),
            Ocr([.. firstPages]),
            Ocr([.. firstPages]),
            Ocr([.. scrolledPage]));
        harness.State.SaveTargetMember = true;
        harness.State.SnowMeditationTargetCard = "剑雨";
        harness.State.SnowMeditationTargetFrameSequence = 2000 - 6;

        for (var run = 0; run < 3; run++)
        {
            Assert.True(await harness.RunAsync());
        }

        // 前 3 帧：待冥想卡不在画面上，不取消冥想，先滚到目标主战员。
        Assert.Empty(harness.Input.Clicks);
        Assert.Equal(3, harness.Input.Scrolls.Count);
        Assert.True(harness.Logged("冥想闪光：优先重新闪光待冥想卡「剑雨」（当前画面没有，按选卡流程翻页查找）"));
        Assert.False(harness.Logged("取消本次冥想"));

        // 第 4 帧：目标主战员和待冥想卡都出现了。
        matcher.AddRel("target_member_in_select_card", 0.144, 0.30, 0.9);
        Assert.True(await harness.RunAsync());

        AssertPoint(Assert.Single(harness.Input.Clicks), 0.3405, 0.223);
        Assert.True(harness.Logged("命中优先级「剑雨」"));
        Assert.Equal("剑雨", harness.State.SnowMeditationTargetCard);
        Assert.True(harness.State.PendingCardSelectionConfirm);
    }

    [Fact]
    public async Task MeditationTargetWindowStillExpiresAwayFromTheCardSelectPage()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine> { Prompt(GrantFlashPrompt), LineRel("取消", 0.770, 0.929) };
        DeckCard(matcher, lines, "skill_in_deck", 0.30, 0.25, "水之伞", "技能");
        DeckCard(matcher, lines, "skill_in_deck", 0.50, 0.25, "剑雨", "技能");
        var frames = new ScriptedFrames(_ => CreateFrame()) { NextSequence = 3000 };
        var harness = new Harness(frames, matcher, Config(("闪光卡牌列表", new[] { "水之伞" })), Ocr([.. lines]));
        // 冥想之后隔了 20 帧（都不在选卡页上）才出现选卡页：窗口已过期，按闪光卡牌列表选。
        harness.State.SnowMeditationTargetCard = "剑雨";
        harness.State.SnowMeditationTargetFrameSequence = 3000 - 20;

        Assert.True(await harness.RunAsync());

        Assert.False(harness.Logged("冥想闪光"));
        AssertPoint(Assert.Single(harness.Input.Clicks), 0.3405, 0.223);
    }

    [Fact]
    public async Task MeditationTargetOnlyAppliesToFlashSelectPages()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine> { Prompt(CopyPrompt), LineRel("取消", 0.770, 0.929) };
        DeckCard(matcher, lines, "skill_in_deck", 0.30, 0.25, "水之伞", "技能");
        DeckCard(matcher, lines, "skill_in_deck", 0.50, 0.25, "剑雨", "技能");
        var frames = new ScriptedFrames(_ => CreateFrame()) { NextSequence = 4000 };
        var harness = new Harness(frames, matcher, Config(("复制卡牌列表", new[] { "水之伞" })), Ocr([.. lines]));
        harness.State.SnowMeditationTargetCard = "剑雨";
        harness.State.SnowMeditationTargetFrameSequence = 4000 - 2;

        Assert.True(await harness.RunAsync());

        // 复制页按「复制卡牌列表」选，不认待冥想卡，也不替它冻结窗口。
        Assert.False(harness.Logged("冥想闪光"));
        AssertPoint(Assert.Single(harness.Input.Clicks), 0.3405, 0.223);
        Assert.Equal(4000 - 2, harness.State.SnowMeditationTargetFrameSequence);
    }

    // ------------------------------------------------------------------ 4. 动画页面豁免画面变化校验

    [Fact]
    public async Task FlashEffectTargetClickIsNotBlockedByTheCardAnimation()
    {
        // 实机 23:48:04：「选择 target 卡牌」整屏差异 28.9 / 落点差异 32.1，被拦两次、第 3 次才点下去。
        var matcher = new RegionFeatureMatcher();
        var lines = FlashPage(matcher);
        matcher.AddRel("target", 0.70, 0.25);
        var frames = new ScriptedFrames(_ => CreateFrame()) { Peeked = Solid(255) };
        var harness = new Harness(frames, matcher, Config(("闪光优先级", new[] { "剑雨描述二" })), Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        AssertPoint(Assert.Single(harness.Input.Clicks), 0.70 - 0.0975, 0.25 + 0.2460);
        Assert.True(harness.Logged("选择 target 卡牌，点击"));
        Assert.True(harness.Logged("动画页面，跳过画面变化校验"));
        Assert.False(harness.Logged("画面已变化"));
        Assert.Equal(0, harness.State.ConsecutiveStaleClickBlocks);
    }

    [Fact]
    public async Task FlashEffectChosenCardClickIsNotBlockedByTheCardAnimation()
    {
        // 实机 23:36:04：「选择闪光卡牌「主廚的御用助手」」整屏差异 27.8 / 31.5 被拦两次。
        var matcher = new RegionFeatureMatcher();
        var lines = FlashPage(matcher);
        var frames = new ScriptedFrames(_ => CreateFrame()) { Peeked = Solid(255) };
        var harness = new Harness(frames, matcher, Config(("闪光优先级", new[] { "剑雨描述二" })), Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        AssertPoint(Assert.Single(harness.Input.Clicks), 0.465, 0.2595);
        Assert.True(harness.Logged("选择闪光卡牌「剑雨」，点击"));
        Assert.True(harness.Logged("动画页面，跳过画面变化校验"));
        Assert.Equal(0, harness.State.ConsecutiveStaleClickBlocks);
    }

    [Fact]
    public async Task FlashAgainFreeClickIsNotBlockedByTheCardAnimation()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = FlashPage(matcher);
        matcher.AddRel("flash_again_free_button", 0.85, 0.93);
        var frames = new ScriptedFrames(_ => CreateFrame()) { Peeked = Solid(255) };
        var harness = new Harness(frames, matcher, Config(("闪光优先级", new[] { "不存在" })), Ocr([.. lines]));

        // 第 1 帧：卡面特效未稳定，等下一帧（原有规则）。
        Assert.True(await harness.RunAsync());
        Assert.Empty(harness.Input.Clicks);
        Assert.True(await harness.RunAsync());

        AssertPoint(Assert.Single(harness.Input.Clicks), 0.85, 0.93);
        Assert.True(harness.Logged("检测到免费再次闪光，点击「免费」，点击"));
        Assert.True(harness.Logged("动画页面，跳过画面变化校验"));
    }

    [Fact]
    public async Task RestClickIsNotBlockedByThePulsingRestIcon()
    {
        // 实机 00:12:13：「检测到休息界面，点击休息」整屏 16.7 / 落点 42.5 被拦，白等两轮 5 帧。
        var matcher = new RegionFeatureMatcher();
        matcher.AddRel("rest", 0.267, 0.70);
        var frames = new ScriptedFrames(_ => CreateFrame()) { Peeked = Solid(255) };
        var harness = new Harness(frames, matcher, Config(), Ocr(LineRel("免费", 0.25, 0.78)));
        harness.State.FlashOrRest = true;

        Assert.True(await harness.RunAsync());

        AssertPoint(Assert.Single(harness.Input.Clicks), 0.267, 0.70);
        Assert.True(harness.Logged("检测到休息界面，点击休息，点击"));
        Assert.True(harness.Logged("动画页面，跳过画面变化校验"));
        Assert.True(harness.State.AwaitingRestConfirmation);
    }

    [Fact]
    public async Task OtherClicksOnAChangedScreenAreStillBlocked()
    {
        // 只给日志里出现过的动画页面点击豁免：选卡页点卡照旧拦。
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine> { Prompt(GrantFlashPrompt) };
        DeckCard(matcher, lines, "skill_in_deck", 0.30, 0.25, "剑雨", "技能");
        var frames = new ScriptedFrames(_ => CreateFrame()) { Peeked = Solid(255) };
        var harness = new Harness(frames, matcher, Config(("闪光卡牌列表", new[] { "剑雨" })), Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        Assert.Empty(harness.Input.Clicks);
        Assert.True(harness.Logged("画面已变化"));
        Assert.False(harness.Logged("动画页面"));
        Assert.Equal(1, harness.State.ConsecutiveStaleClickBlocks);
    }

    // ------------------------------------------------------------------ 5. 装备路由不认领选卡页

    [Fact]
    public async Task CardSelectPageWithEnhanceCardTypeIsNotAnEquipmentPage()
    {
        // 实机 23:35:39 帧 #1509（collect 记录里的 OCR 行）：「强化」(0.346, 0.383) 落在安装装备名称区，
        // 命中装备词典「改良战斗强化服」，装备路由抢走了「赋予闪光」选卡页。
        var harness = new Harness(CreateFrame(), new RegionFeatureMatcher(), Config(), Ocr([.. EnhanceCardSelectLines(withPrompt: true)]));

        await harness.RunAsync();

        Assert.True(harness.Logged("检测到卡牌闪光选择"));
        Assert.False(harness.Logged("检测到装备页面"));
        Assert.False(harness.Logged("检测到安装装备界面"));
        Assert.False(harness.Logged("命中装备词典"));
    }

    [Fact]
    public async Task WithoutTheCardSelectPromptTheSameTextStillLooksLikeAnInstallPage()
    {
        // 对照：去掉顶部选卡提示，同样的文字仍按原规则命中安装装备界面（说明上面那条是提示守卫起的作用）。
        var harness = new Harness(CreateFrame(), new RegionFeatureMatcher(), Config(), Ocr([.. EnhanceCardSelectLines(withPrompt: false)]));

        await harness.RunAsync();

        Assert.True(harness.Logged("检测到装备页面"));
    }

    // ------------------------------------------------------------------ 6. 复制卡牌选择页帧龄

    [Fact]
    public async Task CopyCardPickerDoesNotWaitForFrameAgeInStableMode()
    {
        // 实机 00:13:30：稳定模式每帧约 780ms，帧龄 723ms 永远过不了 500ms 的判断。
        var frames = new ScriptedFrames(_ => CreateFrame()) { Age = TimeSpan.FromMilliseconds(800) };
        var harness = new Harness(
            frames,
            CopyCardMatcher(),
            Config(("复制卡牌列表", new[] { "技能卡" }), (ChaosModeConfigSchema.StableModeKey, true)),
            CopyCardOcr());

        Assert.True(await harness.RunAsync());

        Assert.False(harness.Logged("尚未稳定"));
        var click = Assert.Single(harness.Input.Clicks);
        Assert.InRange(click.X, 0.380, 0.383);
        Assert.InRange(click.Y, 0.360, 0.365);
    }

    [Theory]
    [InlineData(1200, true)]
    [InlineData(2600, false)]
    public async Task CopyCardPickerAllowsTwoSecondOldFramesInFastMode(int ageMs, bool clicks)
    {
        var frames = new ScriptedFrames(_ => CreateFrame()) { Age = TimeSpan.FromMilliseconds(ageMs) };
        var harness = new Harness(
            frames,
            CopyCardMatcher(),
            Config(("复制卡牌列表", new[] { "技能卡" })),
            CopyCardOcr());

        Assert.True(await harness.RunAsync());

        if (clicks)
        {
            Assert.False(harness.Logged("尚未稳定"));
            Assert.Single(harness.Input.Clicks);
        }
        else
        {
            Assert.True(harness.Logged("复制卡牌选择页面尚未稳定（帧较旧）"));
            Assert.Empty(harness.Input.Clicks);
        }
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>「赋予闪光」选卡页：提示、卡组里一张「剑雨」、右下角「取消」「赋予闪光」（按截图位置）。</summary>
    private static (BgraFrame Frame, RegionFeatureMatcher Matcher, List<OcrTextLine> Lines) GrantFlashPage(bool greyButton)
    {
        var frame = CreateFrame();
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine>
        {
            Prompt(GrantFlashPrompt),
            LineRel("取消", 0.770, 0.929, width: 72, height: 42),
            LineRel("赋予闪光", 0.934, 0.930, width: 130, height: 42)
        };
        DeckCard(matcher, lines, "skill_in_deck", 0.30, 0.25, "剑雨", "技能");
        if (greyButton)
        {
            // 截图里未激活的按钮是灰色（IsButtonActive 取文字左侧一块：120–200 的灰）。
            PaintRect(frame, 1300, 805, 140, 70, 150, 150, 150);
        }

        return (frame, matcher, lines);
    }

    private static RegionFeatureMatcher ReflashMatcherAndLines(out List<OcrTextLine> lines)
    {
        var matcher = new RegionFeatureMatcher();
        lines = [Prompt(ReflashPrompt), LineRel("取消", 0.770, 0.929)];
        DeckCard(matcher, lines, "skill_in_deck", 0.30, 0.25, "剑雨", "技能");
        return matcher;
    }

    /// <summary>每帧画面都不一样（中间一大块黑白交替），滚动“有效”；滚动条有滑块、底部不是白色。</summary>
    private static BgraFrame MovingFrame(int index)
    {
        var frame = CreateFrame();
        PaintScrollbarThumb(frame);
        if (index % 2 == 1)
        {
            PaintRect(frame, 400, 300, 800, 300, 255, 255, 255);
        }

        return frame;
    }

    /// <summary>实机 23:35:37 帧 #1509 的 OCR 行（collect 记录，节选）。</summary>
    private static IEnumerable<OcrTextLine> EnhanceCardSelectLines(bool withPrompt)
    {
        if (withPrompt)
        {
            yield return Box(GrantFlashPrompt, 0.1019, 0.0289, 0.2306, 0.0356);
        }

        yield return Box("长按卡牌以查看信息。", 0.8019, 0.0289, 0.1475, 0.0356);
        yield return Box("驱魔之势", 0.3156, 0.34, 0.0594, 0.0344);
        yield return Box("雨霖铃", 0.4631, 0.34, 0.0656, 0.0344);
        yield return Box("独舞", 0.6469, 0.3422, 0.0325, 0.0311);
        yield return Box("强化", 0.3288, 0.3678, 0.0338, 0.0311);
        yield return Box("技能", 0.4863, 0.3678, 0.0419, 0.0311);
        yield return Box("技能", 0.6506, 0.3678, 0.0419, 0.0289);
        yield return Box("强化", 0.8169, 0.3678, 0.0394, 0.0311);
        yield return Box("[开战唯]", 0.3231, 0.5333, 0.07, 0.0267);
        yield return Box("己方主动抽取时，降临1", 0.2981, 0.5589, 0.1206, 0.0267);
        yield return Box("采摘时刻", 0.3162, 0.7589, 0.0594, 0.0378);
        yield return Box("充能特调", 0.4813, 0.76, 0.06, 0.0333);
        yield return Box("主厨的御用助手", 0.6538, 0.76, 0.0938, 0.0333);
        yield return Box("取消", 0.7456, 0.9022, 0.0469, 0.0533);
        yield return Box("赋予闪光", 0.8919, 0.9067, 0.0831, 0.0467);
    }

    private static RegionFeatureMatcher CopyCardMatcher()
        => new RegionFeatureMatcher().AddPixels("skill", 600, 190, 20, 20, 0.97);

    private static OcrFrameResult CopyCardOcr()
        => Ocr(
            new OcrTextLine("请选择要复制的卡牌。", 0.99, new OcrTextRegion(700, 90, 200, 40)),
            new OcrTextLine("技能卡", 0.99, new OcrTextRegion(600, 160, 80, 20)),
            new OcrTextLine("技能", 0.99, new OcrTextRegion(610, 200, 60, 20)),
            new OcrTextLine("第二张描述关键字", 0.99, new OcrTextRegion(600, 340, 120, 20)),
            new OcrTextLine("跳过", 0.99, new OcrTextRegion(1450, 810, 70, 30)));

    /// <summary>闪光效果页：右上「查看原件」+ 三张大卡，第二张是「剑雨」（同 ChaosCardFlowParityTests）。</summary>
    private static List<OcrTextLine> FlashPage(RegionFeatureMatcher matcher)
    {
        var lines = new List<OcrTextLine> { LineRel("查看原件", 0.890, 0.051) };
        BigCard(matcher, lines, "attack", 0.10, 0.30, "斩击", "攻击", "斩击描述一");
        BigCard(matcher, lines, "skill", 0.40, 0.30, "剑雨", "技能", "剑雨描述二");
        BigCard(matcher, lines, "enhance", 0.70, 0.30, "防御", "强化", "防御描述三");
        return lines;
    }

    private static void BigCard(
        RegionFeatureMatcher matcher,
        List<OcrTextLine> lines,
        string feature,
        double x,
        double y,
        string name,
        string type,
        string description)
    {
        matcher.AddRel(feature, x, y);
        lines.Add(LineRel(name, x + 0.065, y - 0.0405));
        lines.Add(LineRel(type, x + 0.0605, y + 0.002, width: 60));
        lines.Add(LineRel(description, x + 0.0465, y + 0.3045, width: 120));
    }

    /// <summary>卡组列表里的一张卡；点击点 = 名称区域中心 (x + 0.0405, y − 0.027)。</summary>
    private static void DeckCard(
        RegionFeatureMatcher matcher,
        List<OcrTextLine> lines,
        string feature,
        double x,
        double y,
        string name,
        string type,
        string description = "卡牌描述")
    {
        matcher.AddRel(feature, x, y);
        lines.Add(LineRel(name, x + 0.0405, y - 0.027));
        lines.Add(LineRel(type, x + 0.0475, y, width: 60));
        lines.Add(LineRel(description, x + 0.0315, y + 0.1905, width: 120));
    }

    private static Dictionary<string, object> Config(params (string Key, object Value)[] entries)
        => entries.ToDictionary(entry => entry.Key, entry => entry.Value);

    private static OcrTextLine Prompt(string text) => LineRel(text, 0.198, 0.039, width: 360);

    private static BgraFrame CreateFrame() => Solid(0);

    private static BgraFrame Solid(byte value)
    {
        var pixels = new byte[Width * Height * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index] = value;
            pixels[index + 1] = value;
            pixels[index + 2] = value;
            pixels[index + 3] = 255;
        }

        return new BgraFrame(Width, Height, pixels);
    }

    /// <summary>滚动条区域 (0.976, 0.119)-(0.988, 0.858) 里画一段白色滑块，不碰顶部 / 底部探测点。</summary>
    private static void PaintScrollbarThumb(BgraFrame frame)
        => PaintRect(frame, 1562, 180, 18, 200, 255, 255, 255);

    private static void PaintRect(BgraFrame frame, int x, int y, int width, int height, byte blue, byte green, byte red)
    {
        for (var row = Math.Max(0, y); row < y + height && row < frame.Height; row++)
        {
            var offset = (row * frame.Stride) + (Math.Max(0, x) * 4);
            for (var column = Math.Max(0, x); column < x + width && column < frame.Width; column++)
            {
                frame.Pixels[offset] = blue;
                frame.Pixels[offset + 1] = green;
                frame.Pixels[offset + 2] = red;
                frame.Pixels[offset + 3] = 255;
                offset += 4;
            }
        }
    }

    private static void AssertPoint(RelativePoint point, double x, double y)
    {
        Assert.InRange(point.X, x - 0.004, x + 0.004);
        Assert.InRange(point.Y, y - 0.004, y + 0.004);
    }

    private static bool Near(RelativePoint point, double x, double y)
        => Math.Abs(point.X - x) <= 0.01 && Math.Abs(point.Y - y) <= 0.01;

    private static OcrTextLine LineRel(string text, double x, double y, int width = 80, int height = 24)
        => new(
            text,
            0.99,
            new OcrTextRegion(
                (int)Math.Round(x * Width) - (width / 2),
                (int)Math.Round(y * Height) - (height / 2),
                width,
                height));

    /// <summary>collect 记录的框：左上角相对坐标 + 相对宽高。</summary>
    private static OcrTextLine Box(string text, double left, double top, double width, double height)
        => new(
            text,
            0.99,
            new OcrTextRegion(
                (int)Math.Round(left * Width),
                (int)Math.Round(top * Height),
                (int)Math.Round(width * Width),
                (int)Math.Round(height * Height)));

    private static OcrFrameResult Ocr(params OcrTextLine[] lines)
        => new(string.Join(" ", lines.Select(line => line.Text)), 0.99, lines);

    private sealed class Harness
    {
        public Harness(
            BgraFrame frame,
            IFeatureMatcher matcher,
            IReadOnlyDictionary<string, object>? config,
            params OcrFrameResult[] ocr)
            : this(new ScriptedFrames(_ => frame), matcher, config, UiProfile.WindowsPc, ocr)
        {
        }

        public Harness(
            ScriptedFrames frames,
            IFeatureMatcher matcher,
            IReadOnlyDictionary<string, object>? config,
            params OcrFrameResult[] ocr)
            : this(frames, matcher, config, UiProfile.WindowsPc, ocr)
        {
        }

        public Harness(
            ScriptedFrames frames,
            IFeatureMatcher matcher,
            IReadOnlyDictionary<string, object>? config,
            UiProfile profile,
            params OcrFrameResult[] ocr)
        {
            Context = new TaskContext(
                "w1-select-card-flash",
                profile,
                TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
                frames,
                Input,
                taskConfig: config,
                ocr: new SequencedOcr(ocr),
                featureMatcher: matcher);
        }

        public RecordingInput Input { get; } = new();

        public TaskContext Context { get; }

        public ChaosModeTask Task { get; } = new();

        public ChaosRunState State => Task.RunState;

        public async Task<bool> RunAsync()
            => await Task.RunOnceAsync(Context, CancellationToken.None);

        public bool Logged(string text)
            => Context.GetRecentLogs().Any(log => log.Contains(text, StringComparison.Ordinal));
    }

    private sealed class SequencedOcr(params OcrFrameResult[] results) : IOcrProvider
    {
        private int _index;

        public OcrFrameResult Recognize(BgraFrame frame)
        {
            // 小区域重识别（裁剪图）不推进序列，只有整帧识别才换下一份结果。
            if (frame.Width != Width || frame.Height != Height)
            {
                return results[Math.Min(Math.Max(0, _index - 1), results.Length - 1)];
            }

            var index = Math.Min(_index, results.Length - 1);
            _index++;
            return results[index];
        }
    }

    /// <summary>
    /// 可控的帧源：每次取帧用 <paramref name="frameAt"/>（按取帧次数）给画面，序号从 <see cref="NextSequence"/>
    /// 起每次加 <see cref="Step"/>，拍摄时间 = 现在 − <see cref="Age"/>；<see cref="Peeked"/> 不为空时，
    /// 点击前的画面核对看到的是这张（模拟动画 / 换页）。
    /// </summary>
    private sealed class ScriptedFrames(Func<int, BgraFrame> frameAt)
        : IFrameSource, IFrameSourceCaptureNow, IFrameSourceSnapshot
    {
        private int _captures;
        private long _lastSequence;

        public long NextSequence { get; set; } = 1000;

        public long Step { get; set; } = 1;

        public TimeSpan Age { get; set; } = TimeSpan.Zero;

        public BgraFrame? Peeked { get; set; }

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease>(Next());

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease>(Next());

        public ValueTask<FrameLease?> CaptureNowAsync(
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease?>(Next());

        public FrameLease? TryPeekLatest()
            => Peeked is { } peeked
                ? new Lease(peeked, _lastSequence + 1, DateTimeOffset.Now)
                : null;

        private Lease Next()
        {
            var frame = frameAt(_captures++);
            _lastSequence = NextSequence;
            NextSequence += Step;
            return new Lease(frame, _lastSequence, DateTimeOffset.Now - Age);
        }
    }

    private sealed class Lease(BgraFrame frame, long sequence, DateTimeOffset capturedAt)
        : FrameLease(sequence, capturedAt, frame.Width, frame.Height, "BGRA32"), IBgraFrameLease
    {
        public BgraFrame Frame { get; } = frame;

        public override void Dispose()
        {
        }
    }

    /// <summary>按搜索区域和阈值过滤的特征匹配器：只返回中心落在搜索区域里的框（和真实模板匹配一致）。</summary>
    private sealed class RegionFeatureMatcher : IFeatureMatcher
    {
        private readonly Dictionary<string, List<FeatureBox>> _boxes = new(StringComparer.Ordinal);

        /// <summary>以相对中心放一个 size×size 像素的特征框。</summary>
        public RegionFeatureMatcher AddRel(string name, double x, double y, double confidence = 0.99, int size = 40)
            => AddPixels(
                name,
                (int)Math.Round(x * Width) - (size / 2),
                (int)Math.Round(y * Height) - (size / 2),
                size,
                size,
                confidence);

        public RegionFeatureMatcher AddPixels(string name, int x, int y, int width, int height, double confidence)
        {
            if (!_boxes.TryGetValue(name, out var list))
            {
                list = [];
                _boxes[name] = list;
            }

            list.Add(new FeatureBox(name, x, y, width, height, confidence));
            return this;
        }

        public IReadOnlyList<FeatureBox> Find(
            BgraFrame frame,
            string featureName,
            FeatureSearchRegion? region = null,
            double? threshold = null)
        {
            if (!_boxes.TryGetValue(featureName, out var list))
            {
                return [];
            }

            return list
                .Where(box => region is null
                              || (box.CenterX(frame.Width) >= region.Left
                                  && box.CenterX(frame.Width) <= region.Right
                                  && box.CenterY(frame.Height) >= region.Top
                                  && box.CenterY(frame.Height) <= region.Bottom))
                .Where(box => threshold is null || box.Confidence >= threshold.Value)
                .ToArray();
        }
    }

    private sealed class RecordingInput : IInputSink
    {
        public List<RelativePoint> Clicks { get; } = [];

        public List<(RelativePoint Point, int Notches)> Scrolls { get; } = [];

        public List<(RelativePoint From, RelativePoint To)> Swipes { get; } = [];

        public ValueTask ClickAsync(RelativePoint point, CancellationToken cancellationToken = default)
        {
            Clicks.Add(point);
            return ValueTask.CompletedTask;
        }

        public ValueTask SwipeAsync(
            RelativePoint from,
            RelativePoint to,
            TimeSpan duration,
            CancellationToken cancellationToken = default)
        {
            Swipes.Add((from, to));
            return ValueTask.CompletedTask;
        }

        public ValueTask ScrollAsync(
            RelativePoint point,
            int wheelNotches,
            CancellationToken cancellationToken = default)
        {
            Scrolls.Add((point, wheelNotches));
            return ValueTask.CompletedTask;
        }

        public ValueTask KeyAsync(InputKey key, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask TextAsync(string text, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }
}
