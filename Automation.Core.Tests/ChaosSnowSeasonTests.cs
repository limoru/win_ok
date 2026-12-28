using Automation.Core.Configuration;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks;
using Kes.Tasks.Configuration;
using Xunit;

namespace Automation.Core.Tests;

public sealed class ChaosSnowSeasonTests
{
    [Fact]
    public async Task SnowWhiteMemoryClicksScreenCenterOnlyForSnowSeason()
    {
        var snowInput = new RecordingInputSink();
        var snowTask = new ChaosModeTask();
        var snowContext = CreateContext(
            CreateOcr("纯白的记忆", Line("纯白的记忆", 650, 390, 300, 40)),
            snowInput,
            new Dictionary<string, object>
            {
                [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason
            });

        Assert.True(await snowTask.RunOnceAsync(snowContext, CancellationToken.None));
        var click = Assert.Single(snowInput.Clicks);
        Assert.InRange(click.X, 0.499, 0.501);
        Assert.InRange(click.Y, 0.499, 0.501);

        var otherInput = new RecordingInputSink();
        var otherTask = new ChaosModeTask();
        var otherContext = CreateContext(
            CreateOcr("纯白的记忆", Line("纯白的记忆", 650, 390, 300, 40)),
            otherInput,
            new Dictionary<string, object>
            {
                [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.NoSeasonContent
            });

        Assert.False(await otherTask.RunOnceAsync(otherContext, CancellationToken.None));
        Assert.Empty(otherInput.Clicks);
        Assert.False(otherTask.RunState.SnowWhiteMemoryPageActive);
        Assert.False(otherTask.RunState.SnowWhiteMemoryInputSent);
    }

    [Fact]
    public async Task SnowWhiteMemoryClicksCloseHintOnceAndAllowsANewPageSession()
    {
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();
        var config = new Dictionary<string, object>
        {
            [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason
        };
        var firstOcr = CreateOcr(
            "获得[纯白的记忆] 点击屏幕可关闭",
            Line("纯白的记忆", 688, 196, 180, 39),
            Line("点击屏幕可关闭", 705, 825, 192, 32));

        Assert.True(await task.RunOnceAsync(
            CreateContext(firstOcr, input, config),
            CancellationToken.None));
        var closeClick = Assert.Single(input.Clicks);
        Assert.InRange(closeClick.X, 0.500, 0.502);
        Assert.InRange(closeClick.Y, 0.933, 0.935);

        var changedFingerprintOcr = CreateOcr(
            "获得[纯白的记忆] 点击屏幕可关闭",
            Line("纯白的记忆", 721, 196, 147, 35),
            Line("点击屏幕可关闭", 705, 825, 192, 32));
        Assert.True(await task.RunOnceAsync(
            CreateContext(changedFingerprintOcr, input, config),
            CancellationToken.None));
        Assert.Single(input.Clicks);

        var endInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(
            CreateContext(
                CreateOcr("前往记忆之末", Line("前往记忆之末", 650, 790, 300, 38)),
                endInput,
                config),
            CancellationToken.None));
        Assert.Single(endInput.Clicks);

        var nextSessionInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(
            CreateContext(firstOcr, nextSessionInput, config),
            CancellationToken.None));
        Assert.Single(nextSessionInput.Clicks);
    }

    [Fact]
    public async Task SnowEventWithoutIconPressesF1OnlyOnceForSameSemanticPageDespiteOcrJitter()
    {
        var task = new ChaosModeTask();
        var ocr = CreateOcr("铭刻的记忆", Line("铭刻的记忆", 610, 90, 380, 42));
        var changedOcr = CreateOcr(
            "闪烁噪声A 铭刻的记忆",
            Line("闪烁噪声A", 100, 40, 130, 30),
            Line("铭刻的记忆", 610, 90, 380, 42));
        var config = new Dictionary<string, object>
        {
            [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason
        };
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            CreateContext(ocr, input, config),
            CancellationToken.None));
        Assert.Equal([InputKey.F1], input.Keys);

        Assert.True(await task.RunOnceAsync(
            CreateContext(changedOcr, input, config),
            CancellationToken.None));
        Assert.Equal([InputKey.F1], input.Keys);
    }

