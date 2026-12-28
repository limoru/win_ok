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
/// 新地图「不朽的假说」：逐条对应 Python tests/test_immortal_hypothesis.py（37 个），
/// 再加上 C# 有意差异（重新搜索判断、再次闪光确认的上下文限定、繁中词汇）的用例。
/// 全部走稳定模式（带 schema），每次决策只看一张整屏截图和它的 OCR 结果。
/// </summary>
public sealed class ChaosImmortalHypothesisTests
{
    private const int FrameWidth = 1600;
    private const int FrameHeight = 900;

    // ── 收藏料理页（Python TestImmortalRecipeCollect）──────────────────────

    [Fact]
    public async Task RecipeCollectClicksDecideTemplate()
    {
        var scene = new Scene()
            .Text("请收藏想要制作的料理。", 0.5, 0.13, 0.3, 0.05)
            .Feature("recipe_decide_button", 0.89, 0.93, 0.176, 0.071);

        var clicks = await RunAsync(new ChaosModeTask(), scene);

        AssertSingleClick(clicks, 0.89, 0.93);
    }

    [Fact]
    public async Task RecipeCollectFallsBackToDecideText()
    {
        var scene = new Scene()
            .Text("请收藏想要制作的料理。", 0.5, 0.13, 0.3, 0.05)
            .Text("决定", 0.92, 0.93, 0.05, 0.04);

        var clicks = await RunAsync(new ChaosModeTask(), scene);

        AssertSingleClick(clicks, 0.92, 0.93);
    }

    [Fact]
    public async Task RecipeCollectWithoutDecideButtonDoesNothing()
    {
        var scene = new Scene().Text("请收藏想要制作的料理。", 0.5, 0.13, 0.3, 0.05);

        var clicks = await RunAsync(new ChaosModeTask(), scene);

        Assert.Empty(clicks);
    }

    [Fact]
    public async Task RecipeCollectIgnoresOtherPages()
    {
        var scene = new Scene()
            .Text("选择保留材料 (0/1)", 0.5, 0.13)
            .Feature("recipe_decide_button", 0.89, 0.93, 0.176, 0.071);

        var clicks = await RunAsync(new ChaosModeTask(), scene);

        Assert.Empty(clicks);
    }

    [Fact]
    public async Task RecipeCollectAcceptsTraditionalGlyphs()
    {
        var scene = new Scene()
            .Text("請收藏想要製作的料理。", 0.5, 0.13, 0.3, 0.05)
            .Text("決定", 0.92, 0.93, 0.05, 0.04)
            .Config("游戏语言", "繁体中文");

        var clicks = await RunAsync(new ChaosModeTask(), scene);

        AssertSingleClick(clicks, 0.92, 0.93);
    }

    // ── 采集行动（Python TestGatherAction）──────────────────────────────

    private static readonly double[] GatherOptionX = [0.281, 0.497, 0.715];

    private static Scene GatherScene(
        string[]? options = null,
        object? configured = null,
        bool confirmActive = false)
    {
        var scene = new Scene().Text("采集行动", 0.5, 0.128, 0.1, 0.05);
        options ??= ["处理", "搜索周围", "被遗弃的补给箱"];
        for (var index = 0; index < options.Length; index++)
        {
            scene.Text(options[index], GatherOptionX[index], 0.684, 0.12, 0.04);
        }

        var confirm = scene.AddText("确认", 0.921, 0.931, 0.05, 0.04);
        if (!confirmActive)
        {
            scene.PaintInactive(confirm);
        }

        scene.Text("跳过", 0.748, 0.929, 0.05, 0.04);
        if (configured is not null)
        {
            scene.Config(ChaosModeConfigSchema.GatherActionOptionsKey, configured);
        }

        return scene;
    }

    [Fact]
    public async Task GatherActionSelectsConfiguredOption()
    {
        var clicks = await RunAsync(new ChaosModeTask(), GatherScene(configured: "被遗弃的补给箱"));

        AssertSingleClick(clicks, 0.715, 0.684);
    }

    [Fact]
    public async Task GatherActionFollowsKeywordOrder()
    {
        // 两个关键词都命中时按配置顺序优先。
        var clicks = await RunAsync(new ChaosModeTask(), GatherScene(configured: "搜索周围,被遗弃"));

        AssertSingleClick(clicks, 0.497, 0.684);
    }

    [Fact]
    public async Task GatherActionPicksRandomOptionWhenNothingMatches()
    {
        var clicks = await RunAsync(new ChaosModeTask(), GatherScene(configured: "没有这个选项"));

        var click = Assert.Single(clicks);
        Assert.InRange(click.Y, 0.680, 0.688);
        Assert.Contains(GatherOptionX, x => Math.Abs(x - click.X) < 0.002);
    }

    [Fact]
    public async Task GatherActionWorksWithTwoOptions()
    {
        var clicks = await RunAsync(
            new ChaosModeTask(),
            GatherScene(options: ["处理", "搜索周围"], configured: "搜索"));

        AssertSingleClick(clicks, 0.497, 0.684);
    }

    [Fact]
    public async Task GatherActionClicksActiveConfirmFirst()
    {
        var clicks = await RunAsync(
            new ChaosModeTask(),
            GatherScene(configured: "处理", confirmActive: true));

        AssertSingleClick(clicks, 0.921, 0.931);
    }

    [Fact]
    public async Task GatherActionIgnoresPagesWithoutTitle()
    {
        var scene = GatherScene(configured: "处理");
        scene.RemoveText("采集行动");

        var clicks = await RunAsync(new ChaosModeTask(), scene);

        Assert.DoesNotContain(clicks, click => Math.Abs(click.Y - 0.684) < 0.01);
    }

