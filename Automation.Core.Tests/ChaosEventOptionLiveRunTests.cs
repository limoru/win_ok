using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks;
using Kes.Tasks.Configuration;
using Xunit;
using static Automation.Core.Tests.W2Scene;

namespace Automation.Core.Tests;

/// <summary>
/// 批次 W2：事件选项的两个实机问题。
/// 1. 2026-12-28 23:28：「获得装备[森林回声]」的选项被「拉黑任务」（压力）过滤，装备优先级选不到「森林回声」。
/// 批次 W5（用户 2026-12-29 更正）：只有获得的东西是刷取需要的（装备优先级 / 奖励页卡牌列表 / 闪光优先级）才无视拉黑。
/// 2. 2026-12-29 00:07：「询问情况」类选项点了 2 次（选中+确认）后回到同一选项页，从此不再点任何选项（死锁）。
/// </summary>
public sealed class ChaosEventOptionLiveRunTests
{
    private const double LeftX = 0.25;
    private const double MiddleX = 0.50;
    private const double RightX = 0.75;
    private const double OptionY = 0.95;

    // 实机 23:28 的三个选项（「帶走」是繁体字形，OCR 原样）。
    private const string SearchNest = "翻找巢穴己方压力减少6，信用点增加80";
    private const string TakeOrb = "帶走球体获得装备[森林回声]，己方压力增加5";
    // 简中服的 OCR 结果会把 GB2312 以外的繁体字形换回简体（ChaosOcrGlyphs），日志里是「带走」。
    private static readonly string TakeOrbAsRead = ChaosOcrGlyphs.ToSimplified(TakeOrb);
    private const string BreakOrb = "打碎球体赋予1张随机卡牌瑟克洛斯闪光，强制获得咒术卡牌[污染征兆]";

    // 实机 00:07 的三个选项。
    private const string Inquire = "向森林代行者询问情况确认信息[污染的枷锁]";
    private const string LiftShackle = "捞起枷锁赋予1张随机卡牌瑟克洛斯闪光，己方压力增加5";
    private const string Persuade = "劝森林代行者放弃枷锁随机获得稀有~传说装备";

    private static readonly string[] LiveBlacklist = ["压力", "最大生命值减少", "信用点减少", "转换", "重复"];

    // =====================================================================
    // 1. 被拉黑的选项：只有获得的东西是刷取需要的才无视拉黑（批次 W5 按用户 2026-12-29 更正改写）
    // =====================================================================

    private static readonly string[] NoPriority = [];

    [Theory]
    [InlineData(TakeOrb, "森林回声", "森林回声")]
    [InlineData("接受恩宠获得装备[树液燃料火焰喷射器]", "树液燃料火焰喷射器", "树液燃料火焰喷射器")]
    [InlineData("接受恩寵獲得裝備[樹液燃料火焰噴射器]", "樹液燃料火焰噴射器", "樹液燃料火焰噴射器")]
    [InlineData("帶走球体获得装备[森林回声，己方压力增加5", "森林回声", "森林回声")] // OCR 丢了右括号
    [InlineData("获得森林回声装备，己方压力增加5", "森林回声", "森林回声")] // 没有方括号：按装备优先级关键词匹配
    public void EquipmentInTheEquipmentPriorityIsNeeded(string description, string keyword, string name)
    {
        var need = ChaosEventOptionRules.FindFarmingNeed(description, [keyword], NoPriority, NoPriority);
        Assert.NotNull(need);
        Assert.Equal(EventOptionNeedKind.Equipment, need.Kind);
        Assert.Equal(name, need.Name);
        Assert.Equal($"装备「{name}」", need.Describe());
    }

    [Theory]
    [InlineData(TakeOrb)]
    [InlineData("接受恩宠获得装备[树液燃料火焰喷射器]")]
    public void EquipmentOutsideTheEquipmentPriorityIsNotNeeded(string description)
        => Assert.Null(ChaosEventOptionRules.FindFarmingNeed(description, ["异象石碑", "蚀化臂铠"], NoPriority, NoPriority));

    [Theory]
    [InlineData(Persuade)]
    [InlineData("[巧手]取出紧握的装备滚动骰子6成功时，随机获得稀有~传说装备，信用点增加40")]
    [InlineData("隨機獲得稀有~傳說裝備")]
    public void RandomEquipmentWithoutANameIsNeverNeeded(string description)
        // 装备优先级里即使有能和描述对上的词（「传说装备」「稀有」），没有具体装备名也不算需要。
        => Assert.Null(ChaosEventOptionRules.FindFarmingNeed(
            description,
            ["传说装备", "稀有", "傳說裝備"],
            NoPriority,
            NoPriority));