    [Fact]
    public async Task SnowEventWithoutIconUsesSelectedEventNodeWhenTitleOmitsEventKeyword()
    {
        var task = new ChaosModeTask();
        task.RunState.PendingEventLanding = true;
        task.RunState.NodeType = "事件";
        var input = new RecordingInputSink();
        var ocr = CreateOcr(
            "命运的抉择 点击屏幕",
            Line("命运的抉择", 650, 80, 300, 40),
            Line("点击屏幕", 650, 820, 300, 40));

        Assert.True(await task.RunOnceAsync(
            CreateContext(
                ocr,
                input,
                new Dictionary<string, object>
                {
                    [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason
                }),
            CancellationToken.None));

        Assert.Equal([InputKey.F1], input.Keys);
        Assert.Empty(input.Clicks);
    }

    [Fact]
    public async Task SnowPendingLandingWithoutSkipPromptDoesNotClaimTitlePage()
    {
        var task = new ChaosModeTask();
        task.RunState.PendingEventLanding = true;
        task.RunState.NodeType = "事件";
        var input = new RecordingInputSink();
        var ocr = CreateOcr("命运的抉择", Line("命运的抉择", 650, 80, 300, 40));

        Assert.False(await task.RunOnceAsync(
            CreateContext(
                ocr,
                input,
                new Dictionary<string, object>
                {
                    [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason
                }),
            CancellationToken.None));

        Assert.Empty(input.Keys);
        Assert.Empty(input.Clicks);
    }

    [Theory]
    [InlineData("领受计划的指示", SnowSeasonPhase.PlanMemoryChoice)]
    [InlineData("精密加工记忆", SnowSeasonPhase.PrecisionEventSelected)]
    public async Task SnowSeasonEventsTakePriorityOverOrdinaryEventOptions(
        string preferredDescription,
        SnowSeasonPhase expectedPhase)
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        var matcher = new StaticFeatureMatcher(
            new Dictionary<string, IReadOnlyList<FeatureBox>>
            {
                ["event1"] = [new FeatureBox("event1", 400, 850, 50, 20, 0.96)],
                ["event2"] = [new FeatureBox("event2", 900, 850, 50, 20, 0.98)]
            });
        var ocr = CreateOcr(
            "普通事件选项 " + preferredDescription,
            Line("普通事件选项", 260, 690, 240, 34),
            Line(preferredDescription, 760, 690, 280, 34));

        Assert.True(await task.RunOnceAsync(
            CreateContext(
                ocr,
                input,
                new Dictionary<string, object>
                {
                    [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason
                },
                matcher),
            CancellationToken.None));

        Assert.Equal(expectedPhase, task.RunState.SnowSeasonPhase);
        Assert.Equal(2, input.Clicks.Count);
        var click = input.Clicks[0];
        Assert.InRange(click.X, 0.55, 0.58);
        Assert.InRange(click.Y, 0.81, 0.85);
    }

    [Fact]
    public async Task ConfiguredSnowMemoryIsSelectedBeforeAnyFooterConfirmation()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        var ocr = CreateSnowMemoryOcr("目标记忆", "霜之一", "霜之二");

        Assert.True(await task.RunOnceAsync(
            CreateContext(
                ocr,
                input,
                new Dictionary<string, object>
                {
                    [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason,
                    [ChaosModeConfigSchema.SnowMemoryPriorityKey] = new[] { "目标记忆" }
                }),
            CancellationToken.None));

        var click = Assert.Single(input.Clicks);
        Assert.InRange(click.X, 0.145, 0.165);
        Assert.InRange(click.Y, 0.37, 0.42);
        Assert.Equal(SnowSeasonPhase.PlanCardSelected, task.RunState.SnowSeasonPhase);
    }

    [Fact]
    public async Task ConfiguredSnowMemoryClicksCardTitleInsteadOfHighConfidenceBodyLabel()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        var ocr = CreateOcr(
            "选择铭刻的记忆 记忆：万花筒 记忆：渴望 记忆：丧失 记忆",
            Line("选择铭刻的记忆", 658, 79, 286, 49),
            Line("记忆：万花筒", 301, 190, 210, 53),
            Line("记忆：渴望", 711, 194, 171, 47),
            Line("记忆：丧失", 1060, 194, 224, 52),
            new OcrTextLine(
                "记忆",
                0.9991,
                new OcrTextRegion(1144, 429, 75, 30)),
            Line("重新搜索 3/3", 266, 724, 110, 34),
            Line("重新搜索 3/3", 627, 721, 148, 39),
            Line("重新搜索 3/3", 1031, 720, 148, 40));

        Assert.True(await task.RunOnceAsync(
            CreateContext(
                ocr,
                input,
                new Dictionary<string, object>
                {
                    [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason,
                    [ChaosModeConfigSchema.SnowMemoryPriorityKey] = new[] { "记忆 丧失" }
                }),
            CancellationToken.None));

        var click = Assert.Single(input.Clicks);
        Assert.InRange(click.X, 0.732, 0.734);
        Assert.InRange(click.Y, 0.243, 0.246);
        Assert.Equal(SnowSeasonPhase.PlanCardSelected, task.RunState.SnowSeasonPhase);
    }

    /// <summary>
    /// Regression: with only two of three refresh rows recognised, the old builder derived
    /// card regions from midpoints between the recognised rows, so the right-hand region
    /// spanned cards 2+3 and their titles/body text were concatenated into one candidate.
    /// A configured name belonging to card 3 then matched that blob and the click landed on
    /// card 2. Regions must come from the fixed three columns instead.
    /// </summary>
    [Fact]
    public async Task SnowMemoryPicksTheConfiguredCardEvenWhenARefreshRowIsMissing()
    {
        var task = new ChaosModeTask();
        var config = new Dictionary<string, object>
        {
            [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason,
            [ChaosModeConfigSchema.SnowMemoryPriorityKey] = new[] { "记忆 埋怨" }
        };
        var ocr = CreateOcr(
            "选择铭刻的记忆 记忆：渴望 记忆：贪婪 记忆：埋怨",
            Line("选择铭刻的记忆", 560, 90, 360, 38),
            Line("记忆：渴望", 320, 330, 220, 36),
            Line("记忆：贪婪", 720, 330, 220, 36),
            Line("记忆：埋怨", 1120, 330, 220, 36),
            Line("若发动可增加韧性伤害的攻击卡牌", 320, 600, 220, 30),
            Line("1回合内若发动3次全体攻击卡牌", 720, 600, 220, 30),
            Line("1回合内若丢弃3张攻击卡牌", 1120, 600, 220, 30),
            // Only two of the three refresh rows are recognised (the reported situation).
            Line("重新搜索", 380, 760, 120, 30),
            Line("重新搜索", 780, 760, 120, 30));
        var input = new RecordingInputSink();

        Assert.True(await task.RunOnceAsync(
            CreateContext(ocr, input, config),
            CancellationToken.None));

        var click = Assert.Single(input.Clicks);
        Assert.InRange(click.X, 0.74, 0.80);
        Assert.InRange(click.Y, 0.36, 0.41);
    }

    [Fact]
    public async Task SnowMemoryRetriesOncePerCardWhenCountDoesNotChangeThenEscapesViaMenuAndRandomCard()
    {
        var task = new ChaosModeTask();
        var config = new Dictionary<string, object>
        {
            [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason,
            [ChaosModeConfigSchema.SnowMemoryPriorityKey] = Array.Empty<string>()
        };
        var ocr = CreateSnowMemoryOcr("霜之一", "霜之二", "霜之三");
        var refreshClicks = new List<RelativePoint>();

        // The OCR is identical every frame, so the remaining counter never decreases.
        // Each slot is clicked twice (one retry for a click that may have been lost), then
        // declared exhausted. Python handle_memory_card_select then leaves the run even with an
        // empty 「选择铭刻的记忆」: first the top-right menu, then a random card closes the popup.
        for (var index = 0; index < 6; index++)
        {
            var input = new RecordingInputSink();
            Assert.True(await task.RunOnceAsync(
                CreateContext(ocr, input, config),
                CancellationToken.None));
            refreshClicks.Add(Assert.Single(input.Clicks));
        }

        Assert.Equal([2, 2, 2], task.RunState.SnowMemoryRefreshAttempts);
        Assert.All(refreshClicks, point => Assert.InRange(point.Y, 0.85, 0.87));

        var menuInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(
            CreateContext(ocr, menuInput, config),
            CancellationToken.None));
        AssertSnowMemoryEscapeMenuClick(Assert.Single(menuInput.Clicks));
        Assert.Equal([2, 2, 2], task.RunState.SnowMemoryRefreshAttempts);
        Assert.True(task.RunState.MemoryEscapePending);

        var randomInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(
            CreateContext(ocr, randomInput, config),
            CancellationToken.None));
        var randomClick = Assert.Single(randomInput.Clicks);
        Assert.InRange(randomClick.Y, 0.37, 0.42);
        Assert.Equal(SnowSeasonPhase.PlanCardSelected, task.RunState.SnowSeasonPhase);
    }

    [Fact]
    public async Task SnowMemoryStopsRefreshingWhenTheCounterDoesNotDecrease()
    {
        var task = new ChaosModeTask();
        var config = new Dictionary<string, object>
        {
            [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason,
            [ChaosModeConfigSchema.SnowMemoryPriorityKey] = Array.Empty<string>()
        };
        var ocr = CreateOcr(
            "选择铭刻的记忆 霜之一 霜之二 霜之三 重新搜索 1/4 重新搜索 0/4 重新搜索 0/4",
            Line("选择铭刻的记忆", 560, 90, 360, 38),
            Line("霜之一", 150, 350, 200, 38),
            Line("霜之二", 550, 350, 200, 38),
            Line("霜之三", 950, 350, 200, 38),
            Line("重新搜索", 150, 760, 120, 30),
            Line("1/4", 330, 760, 60, 30),
            Line("重新搜索", 550, 760, 120, 30),
            Line("0/4", 730, 760, 60, 30),
            Line("重新搜索", 950, 760, 120, 30),
            Line("0/4", 1130, 760, 60, 30));

        // The 1/4 slot is clicked twice because a single unchanged frame is ambiguous.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var refreshInput = new RecordingInputSink();
            Assert.True(await task.RunOnceAsync(
                CreateContext(ocr, refreshInput, config),
                CancellationToken.None));
            var refreshClick = Assert.Single(refreshInput.Clicks);
            Assert.InRange(refreshClick.X, 0.12, 0.14);
            Assert.InRange(refreshClick.Y, 0.85, 0.87);
        }

        // No third refresh: the slot is treated as exhausted, so the run is left (Python
        // handle_memory_card_select, also with an empty 「选择铭刻的记忆」): menu first ...
        var menuInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(
            CreateContext(ocr, menuInput, config),
            CancellationToken.None));
        AssertSnowMemoryEscapeMenuClick(Assert.Single(menuInput.Clicks));
        Assert.Equal([2, 0, 0], task.RunState.SnowMemoryRefreshAttempts);
        Assert.True(task.RunState.MemoryEscapePending);

        // ... then a random card closes the popup.
        var randomInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(
            CreateContext(ocr, randomInput, config),
            CancellationToken.None));
        var randomClick = Assert.Single(randomInput.Clicks);
        Assert.InRange(randomClick.Y, 0.37, 0.42);
        Assert.Equal([2, 0, 0], task.RunState.SnowMemoryRefreshAttempts);
        Assert.Equal(SnowSeasonPhase.PlanCardSelected, task.RunState.SnowSeasonPhase);
    }