    [Fact]
    public async Task GatherActionAcceptsListConfiguration()
    {
        var clicks = await RunAsync(
            new ChaosModeTask(),
            GatherScene(configured: new[] { " 没有 ", "补给箱" }));

        AssertSingleClick(clicks, 0.715, 0.684);
    }

    [Fact]
    public async Task GatherActionWithoutOptionsDoesNothing()
    {
        // 流程图 b2：有标题、确认未激活、选项行（y 0.64–0.73）为空 → 返回 False，不点任何东西。
        var scene = GatherScene(options: []);

        Assert.Empty(await RunAsync(new ChaosModeTask(), scene));
    }

    [Fact]
    public async Task GatherActionAcceptsTraditionalTitle()
    {
        var scene = GatherScene(configured: "補給箱", options: ["處理", "搜索周圍", "被遺棄的補給箱"])
            .Config("游戏语言", "繁体中文");
        scene.RemoveText("采集行动");
        scene.Text("採集行動", 0.5, 0.128, 0.1, 0.05);

        AssertSingleClick(await RunAsync(new ChaosModeTask(), scene), 0.715, 0.684);
    }

    [Fact]
    public void KeywordConfigOfOtherTypesIsEmpty()
    {
        // Python _config_keywords：既不是列表也不是字符串（例如数字）→ []。
        var reader = new TaskConfigReader(
            ChaosModeConfigSchema.Instance,
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                [ChaosModeConfigSchema.GatherActionOptionsKey] = 123,
                [ChaosModeConfigSchema.DispatchSupportOptionsKey] = new[] { " 讨伐 ", "", "  " }
            });