    [Theory]
    [InlineData("获得卡牌[夺取的果实]，强制获得咒术卡牌[污染征兆]", new[] { "夺取的果实" })]
    [InlineData("清除果实获得卡牌[夺取的果实]", new[] { "夺取的果实" })]
    [InlineData("获得卡牌[夺取的果实", new[] { "夺取的果实" })] // OCR 丢了右括号
    [InlineData("强制获得咒术卡牌[污染征兆]", new string[0])] // 咒术卡本身不算获得的东西
    [InlineData("強制獲得咒術卡牌[污染徵兆]", new string[0])]
    [InlineData(BreakOrb, new string[0])]
    [InlineData("获得咒术卡牌", new string[0])]
    [InlineData("舍弃世俗将选中的普通卡牌转换为卡牌[进化外壳]", new string[0])]
    public void GainedCardNamesSkipTheForcedCurseCard(string description, string[] expected)
        => Assert.Equal(expected, ChaosEventOptionRules.GainedCardNames(description));

    [Fact]
    public void CardInTheRewardPageListIsNeededButTheCurseCardItselfIsNot()
    {
        const string fruit = "获得卡牌[夺取的果实]，强制获得咒术卡牌[污染征兆]";
        var need = ChaosEventOptionRules.FindFarmingNeed(fruit, NoPriority, ["夺取的果实"], NoPriority);
        Assert.NotNull(need);
        Assert.Equal(EventOptionNeedKind.Card, need.Kind);
        Assert.Equal("卡牌「夺取的果实」", need.Describe());

        // 奖励页卡牌列表里有咒术卡的名字也不算：它是被强制塞进来的，不是获得的东西。
        Assert.Null(ChaosEventOptionRules.FindFarmingNeed(fruit, NoPriority, ["污染征兆"], NoPriority));
        Assert.Null(ChaosEventOptionRules.FindFarmingNeed("强制获得咒术卡牌[污染征兆]", NoPriority, ["污染征兆"], NoPriority));
        Assert.Null(ChaosEventOptionRules.FindFarmingNeed(fruit, NoPriority, NoPriority, NoPriority));
    }

    [Fact]
    public void FlashIsNeededOnlyWhenTheOptionTextHitsTheFlashPriority()
    {
        // 默认的闪光优先级（闪光效果描述）对不上事件选项文字：照常拉黑。
        Assert.Null(ChaosEventOptionRules.FindFarmingNeed(LiftShackle, NoPriority, NoPriority, ["剑雨感应：生成2张极光剑"]));
        Assert.Null(ChaosEventOptionRules.FindFarmingNeed(BreakOrb, NoPriority, ["污染征兆"], ["剑雨感应：生成2张极光剑"]));

        var need = ChaosEventOptionRules.FindFarmingNeed(LiftShackle, NoPriority, NoPriority, ["瑟克洛斯 闪光"]);
        Assert.NotNull(need);
        Assert.Equal(EventOptionNeedKind.Flash, need.Kind);
        Assert.Equal("闪光「瑟克洛斯闪光」", need.Describe());

        // 不是「赋予…闪光」的选项（选择1张卡牌闪光）即使文字对上也不算。
        Assert.Null(ChaosEventOptionRules.FindFarmingNeed("讨伐恶灵发生战斗，选择1张卡牌闪光，己方压力减少3", NoPriority, NoPriority, ["卡牌闪光"]));
    }

    [Theory]
    [InlineData(SearchNest)]
    [InlineData("失去装备[森林回声]")]
    [InlineData("获得信用点，装备栏扩充")] // 「获得」和「装备」不在同一分句
    [InlineData("复制一张卡牌[夺取的果实]")]
    [InlineData("")]
    [InlineData(null)]
    public void OptionsThatGainNothingAreNeverNeeded(string? description)
        => Assert.Null(ChaosEventOptionRules.FindFarmingNeed(
            description,
            ["森林回声", "装备栏"],
            ["夺取的果实"],
            ["卡牌"]));

