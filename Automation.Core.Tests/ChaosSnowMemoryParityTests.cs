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
/// 批次 E：Python 五个记忆处理器（utils_chaos.py handle_memory_process / handle_precision_memory_process /
/// handle_memory_card_select / handle_go_to_memory_end / handle_pending_memory_escape）的判断节点对照。
/// 测试名前缀对应处理器，注释里的 a1/b4… 对应流程图 h.&lt;处理器&gt;.mmd 的节点。
/// 画面 1600×900，全黑；需要「按钮可用（橙色）」时按 Python 的颜色规则涂橙色。
/// </summary>
public sealed class ChaosSnowMemoryParityTests
{
    private const string GameLanguageKey = "游戏语言";
    private const string TraditionalChinese = "繁体中文";

    // ------------------------------------------------------------------ #21 handle_memory_process

    [Fact]
    public async Task MemoryProcess_PrecisionTitleIsNotThePicker()
    {
        // a2：标题含「精密加工记忆」= 记忆雕琢页面，交给 #34（这里点精密加工，不点跳过）。
        var task = new ChaosModeTask();
        var precision = Line("精密加工记忆", 1300, 700, 200, 40);
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(PrecisionOverview(precisionButton: precision), input, Snow(), frame: Orange(precision)),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.875, 0.800);
        Assert.False(task.RunState.MemoryProcessDone);
        Assert.Equal(SnowSeasonPhase.PrecisionConfirmPending, task.RunState.SnowSeasonPhase);
    }

    [Fact]
    public async Task MemoryProcess_TraditionalPickerTitleWithoutKeywordsClicksSkip()
    {
        // a3（繁中「记忆加工」）→ a4 写状态 → 没有关键字（n1）→ d1 否 → d2 点跳过 (0.762, 0.935)。
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(Picker("记忆加工", ThreeMemoryCards(), confirm: true), input, Snow()),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.762, 0.935);
        Assert.True(task.RunState.MemoryProcessDone);
        Assert.True(task.RunState.PrecisionMemoryVisited);
        Assert.Equal(SnowSeasonPhase.None, task.RunState.SnowSeasonPhase);
    }

    [Fact]
    public async Task MemoryProcess_UnrelatedTitleIsIgnored()
    {
        // a3 否：标题区域没有「加工记忆 / 记忆加工」。
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();

        await task.RunOnceAsync(
            Context(Ocr([Line("普通标题", 730, 90, 140, 40), .. ThreeMemoryCards()]), input, Snow()),
            CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.False(task.RunState.MemoryProcessDone);
        Assert.False(task.RunState.PrecisionMemoryVisited);
    }

    [Fact]
    public async Task MemoryProcess_SingleCardWithoutConfirmClicksDismiss()
    {
        // b2 没有确认按钮 → b4 卡 ≤ 1 张 → b5 点 (0.500, 0.900)。
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(Picker("加工记忆", [Line("记忆：渴望", 700, 250, 200, 40)], confirm: false), input, Snow()),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.500, 0.900);
        Assert.Equal(SnowSeasonPhase.None, task.RunState.SnowSeasonPhase);
    }

    [Fact]
    public async Task MemoryProcess_SingleCardRightAfterOpeningThePickerWaits()
    {
        // C# 防护：刚点「记忆加工」（PrecisionCardChoice）时卡面在淡入，不当成单卡展示，也不立刻跳过。
        var task = new ChaosModeTask();
        task.RunState.SnowSeasonPhase = SnowSeasonPhase.PrecisionCardChoice;
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(Picker("加工记忆", [Line("记忆：渴望", 700, 250, 200, 40)], confirm: false), input, Snow()),
            CancellationToken.None));

        Assert.Empty(input.Clicks);
    }

    [Fact]
    public async Task MemoryProcess_OrangeConfirmIsClickedThenNewEntryIsDismissed()
    {
        // b6 确认已变橙 → b7 点确认；下一帧新词条单卡展示 → b5 点 (0.500, 0.900)。
        var task = new ChaosModeTask();
        var confirmInput = new RecordingInputSink();
        var orangeConfirm = OrangeRegion(0.800, 0.910, 0.980, 0.960);

        Assert.True(await task.RunOnceAsync(
            Context(Picker("加工记忆", ThreeMemoryCards(), confirm: true), confirmInput, Snow(), frame: orangeConfirm),
            CancellationToken.None));
        AssertClick(Assert.Single(confirmInput.Clicks), 0.841, 0.941);
        Assert.Equal(SnowSeasonPhase.PrecisionCardConfirmed, task.RunState.SnowSeasonPhase);

        var dismissInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(
            Context(Picker("加工记忆", [Line("记忆：渴望", 700, 250, 200, 40)], confirm: false), dismissInput, Snow()),
            CancellationToken.None));
        AssertClick(Assert.Single(dismissInput.Clicks), 0.500, 0.900);
        Assert.Equal(SnowSeasonPhase.None, task.RunState.SnowSeasonPhase);
    }

    [Fact]
    public async Task MemoryProcess_KeywordFromStringConfigSelectsMatchingCardThenConfirms()
    {
        // b6 否（确认是灰的）→ ③ 字符串按逗号拆开 → ④ 卡名+描述子序列命中 → d3 点卡 → d5 点确认。
        var task = new ChaosModeTask();
        var config = Snow((ChaosModeConfigSchema.SnowMemoryProcessKeywordsKey, "不存在的词条，全体 攻击"));
        var selectInput = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(Picker("加工记忆", ThreeMemoryCards(), confirm: true), selectInput, config),
            CancellationToken.None));
        AssertClick(Assert.Single(selectInput.Clicks), 0.406, 0.300);
        Assert.Equal(SnowSeasonPhase.PrecisionEventSelected, task.RunState.SnowSeasonPhase);
        Assert.Equal("记忆：贪婪", task.RunState.SnowSelectedMemoryName);

        var confirmInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(
            Context(Picker("加工记忆", ThreeMemoryCards(), confirm: true), confirmInput, config),
            CancellationToken.None));
        AssertClick(Assert.Single(confirmInput.Clicks), 0.841, 0.941);
        Assert.Equal(SnowSeasonPhase.PrecisionCardConfirmed, task.RunState.SnowSeasonPhase);
    }

    [Fact]
    public async Task MemoryProcess_KeywordsFallBackToSnowMemoryPriority()
    {
        // ③ k2/k3：「加工记忆词条」为空时改读「指定记忆卡牌」（C# 键「选择铭刻的记忆」）。
        var task = new ChaosModeTask();
        var config = Snow((ChaosModeConfigSchema.SnowMemoryPriorityKey, new[] { "埋怨" }));
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(Picker("加工记忆", ThreeMemoryCards(), confirm: true), input, config),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.656, 0.300);
    }

    [Fact]
    public async Task MemoryProcess_FewerThanThreeCardsRetriesThenSkips()
    {
        // c2-c10：没命中且不到 3 张卡时最多试 3 次（C# 按帧），之后 d2 点跳过。
        var task = new ChaosModeTask();
        var config = Snow((ChaosModeConfigSchema.SnowMemoryProcessKeywordsKey, new[] { "不存在的词条" }));
        var twoCards = ThreeMemoryCards().Take(4).ToArray();

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var waitInput = new RecordingInputSink();
            Assert.True(await task.RunOnceAsync(
                Context(Picker("加工记忆", twoCards, confirm: true), waitInput, config),
                CancellationToken.None));
            Assert.Empty(waitInput.Clicks);
        }

        var skipInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(
            Context(Picker("加工记忆", twoCards, confirm: true), skipInput, config),
            CancellationToken.None));
        AssertClick(Assert.Single(skipInput.Clicks), 0.762, 0.935);
    }

    [Fact]
    public async Task MemoryProcess_EnabledWithoutKeywordsClicksSkip()
    {
        // ⚙「加工记忆」开启但「加工记忆词条」和「选择铭刻的记忆」都为空 → d1 否 → d2 点跳过 (0.762, 0.935)，
        // 与 Python 一致。旧方案里残留的「选择铭刻的记忆（加工记忆）」位置值不再起作用。
        var task = new ChaosModeTask();
        var config = Snow(
            (ChaosModeConfigSchema.SnowMemoryProcessKey, true),
            ("选择铭刻的记忆（加工记忆）", "3"));
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(Picker("加工记忆", ThreeMemoryCards(), confirm: true), input, config),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.762, 0.935);
        Assert.Equal(SnowSeasonPhase.None, task.RunState.SnowSeasonPhase);
        Assert.True(string.IsNullOrEmpty(task.RunState.SnowSelectedMemoryName));
        Assert.True(task.RunState.MemoryProcessDone);
    }

    [Fact]
    public async Task MemoryProcess_MissingConfirmUsesPythonFixedPoint()
    {
        // d4 否 → d6 点固定确认位置 (0.885, 0.935)（C# 先等一帧确认按钮出现）。
        var task = new ChaosModeTask();
        task.RunState.SnowSeasonPhase = SnowSeasonPhase.PrecisionEventSelected;
        var ocr = Picker("加工记忆", ThreeMemoryCards(), confirm: false);

        var waitInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(Context(ocr, waitInput, Snow()), CancellationToken.None));
        Assert.Empty(waitInput.Clicks);

        var fallbackInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(Context(ocr, fallbackInput, Snow()), CancellationToken.None));
        AssertClick(Assert.Single(fallbackInput.Clicks), 0.885, 0.935);
        Assert.Equal(SnowSeasonPhase.PrecisionCardConfirmed, task.RunState.SnowSeasonPhase);
    }

    [Fact]
    public async Task MemoryProcess_JsonStringKeywordConfigIsSplit()
    {
        // ③ k6/k7：旧方案里的 JSON 字符串也按逗号拆开读取。
        var task = new ChaosModeTask();
        var config = Snow((ChaosModeConfigSchema.SnowMemoryProcessKeywordsKey, Json("\"不存在的词条，全体攻击\"")));
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(Picker("加工记忆", ThreeMemoryCards(), confirm: true), input, config),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.406, 0.300);
    }

    [Fact]
    public async Task MemoryProcess_NonTextKeywordConfigCountsAsEmpty()
    {
        // ③ k8：既不是列表也不是字符串 → 当成空 → d2 点跳过。
        var task = new ChaosModeTask();
        var config = Snow((ChaosModeConfigSchema.SnowMemoryProcessKeywordsKey, 123));
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(Picker("加工记忆", ThreeMemoryCards(), confirm: true), input, config),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.762, 0.935);
    }

    [Fact]
    public void MemoryProcess_KeywordSplittingAndMatchingFollowPython()
    {
        // ③ k4-k10：按中英文逗号、分号拆开，连着的分隔符算一个，去掉所有空白，空项丢弃。
        Assert.Equal(
            ["全体攻击", "丢弃", "3张"],
            ChaosModeTask.SplitMemoryKeywords(["全体 攻击，丢弃;;3张", "", "  "]));

        // ④ m1-m5：卡名 +「：:」+ 描述 去空白后按顺序找第一个子序列命中的关键字。
        Assert.Equal(
            "全体攻击",
            ChaosModeTask.MatchMemoryKeyword("记忆：贪婪", "1回合内若发动3次全体 攻击卡牌", ["丢弃", "全体攻击"]));
        Assert.Equal(
            "回合",
            ChaosModeTask.MatchMemoryKeyword("记忆：贪婪", "1回合内若发动3次全体攻击卡牌", ["回合", "全体"]));
        Assert.Equal(
            "贪婪攻击",
            ChaosModeTask.MatchMemoryKeyword("记忆：贪婪", "全体攻击", ["贪婪攻击"]));
        Assert.Null(ChaosModeTask.MatchMemoryKeyword("记忆：贪婪", "全体攻击", ["攻击贪婪"]));
    }

    // ------------------------------------------------------------------ #34 handle_precision_memory_process

    [Fact]
    public async Task PrecisionMemory_ProcessOffClicksPrecisionAndMarksVisited()
    {
        // a2 标题 → a4 precision_memory_visited → a6 否（「加工记忆」默认关闭）→ d3-d6 点精密加工。
        var task = new ChaosModeTask();
        var process = Line("加工记忆", 200, 700, 140, 40);
        var precision = Line("精密加工记忆", 1300, 700, 200, 40);
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(PrecisionOverview(process, precision), input, Snow(), frame: Orange(process, precision)),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.875, 0.800);
        Assert.True(task.RunState.PrecisionMemoryVisited);
        Assert.False(task.RunState.MemoryProcessDone);
        Assert.Equal(SnowSeasonPhase.PrecisionConfirmPending, task.RunState.SnowSeasonPhase);
    }

    [Fact]
    public async Task PrecisionMemory_UnmatchedCardClicksProcessButton()
    {
        // a6 是 → b4 否 → c1/c2 按钮可用 → c3 memory_process_done → c4 点「记忆加工」。
        var task = new ChaosModeTask();
        var process = Line("加工记忆", 200, 700, 140, 40);
        var precision = Line("精密加工记忆", 1300, 700, 200, 40);
        var config = Snow(
            (ChaosModeConfigSchema.SnowMemoryProcessKey, true),
            (ChaosModeConfigSchema.SnowMemoryProcessKeywordsKey, new[] { "丢弃" }));
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(PrecisionOverview(process, precision), input, config, frame: Orange(process, precision)),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.169, 0.800);
        Assert.True(task.RunState.MemoryProcessDone);
        Assert.Equal(SnowSeasonPhase.PrecisionCardChoice, task.RunState.SnowSeasonPhase);
    }

    [Fact]
    public async Task PrecisionMemory_NoCardRecognisedCountsAsUnmatched()
    {
        // n1：中间一张卡都没认出来也算「没命中」，去点「记忆加工」。
        var task = new ChaosModeTask();
        var process = Line("加工记忆", 200, 700, 140, 40);
        var precision = Line("精密加工记忆", 1300, 700, 200, 40);
        var config = Snow(
            (ChaosModeConfigSchema.SnowMemoryProcessKey, true),
            (ChaosModeConfigSchema.SnowMemoryProcessKeywordsKey, new[] { "全体攻击" }));
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(Ocr(Line("精密加工记忆", 700, 95, 200, 36), process, precision), input, config,
                frame: Orange(process, precision)),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.169, 0.800);
        Assert.True(task.RunState.MemoryProcessDone);
    }

    [Fact]
    public async Task PrecisionMemory_MatchedCardSkipsProcessing()
    {
        // b3/b4 命中 → b5 memory_process_done → d1 直接雕琢。
        var task = new ChaosModeTask();
        var process = Line("加工记忆", 200, 700, 140, 40);
        var precision = Line("精密加工记忆", 1300, 700, 200, 40);
        var config = Snow(
            (ChaosModeConfigSchema.SnowMemoryProcessKey, true),
            (ChaosModeConfigSchema.SnowMemoryProcessKeywordsKey, new[] { "全体攻击" }));
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(PrecisionOverview(process, precision), input, config, frame: Orange(process, precision)),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.875, 0.800);
        Assert.True(task.RunState.MemoryProcessDone);
    }

    [Fact]
    public async Task PrecisionMemory_GreyProcessButtonGoesStraightToPrecision()
    {
        // c2 否：「记忆加工」按钮变灰（红 − 蓝 ≤ 30）→ 不加工，直接雕琢。
        var task = new ChaosModeTask();
        var process = Line("加工记忆", 200, 700, 140, 40);
        var precision = Line("精密加工记忆", 1300, 700, 200, 40);
        var config = Snow(
            (ChaosModeConfigSchema.SnowMemoryProcessKey, true),
            (ChaosModeConfigSchema.SnowMemoryProcessKeywordsKey, new[] { "丢弃" }));
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(PrecisionOverview(process, precision), input, config, frame: Orange(precision)),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.875, 0.800);
        Assert.False(task.RunState.MemoryProcessDone);
    }

    [Fact]
    public async Task PrecisionMemory_AlreadyProcessedNodeDoesNotProcessAgain()
    {
        // a6 否：本节点 memory_process_done 已为 True。
        var task = new ChaosModeTask();
        task.RunState.MemoryProcessDone = true;
        var process = Line("加工记忆", 200, 700, 140, 40);
        var precision = Line("精密加工记忆", 1300, 700, 200, 40);
        var config = Snow(
            (ChaosModeConfigSchema.SnowMemoryProcessKey, true),
            (ChaosModeConfigSchema.SnowMemoryProcessKeywordsKey, new[] { "丢弃" }));
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(PrecisionOverview(process, precision), input, config, frame: Orange(process, precision)),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.875, 0.800);
    }

    [Fact]
    public async Task PrecisionMemory_DoneLabelHandsOverToLeave()
    {
        // d1/d2：雕琢按钮区域出现「完成」→ 返回 False，后面的「离开」路由点离开。
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();
        var ocr = Ocr(
            Line("精密加工记忆", 700, 95, 200, 36),
            Line("完成", 1350, 700, 100, 40),
            Line("离开", 1470, 810, 80, 34));

        Assert.True(await task.RunOnceAsync(Context(ocr, input, Snow()), CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.944, 0.919);
        Assert.True(task.RunState.PrecisionMemoryVisited);
    }

    [Fact]
    public async Task PrecisionMemory_GreyPrecisionButtonIsNotClicked()
    {
        // d5 否：「精密加工记忆」变灰（材料用完）→ 不点。
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();

        await task.RunOnceAsync(
            Context(PrecisionOverview(precisionButton: Line("精密加工记忆", 1300, 700, 200, 40)), input, Snow()),
            CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.Empty(input.Keys);
        Assert.True(task.RunState.PrecisionMemoryVisited);
    }

    [Fact]
    public async Task PrecisionMemory_TitleWithoutButtonsDoesNothing()
    {
        // d4 否：认出标题但没有精密加工按钮。
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();

        await task.RunOnceAsync(
            Context(Ocr(Line("精密加工记忆", 700, 95, 200, 36)), input, Snow()),
            CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.Empty(input.Keys);
        Assert.True(task.RunState.PrecisionMemoryVisited);
    }

    [Fact]
    public async Task PrecisionMemory_TraditionalWordingIsRecognised()
    {
        // 繁中服：标题 / 右键「记忆雕琢」、左键「记忆加工」（zh_tw.py:21、23）。
        var task = new ChaosModeTask();
        var process = Line("记忆加工", 200, 700, 140, 40);
        var precision = Line("记忆雕琢", 1300, 700, 200, 40);
        var ocr = Ocr(
            Line("记忆雕琢", 700, 95, 200, 36),
            Line("记忆：渴望", 700, 250, 200, 40),
            Line("1回合内若发动3次全体攻击卡牌", 650, 400, 300, 30),
            process,
            precision);
        var config = Snow(
            (GameLanguageKey, TraditionalChinese),
            (ChaosModeConfigSchema.SnowMemoryProcessKey, true),
            (ChaosModeConfigSchema.SnowMemoryProcessKeywordsKey, new[] { "丢弃" }));
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(ocr, input, config, frame: Orange(process, precision)),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.169, 0.800);
    }

    [Fact]
    public async Task PrecisionEvent_VisitedNodeChoosesLeaveInsteadOfPrecision()
    {
        // precision_memory_visited 的读取方（Python handle_event_task utils.py:4147-4161）：
        // 进过记忆雕琢后选「就此离开」，不再进精密加工记忆。
        var task = new ChaosModeTask();
        task.RunState.PrecisionMemoryVisited = true;
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(EventOptions("精密加工记忆", "就此离开"), input, Snow(), EventMatcher()),
            CancellationToken.None));

        Assert.Equal(2, input.Clicks.Count);
        Assert.InRange(input.Clicks[0].X, 0.55, 0.58);
        Assert.Equal(SnowSeasonPhase.None, task.RunState.SnowSeasonPhase);
    }

    [Fact]
    public async Task PrecisionEvent_TraditionalSculptOptionIsPreferredBeforeVisiting()
    {
        // Python utils.py:4167 的关键字含「记忆雕琢」（繁中服的精密加工记忆）。
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(EventOptions("普通事件选项", "记忆雕琢"), input, Snow(), EventMatcher()),
            CancellationToken.None));

        Assert.Equal(2, input.Clicks.Count);
        Assert.InRange(input.Clicks[0].X, 0.55, 0.58);
        Assert.Equal(SnowSeasonPhase.PrecisionEventSelected, task.RunState.SnowSeasonPhase);
    }

    // ------------------------------------------------------------------ #53 handle_memory_card_select

    [Fact]
    public async Task MemoryCardSelect_TraditionalTitleIsRecognised()
    {
        // a2：繁中服标题「选择刻印的记忆」（zh_tw.py:20）。
        var task = new ChaosModeTask();
        var config = Snow((GameLanguageKey, TraditionalChinese), (ChaosModeConfigSchema.SnowMemoryPriorityKey, new[] { "贪婪" }));
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(SelectPage("选择刻印的记忆", "3/3"), input, config),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.406, 0.300);
        Assert.Equal(SnowSeasonPhase.PlanCardSelected, task.RunState.SnowSeasonPhase);
    }

    [Fact]
    public async Task MemoryCardSelect_TargetMarkerWinsAndClearsEscapeFlags()
    {
        // b3/b4 target → b5 清 memory_escape_pending / _memory_escape_tried_esc → b6 点 (x − 0.0975, y + 0.2460)。
        var task = new ChaosModeTask();
        task.RunState.MemoryEscapePending = true;
        task.RunState.MemoryEscapeTriedEsc = true;
        var matcher = new StaticFeatureMatcher(new Dictionary<string, IReadOnlyList<FeatureBox>>
        {
            ["target"] = [new FeatureBox("target", 480, 220, 40, 40, 0.95)]
        });
        var config = Snow((ChaosModeConfigSchema.SnowMemoryPriorityKey, new[] { "贪婪" }));
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(SelectPage("选择铭刻的记忆", "3/3"), input, config, matcher),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.3125 - 0.0975, (240d / 900) + 0.2460);
        Assert.False(task.RunState.MemoryEscapePending);
        Assert.False(task.RunState.MemoryEscapeTriedEsc);
        Assert.Equal(SnowSeasonPhase.PlanCardSelected, task.RunState.SnowSeasonPhase);
    }

    [Fact]
    public async Task MemoryCardSelect_ConfiguredMemoryMatchesCardDescription()
    {
        // b8/b9：指定记忆卡牌是 卡名 +「：:」+ 描述 的子序列 → b10 清逃脱标记 → b11 点这张卡。
        var task = new ChaosModeTask();
        task.RunState.MemoryEscapePending = true;
        var config = Snow((ChaosModeConfigSchema.SnowMemoryPriorityKey, new[] { "护盾" }));
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(SelectPage("选择铭刻的记忆", "3/3"), input, config),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.656, 0.300);
        Assert.False(task.RunState.MemoryEscapePending);
    }

    [Fact]
    public async Task MemoryCardSelect_JsonStringConfiguredMemoryIsRead()
    {
        // b7：「选择铭刻的记忆」是一整段 JSON 字符串（Python「指定记忆卡牌」的写法）时也能读到。
        var task = new ChaosModeTask();
        var config = Snow((ChaosModeConfigSchema.SnowMemoryPriorityKey, Json("\"护盾\"")));
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(SelectPage("选择铭刻的记忆", "3/3"), input, config),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.656, 0.300);
    }

    [Fact]
    public async Task MemoryCardSelect_RefreshKeywordShuaxinIsRecognisedInRefreshRow()
    {
        // ① f0/f3：刷新关键字还有「刷新」→ d3 点这一列的刷新。
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(SelectPage("选择铭刻的记忆", "2/3", refreshLabel: "刷新"), input, Snow()),
            CancellationToken.None));

        var click = Assert.Single(input.Clicks);
        Assert.InRange(click.Y, 0.85, 0.87);
        Assert.Equal([1, 0, 0], task.RunState.SnowMemoryRefreshAttempts);
    }

    [Fact]
    public async Task MemoryCardSelect_ExhaustedWithConfiguredTargetTriesMenuThenPicksRandomly()
    {
        // d4 否 → e1 memory_escape_pending → e2/e3/e4 第一次点右上角 (0.959, 0.053)；
        // 下一帧仍在弹窗里 → e5/e6 随机选一张关弹窗。
        var task = new ChaosModeTask();
        var config = Snow((ChaosModeConfigSchema.SnowMemoryPriorityKey, new[] { "不存在的记忆" }));
        var ocr = SelectPage("选择铭刻的记忆", "0/3");

        var menuInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(Context(ocr, menuInput, config), CancellationToken.None));
        AssertClick(Assert.Single(menuInput.Clicks), 0.959, 0.053);
        Assert.True(task.RunState.MemoryEscapePending);
        Assert.True(task.RunState.MemoryEscapeTriedEsc);
        Assert.True(task.RunState.MemoryEscapeCommandDispatched);

        var randomInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(Context(ocr, randomInput, config), CancellationToken.None));
        var randomClick = Assert.Single(randomInput.Clicks);
        Assert.InRange(randomClick.Y, 0.28, 0.32);
        Assert.Equal(SnowSeasonPhase.PlanCardSelected, task.RunState.SnowSeasonPhase);
        Assert.True(task.RunState.MemoryEscapePending);
    }

    [Fact]
    public async Task MemoryCardSelect_PartialLoadWaitsTwoFramesBeforeEscaping()
    {
        // c2 否（只认出 2 个刷新按钮）→ c3 再等最多 2 帧 → 3 次都试完再走逃脱。
        var task = new ChaosModeTask();
        var config = Snow((ChaosModeConfigSchema.SnowMemoryPriorityKey, new[] { "不存在的记忆" }));
        var ocr = SelectPage("选择铭刻的记忆", "0/3", refreshColumns: 2);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var waitInput = new RecordingInputSink();
            Assert.True(await task.RunOnceAsync(Context(ocr, waitInput, config), CancellationToken.None));
            Assert.Empty(waitInput.Clicks);
            Assert.False(task.RunState.MemoryEscapePending);
        }

        var menuInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(Context(ocr, menuInput, config), CancellationToken.None));
        AssertClick(Assert.Single(menuInput.Clicks), 0.959, 0.053);
        Assert.True(task.RunState.MemoryEscapePending);
    }

    [Fact]
    public async Task MemoryCardSelect_ExhaustedWithoutConfiguredMemoryAlsoEscapes()
    {
        // 与 Python 一致：「指定记忆卡牌」（C#「选择铭刻的记忆」）留空、刷新用尽 → e1 memory_escape_pending →
        // 第一次点右上角 (0.959, 0.053)；下一帧仍在弹窗里 → e5/e6 随机选一张关弹窗，之后由逃脱流程退出。
        var task = new ChaosModeTask();
        var ocr = SelectPage("选择铭刻的记忆", "0/3");

        var menuInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(Context(ocr, menuInput, Snow()), CancellationToken.None));
        AssertClick(Assert.Single(menuInput.Clicks), 0.959, 0.053);
        Assert.True(task.RunState.MemoryEscapePending);
        Assert.True(task.RunState.MemoryEscapeTriedEsc);

        var randomInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(Context(ocr, randomInput, Snow()), CancellationToken.None));
        var randomClick = Assert.Single(randomInput.Clicks);
        Assert.InRange(randomClick.Y, 0.28, 0.32);
        Assert.Equal(SnowSeasonPhase.PlanCardSelected, task.RunState.SnowSeasonPhase);
        Assert.True(task.RunState.MemoryEscapePending);
    }

    [Fact]
    public async Task MemoryCardSelect_ClosePromptIsHandledBeforeTheMemoryPage()
    {
        // Python #8 handle_close_page 在 #53 之前：「点击屏幕」提示先点掉，雪季路由不抢。
        var task = new ChaosModeTask();
        var config = Snow((ChaosModeConfigSchema.SnowMemoryPriorityKey, new[] { "贪婪" }));
        var ocr = Ocr([.. SelectPage("选择铭刻的记忆", "3/3").Lines, Line("点击屏幕继续", 650, 820, 300, 30)]);
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(Context(ocr, input, config), CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.500, 0.928);
        Assert.Empty(input.Keys);
        Assert.Equal(SnowSeasonPhase.None, task.RunState.SnowSeasonPhase);
    }

    [Fact]
    public async Task PrecisionMemory_BlankOverlayIsHandledBeforeThePrecisionPage()
    {
        // C# close-page 的「点击空白」遮罩盖在记忆雕琢页面上时先关遮罩，不在遮罩下点精密加工。
        var task = new ChaosModeTask();
        var precision = Line("精密加工记忆", 1300, 700, 200, 40);
        var ocr = Ocr([.. PrecisionOverview(precisionButton: precision).Lines, Line("点击空白处退出", 650, 470, 300, 38)]);
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(ocr, input, Snow(), frame: Orange(precision)),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.500, 0.543);
    }

    // ------------------------------------------------------------------ #62 handle_go_to_memory_end

    [Fact]
    public async Task MemoryEnd_ButtonInPythonRegionIsClicked()
    {
        // a1/a2/a3：右下区域 (0.740, 0.850)-(0.995, 0.980) 含「记忆之末」的文字框。
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(Ocr(Line("前往记忆之末", 1250, 800, 300, 40)), input, Snow()),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.875, 0.911);
    }

    [Fact]
    public async Task MemoryEnd_SplitTextClicksPythonFixedPoint()
    {
        // a4/a5/a6：文字被拆成几个框，区域文字拼起来含「记忆之末」→ 点 (0.881, 0.908)。
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(Ocr(Line("前往记忆", 1220, 800, 150, 40), Line("之末", 1380, 800, 100, 40)), input, Snow()),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.881, 0.908);
    }

    [Fact]
    public async Task MemoryEnd_TraditionalWordingIsRecognised()
    {
        // 繁中服「记忆的尽头」（zh_tw.py:22）。
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(Ocr(Line("前往记忆的尽头", 1250, 800, 300, 40)), input, Snow((GameLanguageKey, TraditionalChinese))),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.875, 0.911);
    }

    [Fact]
    public async Task MemoryEnd_OtherSeasonOrMissingTextDoesNothing()
    {
        // a5 否：没有「记忆之末」；赛季门槛（C#）：没选「凝结于雪上的约定」时不处理。
        var otherSeason = new ChaosModeTask();
        var otherInput = new RecordingInputSink();
        await otherSeason.RunOnceAsync(
            Context(
                Ocr(Line("前往记忆之末", 1250, 800, 300, 40)),
                otherInput,
                new Dictionary<string, object>
                {
                    [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.NoSeasonContent
                }),
            CancellationToken.None);
        Assert.Empty(otherInput.Clicks);

        var missing = new ChaosModeTask();
        var missingInput = new RecordingInputSink();
        await missing.RunOnceAsync(
            Context(Ocr(Line("前往记忆", 1250, 800, 300, 40)), missingInput, Snow()),
            CancellationToken.None);
        Assert.Empty(missingInput.Clicks);
    }

    [Fact]
    public async Task MemoryEnd_ChaosRewardSettlementRunsFirst()
    {
        // Python #60 handle_chaos_reward_settlement 在 #62 之前：只打第一层且已通关时先退出结算页面。
        // 以前 snow-season(4) 会抢先点「前往记忆之末」。
        var task = new ChaosModeTask();
        task.RunState.PassFinalBossCount = 1;
        var input = new RecordingInputSink();
        var ocr = Ocr(Line("结算", 840, 45, 100, 30), Line("前往记忆之末", 1250, 800, 300, 40));

        Assert.True(await task.RunOnceAsync(
            Context(ocr, input, Snow(("只打第一层", true))),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.959, 0.051);
    }

    [Fact]
    public async Task MemoryEnd_IsPreferredOverContinue()
    {
        // Python #62 在 #63 handle_continue 之前。
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();
        var ocr = Ocr(Line("继续", 900, 850, 80, 36), Line("前往记忆之末", 1250, 800, 300, 40));

        Assert.True(await task.RunOnceAsync(Context(ocr, input, Snow()), CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.875, 0.911);
    }

    // ------------------------------------------------------------------ #80 handle_pending_memory_escape

    [Fact]
    public async Task PendingEscape_NotPendingDoesNothing()
    {
        // a2 否。
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();

        await task.RunOnceAsync(Context(HpPage(), input, Snow()), CancellationToken.None);

        Assert.Empty(input.Clicks);
    }

    [Fact]
    public async Task PendingEscape_UnreadableHpWaits()
    {
        // a6 是：顶部生命值读不到（还在弹窗里）→ 不点。
        var task = new ChaosModeTask();
        task.RunState.MemoryEscapePending = true;
        var input = new RecordingInputSink();

        await task.RunOnceAsync(
            Context(Ocr(Line("普通弹窗文字", 600, 400, 300, 40)), input, Snow()),
            CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.True(task.RunState.MemoryEscapePending);
    }

    [Fact]
    public async Task PendingEscape_ReadableHpClicksMenu()
    {
        // a7：点右上角菜单 (0.959, 0.053)，并给 C# 逃脱路由发逃脱指令。
        var task = new ChaosModeTask();
        task.RunState.MemoryEscapePending = true;
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(Context(HpPage(), input, Snow()), CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.959, 0.053);
        Assert.True(task.RunState.MemoryEscapeCommandDispatched);
    }

    [Fact]
    public async Task PendingEscape_AlreadyEscapedClearsTheFlags()
    {
        // a3 是 → a4 memory_escape_pending = False（Python handle_escape 另清 _memory_escape_tried_esc）。
        var task = new ChaosModeTask();
        task.RunState.MemoryEscapePending = true;
        task.RunState.MemoryEscapeTriedEsc = true;
        task.RunState.IsEscaped = true;
        var input = new RecordingInputSink();

        await task.RunOnceAsync(Context(HpPage(), input, Snow()), CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.False(task.RunState.MemoryEscapePending);
        Assert.False(task.RunState.MemoryEscapeTriedEsc);
    }

    [Fact]
    public async Task PendingEscape_RoutePageClicksMenuBeforeChoosingANode()
    {
        // Python #4 handle_route_selection 的 memory_escape_pending 分支（utils.py:4574）：不看生命值，不记 enter_new_node。
        var task = new ChaosModeTask();
        task.RunState.MemoryEscapePending = true;
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(Ocr(Line("无法接收到梦境号", 200, 750, 200, 30)), input, Snow()),
            CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.959, 0.053);
        Assert.False(task.RunState.EnterNewNode);
    }

    [Fact]
    public async Task PendingEscape_EventPageClicksMenuBeforeEventOptions()
    {
        // Python #80 在 #83 handle_event_task 之前：事件对话页生命值可读时先点菜单。
        var task = new ChaosModeTask();
        task.RunState.MemoryEscapePending = true;
        var input = new RecordingInputSink();
        var ocr = Ocr([HpLine(), .. EventOptions("普通事件选项", "另一个选项").Lines]);

        Assert.True(await task.RunOnceAsync(Context(ocr, input, Snow(), EventMatcher()), CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.959, 0.053);
    }

    [Fact]
    public async Task PendingEscape_SnowEventWithoutIconDoesNotPressF1()
    {
        // 雪季「无图标事件」按 F1 是 C# 的处理；记忆逃脱待执行时先点菜单（Python 没有 F1 分支）。
        var task = new ChaosModeTask();
        task.RunState.MemoryEscapePending = true;
        var input = new RecordingInputSink();
        var ocr = Ocr(HpLine(), Line("铭刻的记忆", 610, 90, 380, 42));

        Assert.True(await task.RunOnceAsync(Context(ocr, input, Snow()), CancellationToken.None));

        Assert.Empty(input.Keys);
        AssertClick(Assert.Single(input.Clicks), 0.959, 0.053);
    }

    [Fact]
    public async Task PendingEscape_EscapeMenuIsLeftToTheEscapeRoute()
    {
        // Python #79 handle_escape 在 #80 之前：菜单上的「逃脱」由逃脱路由点（用记忆逃脱发的指令），
        // 之后 a3 清掉待逃脱标记。
        var task = new ChaosModeTask();
        task.RunState.MemoryEscapePending = true;
        var menuInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(Context(HpPage(), menuInput, Snow()), CancellationToken.None));
        AssertClick(Assert.Single(menuInput.Clicks), 0.959, 0.053);

        var escapeInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(
            Context(Ocr(HpLine(), Line("逃脱", 1490, 820, 70, 34)), escapeInput, Snow()),
            CancellationToken.None));
        AssertClick(Assert.Single(escapeInput.Clicks), 0.953, 0.930);
        Assert.True(task.RunState.IsEscaped);

        var afterInput = new RecordingInputSink();
        await task.RunOnceAsync(Context(HpPage(), afterInput, Snow()), CancellationToken.None);
        Assert.Empty(afterInput.Clicks);
        Assert.False(task.RunState.MemoryEscapePending);
        Assert.False(task.RunState.MemoryEscapeCommandDispatched);
    }

    [Fact]
    public async Task PendingEscape_EscapeMenuOverSnowEventIsNotPressedF1()
    {
        // Python #79 handle_escape 在 #83 事件之前：菜单盖在雪季事件页（仍认得出「铭刻的记忆」）上时，
        // snow-season(4) 的无图标事件 F1 不能抢在 escape(510) 之前。
        var task = new ChaosModeTask();
        task.RunState.MemoryEscapePending = true;
        var menuInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(
            Context(Ocr(HpLine(), Line("铭刻的记忆", 610, 90, 380, 42)), menuInput, Snow()),
            CancellationToken.None));
        AssertClick(Assert.Single(menuInput.Clicks), 0.959, 0.053);

        var escapeInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(
            Context(
                Ocr(HpLine(), Line("铭刻的记忆", 610, 90, 380, 42), Line("逃脱", 1490, 820, 70, 34)),
                escapeInput,
                Snow()),
            CancellationToken.None));

        Assert.Empty(escapeInput.Keys);
        AssertClick(Assert.Single(escapeInput.Clicks), 0.953, 0.930);
        Assert.True(task.RunState.IsEscaped);
    }

    [Fact]
    public async Task SnowEvent_EscapeMenuWithCancelWithoutCommandIsLeftToEscapeRoute()
    {
        // 没有逃脱指令时，逃脱路由点「取消」关菜单；snow-season 不在菜单下按 F1。
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();
        var ocr = Ocr(
            Line("铭刻的记忆", 610, 90, 380, 42),
            Line("取消", 1300, 820, 70, 34),
            Line("逃脱", 1490, 820, 70, 34));

        Assert.True(await task.RunOnceAsync(Context(ocr, input, Snow()), CancellationToken.None));

        Assert.Empty(input.Keys);
        AssertClick(Assert.Single(input.Clicks), 0.834, 0.930);
        Assert.False(task.RunState.IsEscaped);
    }

    [Fact]
    public async Task SnowEvent_WithoutEscapeMenuStillPressesF1()
    {
        // 对照：同一事件页没有逃脱菜单时，C# 的无图标事件兜底照常按 F1。
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            Context(Ocr(Line("铭刻的记忆", 610, 90, 380, 42)), input, Snow()),
            CancellationToken.None));

        Assert.Equal(InputKey.F1, Assert.Single(input.Keys));
        Assert.Empty(input.Clicks);
    }

    [Fact]
    public async Task PendingEscape_CenterConfirmationIsLeftToSharedConfirmation()
    {
        // Python #16 handle_center_confirm 在 #80 之前。
        var task = new ChaosModeTask();
        task.RunState.MemoryEscapePending = true;
        var input = new RecordingInputSink();
        var ocr = Ocr(HpLine(), Line("确认", 900, 600, 80, 36), Line("取消", 1040, 600, 80, 36));

        Assert.True(await task.RunOnceAsync(Context(ocr, input, Snow()), CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.5875, 0.687);
        Assert.True(task.RunState.MemoryEscapePending);
    }

    // ------------------------------------------------------------------ 单局状态 / 配置 / 路由顺序

    [Fact]
    public void MemoryState_ResetLayerKeepsEscapeFlagsAndClearsNodeFlags()
    {
        // Python reset_layer_status 保留 memory_escape_pending，不动 _memory_escape_tried_esc；
        // memory_process_done / precision_memory_visited 随 node_status 重建清零。
        var state = new ChaosModeTask().RunState;
        state.NodeCount = 3;
        state.MemoryProcessDone = true;
        state.PrecisionMemoryVisited = true;
        state.MemoryEscapePending = true;
        state.MemoryEscapeTriedEsc = true;
        state.MemoryEscapeCommandDispatched = true;

        state.ResetLayer();

        Assert.True(state.MemoryEscapePending);
        Assert.True(state.MemoryEscapeTriedEsc);
        Assert.True(state.MemoryEscapeCommandDispatched);
        Assert.False(state.MemoryProcessDone);
        Assert.False(state.PrecisionMemoryVisited);
    }

    [Fact]
    public void MemoryState_ResetMissionClearsEverything()
    {
        // Python reset_mission_status：node_status 重建、_memory_escape_tried_esc = False。
        var state = new ChaosModeTask().RunState;
        state.MemoryProcessDone = true;
        state.PrecisionMemoryVisited = true;
        state.MemoryEscapePending = true;
        state.MemoryEscapeTriedEsc = true;
        state.MemoryEscapeCommandDispatched = true;

        state.ResetMission();

        Assert.False(state.MemoryEscapePending);
        Assert.False(state.MemoryEscapeTriedEsc);
        Assert.False(state.MemoryEscapeCommandDispatched);
        Assert.False(state.MemoryProcessDone);
        Assert.False(state.PrecisionMemoryVisited);
    }

    [Fact]
    public void MemoryState_EnteringANewNodeClearsNodeFlags()
    {
        // Python handle_route_selection 离开路线页时清 precision_memory_visited / memory_process_done（utils.py:4567）。
        var state = new ChaosModeTask().RunState;
        state.NodeCount = 2;
        state.MemoryProcessDone = true;
        state.PrecisionMemoryVisited = true;

        state.NodeCount++;

        Assert.False(state.MemoryProcessDone);
        Assert.False(state.PrecisionMemoryVisited);
    }

    [Fact]
    public async Task SnowPhase_StaleMemberChoiceGrabsFooterConfirmPage()
    {
        // 对照：残留的 PlanMemberChoice 会让只有底部「确认」的页面被 snow-season(4) 当成主战员选择页。
        var task = new ChaosModeTask();
        task.RunState.SnowSeasonPhase = SnowSeasonPhase.PlanMemberChoice;
        var input = new RecordingInputSink();

        await task.RunOnceAsync(Context(FooterConfirmPage(), input, Snow()), CancellationToken.None);

        Assert.Equal(1, task.RunState.SnowMemberAttemptIndex);
    }

    [Fact]
    public async Task SnowPhase_RouteSelectionPageClearsStalePhase()
    {
        // C# 防护：回到路线页说明上一个节点的记忆流程已结束，清掉残留阶段，之后的底部「确认」页面不再被雪季抢走。
        var task = new ChaosModeTask();
        task.RunState.SnowSeasonPhase = SnowSeasonPhase.PlanMemberChoice;

        await task.RunOnceAsync(
            Context(Ocr(Line("无法接收到梦境号", 200, 750, 200, 30)), new RecordingInputSink(), Snow()),
            CancellationToken.None);
        Assert.Equal(SnowSeasonPhase.None, task.RunState.SnowSeasonPhase);

        await task.RunOnceAsync(Context(FooterConfirmPage(), new RecordingInputSink(), Snow()), CancellationToken.None);
        Assert.Equal(0, task.RunState.SnowMemberAttemptIndex);
        Assert.Equal(SnowSeasonPhase.None, task.RunState.SnowSeasonPhase);
    }

    [Fact]
    public async Task SnowPhase_OtherSeasonKeepsPhaseUntouched()
    {
        // 清阶段只在选了「凝结于雪上的约定」时做（和雪季其他观察一样）。
        var task = new ChaosModeTask();
        task.RunState.SnowSeasonPhase = SnowSeasonPhase.PlanMemberChoice;

        await task.RunOnceAsync(
            Context(
                Ocr(Line("无法接收到梦境号", 200, 750, 200, 30)),
                new RecordingInputSink(),
                new Dictionary<string, object>
                {
                    [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.NoSeasonContent
                }),
            CancellationToken.None);

        Assert.Equal(SnowSeasonPhase.PlanMemberChoice, task.RunState.SnowSeasonPhase);
    }

    [Fact]
    public void MemoryConfig_PythonKeysUsePythonDefaults()
    {
        // Python ChaosMode.py:88-90：指定记忆卡牌 ""（C# 用「选择铭刻的记忆」）、加工记忆 False、加工记忆词条 ""。
        var group = ChaosModeConfigSchema.Instance.Groups.Single(group =>
            group.DisplayName == ChaosModeConfigSchema.SnowboundPromiseGroupName);

        var process = group.Options.Single(option => option.Key == "加工记忆");
        Assert.Equal(TaskConfigValueKind.Boolean, process.Kind);
        Assert.Equal(false, process.DefaultValue);

        var keywords = group.Options.Single(option => option.Key == "加工记忆词条");
        Assert.Equal(TaskConfigValueKind.StringList, keywords.Kind);
        Assert.Empty((IReadOnlyList<string>)keywords.DefaultValue);

        var memory = group.Options.Single(option => option.Key == "选择铭刻的记忆");
        Assert.Empty((IReadOnlyList<string>)memory.DefaultValue);
    }

    [Fact]
    public void MemoryRoutes_KeepPythonRelativeOrder()
    {
        var priorities = ChaosModeTask.GetFrameRoutePriorities()
            .ToDictionary(route => route.Id, route => route.Priority, StringComparer.Ordinal);

        // #4 路线页分支在 route-selection 之前；和 route-selection 一样排在 close-page 之后。
        Assert.Equal(8, priorities["memory-escape-route-page"]);
        Assert.True(priorities["close-page"] < priorities["memory-escape-route-page"]);
        Assert.True(priorities["memory-escape-route-page"] < priorities["route-selection"]);
        // #80 在 #83 event-task 之前。
        Assert.True(priorities["pending-memory-escape-event"] < priorities["event-task"]);
        // #60 / #61 < #62 < #63。
        Assert.True(priorities["chaos-reward-settlement"] < priorities["memory-end"]);
        Assert.True(priorities["chaos-reward-claim"] < priorities["memory-end"]);
        Assert.True(priorities["memory-end"] < priorities["continue"]);
        // #78 < #80 < #82 / #84。
        Assert.True(priorities["conquer-difficulty"] < priorities["pending-memory-escape"]);
        Assert.True(priorities["pending-memory-escape"] < priorities["skip"]);
        Assert.True(priorities["pending-memory-escape"] < priorities["held-cards"]);
        // 避开其他批次已占用的优先级（D：9、14、16–19、118；A：12、205、372、374、376、400；B1：515）。
        int[] otherBatches = [9, 14, 16, 17, 18, 19, 118, 12, 205, 372, 374, 376, 400, 515];
        Assert.DoesNotContain(
            new[] { "memory-escape-route-page", "pending-memory-escape-event", "memory-end", "pending-memory-escape" },
            id => otherBatches.Contains(priorities[id]));
    }

    // ------------------------------------------------------------------ 画面构造

    private static System.Text.Json.JsonElement Json(string json)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static Dictionary<string, object> Snow(params (string Key, object Value)[] entries)
    {
        var config = new Dictionary<string, object>
        {
            [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason
        };
        foreach (var (key, value) in entries)
        {
            config[key] = value;
        }

        return config;
    }

    /// <summary>三张「记忆：xxx」卡（标题 + 描述），列中心 x = 0.156 / 0.406 / 0.656，标题 y = 0.300。</summary>
    private static OcrTextLine[] ThreeMemoryCards()
        =>
        [
            Line("记忆：渴望", 150, 250, 200, 40),
            Line("若发动可增加韧性伤害的攻击卡牌", 120, 450, 260, 30),
            Line("记忆：贪婪", 550, 250, 200, 40),
            Line("1回合内若发动3次全体攻击卡牌", 520, 450, 260, 30),
            Line("记忆：埋怨", 950, 250, 200, 40),
            Line("回合开始时获得1层护盾", 960, 450, 260, 30)
        ];

    /// <summary>加工记忆三选一：标题在 (0.4, 0.07)-(0.6, 0.175)，确认在 (0.841, 0.941)。</summary>
    private static OcrFrameResult Picker(string title, IEnumerable<OcrTextLine> cards, bool confirm)
    {
        var lines = new List<OcrTextLine> { Line(title, 730, 90, 140, 40) };
        lines.AddRange(cards);
        if (confirm)
        {
            lines.Add(Line("确认", 1310, 830, 70, 34));
        }

        lines.Add(Line("跳过", 1180, 830, 80, 34));
        return Ocr([.. lines]);
    }

    /// <summary>记忆雕琢页面：标题居中，中间一张卡，左下「记忆加工」、右下「精密加工记忆」。</summary>
    private static OcrFrameResult PrecisionOverview(
        OcrTextLine? processButton = null,
        OcrTextLine? precisionButton = null)
    {
        var lines = new List<OcrTextLine>
        {
            Line("精密加工记忆", 700, 95, 200, 36),
            Line("记忆：渴望", 700, 250, 200, 40),
            Line("1回合内若发动3次全体攻击卡牌", 650, 400, 300, 30)
        };
        if (processButton is not null)
        {
            lines.Add(processButton);
        }

        if (precisionButton is not null)
        {
            lines.Add(precisionButton);
        }

        return Ocr([.. lines]);
    }

    /// <summary>选择铭刻的记忆：三张卡 + 底部每列「重新搜索 n/3」（y ≈ 0.861）。</summary>
    private static OcrFrameResult SelectPage(
        string title,
        string counter,
        string refreshLabel = "重新搜索",
        int refreshColumns = 3)
    {
        var lines = new List<OcrTextLine> { Line(title, 560, 90, 360, 38) };
        lines.AddRange(ThreeMemoryCards());
        foreach (var x in new[] { 150, 550, 950 }.Take(refreshColumns))
        {
            lines.Add(Line($"{refreshLabel} {counter}", x, 760, 180, 30));
        }

        return Ocr([.. lines]);
    }

    private static OcrTextLine HpLine() => Line("56/80", 300, 25, 80, 25);

    /// <summary>只有右下角「确认」的普通页面（与 ChaosSnowSeasonTests 的主战员确认按钮同一位置）。</summary>
    private static OcrFrameResult FooterConfirmPage() => Ocr(Line("确认", 1450, 830, 70, 32));

    private static OcrFrameResult HpPage() => Ocr(HpLine(), Line("普通页面", 600, 400, 300, 40));

    /// <summary>与 ChaosSnowSeasonTests 相同的两项事件选项布局（第二项点击 x ≈ 0.56）。</summary>
    private static OcrFrameResult EventOptions(string first, string second)
        => Ocr(Line(first, 260, 690, 240, 34), Line(second, 760, 690, 280, 34));

    private static StaticFeatureMatcher EventMatcher()
        => new(new Dictionary<string, IReadOnlyList<FeatureBox>>
        {
            ["event1"] = [new FeatureBox("event1", 400, 850, 50, 20, 0.96)],
            ["event2"] = [new FeatureBox("event2", 900, 850, 50, 20, 0.98)]
        });

    private static OcrFrameResult Ocr(params OcrTextLine[] lines)
        => new(string.Join(" ", lines.Select(line => line.Text)), 0.99, lines);

    private static OcrTextLine Line(string text, int x, int y, int width, int height)
        => new(text, 0.99, new OcrTextRegion(x, y, width, height));

    private static void AssertClick(RelativePoint click, double x, double y)
    {
        Assert.InRange(click.X, x - 0.004, x + 0.004);
        Assert.InRange(click.Y, y - 0.004, y + 0.004);
    }

    private static BgraFrame CreateFrame() => new(1600, 900, new byte[1600 * 900 * 4]);

    /// <summary>把按钮文字框涂成橙色（红 − 蓝 = 190），Python _precision_button_active 视为可用。</summary>
    private static BgraFrame Orange(params OcrTextLine[] buttons)
    {
        var frame = CreateFrame();
        foreach (var button in buttons)
        {
            Paint(frame, button.Region.X, button.Region.Y, button.Region.Width, button.Region.Height);
        }

        return frame;
    }

    private static BgraFrame OrangeRegion(double left, double top, double right, double bottom)
    {
        var frame = CreateFrame();
        var x = (int)(left * frame.Width);
        var y = (int)(top * frame.Height);
        Paint(frame, x, y, (int)(right * frame.Width) - x, (int)(bottom * frame.Height) - y);
        return frame;
    }

    private static void Paint(BgraFrame frame, int x, int y, int width, int height)
    {
        for (var row = y; row < y + height; row++)
        {
            for (var column = x; column < x + width; column++)
            {
                var offset = (row * frame.Stride) + (column * 4);
                frame.Pixels[offset] = 40;
                frame.Pixels[offset + 1] = 140;
                frame.Pixels[offset + 2] = 230;
                frame.Pixels[offset + 3] = 255;
            }
        }
    }

    private static TaskContext Context(
        OcrFrameResult ocr,
        IInputSink input,
        IReadOnlyDictionary<string, object> config,
        IFeatureMatcher? matcher = null,
        BgraFrame? frame = null)
        => new(
            "snow-memory-parity-test",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            new StaticFrameSource(new TestBgraFrameLease(frame ?? CreateFrame())),
            input,
            taskConfig: config,
            ocr: new StaticOcrProvider(ocr),
            featureMatcher: matcher ?? new StaticFeatureMatcher(
                new Dictionary<string, IReadOnlyList<FeatureBox>>()));

    private sealed class StaticFrameSource(FrameLease frame) : IFrameSource
    {
        private static long _lastSequence = 50000;

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Next());

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Next());

        private FrameLease Next()
        {
            var layer = (IBgraFrameLease)frame;
            var sequence = Interlocked.Increment(ref _lastSequence);
            return new TestBgraFrameLease(layer.Frame, sequence);
        }
    }

    private sealed class TestBgraFrameLease(BgraFrame frame, long sequence = 1) : FrameLease(
        sequence,
        DateTimeOffset.Now,
        frame.Width,
        frame.Height,
        "BGRA32"), IBgraFrameLease
    {
        public BgraFrame Frame { get; } = frame;

        public override void Dispose()
        {
        }
    }

    private sealed class StaticOcrProvider(OcrFrameResult result) : IOcrProvider
    {
        public OcrFrameResult Recognize(BgraFrame frame) => result;
    }

    private sealed class StaticFeatureMatcher(
        IReadOnlyDictionary<string, IReadOnlyList<FeatureBox>> features) : IFeatureMatcher
    {
        public IReadOnlyList<FeatureBox> Find(
            BgraFrame frame,
            string featureName,
            FeatureSearchRegion? region = null,
            double? threshold = null)
            => features.TryGetValue(featureName, out var boxes)
                ? boxes
                : [];
    }

    private sealed class RecordingInputSink : IInputSink
    {
        public List<RelativePoint> Clicks { get; } = [];
        public List<InputKey> Keys { get; } = [];

        public ValueTask ClickAsync(
            RelativePoint point,
            CancellationToken cancellationToken = default)
        {
            Clicks.Add(point);
            return ValueTask.CompletedTask;
        }

        public ValueTask SwipeAsync(
            RelativePoint from,
            RelativePoint to,
            TimeSpan duration,
            CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask ScrollAsync(
            RelativePoint point,
            int wheelNotches,
            CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask KeyAsync(
            InputKey key,
            CancellationToken cancellationToken = default)
        {
            Keys.Add(key);
            return ValueTask.CompletedTask;
        }

        public ValueTask TextAsync(
            string text,
            CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }
}