        Assert.Empty(ChaosModeTask.ReadImmortalKeywords(reader, ChaosModeConfigSchema.GatherActionOptionsKey));
        Assert.Equal(
            ["讨伐"],
            ChaosModeTask.ReadImmortalKeywords(reader, ChaosModeConfigSchema.DispatchSupportOptionsKey));
    }

    [Fact]
    public void KeywordTextIsSplitOnChineseAndEnglishSeparators()
    {
        Assert.Equal(
            ["a", "b", "c", "d", "e", "f", "g"],
            ChaosModeTask.SplitImmortalKeywords("a, b，c、d;e；f\ng,,"));
        Assert.Empty(ChaosModeTask.SplitImmortalKeywords(""));
        Assert.Empty(ChaosModeTask.SplitImmortalKeywords(null));
    }

    // ── 特殊标记（Python TestSpecialMarker）─────────────────────────────

    [Fact]
    public async Task SpecialMarkerIsClickedOnceThenCoolsDown()
    {
        var task = new ChaosModeTask();
        var scene = new Scene().Feature("special_marker", 0.575, 0.527, 0.04, 0.06);

        AssertSingleClick(await RunAsync(task, scene), 0.575, 0.527);
        Assert.NotEqual(default, task.RunState.SpecialMarkerClickedAt);

        // 1.5 秒内不重复点同一个标记。
        Assert.Empty(await RunAsync(task, scene));

        // 冷却过后图标还在就再点一次（Python 行为）。
        task.RunState.SpecialMarkerClickedAt = DateTimeOffset.Now - TimeSpan.FromSeconds(2);
        AssertSingleClick(await RunAsync(task, scene), 0.575, 0.527);
    }

    [Fact]
    public async Task SpecialMarkerSecondTemplateIsClickedToo()
    {
        var scene = new Scene().Feature("special_marker_2", 0.724, 0.566, 0.04, 0.06);

        AssertSingleClick(await RunAsync(new ChaosModeTask(), scene), 0.724, 0.566);
    }

    [Fact]
    public async Task NoSpecialMarkerNoAction()
    {
        var task = new ChaosModeTask();

        Assert.Empty(await RunAsync(task, new Scene()));
        Assert.Equal(default, task.RunState.SpecialMarkerClickedAt);
    }

    [Fact]
    public async Task SpecialMarkerSearchesWholeScreenWithLooserThreshold()
    {
        var scene = new Scene();
        var matcher = new RecordingFeatureMatcher(scene.Features);

        Assert.Empty(await RunAsync(new ChaosModeTask(), scene, matcher));

        var searched = matcher.CallsFor("special_marker", "special_marker_2");
        Assert.Equal(
            ["special_marker", "special_marker_2"],
            searched.Select(call => call.Name).Distinct());
        Assert.All(searched, call =>
        {
            Assert.Equal(FeatureSearchRegion.FullScreen, call.Region);
            Assert.Equal(0.7, call.Threshold);
        });
        Assert.Equal(0.7, ChaosModeTask.SpecialMarkerThreshold);
        Assert.Equal(TimeSpan.FromSeconds(1.5), ChaosModeTask.SpecialMarkerCooldown);
    }

    [Fact]
    public async Task SpecialMarkerAnywhereIsClickedAtItsCenter()
    {
        var scene = new Scene().Feature("special_marker", 0.15, 0.85, 0.04, 0.06);

        AssertSingleClick(await RunAsync(new ChaosModeTask(), scene), 0.15, 0.85);
    }

    [Fact]
    public async Task SpecialMarkerCooldownSkipsSearching()
    {
        var task = new ChaosModeTask();
        task.RunState.SpecialMarkerClickedAt = DateTimeOffset.Now;
        var scene = new Scene().Feature("special_marker", 0.575, 0.527, 0.04, 0.06);
        var matcher = new RecordingFeatureMatcher(scene.Features);

        Assert.Empty(await RunAsync(task, scene, matcher));
        Assert.Empty(matcher.CallsFor("special_marker", "special_marker_2"));
    }

    // ── 选择保留材料（Python TestKeepMaterialEvent）─────────────────────

    private static Scene KeepMaterialScene(bool decideActive)
    {
        var scene = new Scene()
            .Text("选择保留材料 (0/1)", 0.495, 0.128, 0.2, 0.05)
            .Text("自动选择", 0.53, 0.929, 0.1, 0.04);
        var decide = scene.AddText("决定", 0.922, 0.929, 0.08, 0.04);
        if (!decideActive)
        {
            scene.PaintInactive(decide);
        }

        return scene;
    }

    [Fact]
    public async Task KeepMaterialClicksAutoSelectWhileDecideIsGrey()
    {
        var scene = KeepMaterialScene(decideActive: false)
            .Feature("keep_material_auto_select", 0.53, 0.929, 0.145, 0.061);

        AssertSingleClick(await RunAsync(new ChaosModeTask(), scene), 0.53, 0.929);
    }

    [Fact]
    public async Task KeepMaterialClicksOrangeDecideTemplate()
    {
        var scene = KeepMaterialScene(decideActive: false)
            .Feature("keep_material_decide_button", 0.89, 0.93, 0.165, 0.054)
            .Feature("keep_material_auto_select", 0.53, 0.929, 0.145, 0.061);

        AssertSingleClick(await RunAsync(new ChaosModeTask(), scene), 0.89, 0.93);
    }

    [Fact]
    public async Task KeepMaterialClicksActiveDecideTextWithoutTemplate()
    {
        var scene = KeepMaterialScene(decideActive: true)
            .Feature("keep_material_auto_select", 0.53, 0.929, 0.145, 0.061);

        AssertSingleClick(await RunAsync(new ChaosModeTask(), scene), 0.922, 0.929);
    }

    [Fact]
    public async Task KeepMaterialIgnoresTextOutsideTheTitle()
    {
        var scene = new Scene()
            .Text("选择保留材料不是标题", 0.5, 0.6)
            .Feature("keep_material_auto_select", 0.53, 0.929, 0.145, 0.061);

        Assert.Empty(await RunAsync(new ChaosModeTask(), scene));
    }

    [Fact]
    public async Task KeepMaterialAcceptsTraditionalTitle()
    {
        var scene = new Scene()
            .Text("選擇保留 材料 (0/1)", 0.495, 0.128, 0.2, 0.05)
            .Feature("keep_material_auto_select", 0.53, 0.929, 0.145, 0.061)
            .Config("游戏语言", "繁体中文");

        AssertSingleClick(await RunAsync(new ChaosModeTask(), scene), 0.53, 0.929);
    }

    [Fact]
    public async Task KeepMaterialWithoutAnyButtonDoesNothing()
    {
        Assert.Empty(await RunAsync(new ChaosModeTask(), KeepMaterialScene(decideActive: false)));
    }

    // ── 派遣支援（Python TestDispatchSupport）───────────────────────────

    private static readonly double[] DispatchTitleX = [0.205, 0.499, 0.799];
    private static readonly double[] DispatchResearchX = [0.14, 0.435, 0.734];
    private static readonly double[] DispatchCountX = [0.309, 0.604, 0.903];

    private static Scene DispatchScene(
        object? configured = null,
        bool withResearch = false,
        string?[]? counts = null,
        int[]? emptyTemplateColumns = null,
        string researchText = "重新搜索")
    {
        var scene = new Scene().Text("派遣支援", 0.5, 0.928, 0.12, 0.04);
        string[] titles = ["讨伐尖兵统领", "讨伐恶灵杜拉汉", "讨伐阿比图姆群"];
        for (var index = 0; index < titles.Length; index++)
        {
            scene.Text(titles[index], DispatchTitleX[index], 0.153, 0.12, 0.035);
        }

        if (withResearch)
        {
            for (var index = 0; index < DispatchResearchX.Length; index++)
            {
                scene.Text(researchText, DispatchResearchX[index], 0.807, 0.07, 0.035);
                var count = counts is null ? "2/2" : counts[index];
                if (count is not null)
                {
                    scene.Text(count, DispatchCountX[index], 0.808, 0.04, 0.03);
                }
            }
        }

        foreach (var column in emptyTemplateColumns ?? [])
        {
            scene.Feature("dispatch_research_empty", DispatchResearchX[column] + 0.065, 0.81, 0.248, 0.048);
        }

        if (configured is not null)
        {
            scene.Config(ChaosModeConfigSchema.DispatchSupportOptionsKey, configured);
        }

        return scene;
    }

    [Fact]
    public async Task DispatchSelectsConfiguredOption()
    {
        var clicks = await RunAsync(new ChaosModeTask(), DispatchScene(configured: "讨伐恶灵杜拉汉"));

        AssertSingleClick(clicks, 0.499, 0.153);
    }

    [Fact]
    public async Task DispatchPartialKeywordMatches()
    {
        var clicks = await RunAsync(new ChaosModeTask(), DispatchScene(configured: "阿比图姆"));

        AssertSingleClick(clicks, 0.799, 0.153);
    }

    [Fact]
    public async Task DispatchClicksSelectedConfirmTemplate()
    {
        var task = new ChaosModeTask();
        task.RunState.IncrementDispatchResearchClicks(0);
        var scene = DispatchScene(configured: "讨伐尖兵统领")
            .Feature("dispatch_confirm_selected", 0.89, 0.93, 0.172, 0.059);

        AssertSingleClick(await RunAsync(task, scene), 0.89, 0.93);
        Assert.Equal([0, 0, 0], task.RunState.DispatchResearchClicks);
    }

    [Fact]
    public async Task DispatchClicksActiveConfirmText()
    {
        var scene = DispatchScene(configured: "讨伐尖兵统领").Text("确认", 0.92, 0.93, 0.05, 0.04);

        AssertSingleClick(await RunAsync(new ChaosModeTask(), scene), 0.92, 0.93);
    }

    [Fact]
    public async Task DispatchInactiveConfirmFallsThroughToOptions()
    {
        // 流程图 a8：确认文字存在但未激活 → 继续按配置选选项。
        var scene = DispatchScene(configured: "讨伐尖兵统领");
        scene.PaintInactive(scene.AddText("确认", 0.92, 0.93, 0.05, 0.04));

        AssertSingleClick(await RunAsync(new ChaosModeTask(), scene), 0.205, 0.153);
    }

    [Fact]
    public async Task DispatchPageWithoutOptionsDoesNothing()
    {
        // 流程图 b2：选项标题行（y 0.10–0.20、宽 ≥ 0.05）为空 → 返回 False。
        var scene = new Scene()
            .Text("派遣支援", 0.5, 0.928, 0.12, 0.04)
            .Text("短", 0.5, 0.153, 0.02, 0.035);

        Assert.Empty(await RunAsync(new ChaosModeTask(), scene));
    }

    [Fact]
    public async Task DispatchResearchesNextColumnWhenNothingMatches()
    {
        var task = new ChaosModeTask();
        var scene = DispatchScene(
            configured: "根本不存在的选项",
            withResearch: true,
            counts: ["0/2", "1/2", "2/2"],
            emptyTemplateColumns: [0]);

        AssertSingleClick(await RunAsync(task, scene), 0.435, 0.807);
        Assert.Equal([0, 1, 0], task.RunState.DispatchResearchClicks);
    }

    [Fact]
    public async Task DispatchWithoutConfiguredOptionsPicksOneWithoutResearching()
    {
        // 用户改动：「派遣支援选项」为空时直接在三个选项里选一个，不点「重新搜索」（Python 会先刷新）。
        var task = new ChaosModeTask();
        var scene = DispatchScene(configured: "", withResearch: true, counts: ["2/2", "2/2", "2/2"]);

        var click = Assert.Single(await RunAsync(task, scene));

        Assert.Contains(DispatchTitleX, x => Math.Abs(click.X - x) <= 0.003);
        Assert.InRange(click.Y, 0.150, 0.156);
        Assert.Equal([0, 0, 0], task.RunState.DispatchResearchClicks);
    }

    [Fact]
    public async Task DispatchSkipsColumnWhoseCountStartsWithZero()
    {
        var scene = DispatchScene(
            configured: "没有",
            withResearch: true,
            counts: ["0/2", "1/2", "0/2"]);

        // 第二列（0.435）还有次数，应该点它而不是第一列。
        AssertSingleClick(await RunAsync(new ChaosModeTask(), scene), 0.435, 0.807);
    }

    [Fact]
    public async Task DispatchPicksRandomOptionWhenEveryResearchIsUsedUp()
    {
        var scene = DispatchScene(
            configured: "没有",
            withResearch: true,
            counts: ["0/2", "0/2", "0/2"],
            emptyTemplateColumns: [0, 1, 2]);

        var click = Assert.Single(await RunAsync(new ChaosModeTask(), scene));
        Assert.InRange(click.Y, 0.150, 0.156);
        Assert.Contains(DispatchTitleX, x => Math.Abs(x - click.X) < 0.002);
    }

    [Fact]
    public async Task DispatchIgnoresTheCampEntryButton()
    {
        // 营地页右下角也有「派遣支援」，不是底部居中，不能当成派遣页处理；
        // 它由营地入口路由（Python handle_rest 末尾分支）点击。
        var task = new ChaosModeTask();
        var scene = new Scene()
            .Text("派遣支援", 0.86, 0.93, 0.12, 0.04)
            .Text("讨伐尖兵统领", 0.205, 0.153, 0.12, 0.035);

        AssertSingleClick(await RunAsync(task, scene), 0.86, 0.93);
    }

    [Fact]
    public async Task DispatchResearchIgnoresTheUnreliableEmptyTemplate()
    {
        // 有意差异（Python 缺陷 1）：dispatch_research_empty 对 2/2 的按钮也有 0.970 相似度，
        // Python 因此永远点不到左栏；C# 只看计数文字，左栏 2/2 照常点击。
        var scene = DispatchScene(
            configured: "没有",
            withResearch: true,
            counts: ["2/2", "2/2", "2/2"],
            emptyTemplateColumns: [0]);

        AssertSingleClick(await RunAsync(new ChaosModeTask(), scene), 0.14, 0.807);
    }

    [Fact]
    public async Task DispatchResearchUsesTraditionalClientWording()
    {
        // 有意差异（Python 缺陷 2）：繁中服的按钮是「重新探索」，经由 GameText 认出来。
        var scene = DispatchScene(
                configured: "没有",
                withResearch: true,
                counts: ["0/2", "2/2", "2/2"],
                researchText: "重新探索")
            .Config("游戏语言", "繁体中文");

        AssertSingleClick(await RunAsync(new ChaosModeTask(), scene), 0.435, 0.807);
    }

    [Fact]
    public async Task DispatchResearchStopsAfterLimitWhenCountIsUnreadable()
    {
        var task = new ChaosModeTask();
        var scene = DispatchScene(
            configured: "没有",
            withResearch: true,
            counts: [null, null, null]);

        AssertSingleClick(await RunAsync(task, scene), 0.14, 0.807);
        AssertSingleClick(await RunAsync(task, scene), 0.14, 0.807);
        // 计数读不出时每列最多点 2 次，之后换下一列，不会对着用完的按钮一直点。
        AssertSingleClick(await RunAsync(task, scene), 0.435, 0.807);
        Assert.Equal([2, 1, 0], task.RunState.DispatchResearchClicks);
    }

    [Fact]
    public async Task DispatchResearchTrustsAReadableCountOverTheClickCounter()
    {
        // 读得到「x/N」时只看计数文字：本页计数器（例如上一个派遣页没走确认就离开留下的）不拦截。
        var task = new ChaosModeTask();
        task.RunState.IncrementDispatchResearchClicks(0);
        task.RunState.IncrementDispatchResearchClicks(0);
        var scene = DispatchScene(
            configured: "没有",
            withResearch: true,
            counts: ["1/2", "2/2", "2/2"]);

        AssertSingleClick(await RunAsync(task, scene), 0.14, 0.807);
        Assert.Equal([3, 0, 0], task.RunState.DispatchResearchClicks);
    }

    [Theory]
    [InlineData("0/2", true, 2)]
    [InlineData("0 / 2", true, 2)]
    [InlineData("o/2", true, 2)]
    [InlineData("1/2", false, 2)]
    [InlineData("2 / 2", false, 2)]
    [InlineData("212", false, null)]
    [InlineData("0", true, null)]
    public void DispatchResearchCountParsing(string text, bool exhausted, int? limit)
    {
        var count = ChaosModeTask.ParseDispatchResearchCount(text);

        Assert.Equal(exhausted, count.Exhausted);
        Assert.Equal(limit, count.Limit);
    }

    // ── 再次闪光（Python TestFlashAgain）────────────────────────────────

    private static Scene FlashScene(int credit = 0, string? cost = null)
    {
        var scene = new Scene()
            .Config("闪光优先级", new[] { "不会命中的闪光" })
            .Line("请决定闪光效果。", 1400, 30, 100, 30)
            .Line("攻击卡", 200, 160, 80, 20)
            .Line("攻击", 210, 200, 60, 20)
            .Line("第一张描述", 200, 340, 100, 20)
            .Line("技能卡", 600, 160, 80, 20)
            .Line("技能", 610, 200, 60, 20)
            .Line("第二张描述关键字", 600, 340, 120, 20)
            .RawFeature("attack", 200, 190, 20, 20, 0.96)
            .RawFeature("skill", 600, 190, 20, 20, 0.97);
        if (credit > 0)
        {
            scene.Text(credit.ToString(System.Globalization.CultureInfo.InvariantCulture), 0.743, 0.05, 0.04, 0.03);
        }

        if (cost is not null)
        {
            scene.Text(cost, 0.895, 0.928, 0.03, 0.03);
        }

        return scene;
    }

    // 卡牌闪光页没命中优先级时，F2 按 Python 先重新识别两次、每次等下一帧（utils.py:6037-6071）。
    // 用同一个 task 连续喂同一画面，最多 3 帧，返回最后一帧的点击。
    private static async Task<IReadOnlyList<RelativePoint>> RunFlashAsync(ChaosModeTask task, Scene scene)
    {
        IReadOnlyList<RelativePoint> clicks = [];
        for (var frame = 0; frame < 3; frame++)
        {
            clicks = await RunAsync(task, scene);
            if (clicks.Count > 0 || task.RunState.FlashEffectRetryAttempt == 0)
            {
                break;
            }
        }

        return clicks;
    }

    private static void AssertClickedFlashCard(IReadOnlyList<RelativePoint> clicks)
    {
        var click = Assert.Single(clicks);
        Assert.InRange(click.Y, 0.15, 0.25);
    }

    [Fact]
    public async Task FlashAgainClicksFreeButtonFirst()
    {
        var task = new ChaosModeTask();
        var scene = FlashScene(credit: 999, cost: "100")
            .Feature("flash_again_free_button", 0.85, 0.93, 0.118, 0.084)
            .Feature("flash_again_paid_button", 0.88, 0.93, 0.118, 0.086);

        AssertSingleClick(await RunFlashAsync(task, scene), 0.85, 0.93);
        Assert.NotEqual(default, task.RunState.FlashAgainClickedAt);
    }

    [Fact]
    public async Task FlashAgainPaysWhenCreditIsAboveThreshold()
    {
        var task = new ChaosModeTask();
        var scene = FlashScene(credit: 601, cost: "100")
            .Config("多少信用点以上冥想", 600)
            .Feature("flash_again_paid_button", 0.87, 0.93, 0.118, 0.086);

        AssertSingleClick(await RunFlashAsync(task, scene), 0.87, 0.93);
        Assert.NotEqual(default, task.RunState.FlashAgainClickedAt);
    }

    [Fact]
    public async Task FlashAgainDoesNotPayWhenCreditIsNotAboveThreshold()
    {
        var task = new ChaosModeTask();
        var scene = FlashScene(credit: 600, cost: "100")
            .Config("多少信用点以上冥想", 600)
            .Feature("flash_again_paid_button", 0.87, 0.93, 0.118, 0.086);

        // 不再闪光，回到老逻辑随机选一张闪光卡。
        AssertClickedFlashCard(await RunFlashAsync(task, scene));
        Assert.Equal(default, task.RunState.FlashAgainClickedAt);
    }

    [Fact]
    public async Task FlashAgainDoesNotPayWhenCreditIsBelowCost()
    {
        var scene = FlashScene(credit: 601, cost: "1000")
            .Config("多少信用点以上冥想", 100)
            .Feature("flash_again_paid_button", 0.87, 0.93, 0.118, 0.086);

        AssertClickedFlashCard(await RunFlashAsync(new ChaosModeTask(), scene));
    }

    [Fact]
    public async Task FlashAgainUsesDefaultThresholdOf300()
    {
        var scene = FlashScene(credit: 300, cost: "100")
            .Feature("flash_again_paid_button", 0.87, 0.93, 0.118, 0.086);

        AssertClickedFlashCard(await RunFlashAsync(new ChaosModeTask(), scene));

        var richer = FlashScene(credit: 301)
            .Feature("flash_again_paid_button", 0.87, 0.93, 0.118, 0.086);
        // 读不到花费时不按花费拦（Python cost=None）。
        AssertSingleClick(await RunFlashAsync(new ChaosModeTask(), richer), 0.87, 0.93);
    }

    [Fact]
    public async Task FlashAgainNonIntegerThresholdFallsBackTo300()
    {
        // Python int(threshold) 失败时按 300。
        var poor = FlashScene(credit: 300)
            .Config("多少信用点以上冥想", "abc")
            .Feature("flash_again_paid_button", 0.87, 0.93, 0.118, 0.086);
        AssertClickedFlashCard(await RunFlashAsync(new ChaosModeTask(), poor));

        var rich = FlashScene(credit: 301)
            .Config("多少信用点以上冥想", "abc")
            .Feature("flash_again_paid_button", 0.87, 0.93, 0.118, 0.086);
        AssertSingleClick(await RunFlashAsync(new ChaosModeTask(), rich), 0.87, 0.93);
    }

    [Fact]
    public async Task FlashAgainWithoutButtonsKeepsTheRandomPick()
    {
        AssertClickedFlashCard(await RunFlashAsync(new ChaosModeTask(), FlashScene(credit: 999)));
    }

    [Fact]
    public async Task PickingAFlashCardEndsTheFlashAgainConfirmWindow()
    {
        // 选定闪光卡后不再等再次闪光的确认弹窗：之后单独出现的同款橙色确认不再被这条路由点击。
        var task = new ChaosModeTask();
        task.RunState.FlashAgainClickedAt = DateTimeOffset.Now;

        AssertClickedFlashCard(await RunFlashAsync(task, FlashScene(credit: 999)));
        Assert.Equal(default, task.RunState.FlashAgainClickedAt);
        Assert.Empty(await RunAsync(task, FlashAgainConfirmScene()));
    }

    [Fact]
    public async Task FlashAgainIsNotTriedWhenAPriorityCardMatches()
    {
        var scene = FlashScene(credit: 999)
            .Config("闪光优先级", new[] { "第二张描述关键字" })
            .Feature("flash_again_free_button", 0.85, 0.93, 0.118, 0.084);

        var click = Assert.Single(await RunAsync(new ChaosModeTask(), scene));
        Assert.InRange(click.X, 0.443, 0.449);
        Assert.InRange(click.Y, 0.178, 0.185);
    }

    // ── 再次闪光确认弹窗（Python test_flash_again_confirm_template_click + 有意差异 3）──

    private static Scene FlashAgainConfirmScene()
        => new Scene().Feature("flash_again_confirm", 0.666, 0.632, 0.31, 0.1);

    [Fact]
    public async Task FlashAgainConfirmClicksTemplateRightAfterFlashAgain()
    {
        var task = new ChaosModeTask();
        task.RunState.FlashAgainClickedAt = DateTimeOffset.Now;

        AssertSingleClick(await RunAsync(task, FlashAgainConfirmScene()), 0.666, 0.632);
        Assert.Equal(default, task.RunState.FlashAgainClickedAt);
    }

    [Fact]
    public async Task FlashAgainConfirmAcceptsTheDialogText()
    {
        var scene = FlashAgainConfirmScene().Text("确定要消耗信用点更新闪光效果吗？", 0.5, 0.45, 0.4, 0.04);

        AssertSingleClick(await RunAsync(new ChaosModeTask(), scene), 0.666, 0.632);
    }

    [Fact]
    public async Task FlashAgainConfirmTemplateAloneIsNotClicked()
    {
        var task = new ChaosModeTask();
        task.RunState.FlashAgainClickedAt = DateTimeOffset.Now - TimeSpan.FromMinutes(1);

        Assert.Empty(await RunAsync(task, FlashAgainConfirmScene()));
    }

    [Fact]
    public async Task FlashAgainConfirmDoesNotStealTheRefineEquipmentDialog()
    {
        var scene = FlashAgainConfirmScene().Text("以信用点接收", 0.598, 0.635, 0.12, 0.04);

        AssertSingleClick(await RunAsync(new ChaosModeTask(), scene), 0.598, 0.635);
    }

    [Fact]
    public async Task PaidFlashAgainThenConfirmDialog()
    {
        var task = new ChaosModeTask();
        var flash = FlashScene(credit: 999, cost: "100")
            .Feature("flash_again_paid_button", 0.87, 0.93, 0.118, 0.086);

        AssertSingleClick(await RunFlashAsync(task, flash), 0.87, 0.93);
        AssertSingleClick(await RunAsync(task, FlashAgainConfirmScene()), 0.666, 0.632);
        Assert.Equal(default, task.RunState.FlashAgainClickedAt);
    }

    // ── 营地页的派遣支援入口（Python TestRestDispatchSupport）────────────

    [Fact]
    public async Task CampDispatchEntryIsClickedAfterRestShopLogic()
    {
        var scene = new Scene().Text("派遣支援", 0.86, 0.93, 0.12, 0.04);

        AssertSingleClick(await RunAsync(new ChaosModeTask(), scene), 0.86, 0.93);
    }

    [Fact]
    public async Task CampDispatchEntryFallsBackToTemplate()
    {
        var scene = new Scene().Feature("dispatch_support_entry", 0.886, 0.93, 0.17, 0.04);

        AssertSingleClick(await RunAsync(new ChaosModeTask(), scene), 0.886, 0.93);
    }

    [Fact]
    public async Task OldCampPageWithoutDispatchDoesNothing()
    {
        Assert.Empty(await RunAsync(new ChaosModeTask(), new Scene()));
    }

    [Fact]
    public async Task CampDescriptionMentioningDispatchIsNotClicked()
    {
        // OCR 说明句中心 x 也 ≥ 0.7，但不是右下角按钮，不能被当成「派遣支援」文字点掉。
        var scene = new Scene().Text("请选择要在派遣支援所采取的1个行动。", 0.823, 0.77, 0.29, 0.04);

        Assert.Empty(await RunAsync(new ChaosModeTask(), scene));
    }

    [Fact]
    public async Task CampRestComesBeforeTheDispatchEntry()
    {
        var scene = new Scene()
            .Feature("rest", 0.30, 0.68, 0.05, 0.08)
            .Text("免费", 0.25, 0.75, 0.05, 0.03)
            .Text("派遣支援", 0.86, 0.93, 0.12, 0.04);

        AssertSingleClick(await RunAsync(new ChaosModeTask(), scene), 0.30, 0.68);
    }

    [Fact]
    public async Task CampDispatchEntryIsClickedWhenRestIsUsedUp()
    {
        // 有 rest 图标但没有「免费」：休息处理器没事可做返回 false，回落到派遣支援入口。
        var scene = new Scene()
            .Feature("rest", 0.30, 0.68, 0.05, 0.08)
            .Text("派遣支援", 0.86, 0.93, 0.12, 0.04);

        AssertSingleClick(await RunAsync(new ChaosModeTask(), scene), 0.86, 0.93);
    }

    // ── 配置与注册（Python TestImmortalConfigAndRegistration）────────────

    [Fact]
    public void ImmortalSeasonConfigMatchesPythonDefaults()
    {
        var season = ChaosModeConfigSchema.Instance.Options.Single(option =>
            option.Key == ChaosModeConfigSchema.SeasonSelectorKey);
        Assert.Contains(ChaosModeConfigSchema.ImmortalHypothesisSeason, season.Choices!);
        Assert.Equal("不朽的假说", ChaosModeConfigSchema.ImmortalHypothesisSeason);

        Assert.Equal(
            [ChaosModeConfigSchema.EquipmentGroupName, ChaosModeConfigSchema.ImmortalHypothesisGroupName],
            ChaosModeConfigSchema.SeasonContextGroupNames(ChaosModeConfigSchema.ImmortalHypothesisSeason));

        var group = ChaosModeConfigSchema.Instance.Groups.Single(group =>
            group.DisplayName == ChaosModeConfigSchema.ImmortalHypothesisGroupName);
        Assert.Equal(["采集行动选项", "派遣支援选项"], group.Options.Select(option => option.Key));
        Assert.All(group.Options, option =>
        {
            Assert.Equal(TaskConfigValueKind.Text, option.Kind);
            Assert.Equal(string.Empty, option.DefaultValue);
            Assert.False(string.IsNullOrWhiteSpace(option.Description));
        });

        var reader = new TaskConfigReader(ChaosModeConfigSchema.Instance);
        Assert.Empty(ChaosModeTask.ReadImmortalKeywords(reader, ChaosModeConfigSchema.GatherActionOptionsKey));
        Assert.Empty(ChaosModeTask.ReadImmortalKeywords(reader, ChaosModeConfigSchema.DispatchSupportOptionsKey));
    }

    [Fact]
    public void ImmortalRoutesRunBeforeGenericConfirmInPythonOrder()
    {
        var priorities = ChaosModeTask.GetFrameRoutePriorities()
            .ToDictionary(route => route.Id, route => route.Priority, StringComparer.Ordinal);
        string[] pythonOrder =
        [
            "immortal-recipe-collect",
            "gather-action",
            "special-marker-event",
            "keep-material-event",
            "dispatch-support",
            "flash-again-confirm"
        ];

        var ordered = pythonOrder.Select(id => priorities[id]).ToArray();
        Assert.Equal(ordered.OrderBy(value => value), ordered);
        Assert.All(ordered, priority =>
        {
            Assert.True(priority > priorities["close-page"]);
            Assert.True(priority < priorities["refine-equipment-credit"]);
            Assert.True(priority < priorities["shared-confirmation"]);
            Assert.True(priority < priorities["confirm"]);
            // 11–13 留给其他批次（12 = 卡住兜底）。
            Assert.False(priority is >= 11 and <= 13);
        });

        // 只有收藏料理（只认「请收藏…料理」标题）排在路线选择之前，其余与 Python 一样在它之后。
        Assert.All(ordered.Skip(1), priority => Assert.True(priority > priorities["route-selection"]));
        Assert.True(priorities["special-marker-event"] > priorities["route-selection"]);

        // Python handle_rest 末尾的派遣支援入口：休息之后、关闭按钮之前。
        Assert.True(priorities["camp-dispatch-support"] > priorities["rest"]);
        Assert.True(priorities["camp-dispatch-support"] < priorities["close-button"]);
    }

    [Fact]
    public void ImmortalStateResetsLikePythonAttributes()
    {
        var state = new ChaosRunState();
        var clickedAt = DateTimeOffset.Now;
        state.SpecialMarkerClickedAt = clickedAt;
        state.FlashAgainClickedAt = clickedAt;
        state.IncrementDispatchResearchClicks(1);

        state.ResetLayer();
        Assert.Equal(clickedAt, state.SpecialMarkerClickedAt);
        Assert.Equal(default, state.FlashAgainClickedAt);
        Assert.Equal([0, 0, 0], state.DispatchResearchClicks);

        state.FlashAgainClickedAt = clickedAt;
        state.ResetMission();
        Assert.Equal(clickedAt, state.SpecialMarkerClickedAt);
        Assert.Equal(default, state.FlashAgainClickedAt);
    }

    // ── 测试工具 ────────────────────────────────────────────────────────

    private static void AssertSingleClick(IReadOnlyList<RelativePoint> clicks, double x, double y)
    {
        var click = Assert.Single(clicks);
        Assert.InRange(click.X, x - 0.003, x + 0.003);
        Assert.InRange(click.Y, y - 0.003, y + 0.003);
    }

    private static async Task<IReadOnlyList<RelativePoint>> RunAsync(
        ChaosModeTask task,
        Scene scene,
        IFeatureMatcher? matcher = null)
    {
        var input = new RecordingInputSink();
        var ocr = new OcrFrameResult(
            string.Join(" ", scene.Lines.Select(line => line.Text)),
            0.99,
            scene.Lines.ToArray());
        var context = new TaskContext(
            "immortal-hypothesis-test",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            new IncrementingFrameSource(scene.Frame),
            input,
            taskConfig: scene.Values,
            ocr: new StaticOcrProvider(ocr),
            taskConfigSchema: ChaosModeConfigSchema.Instance,
            featureMatcher: matcher ?? new RecordingFeatureMatcher(scene.Features));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await task.RunOnceAsync(context, cancellation.Token);
        return input.Clicks;
    }

    private sealed class Scene
    {
        public List<OcrTextLine> Lines { get; } = [];

        public Dictionary<string, List<FeatureBox>> Features { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, object> Values { get; } = new(StringComparer.Ordinal)
        {
            [ChaosModeConfigSchema.StableSettleDelayKey] = 200
        };

        public BgraFrame Frame { get; } = CreateFrame();

        public Scene Text(string text, double centerX, double centerY, double width = 0.1, double height = 0.04)
        {
            AddText(text, centerX, centerY, width, height);
            return this;
        }

        public OcrTextLine AddText(string text, double centerX, double centerY, double width = 0.1, double height = 0.04)
        {
            var line = new OcrTextLine(
                text,
                0.99,
                new OcrTextRegion(
                    (int)Math.Round((centerX - (width / 2)) * FrameWidth),
                    (int)Math.Round((centerY - (height / 2)) * FrameHeight),
                    (int)Math.Round(width * FrameWidth),
                    (int)Math.Round(height * FrameHeight)));
            Lines.Add(line);
            return line;
        }

        public Scene Line(string text, int x, int y, int width, int height)
        {
            Lines.Add(new OcrTextLine(text, 0.99, new OcrTextRegion(x, y, width, height)));
            return this;
        }

        public void RemoveText(string text)
            => Lines.RemoveAll(line => string.Equals(line.Text, text, StringComparison.Ordinal));

        public Scene Feature(
            string name,
            double centerX,
            double centerY,
            double width,
            double height,
            double confidence = 0.95)
            => RawFeature(
                name,
                (int)Math.Round((centerX - (width / 2)) * FrameWidth),
                (int)Math.Round((centerY - (height / 2)) * FrameHeight),
                (int)Math.Round(width * FrameWidth),
                (int)Math.Round(height * FrameHeight),
                confidence);

        public Scene RawFeature(string name, int x, int y, int width, int height, double confidence)
        {
            if (!Features.TryGetValue(name, out var boxes))
            {
                boxes = [];
                Features[name] = boxes;
            }

            boxes.Add(new FeatureBox(name, x, y, width, height, confidence));
            return this;
        }

        public Scene Config(string key, object value)
        {
            Values[key] = value;
            return this;
        }

        /// <summary>按钮左侧涂成灰色，IsButtonActive 判定为未激活（对应 Python mock is_button_active=False）。</summary>
        public void PaintInactive(OcrTextLine line)
        {
            var left = Math.Max(0, line.Region.X - line.Region.Width);
            for (var row = line.Region.Y; row < line.Region.Y + line.Region.Height && row < Frame.Height; row++)
            {
                for (var column = left; column < line.Region.X && column < Frame.Width; column++)
                {
                    var offset = (row * Frame.Stride) + (column * 4);
                    Frame.Pixels[offset] = 150;
                    Frame.Pixels[offset + 1] = 150;
                    Frame.Pixels[offset + 2] = 150;
                }
            }
        }
    }

    private static BgraFrame CreateFrame()
    {
        var pixels = new byte[FrameWidth * FrameHeight * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index + 3] = 255;
        }

        return new BgraFrame(FrameWidth, FrameHeight, pixels);
    }

    /// <summary>每次取帧都给新的序号（跨上下文递增），时间戳取当前时间。</summary>
    private sealed class IncrementingFrameSource(BgraFrame frame) : IFrameSource
    {
        private static long _sequence = 50_000;

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease>(Next());

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease>(Next());

        private TestFrameLease Next() => new(frame, Interlocked.Increment(ref _sequence));
    }

    private sealed class TestFrameLease(BgraFrame frame, long sequence) : FrameLease(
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

    private sealed class RecordingFeatureMatcher(
        IReadOnlyDictionary<string, List<FeatureBox>> boxes) : IFeatureMatcher
    {
        private readonly List<(string Name, FeatureSearchRegion? Region, double? Threshold)> _calls = [];

        public IReadOnlyList<(string Name, FeatureSearchRegion? Region, double? Threshold)> CallsFor(
            params string[] names)
        {
            lock (_calls)
            {
                return _calls.Where(call => names.Contains(call.Name, StringComparer.Ordinal)).ToArray();
            }
        }

        public IReadOnlyList<FeatureBox> Find(
            BgraFrame frame,
            string featureName,
            FeatureSearchRegion? region = null,
            double? threshold = null)
        {
            lock (_calls)
            {
                _calls.Add((featureName, region, threshold));
            }

            return boxes.TryGetValue(featureName, out var matches) ? matches : [];
        }
    }

    private sealed class RecordingInputSink : IInputSink
    {
        private readonly List<RelativePoint> _clicks = [];

        public IReadOnlyList<RelativePoint> Clicks
        {
            get
            {
                lock (_clicks)
                {
                    return _clicks.ToArray();
                }
            }
        }

        public ValueTask ClickAsync(RelativePoint point, CancellationToken cancellationToken = default)
        {
            lock (_clicks)
            {
                _clicks.Add(point);
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask SwipeAsync(
            RelativePoint from,
            RelativePoint to,
            TimeSpan duration,
            CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask KeyAsync(InputKey key, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask TextAsync(string text, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }
}