    [Fact]
    public async Task SnowMemoryRefreshesWithoutCountersInsteadOfWaiting()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        var ocr = CreateOcr(
            "选择铭刻的记忆 霜之一 霜之二 霜之三 重新搜索",
            Line("选择铭刻的记忆", 560, 90, 360, 38),
            Line("霜之一", 150, 350, 200, 38),
            Line("霜之二", 550, 350, 200, 38),
            Line("霜之三", 950, 350, 200, 38),
            Line("重新搜索", 150, 760, 120, 30),
            Line("重新搜索", 550, 760, 120, 30),
            Line("重新搜索", 950, 760, 120, 30));

        Assert.True(await task.RunOnceAsync(
            CreateContext(
                ocr,
                input,
                new Dictionary<string, object>
                {
                    [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason,
                    [ChaosModeConfigSchema.SnowMemoryPriorityKey] = Array.Empty<string>()
                }),
            CancellationToken.None));

        var click = Assert.Single(input.Clicks);
        Assert.InRange(click.Y, 0.85, 0.87);
        Assert.Equal([1, 0, 0], task.RunState.SnowMemoryRefreshAttempts);
    }

    [Fact]
    public async Task SnowMemoryRecognizesRefreshLimitOnceAndReusesItForLaterFrames()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        var config = new Dictionary<string, object>
        {
            [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason,
            [ChaosModeConfigSchema.SnowMemoryPriorityKey] = Array.Empty<string>()
        };
        TaskContext? firstContext = null;

        firstContext = CreateContext(
            CreateOcr(
                "选择铭刻的记忆 霜之一 霜之二 霜之三 重新搜索 重新搜索 4/4 重新搜索",
                Line("选择铭刻的记忆", 560, 90, 360, 38),
                Line("霜之一", 150, 350, 200, 38),
                Line("霜之二", 550, 350, 200, 38),
                Line("霜之三", 950, 350, 200, 38),
                Line("重新搜索", 150, 760, 120, 30),
                Line("重新搜索", 550, 760, 120, 30),
                Line("4/4", 730, 760, 60, 30),
                Line("重新搜索", 950, 760, 120, 30)),
            input,
            config);
        Assert.True(await task.RunOnceAsync(firstContext, CancellationToken.None));

        var firstClick = Assert.Single(input.Clicks);
        Assert.InRange(firstClick.X, 0.12, 0.14);
        Assert.InRange(firstClick.Y, 0.85, 0.87);
        Assert.Equal(4, task.RunState.SnowMemoryRefreshLimit);
        Assert.Equal([1, 0, 0], task.RunState.SnowMemoryRefreshAttempts);

        input.Clicks.Clear();
        TaskContext? secondContext = null;
        secondContext = CreateContext(
            CreateOcr(
                "选择铭刻的记忆 霜之一 霜之二 霜之三 重新搜索 重新搜索 重新搜索",
                Line("选择铭刻的记忆", 560, 90, 360, 38),
                Line("霜之一", 150, 350, 200, 38),
                Line("霜之二", 550, 350, 200, 38),
                Line("霜之三", 950, 350, 200, 38),
                Line("重新搜索", 150, 760, 120, 30),
                Line("重新搜索", 550, 760, 120, 30),
                Line("重新搜索", 950, 760, 120, 30)),
            input,
            config);
        Assert.True(await task.RunOnceAsync(secondContext, CancellationToken.None));

        var secondClick = Assert.Single(input.Clicks);
        Assert.InRange(secondClick.X, 0.12, 0.14);
        Assert.Equal([2, 0, 0], task.RunState.SnowMemoryRefreshAttempts);
        Assert.DoesNotContain(
            firstContext.GetRecentLogs().Concat(secondContext.GetRecentLogs()),
            log => log.Contains("刷新次数未完整识别", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SnowMemoryWaitsInsteadOfClickingAFixedPointWhenNoStableCardAnchorExists()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        var ocr = CreateOcr(
            "选择铭刻的记忆 记忆 记忆 记忆 重新搜索 3/3 重新搜索 3/3 重新搜索 3/3",
            Line("选择铭刻的记忆", 560, 90, 360, 38),
            Line("记忆", 150, 350, 80, 38),
            Line("记忆", 550, 350, 80, 38),
            Line("记忆", 950, 350, 80, 38),
            Line("重新搜索 3/3", 150, 760, 180, 30),
            Line("重新搜索 3/3", 550, 760, 180, 30),
            Line("重新搜索 3/3", 950, 760, 180, 30));
        TaskContext? context = null;

        context = CreateContext(
            ocr,
            input,
            new Dictionary<string, object>
            {
                [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason,
                [ChaosModeConfigSchema.SnowMemoryPriorityKey] = Array.Empty<string>()
            });
        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.Empty(input.Clicks);
        Assert.Equal([0, 0, 0], task.RunState.SnowMemoryRefreshAttempts);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("未识别到候选卡牌", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SnowMemoryActsWithoutWaitingWhenSomeRerollButtonsAreMissing()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        var ocr = CreateOcr(
            "选择铭刻的记忆 霜之一 霜之二 霜之三",
            Line("选择铭刻的记忆", 560, 90, 360, 38),
            Line("霜之一", 150, 350, 200, 38),
            Line("霜之二", 550, 350, 200, 38),
            Line("霜之三", 950, 350, 200, 38),
            Line("重新搜索 3/3", 150, 760, 180, 30),
            Line("重新搜索 3/3", 550, 760, 180, 30));

        Assert.True(await task.RunOnceAsync(
            CreateContext(
                ocr,
                input,
                new Dictionary<string, object>
                {
                    [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason,
                    [ChaosModeConfigSchema.SnowMemoryPriorityKey] = Array.Empty<string>()
                }),
            CancellationToken.None));

        // Only two refresh rows were recognised, but that is enough to start refreshing
        // instead of waiting for a third one that OCR may never produce.
        var click = Assert.Single(input.Clicks);
        Assert.InRange(click.Y, 0.85, 0.87);
        Assert.Equal([1, 0, 0], task.RunState.SnowMemoryRefreshAttempts);
    }

    [Fact]
    public async Task PrecisionMemoryUsesProcessKeywordThenConfirmsAndCloses()
    {
        var task = new ChaosModeTask();
        // Python 「加工记忆」默认关闭：开启且有「加工记忆词条」、当前卡未命中时才会点「记忆加工」，
        // 三选一页面选命中词条的卡 → 确认 → 精密加工 → 关闭。
        var config = new Dictionary<string, object>
        {
            [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason,
            [ChaosModeConfigSchema.SnowMemoryProcessKey] = true,
            [ChaosModeConfigSchema.SnowMemoryProcessKeywordsKey] = new[] { "目标加工记忆" }
        };

        var processingInput = new RecordingInputSink();
        var processingTask = new ChaosModeTask();
        var processButton = Line("加工记忆 1", 1120, 805, 180, 34);
        var processingOcr = CreateOcr(
            "加工记忆 1 精密加工记忆 1",
            processButton,
            Line("精密加工记忆 1", 1120, 850, 240, 34));
        Assert.True(await processingTask.RunOnceAsync(
            CreateContext(processingOcr, processingInput, config, frame: CreateFrameWithOrangeButtons(processButton)),
            CancellationToken.None));
        var processingClick = Assert.Single(processingInput.Clicks);
        Assert.InRange(processingClick.X, 0.73, 0.79);
        Assert.Equal(SnowSeasonPhase.PrecisionCardChoice, processingTask.RunState.SnowSeasonPhase);

        var selectionInput = new RecordingInputSink();
        var selectionOcr = CreateOcr(
            "选择铭刻的记忆（加工记忆） 目标加工记忆 普通记忆",
            Line("选择铭刻的记忆（加工记忆）", 510, 90, 520, 38),
            Line("目标加工记忆", 170, 360, 220, 38),
            Line("普通记忆", 570, 360, 200, 38),
            Line("普通记忆二", 970, 360, 200, 38));
        Assert.True(await processingTask.RunOnceAsync(
            CreateContext(selectionOcr, selectionInput, config),
            CancellationToken.None));
        var selectionClick = Assert.Single(selectionInput.Clicks);
        Assert.InRange(selectionClick.Y, 0.38, 0.43);
        Assert.Equal(SnowSeasonPhase.PrecisionEventSelected, processingTask.RunState.SnowSeasonPhase);

        var precisionInput = new RecordingInputSink();
        var precisionButton = Line("精密加工记忆 1", 720, 820, 260, 38);
        var precisionOcr = CreateOcr(
            "精密加工记忆 1",
            precisionButton);
        Assert.True(await processingTask.RunOnceAsync(
            CreateContext(precisionOcr, precisionInput, config, frame: CreateFrameWithOrangeButtons(precisionButton)),
            CancellationToken.None));
        Assert.Single(precisionInput.Clicks);
        Assert.Equal(SnowSeasonPhase.PrecisionConfirmPending, processingTask.RunState.SnowSeasonPhase);

        var confirmInput = new RecordingInputSink();
        var confirmOcr = CreateOcr(
            "确认 取消",
            Line("确认", 900, 600, 80, 36),
            Line("取消", 1040, 600, 80, 36));
        Assert.True(await processingTask.RunOnceAsync(
            CreateContext(confirmOcr, confirmInput, config),
            CancellationToken.None));
        Assert.Single(confirmInput.Clicks);

        var closeInput = new RecordingInputSink();
        var closeOcr = CreateOcr(
            "点击屏幕可关闭",
            Line("点击屏幕可关闭", 700, 470, 260, 38));
        TaskContext? closeContext = null;
        for (var attempt = 0; attempt < 2 && closeInput.Clicks.Count == 0; attempt++)
        {
            closeContext = CreateContext(closeOcr, closeInput, config);
            Assert.True(await processingTask.RunOnceAsync(closeContext, CancellationToken.None));
        }

        Assert.True(
            closeInput.Clicks.Count == 1,
            string.Join(Environment.NewLine, closeContext?.GetRecentLogs() ?? []));
    }

    [Fact]
    public async Task PrecisionMemoryWithoutKeywordsDoesNotProcessNorPickByPosition()
    {
        // Python handle_precision_memory_process / handle_memory_process：「加工记忆」开启但「加工记忆词条」和
        // 「选择铭刻的记忆」都为空 → 不做记忆加工。旧方案残留的「选择铭刻的记忆（加工记忆）」= 3（按位置选右边）
        // 不再起作用。
        var config = new Dictionary<string, object>
        {
            [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason,
            [ChaosModeConfigSchema.SnowMemoryProcessKey] = true,
            ["选择铭刻的记忆（加工记忆）"] = "3"
        };

        // 记忆雕琢页面：两个按钮都可用，也不点「记忆加工」，直接点「精密加工记忆」。
        var task = new ChaosModeTask();
        var processingInput = new RecordingInputSink();
        var processButton = Line("加工记忆 1", 1120, 805, 180, 34);
        var precisionButton = Line("精密加工记忆 1", 1120, 850, 240, 34);
        var processingOcr = CreateOcr(
            "加工记忆 1 精密加工记忆 1",
            processButton,
            precisionButton);
        Assert.True(await task.RunOnceAsync(
            CreateContext(
                processingOcr,
                processingInput,
                config,
                frame: CreateFrameWithOrangeButtons(processButton, precisionButton)),
            CancellationToken.None));
        var precisionClick = Assert.Single(processingInput.Clicks);
        Assert.InRange(precisionClick.Y, 0.94, 0.98);
        Assert.Equal(SnowSeasonPhase.PrecisionConfirmPending, task.RunState.SnowSeasonPhase);
        Assert.False(task.RunState.MemoryProcessDone);

        // 加工记忆三选一页面（例如手动点进来）：不按位置选右边那张，点跳过 (0.762, 0.935)。
        var pickerTask = new ChaosModeTask();
        pickerTask.RunState.SnowSeasonPhase = SnowSeasonPhase.PrecisionCardChoice;
        var selectionInput = new RecordingInputSink();
        var selectionOcr = CreateOcr(
            "选择铭刻的记忆（加工记忆） 记忆：丧失 记忆：丧失 记忆：丧失",
            Line("选择铭刻的记忆（加工记忆）", 510, 90, 520, 38),
            Line("记忆：丧失", 170, 360, 220, 38),
            Line("记忆：丧失", 570, 360, 200, 38),
            Line("记忆：丧失", 970, 360, 200, 38));
        Assert.True(await pickerTask.RunOnceAsync(
            CreateContext(selectionOcr, selectionInput, config),
            CancellationToken.None));

        var skipClick = Assert.Single(selectionInput.Clicks);
        Assert.InRange(skipClick.X, 0.758, 0.766);
        Assert.InRange(skipClick.Y, 0.931, 0.939);
        Assert.Equal(SnowSeasonPhase.None, pickerTask.RunState.SnowSeasonPhase);
    }

    [Fact]
    public async Task PrecisionActionPrefersThePrecisionButtonAfterTheCardWasChosen()
    {
        // After the card is picked the overview page still shows the (now used) 加工记忆
        // button; the next action must be 精密加工记忆 so the round advances.
        // 「已经加工过」现在按 Python 的 memory_process_done 判断（本节点进过加工记忆页面就记下）。
        var task = new ChaosModeTask();
        task.RunState.SnowSeasonPhase = SnowSeasonPhase.PrecisionEventSelected;
        task.RunState.MemoryProcessDone = true;
        var config = new Dictionary<string, object>
        {
            [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason,
            [ChaosModeConfigSchema.SnowMemoryProcessKey] = true,
            [ChaosModeConfigSchema.SnowMemoryProcessKeywordsKey] = new[] { "不存在的词条" }
        };
        var input = new RecordingInputSink();
        var processButton = Line("加工记忆 1", 1120, 805, 180, 34);
        var precisionButton = Line("精密加工记忆 1", 1120, 850, 240, 34);
        var ocr = CreateOcr(
            "加工记忆 1 精密加工记忆 1",
            processButton,
            precisionButton);

        Assert.True(await task.RunOnceAsync(
            CreateContext(ocr, input, config, frame: CreateFrameWithOrangeButtons(processButton, precisionButton)),
            CancellationToken.None));

        var click = Assert.Single(input.Clicks);
        Assert.InRange(click.Y, 0.94, 0.98);
        Assert.Equal(SnowSeasonPhase.PrecisionConfirmPending, task.RunState.SnowSeasonPhase);
    }

    [Fact]
    public async Task PrecisionPickerIsRecognisedWithoutAPriorPhase()
    {
        // Regression: attaching the task while the 加工记忆 picker is already open used to fall
        // through to the generic "confirm" route, which clicked the disabled 确认 forever.
        var task = new ChaosModeTask();
        // 中间这张卡的描述命中「加工记忆词条」（Python 按 卡名 +「：:」+ 描述 匹配），所以选中间这张。
        var config = new Dictionary<string, object>
        {
            [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason,
            [ChaosModeConfigSchema.SnowMemoryProcessKey] = true,
            [ChaosModeConfigSchema.SnowMemoryProcessKeywordsKey] = new[] { "全体攻击" }
        };
        var input = new RecordingInputSink();
        var ocr = CreateOcr(
            "加工记忆 查看原件 记忆：丧失 记忆：丧失 全体攻击力提升 记忆：丧失 确认 免费",
            Line("加工记忆", 742, 127, 137, 41),
            Line("查看原件", 1398, 131, 106, 35),
            Line("记忆：丧失", 315, 263, 172, 45),
            Line("记忆：丧失", 716, 263, 173, 49),
            Line("全体攻击力提升", 700, 330, 200, 36),
            Line("记忆：丧失", 1121, 263, 170, 45),
            Line("确认", 1303, 849, 62, 37),
            Line("免费", 1498, 849, 59, 37));

        Assert.True(await task.RunOnceAsync(
            CreateContext(ocr, input, config),
            CancellationToken.None));

        var click = Assert.Single(input.Clicks);
        Assert.InRange(click.X, 0.48, 0.52);
        Assert.InRange(click.Y, 0.28, 0.36);
        Assert.Equal(SnowSeasonPhase.PrecisionEventSelected, task.RunState.SnowSeasonPhase);
    }

    [Fact]
    public async Task PrecisionMemoryConfirmsTheSelectedCard()
    {
        // Selecting the card is only step one: the bottom-right 确认/免费 button submits it.
        var task = new ChaosModeTask();
        task.RunState.SnowSeasonPhase = SnowSeasonPhase.PrecisionEventSelected;
        var config = new Dictionary<string, object>
        {
            [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason
        };
        var input = new RecordingInputSink();
        var ocr = CreateOcr(
            "选择铭刻的记忆（加工记忆） 记忆：丧失 确认",
            Line("选择铭刻的记忆（加工记忆）", 510, 90, 520, 38),
            Line("记忆：丧失", 570, 360, 200, 38),
            Line("确认", 1310, 850, 70, 34),
            Line("免费", 1500, 850, 60, 34));

        Assert.True(await task.RunOnceAsync(
            CreateContext(ocr, input, config),
            CancellationToken.None));

        var click = Assert.Single(input.Clicks);
        Assert.InRange(click.Y, 0.92, 0.98);
        Assert.Equal(SnowSeasonPhase.PrecisionCardConfirmed, task.RunState.SnowSeasonPhase);
    }

    [Fact]
    public async Task PrecisionBlankExitOverlayIsClicked()
    {
        // The precision step sometimes ends on a "点击空白退出" overlay; it must be dismissed
        // even though it appears during the snow season.
        var task = new ChaosModeTask();
        task.RunState.SnowSeasonPhase = SnowSeasonPhase.PrecisionConfirmPending;
        var config = new Dictionary<string, object>
        {
            [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason
        };
        var input = new RecordingInputSink();
        var ocr = CreateOcr(
            "点击空白处退出",
            Line("点击空白处退出", 700, 470, 260, 38));

        Assert.True(await task.RunOnceAsync(
            CreateContext(ocr, input, config),
            CancellationToken.None));

        var click = Assert.Single(input.Clicks);
        Assert.InRange(click.X, 0.48, 0.52);
    }

    [Fact]
    public async Task SnowMemberSelectionClicksTargetBeforeFooterConfirm()
    {
        var task = new ChaosModeTask();
        task.RunState.SnowSeasonPhase = SnowSeasonPhase.PlanMemberChoice;
        var matcher = new StaticFeatureMatcher(
            new Dictionary<string, IReadOnlyList<FeatureBox>>
            {
                ["target_member_large"] = [new FeatureBox("target_member_large", 1200, 350, 50, 50, 0.99)]
            });
        var ocr = CreateOcr(
            "请选择主战员 确认",
            Line("请选择主战员", 650, 150, 240, 36),
            Line("确认", 1450, 830, 70, 32));
        var config = new Dictionary<string, object>
        {
            [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason
        };

        var selectInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(
            CreateContext(ocr, selectInput, config, matcher),
            CancellationToken.None));
        var memberClick = Assert.Single(selectInput.Clicks);
        Assert.InRange(memberClick.X, 0.75, 0.76);
        Assert.Equal(1, task.RunState.SnowMemberAttemptIndex);
        Assert.Equal(SnowSeasonPhase.PlanMemberChoice, task.RunState.SnowSeasonPhase);

        var confirmInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(
            CreateContext(ocr, confirmInput, config, matcher),
            CancellationToken.None));
        var confirmClick = Assert.Single(confirmInput.Clicks);
        Assert.InRange(confirmClick.X, 0.91, 0.93);
        Assert.InRange(confirmClick.Y, 0.92, 0.94);
        Assert.Equal(SnowSeasonPhase.None, task.RunState.SnowSeasonPhase);
    }

        [Fact]
    public async Task SnowCardSelectionWaitLogsOnceForUnchangedPage()
    {
        var task = new ChaosModeTask();
        task.RunState.SnowSeasonPhase = SnowSeasonPhase.PlanCardSelected;
        var config = new Dictionary<string, object>
        {
            [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason
        };
        var ocr = CreateOcr(
            "选择铭刻的记忆",
            Line("选择铭刻的记忆", 560, 90, 360, 38));

        var firstContext = CreateContext(ocr, new RecordingInputSink(), config);
        Assert.True(await task.RunOnceAsync(firstContext, CancellationToken.None));
        Assert.Contains(
            firstContext.GetRecentLogs(),
            log => log.Contains("铭刻记忆卡牌已选择", StringComparison.Ordinal));

        var secondContext = CreateContext(ocr, new RecordingInputSink(), config);
        Assert.True(await task.RunOnceAsync(secondContext, CancellationToken.None));
        Assert.DoesNotContain(
            secondContext.GetRecentLogs(),
            log => log.Contains("铭刻记忆卡牌已选择", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SnowMemberWaitWithoutInputDoesNotBlockLaterFrame()
    {
        var task = new ChaosModeTask();
        task.RunState.SnowSeasonPhase = SnowSeasonPhase.PlanMemberChoice;
        var matcher = new StaticFeatureMatcher(
            new Dictionary<string, IReadOnlyList<FeatureBox>>
            {
                ["target_member_large"] = [new FeatureBox("target_member_large", 1200, 350, 50, 50, 0.99)]
            });
        var ocr = CreateOcr(
            "请选择主战员",
            Line("请选择主战员", 650, 150, 240, 36));
        var config = new Dictionary<string, object>
        {
            [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason
        };

        var firstInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(
            CreateContext(ocr, firstInput, config, matcher),
            CancellationToken.None));
        Assert.Single(firstInput.Clicks);

        var waitingInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(
            CreateContext(ocr, waitingInput, config, matcher),
            CancellationToken.None));
        Assert.Empty(waitingInput.Clicks);

        task.RunState.SnowMemberCandidateClickedAt = DateTimeOffset.Now - TimeSpan.FromSeconds(5);
        var retryInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(
            CreateContext(ocr, retryInput, config, matcher),
            CancellationToken.None));
        var retryClick = Assert.Single(retryInput.Clicks);
        // A matched saved avatar is the only valid target: the fallback list must not be used
        // (its first entry sits on the card on the left, which the game reads as a long press).
        Assert.InRange(retryClick.X, 0.75, 0.76);
    }

    [Fact]
    public async Task SnowRestWaitsForActivityFlashObservationBeforeResting()
    {
        var task = new ChaosModeTask();
        task.RunState.FlashOrRest = true;
        var input = new RecordingInputSink();
        var features = new Dictionary<string, IReadOnlyList<FeatureBox>>();
        var matcher = new StaticFeatureMatcher(features);
        var config = new Dictionary<string, object>
        {
            [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason,
            [ChaosModeConfigSchema.RecognitionFallbackWaitRoundsKey] = 2
        };
        var ocr = CreateOcr(
            "休息 免费",
            Line("休息", 400, 640, 70, 40),
            Line("免费", 300, 650, 70, 35));

        Assert.True(await task.RunOnceAsync(
            CreateContext(ocr, input, config, matcher),
            CancellationToken.None));
        Assert.Empty(input.Clicks);
        Assert.Equal(1, task.RunState.SnowRestActivityFlashProbeFrames);

        Assert.True(await task.RunOnceAsync(
            CreateContext(ocr, input, config, matcher),
            CancellationToken.None));
        Assert.Empty(input.Clicks);
        Assert.Equal(2, task.RunState.SnowRestActivityFlashProbeFrames);

        features["activity_flash"] =
        [
            new FeatureBox("activity_flash", 720, 400, 60, 75, 0.99)
        ];
        Assert.True(await task.RunOnceAsync(
            CreateContext(ocr, input, config, matcher),
            CancellationToken.None));

        var click = Assert.Single(input.Clicks);
        Assert.InRange(click.X, 0.468, 0.470);
        Assert.InRange(click.Y, 0.485, 0.487);
        Assert.Equal(0, task.RunState.SnowRestActivityFlashProbeFrames);
    }

    [Fact]
    public async Task SnowRestActivityFlashWaitDoesNotFallThroughToSkip()
    {
        var task = new ChaosModeTask();
        task.RunState.FlashOrRest = true;
        var input = new RecordingInputSink();
        var matcher = new StaticFeatureMatcher(new Dictionary<string, IReadOnlyList<FeatureBox>>());
        var config = new Dictionary<string, object>
        {
            [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason,
            [ChaosModeConfigSchema.RecognitionFallbackWaitRoundsKey] = 2
        };
        var ocr = CreateOcr(
            "休息 免费 跳过",
            Line("休息", 400, 640, 70, 40),
            Line("免费", 300, 650, 70, 35),
            Line("跳过", 1485, 805, 70, 40));

        Assert.True(await task.RunOnceAsync(
            CreateContext(ocr, input, config, matcher),
            CancellationToken.None));
        Assert.Empty(input.Clicks);
        Assert.Equal(1, task.RunState.SnowRestActivityFlashProbeFrames);
    }

    [Fact]
    public async Task ShopEntryTransitionBlocksGenericSkipBeforeShopPageIsReady()
    {
        var task = new ChaosModeTask();
        task.RunState.Shop = true;
        var input = new RecordingInputSink();
        var config = new Dictionary<string, object>();
        var entryOcr = CreateOcr(
            "德朗商店",
            Line("德朗商店", 536, 104, 80, 40));

        Assert.True(await task.RunOnceAsync(
            CreateContext(entryOcr, input, config),
            CancellationToken.None));
        var entryClick = Assert.Single(input.Clicks);
        Assert.InRange(entryClick.X, 0.359, 0.361);
        Assert.InRange(entryClick.Y, 0.137, 0.139);
        Assert.True(task.RunState.AwaitingShopEntry);

        var skipInput = new RecordingInputSink();
        await task.RunOnceAsync(
            CreateContext(
                CreateOcr("跳过", Line("跳过", 1485, 805, 70, 40)),
                skipInput,
                config),
            CancellationToken.None);
        Assert.Empty(skipInput.Clicks);
        Assert.True(task.RunState.AwaitingShopEntry);

        var shopInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(
            CreateContext(
                CreateOcr(
                    "德朗商店 移除卡牌 免费",
                    Line("移除卡牌", 1120, 215, 120, 40),
                    Line("免费", 100, 830, 70, 35)),
                shopInput,
                config),
            CancellationToken.None));
        Assert.False(task.RunState.AwaitingShopEntry);
    }

    [Fact]
    public async Task SnowActivityFlashClicksOnceWhileShopPageRemainsVisible()
    {
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();
        var config = new Dictionary<string, object>
        {
            [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason
        };
        var ocr = CreateOcr(
            "德朗商店 移除卡牌",
            Line("移除卡牌", 1120, 215, 120, 40));
        var matcher = new StaticFeatureMatcher(
            new Dictionary<string, IReadOnlyList<FeatureBox>>
            {
                ["activity_flash"] =
                [
                    new FeatureBox("activity_flash", 720, 400, 60, 75, 0.99)
                ]
            });

        Assert.True(await task.RunOnceAsync(
            CreateContext(ocr, input, config, matcher),
            CancellationToken.None));
        Assert.True(await task.RunOnceAsync(
            CreateContext(ocr, input, config, matcher),
            CancellationToken.None));

        var click = Assert.Single(input.Clicks);
        Assert.InRange(click.X, 0.468, 0.470);
        Assert.InRange(click.Y, 0.485, 0.487);
    }

[Fact]
    public async Task SnowMemoryEndClicksGoToMemoryEndAndOldPhaseDoesNotClaimUnrelatedFrame()
    {
        var task = new ChaosModeTask();
        task.RunState.SnowSeasonPhase = SnowSeasonPhase.PrecisionCardChoice;
        var config = new Dictionary<string, object>
        {
            [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason
        };
        var unrelatedInput = new RecordingInputSink();
        Assert.False(await task.RunOnceAsync(
            CreateContext(CreateOcr("普通记忆页面", Line("普通记忆页面", 600, 300, 300, 38)), unrelatedInput, config),
            CancellationToken.None));
        Assert.Empty(unrelatedInput.Clicks);

        var endInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(
            CreateContext(CreateOcr("前往记忆之末", Line("前往记忆之末", 650, 790, 300, 38)), endInput, config),
            CancellationToken.None));
        var endClick = Assert.Single(endInput.Clicks);
        Assert.InRange(endClick.X, 0.49, 0.52);
        Assert.InRange(endClick.Y, 0.88, 0.91);
    }

    private static OcrFrameResult CreateSnowMemoryOcr(
        string first,
        string second,
        string third)
        => CreateOcr(
            $"选择铭刻的记忆 {first} {second} {third}",
            Line("选择铭刻的记忆", 560, 90, 360, 38),
            Line(first, 150, 350, 200, 38),
            Line(second, 550, 350, 200, 38),
            Line(third, 950, 350, 200, 38),
            Line("重新搜索 3/3", 150, 760, 180, 30),
            Line("重新搜索 3/3", 550, 760, 180, 30),
            Line("重新搜索 3/3", 950, 760, 180, 30));

    private static OcrFrameResult CreateOcr(string text, params OcrTextLine[] lines)
        => new(text, 0.99, lines);

    private static OcrTextLine Line(string text, int x, int y, int width, int height)
        => new(text, 0.99, new OcrTextRegion(x, y, width, height));

    private static TaskContext CreateContext(
        OcrFrameResult ocr,
        IInputSink input,
        IReadOnlyDictionary<string, object>? config,
        IFeatureMatcher? matcher = null,
        BgraFrame? frame = null)
        => new(
            "snow-season-test",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            new StaticFrameSource(new TestBgraFrameLease(frame ?? CreateFrame())),
            input,
            taskConfig: config,
            ocr: new StaticOcrProvider(ocr),
            featureMatcher: matcher ?? new StaticFeatureMatcher(
                new Dictionary<string, IReadOnlyList<FeatureBox>>()));

    private static BgraFrame CreateFrame(int width = 1600, int height = 900)
        => new(width, height, new byte[width * height * 4]);

    /// <summary>
    /// Black frame with the given OCR boxes painted orange: Python _precision_button_active treats a
    /// 记忆加工 / 精密加工记忆 button as usable only when red − blue &gt; 30 around its text.
    /// </summary>
    private static BgraFrame CreateFrameWithOrangeButtons(params OcrTextLine[] buttons)
    {
        var frame = CreateFrame();
        foreach (var button in buttons)
        {
            for (var row = button.Region.Y; row < button.Region.Y + button.Region.Height; row++)
            {
                for (var column = button.Region.X; column < button.Region.X + button.Region.Width; column++)
                {
                    var offset = (row * frame.Stride) + (column * 4);
                    frame.Pixels[offset] = 40;
                    frame.Pixels[offset + 1] = 140;
                    frame.Pixels[offset + 2] = 230;
                    frame.Pixels[offset + 3] = 255;
                }
            }
        }

        return frame;
    }

    /// <summary>Python handle_memory_card_select e4 (utils_chaos.py:302)：右上角菜单 (0.959, 0.053)。</summary>
    private static void AssertSnowMemoryEscapeMenuClick(RelativePoint click)
    {
        Assert.InRange(click.X, 0.955, 0.963);
        Assert.InRange(click.Y, 0.049, 0.057);
    }

    private sealed class StaticFrameSource(FrameLease frame) : IFrameSource
    {
        private static long _lastSequence = 30000;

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