    [Fact]
    public async Task LiveRun2328NeededEquipmentIgnoresTheBlacklistAndWinsByEquipmentPriority()
    {
        // 23:28：拉黑「压力」把「帶走球体获得装备[森林回声]，己方压力增加5」过滤掉，只剩「打碎球体…」被随机选中；
        // 「装备3号位优先级 = 森林回声」没起作用。森林回声是刷取需要的 → 无视拉黑，装备优先级选它。
        var result = await new EventScene()
            .Option(LeftX, SearchNest)
            .Option(MiddleX, TakeOrb)
            .Option(RightX, BreakOrb)
            .RunAsync(
                config: Config(("拉黑任务", LiveBlacklist), ("装备3号位优先级", new[] { "森林回声" })),
                random: new W2FixedRandom(1));

        AssertOptionClicked(result.Input, MiddleX);
        Assert.Contains(result.Logs, log => log.Contains("过滤前3个，过滤后2个", StringComparison.Ordinal));
        Assert.Contains(result.Logs, log => log.Contains($"已拉黑: 描述: {SearchNest}", StringComparison.Ordinal));
        Assert.Contains(result.Logs, log => log.Contains($"无视拉黑（刷取需要：装备「森林回声」）: 描述: {TakeOrbAsRead}", StringComparison.Ordinal));
        Assert.Contains(result.Logs, log => log.Contains("其中1个获得的东西是刷取需要的，无视拉黑", StringComparison.Ordinal));
        Assert.Contains(result.Logs, log => log.Contains("优先选择「森林回声」", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveRun2328EquipmentNotInAnyPriorityIsStillBlacklisted()
    {
        // 森林回声不在任何装备优先级里：照常被「压力」拉黑，不选它（只剩「打碎球体…」）。
        var result = await new EventScene()
            .Option(LeftX, SearchNest)
            .Option(MiddleX, TakeOrb)
            .Option(RightX, BreakOrb)
            .RunAsync(
                config: Config(("拉黑任务", LiveBlacklist), ("装备3号位优先级", new[] { "异象石碑" })),
                random: new W2FixedRandom(0));

        AssertOptionClicked(result.Input, RightX);
        Assert.Contains(result.Logs, log => log.Contains("过滤前3个，过滤后1个", StringComparison.Ordinal));
        Assert.Contains(result.Logs, log => log.Contains($"已拉黑: 描述: {TakeOrbAsRead}", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Logs, log => log.Contains("无视拉黑", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DefaultCurseBlacklistStillFiltersAForcedCurseCardWhenNothingIsNeeded()
    {
        // 默认拉黑词「咒术卡牌」仍然过滤「打碎球体赋予…闪光，强制获得咒术卡牌[污染征兆]」：
        // 闪光没命中闪光优先级，咒术卡本身也不算获得的东西（奖励页卡牌列表里写了它也一样）。
        var result = await new EventScene()
            .Option(LeftX, "获得信用点")
            .Option(MiddleX, BreakOrb)
            .RunAsync(
                config: Config(
                    ("拉黑任务", new[] { "咒术卡牌", "压力" }),
                    (ChaosModeConfigSchema.RewardPageCardListKey, new[] { "污染征兆" }),
                    ("闪光优先级", new[] { "剑雨感应：生成2张极光剑" })),
                random: new W2FixedRandom(1));

        AssertOptionClicked(result.Input, LeftX);
        Assert.Contains(result.Logs, log => log.Contains($"已拉黑: 描述: {BreakOrb}", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Logs, log => log.Contains("无视拉黑", StringComparison.Ordinal));
    }

    private const string FruitOption = "清除果实获得卡牌[夺取的果实]，强制获得咒术卡牌[污染征兆]";

    [Fact]
    public async Task NeededCardIgnoresTheCurseBlacklistAndIsChosenBeforeTaskPriority()
    {
        // 「获得卡牌[夺取的果实]，强制获得咒术卡牌[污染征兆]」：奖励页卡牌列表含「夺取的果实」→ 无视「咒术卡牌」拉黑，
        // 并且排在任务优先级之前选它（任务优先级命中的是另一个选项）。
        var result = await new EventScene()
            .Option(LeftX, "信用点增加80")
            .Option(MiddleX, FruitOption)
            .RunAsync(config: Config(
                ("拉黑任务", new[] { "咒术卡牌", "压力" }),
                (ChaosModeConfigSchema.RewardPageCardListKey, new[] { "剑雨", "夺取的果实" }),
                ("任务优先级", new[] { "信用点增加" })));

        AssertOptionClicked(result.Input, MiddleX);
        Assert.Contains(result.Logs, log => log.Contains($"无视拉黑（刷取需要：卡牌「夺取的果实」）: 描述: {FruitOption}", StringComparison.Ordinal));
        Assert.Contains(result.Logs, log => log.Contains("按奖励页卡牌列表「夺取的果实」选择", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Logs, log => log.Contains("优先选择「信用点增加」", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CardNotInTheRewardPageListIsBlacklistedByTheCurseCard()
    {
        var result = await new EventScene()
            .Option(LeftX, "信用点增加80")
            .Option(MiddleX, FruitOption)
            .RunAsync(
                config: Config(
                    ("拉黑任务", new[] { "咒术卡牌", "压力" }),
                    (ChaosModeConfigSchema.RewardPageCardListKey, new[] { "剑雨" })),
                random: new W2FixedRandom(1));

        AssertOptionClicked(result.Input, LeftX);
        Assert.Contains(result.Logs, log => log.Contains($"已拉黑: 描述: {FruitOption}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CurseCardNameInTheRewardPageListDoesNotCount()
    {
        // 奖励页卡牌列表里只有咒术卡「污染征兆」：它是被强制塞进来的，不算刷取需要 → 照常拉黑。
        var result = await new EventScene()
            .Option(LeftX, "信用点增加80")
            .Option(MiddleX, FruitOption)
            .RunAsync(
                config: Config(
                    ("拉黑任务", new[] { "咒术卡牌" }),
                    (ChaosModeConfigSchema.RewardPageCardListKey, new[] { "污染征兆" })),
                random: new W2FixedRandom(1));

        AssertOptionClicked(result.Input, LeftX);
        Assert.Contains(result.Logs, log => log.Contains($"已拉黑: 描述: {FruitOption}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RandomEquipmentIsBlacklistedEvenWhenAnEquipmentKeywordWouldMatchIt()
    {
        const string randomGear = "[巧手]取出紧握的装备滚动骰子6成功时，随机获得稀有~传说装备，己方压力增加5";
        var result = await new EventScene()
            .Option(LeftX, "获得信用点")
            .Option(MiddleX, randomGear)
            .RunAsync(
                config: Config(("拉黑任务", LiveBlacklist), ("装备1号位优先级", new[] { "传说装备" })),
                random: new W2FixedRandom(1));

        AssertOptionClicked(result.Input, LeftX);
        Assert.Contains(result.Logs, log => log.Contains($"已拉黑: 描述: {randomGear}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EquipmentPriorityStillComesBeforeANeededCard()
    {
        // 插入的一步排在装备优先级之后：装备优先级命中另一个选项时选装备。
        var result = await new EventScene()
            .Option(LeftX, "获得拷问工具箱")
            .Option(MiddleX, FruitOption)
            .RunAsync(config: Config(
                ("拉黑任务", new[] { "咒术卡牌" }),
                (ChaosModeConfigSchema.RewardPageCardListKey, new[] { "夺取的果实" }),
                ("装备2号位优先级", new[] { "拷问工具箱" })));

        AssertOptionClicked(result.Input, LeftX);
        Assert.Contains(result.Logs, log => log.Contains("优先选择「拷问工具箱」", StringComparison.Ordinal));
        Assert.Contains(result.Logs, log => log.Contains("无视拉黑（刷取需要：卡牌「夺取的果实」）", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NeededFlashIsChosenInFlashPriorityOrder()
    {
        // 闪光优先级命中「赋予…闪光」选项（一般不会命中）：无视「压力」拉黑并选它。
        var result = await new EventScene()
            .Option(LeftX, "信用点增加80")
            .Option(MiddleX, LiftShackle)
            .RunAsync(config: Config(
                ("拉黑任务", LiveBlacklist),
                ("闪光优先级", new[] { "瑟克洛斯闪光" }),
                ("任务优先级", new[] { "信用点增加" })));

        AssertOptionClicked(result.Input, MiddleX);
        Assert.Contains(result.Logs, log => log.Contains("按闪光优先级「瑟克洛斯闪光」选择", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TaskPriorityOfAnotherOptionStillWinsWhenNothingIsExempted()
    {
        // 没有无视拉黑的选项时顺序不变：被拉黑的选项不参与，任务优先级命中别的选项就选别的。
        var result = await new EventScene()
            .Option(LeftX, "复制一张卡牌")
            .Option(MiddleX, TakeOrb)
            .RunAsync(config: Config(("拉黑任务", LiveBlacklist), ("任务优先级", new[] { "复制" })));

        AssertOptionClicked(result.Input, LeftX);
    }

    [Fact]
    public void SplittingTheEquipmentAndTaskPriorityChainDoesNotChangeTheResult()
    {
        // 原来「装备优先级 + 任务优先级」拼成一个列表找；现在拆成两步（中间插入无视拉黑的卡牌/闪光一步）。
        // FindByPriority 按关键词顺序找，所以拆开后（中间那一步没选时）结果和拼接完全一样：穷举小字母表的组合验证。
        var alphabet = new[] { "甲", "乙", "丙", "丁" };
        var random = new Random(20261229);
        for (var round = 0; round < 2000; round++)
        {
            var descriptions = Enumerable.Range(0, random.Next(1, 4))
                .Select(_ => string.Concat(Enumerable.Range(0, random.Next(1, 5)).Select(_ => alphabet[random.Next(alphabet.Length)])))
                .ToArray();
            string[] Keywords() => Enumerable.Range(0, random.Next(0, 4))
                .Select(_ => random.Next(6) == 0 ? " " : string.Concat(Enumerable.Range(0, random.Next(1, 3)).Select(_ => alphabet[random.Next(alphabet.Length)])))
                .ToArray();
            var equipment = Keywords();
            var task = Keywords();

            var joined = ChaosEventOptionRules.FindByPriority(descriptions, equipment.Concat(task), out var joinedKeyword);
            var split = ChaosEventOptionRules.FindByPriority(descriptions, equipment, out var splitKeyword);
            if (split < 0)
            {
                split = ChaosEventOptionRules.FindByPriority(descriptions, task, out splitKeyword);
            }

            Assert.Equal(joined, split);
            Assert.Equal(joinedKeyword, splitKeyword);
        }
    }

    [Fact]
    public void NeededCardOrFlashOptionFollowsTheListOrder()
    {
        string[] descriptions =
        [
            "获得卡牌[剑雨]，己方压力增加5",
            "赋予1张随机卡牌瑟克洛斯闪光，己方压力增加5",
            "获得卡牌[夺取的果实]，强制获得咒术卡牌[污染征兆]"
        ];

        // 按奖励页卡牌列表的顺序（不是选项顺序）：「夺取的果实」排在「剑雨」前面就选第 3 个。
        Assert.Equal(2, ChaosEventOptionRules.FindNeededCardOrFlashOption(descriptions, ["夺取的果实", "剑雨"], ["瑟克洛斯"], out var need));
        Assert.Equal("夺取的果实", need!.Name);
        Assert.Equal(0, ChaosEventOptionRules.FindNeededCardOrFlashOption(descriptions, ["剑雨", "夺取的果实"], [], out _));

        // 卡牌都不需要时才看闪光优先级。
        Assert.Equal(1, ChaosEventOptionRules.FindNeededCardOrFlashOption(descriptions, ["污染征兆"], ["瑟克洛斯"], out need));
        Assert.Equal(EventOptionNeedKind.Flash, need!.Kind);
        Assert.Equal(-1, ChaosEventOptionRules.FindNeededCardOrFlashOption(descriptions, ["污染征兆"], [], out need));
        Assert.Null(need);
    }

    [Fact]
    public void BlacklistDescriptionExplainsTheExemption()
    {
        var option = ChaosModeConfigSchema.Instance.Options.Single(item => item.Key == "拉黑任务");
        Assert.Contains("刷取需要的，就无视拉黑", option.Description, StringComparison.Ordinal);
        Assert.Contains("获得装备[森林回声]", option.Description, StringComparison.Ordinal);
        Assert.Contains("获得卡牌[夺取的果实]", option.Description, StringComparison.Ordinal);
        Assert.Contains("强制获得咒术卡牌[污染征兆]", option.Description, StringComparison.Ordinal);
        Assert.Contains("闪光优先级", option.Description, StringComparison.Ordinal);
        Assert.Contains("随机获得稀有~传说装备", option.Description, StringComparison.Ordinal);
    }

    // =====================================================================
    // 2. 点过之后回到同一选项页 → 换一个没试过的选项
    // =====================================================================

    [Fact]
    public async Task LiveRun0007ReturningToTheSameOptionsPagePicksAnUntriedOption()
    {
        var task = new ChaosModeTask();
        task.RunState.EventRandom = new W2FixedRandom(0);
        var config = Config(("拉黑任务", LiveBlacklist));

        // 第 1 帧：随机（固定选第 1 个）选「询问情况」，选中+确认两次点击。
        var first = await LiveRun0007Page().RunAsync(task, config);
        AssertOptionClicked(first.Input, LeftX);

        // 中间页（实机 00:07:05.984 的对话旁白）：没有事件选项。
        var away = await new EventScene().Line("众人问森林代行者，为什么不肯让开。", 0.488, 0.835).RunAsync(task, config);
        Assert.Empty(away.Input.Clicks);
        Assert.True(task.RunState.PendingEventOptionLeftPage);

        // 回到选项文字完全相同的页：「询问情况」记为已试过，在剩下两个里按原规则选。
        // 批次 W5：「捞起枷锁赋予…闪光，己方压力增加5」的闪光没命中闪光优先级，照常被「压力」拉黑，只剩第 3 个。
        var back = await LiveRun0007Page().RunAsync(task, config);
        AssertOptionClicked(back.Input, RightX);
        Assert.Contains(back.Logs, log => log.Contains("又回到了选项文字完全相同的页面，记为已试过", StringComparison.Ordinal));
        Assert.Contains(back.Logs, log => log.Contains("没试过的 2 个选项", StringComparison.Ordinal));
        Assert.Contains(back.Logs, log => log.Contains($"已拉黑: 描述: {LiftShackle}", StringComparison.Ordinal));
        Assert.DoesNotContain(back.Logs, log => log.Contains("不再重复点击", StringComparison.Ordinal));

        // 再离开、再回来：第 3 个也试过了，只剩被拉黑的第 2 个（全部被拉黑时兜底用原列表）。
        await new EventScene().Line("旁白", 0.5, 0.835).RunAsync(task, config);
        var third = await LiveRun0007Page().RunAsync(task, config);
        AssertOptionClicked(third.Input, MiddleX);
        Assert.Contains(third.Logs, log => log.Contains("所有任务均被拉黑，兜底使用原列表", StringComparison.Ordinal));

        // 三个都试过仍回到同一页：记 warning，按原逻辑等待，不再换来换去。
        await new EventScene().Line("旁白", 0.5, 0.835).RunAsync(task, config);
        var exhausted = await LiveRun0007Page().RunAsync(task, config);
        Assert.Empty(exhausted.Input.Clicks);
        Assert.Contains(exhausted.Logs, log => log.Contains("3 个选项都已试过，不再换选项", StringComparison.Ordinal));
        Assert.Contains(exhausted.Logs, log => log.Contains("不再重复点击，等待页面变化", StringComparison.Ordinal));

        // 之后页面一直不变也不再点击。
        var still = await LiveRun0007Page().RunAsync(task, config);
        Assert.Empty(still.Input.Clicks);
    }

    [Fact]
    public async Task ReturnedOptionPageWithAnOcrMissingCharacterStillSwitchesToTheUntriedOption()
    {
        // 临时容错（TODO：有更稳的选项页识别后删除或替换）：
        // 2027-01-02 01:32 实机：点「询问研究员确认信息[补给员的餐食]」后回到同一页，
        // OCR 第二次读成「询问研究员确认信息[补给员的餐]」（漏「食」）；按整页 OCR 全文
        // 签名会被误判成不是同一页而永久等待。改成按选项 key 比较后仍应改选没试过的选项。
        var task = new ChaosModeTask();
        task.RunState.EventRandom = new W2FixedRandom(0);
        var config = Config();

        var first = await new EventScene()
            .Option(LeftX, "询问研究员确认信息[补给员的餐食]")
            .Option(RightX, "帮忙拆解触发事件[拆解支援]")
            .RunAsync(task, config);
        AssertOptionClicked(first.Input, LeftX);

        var away = await new EventScene().Line("旁白", 0.5, 0.835).RunAsync(task, config);
        Assert.Empty(away.Input.Clicks);
        Assert.True(task.RunState.PendingEventOptionLeftPage);

        var back = await new EventScene()
            .Option(LeftX, "询问研究员确认信息[补给员的餐]")
            .Option(RightX, "帮忙拆解触发事件[拆解支援]")
            .RunAsync(task, config);

        AssertOptionClicked(back.Input, RightX);
        Assert.Contains(
            back.Logs,
            log => log.Contains("又回到了选项文字完全相同的页面，记为已试过", StringComparison.Ordinal));
        Assert.Contains(back.Logs, log => log.Contains("没试过的 1 个选项", StringComparison.Ordinal));
        Assert.DoesNotContain(back.Logs, log => log.Contains("不再重复点击", StringComparison.Ordinal));
        Assert.Contains("询问研究员确认信息补", task.RunState.TriedEventOptionKeys);
    }

    [Fact]
    public async Task ReturnedPagePrefersTheUntriedEquipmentOptionByPriority()
    {
        // 回到同一页后在剩余选项里仍按优先级选：装备优先级命中「传说装备」就选它，而不是随机。
        var task = new ChaosModeTask();
        task.RunState.EventRandom = new W2FixedRandom(0);
        var config = Config(("拉黑任务", LiveBlacklist), ("任务优先级", new[] { "询问", "传说装备" }));

        var first = await LiveRun0007Page().RunAsync(task, config);
        AssertOptionClicked(first.Input, LeftX);
        await new EventScene().Line("旁白", 0.5, 0.835).RunAsync(task, config);

        var back = await LiveRun0007Page().RunAsync(task, config);
        AssertOptionClicked(back.Input, RightX);
        Assert.Contains(back.Logs, log => log.Contains("优先选择「传说装备」", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SamePageWithoutLeavingKeepsWaitingAsBefore()
    {
        // 点过之后页面还没切走（没有离开过选项页）：照旧不点第三次，只等页面变化。
        var task = new ChaosModeTask();
        task.RunState.EventRandom = new W2FixedRandom(0);
        var config = Config(("拉黑任务", LiveBlacklist));

        await LiveRun0007Page().RunAsync(task, config);
        var again = await LiveRun0007Page().RunAsync(task, config);

        Assert.Empty(again.Input.Clicks);
        Assert.False(task.RunState.PendingEventOptionLeftPage);
        Assert.Contains(again.Logs, log => log.Contains("等待页面", StringComparison.Ordinal));
        Assert.DoesNotContain(again.Logs, log => log.Contains("记为已试过", StringComparison.Ordinal));
        Assert.Empty(task.RunState.TriedEventOptionKeys);
    }

    [Fact]
    public async Task ReturningToAPageWithDifferentOptionTextsIsANewPage()
    {
        // 离开后回来的选项页文字变了（另一个页面）：不是「回到同一页」，清掉待确认状态按正常流程重新选。
        var task = new ChaosModeTask();
        task.RunState.EventRandom = new W2FixedRandom(0);
        var config = Config(("拉黑任务", LiveBlacklist));

        await LiveRun0007Page().RunAsync(task, config);
        await new EventScene().Line("旁白", 0.5, 0.835).RunAsync(task, config);
        var next = await new EventScene()
            .Option(LeftX, "获得信用点")
            .Option(MiddleX, "恢复生命值")
            .RunAsync(task, config);

        AssertOptionClicked(next.Input, LeftX);
        Assert.Empty(task.RunState.TriedEventOptionKeys);
        Assert.DoesNotContain(next.Logs, log => log.Contains("记为已试过", StringComparison.Ordinal));
    }

    [Fact]
    public void TriedOptionsAreClearedByMissionAndLayerResets()
    {
        var state = new ChaosRunState();
        state.TriedEventOptionKeys.Add("向森林代行者询问情况");
        state.TriedEventOptionPageSignature = "sig";
        state.PendingEventOptionLeftPage = true;
        state.ResetLayer();
        Assert.Empty(state.TriedEventOptionKeys);
        Assert.False(state.PendingEventOptionLeftPage);

        state.TriedEventOptionKeys.Add("向森林代行者询问情况");
        state.ResetMission();
        Assert.Empty(state.TriedEventOptionKeys);
        Assert.Equal(string.Empty, state.TriedEventOptionPageSignature);
    }

    [Fact]
    public async Task FrameBusSwitchesOptionOnTheReturnFrameWithoutWaitingForRepair()
    {
        // 生产配置（帧总线、同步派发）：实机 00:07 回到同一页后先被「本页已决策，只验证不重复决策」压了 4 帧，
        // repair 之后又只打 warning。现在回到同一页的那一帧就换选项点击。
        var eventFrame = UniformFrame(40);
        var awayFrame = UniformFrame(90);
        var eventPage = LiveRun0007Page();
        var eventOcr = Ocr([.. eventPage.Lines]);
        var awayOcr = Ocr(LineAt("众人问森林代行者，为什么不肯让开。", 0.488, 0.835, 520, 40));
        var input = new W2InputSink();
        var screen = new W2FrameSource(eventFrame);
        var context = Context(
            screen,
            input,
            new W2OcrProvider(frame => frame.Pixels[0] == 40 ? eventOcr : awayOcr),
            new W2FeatureMatcher(frame => frame.Pixels[0] == 40 ? eventPage.Features : []),
            Config(("拉黑任务", LiveBlacklist)));
        await using var task = new ChaosModeTask(useFrameDispatchBus: true, synchronousFrameBus: true);
        task.RunState.EventRandom = new W2FixedRandom(0);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        Assert.Equal(2, input.Clicks.Count);
        AssertOptionPoint(input.Clicks[0], LeftX);

        // 实机 00:07:05.984、06.886 两帧 NoConsumer（「询问情况」的旁白，然后选项从底部滑回来）。
        screen.Current = awayFrame;
        await task.RunOnceAsync(context, cancellation.Token);
        await task.RunOnceAsync(context, cancellation.Token);
        Assert.Equal(2, input.Clicks.Count);

        screen.Current = eventFrame;
        Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        Assert.Equal(4, input.Clicks.Count);
        // 批次 W5：第 2 个（赋予…闪光，己方压力增加5）不是刷取需要的，被「压力」拉黑，换到第 3 个。
        AssertOptionPoint(input.Clicks[2], RightX);
        AssertOptionPoint(input.Clicks[3], RightX);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("记为已试过", StringComparison.Ordinal));

        // 换选之后页面还没切走：照常等待，不重复点击。
        Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        Assert.Equal(4, input.Clicks.Count);
    }

    // ---------------------------------------------------------------- helpers

    private static EventScene LiveRun0007Page()
        => new EventScene()
            .Option(LeftX, Inquire)
            .Option(MiddleX, LiftShackle)
            .Option(RightX, Persuade);

    /// <summary>点击选项 = 描述区域 (x − 0.119, y − 0.208)-(x + 0.122, y − 0.021) 的中心；连点两次（选中 + 确认）。</summary>
    private static void AssertOptionClicked(W2InputSink input, double iconX, double iconY = OptionY)
    {
        Assert.Equal(2, input.Clicks.Count);
        Assert.All(input.Clicks, click => AssertOptionPoint(click, iconX, iconY));
    }

    private static void AssertOptionPoint(RelativePoint click, double iconX, double iconY = OptionY)
        => AssertPoint(click, ((iconX - 0.119) + (iconX + 0.122)) / 2, ((iconY - 0.208) + (iconY - 0.021)) / 2);

    private sealed record RunResult(bool Handled, W2InputSink Input, IReadOnlyList<string> Logs);

    /// <summary>事件任务页面：底部选项（图标 + 上方描述）和其他 OCR 文字。</summary>
    private sealed class EventScene
    {
        public List<FeatureBox> Features { get; } = [];
        public List<OcrTextLine> Lines { get; } = [];

        public EventScene Option(double iconX, string description, double y = OptionY)
        {
            Features.Add(Box("event3", iconX, y, 0.96));
            Lines.Add(LineAt(description, iconX, y - 0.11));
            return this;
        }

        public EventScene Line(string text, double x, double y)
        {
            Lines.Add(LineAt(text, x, y, 520, 40));
            return this;
        }

        public async Task<RunResult> RunAsync(
            ChaosModeTask? task = null,
            IReadOnlyDictionary<string, object>? config = null,
            Random? random = null)
        {
            task ??= new ChaosModeTask();
            if (random is not null)
            {
                task.RunState.EventRandom = random;
            }

            var input = new W2InputSink();
            var context = Context(
                new W2FrameSource(UniformFrame()),
                input,
                new W2OcrProvider(Ocr([.. Lines])),
                new W2FeatureMatcher([.. Features]),
                config);
            var handled = await task.RunOnceAsync(context, CancellationToken.None);
            return new RunResult(handled, input, context.GetRecentLogs());
        }
    }
}
