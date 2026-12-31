using Automation.Core.Configuration;

namespace Kes.Tasks.Configuration;

public static class ChaosModeConfigSchema
{
    public const string SeasonSelectorKey = "赛季内容";
    public const string SeasonSelectorGroupName = "赛季内容";
    public const string NoSeasonContent = "不启用赛季内容";
    public const string SongInGalaxySeason = "回荡在银河中的歌声";
    public const string BrokenLightAndClawSeason = "破碎之光与利爪";
    public const string SnowboundPromiseSeason = "凝结于雪上的约定";
    public const string ImmortalHypothesisSeason = "不朽的假说";
    public const string EquipmentGroupName = "装备";
    public const string EngravingGroupName = "回荡在银河中的歌声 · 刻印与面具";
    public const string BrokenLightAndClawGroupName = "破碎之光与利爪 · 欲望卡牌";
    public const string SnowboundPromiseGroupName = "凝结于雪上的约定 · 铭刻记忆";
    public const string SnowMemoryPriorityKey = "选择铭刻的记忆";
    public const string ImmortalHypothesisGroupName = "不朽的假说 · 采集与派遣";

    /// <summary>不常用的稳定性/调参选项，单独成组并默认折叠。</summary>
    public const string AdvancedGroupName = "高级设置";

    /// <summary>Python default_config['采集行动选项']：逗号分隔的关键词，按顺序优先。</summary>
    public const string GatherActionOptionsKey = "采集行动选项";

    /// <summary>Python default_config['派遣支援选项']：逗号分隔的关键词，按顺序优先。</summary>
    public const string DispatchSupportOptionsKey = "派遣支援选项";

    /// <summary>Python 「加工记忆」（ChaosMode.py:89，默认 False）。</summary>
    public const string SnowMemoryProcessKey = "加工记忆";

    /// <summary>Python 「加工记忆词条」（ChaosMode.py:90，默认空）。</summary>
    public const string SnowMemoryProcessKeywordsKey = "加工记忆词条";

    /// <summary>Cards accepted on the reward page; empty means no reward card is accepted.</summary>
    public const string RewardPageCardListKey = "奖励页卡牌列表";

    public const string FeatureFlagsKey = "启用的特性";

    /// <summary>
    /// 「移除卡牌列表」：卡名 + 本局最多删除次数（批次 R 用户规则，取代 Python 的卡名字符串列表）。
    /// 合计次数 = 这一局按列表最多删几张；旧方案里的字符串列表按每项 1 次读取。
    /// </summary>
    public const string RemovalCardListKey = "移除卡牌列表";

    /// <summary>「移除卡牌列表」每项次数的上限（下限 1）。</summary>
    public const int RemovalCardCountMaximum = 9;

    public const string RecognitionFallbackWaitRoundsKey = "识别失败等待轮数";
    public const string FrameDispatchErrorAlertThresholdKey = "帧总线连续错误报警次数";
    public const string ActionRecoveryWaitFramesKey = "动作自动恢复等待帧数";
    public const string ActionMaxAttemptsKey = "动作快速重试上限";

    /// <summary>
    /// 稳定模式：每次决策都整屏识别，不走复用识别结果、底部按钮条探测、中心区域探测和路由缓存；
    /// 每次输入后先等 <see cref="StableSettleDelayKey"/>，再用之后才开始拍的新画面判断。
    /// </summary>
    public const string StableModeKey = "稳定模式";

    public const string StableSettleDelayKey = "点击后等待毫秒";

    public const int StableSettleDelayDefaultMs = 800;

    /// <summary>
    /// C# 专有（Python 没有）：稳定模式下，点击后的画面已经切换并停稳时不等满
    /// <see cref="StableSettleDelayKey"/>，提前判断。默认开启。
    /// </summary>
    public const string StableAdaptiveSettleKey = "点击后自适应等待";

    /// <summary>
    /// Config groups shown for a season selection, in display order.
    /// Equipment applies to every season: selecting a season must never hide the
    /// equipment slots. 刷装备刻印 reads its target names from 装备1/2/3号位优先级, so the
    /// galaxy-song engraving group is shown next to the equipment group, never instead of it.
    /// </summary>
    public static IReadOnlyList<string> SeasonContextGroupNames(string? seasonValue)
    {
        var groups = new List<string>(2) { EquipmentGroupName };
        var seasonGroup = seasonValue switch
        {
            BrokenLightAndClawSeason => BrokenLightAndClawGroupName,
            SnowboundPromiseSeason => SnowboundPromiseGroupName,
            SongInGalaxySeason => EngravingGroupName,
            ImmortalHypothesisSeason => ImmortalHypothesisGroupName,
            _ => null
        };

        if (seasonGroup is not null)
        {
            groups.Add(seasonGroup);
        }

        return groups;
    }

    public static TaskConfigSchema Instance { get; } = new(
        "ChaosMode",
        "自动卡厄思模式",
        "按任务方案配置主战员、卡牌、路线、装备与赛季选项；修改会在后续决策中生效。",
        [
            new TaskConfigGroupDescriptor(
                SeasonSelectorGroupName,
                [
                    Choice(
                        SeasonSelectorKey,
                        [NoSeasonContent, SongInGalaxySeason, BrokenLightAndClawSeason, SnowboundPromiseSeason, ImmortalHypothesisSeason],
                        NoSeasonContent,
                        "选择后显示对应的赛季专属配置。")
                ],
                IsCollapsible: false),
            new TaskConfigGroupDescriptor(
                "刷取目标",
                [
                    Text("刷存档主战员", "海德玛丽"),
                    Choice(
                        ChaosArchiveRetentionLogic.ModeKey,
                        ChaosArchiveRetentionLogic.Choices,
                        ChaosArchiveRetentionLogic.ArchiveValueChoice,
                        "一局结束时三个存档的去留。存档价值（TB）：原有行为，按下一项删低价值存档。"
                        + "装备满足：1/2/3 号位都是「装备N号位优先级」里的装备。卡牌满足：「闪光卡牌列表」里的卡每次闪光都命中「闪光优先级」。"
                        + "达标只留刷存档主战员的存档，不达标三个都删；认不出是哪个存档时全部保留。"),
                    Integer(
                        "保留大于多少TB的存档",
                        62000,
                        description: "仅「存档价值（TB）」时生效：不高于该值的存档删除（回收为金币）；0 = 全部保留。")
                ],
                IsCollapsible: false),
            new TaskConfigGroupDescriptor(
                "常用设置",
                [
                    Choice("游戏语言", ["简体中文", "繁体中文"], "简体中文", "国际服请设置为繁体中文。"),
                    Text(
                        "关键词暂停",
                        string.Empty,
                        "多个关键词可用中英文逗号或分号（,，;；）分隔；OCR结果包含任意一个关键词时暂停工具，等待手动接管；留空不启用。"),
                    // C# 专有（Python 已删除此键），用户决定保留原默认值。
                    List("必选任务优先级", ["复制"], "命中即直接选择该任务选项，排在拉黑任务和装备/任务优先级之前（无视拉黑任务过滤）；填写规则与“任务优先级”相同。留空不启用。"),
                    List("任务优先级", ["复制", "信用点增加", "移除"], "匹配到包含对应文字的选项时会优先选择，顺序越靠前优先级越高。"),
                    Boolean(
                        "事件不点放大镜",
                        false,
                        "开启：事件页遇到放大镜图标不再点击，直接按任务优先级等规则选选项；事件里的特殊标记（星标 / 卷轴图标）照常点击。关闭：保持原来的做法（先点放大镜）。"),
                    List("拉黑任务", ["咒术卡牌", "压力"], "包含这些关键词的任务选项会被过滤。例外：选项获得的东西是刷取需要的，就无视拉黑并优先选它。需要的是指：获得的装备在装备1/2/3号位优先级里（如「获得装备[森林回声]」）；「获得…卡牌[卡名]」的卡名在奖励页卡牌列表里（如「获得卡牌[夺取的果实]」；「强制获得咒术卡牌[污染征兆]」里的是被强制塞进来的咒术卡，不算）；「赋予…闪光」的选项文字命中闪光优先级。「随机获得稀有~传说装备」这类没有具体装备名的不算，照常过滤。"),
                    List(
                        "命运优先级",
                        [],
                        "命运选择界面按列表顺序优先选择名称或效果描述命中关键字的命运（无需完整填写，字序与游戏原文一致即可）。"),
                    List(
                        "拉黑命运",
                        [],
                        "命运选择界面避开名称或效果描述命中关键字的命运（如“领导力”“中立”等）；若三个命运均被拉黑则自动跳过。")
                ],
                IsCollapsible: true,
                IsInitiallyExpanded: true),
            new TaskConfigGroupDescriptor(
                AdvancedGroupName,
                [
                    Boolean(
                        StableModeKey,
                        true,
                        "开启后每次判断都整屏识别，不复用上一帧的识别结果，也不只识别底部或中间区域；每次点击后先等待「点击后等待毫秒」，再用点击之后截的新画面判断。关闭后启用提速路径，速度更快，但可能把页面认错或用到点击前的旧画面。"),
                    Integer(
                        StableSettleDelayKey,
                        StableSettleDelayDefaultMs,
                        minimum: 200,
                        maximum: 3000,
                        "稳定模式下，每次点击、按键、滑动或滚动后等待多少毫秒再截图判断。页面动画较慢时调大。"),
                    Boolean(
                        StableAdaptiveSettleKey,
                        true,
                        "稳定模式下，点击后先等「点击后等待毫秒」的约三分之一（至少 200 毫秒），之后每隔约 90 毫秒截一张图：只有画面已经和点击前明显不同、并且已经停止变化时，才提前判断；画面没变（点击没反应）或一直在动时仍等满「点击后等待毫秒」。关闭则每次固定等满「点击后等待毫秒」。"),
                    Integer(
                        RecognitionFallbackWaitRoundsKey,
                        2,
                        minimum: 1,
                        maximum: 10,
                        "关键操作连续未识别达到该轮数后，停止固定位置点击并保存诊断现场。"),
                    Integer(
                        FrameDispatchErrorAlertThresholdKey,
                        3,
                        minimum: 3,
                        maximum: 5,
                        "帧总线同类错误连续达到该次数后只报警一次；成功处理一帧后重新计数。"),
                    Integer(
                        ActionRecoveryWaitFramesKey,
                        5,
                        minimum: 2,
                        maximum: 20,
                        "快速重试达到上限后等待若干帧再重新识别并执行恢复；避免永久卡死。"),
                    Integer(
                        ActionMaxAttemptsKey,
                        5,
                        minimum: 2,
                        maximum: 10,
                        "同一页面动作允许的连续快速重试次数；达到后进入自动恢复冷却并持续重新识别，不依赖页面语义变化。"),
                    Integer(
                        "存储数据保存上限大于多少",
                        120,
                        minimum: 0,
                        maximum: 300,
                        "赛季卡厄思（再次观测）与零式系统（重新合成）的目标pt上限（如填150则刷到>=150pt才进入）；赛季货币不足时会自动停止刷新并直接进入。"),
                    Integer("几轮后停止(0为不停止)", 0),
                    Choice("第几层boss前自动暂停", ["不暂停", "1", "2"], "不暂停")
                ],
                IsCollapsible: true,
                IsInitiallyExpanded: false),
            new TaskConfigGroupDescriptor(
                "卡牌策略",
                [
                    List("闪光优先级", [
                        "剑雨感应：生成2张极光剑",
                        "剑雨赋予其回收",
                        "缕光芒80%",
                        "缕光芒216%",
                        "展开极光70%",
                        "展开极光安息唯一",
                        "展开极光200%"
                    ], "卡牌名称和描述无需完整填写，输入几个关键字即可，但顺序须与游戏原文一致。"),
                    CountedList(
                        RemovalCardListKey,
                        [
                            new("剑幕", 1),
                            new("剑光", 1),
                            new("水之伞", 1),
                            new("海潮的庇护", 1),
                            new("作战分析", 1)
                        ],
                        RemovalCardCountMaximum,
                        "每项填写卡名和本局最多删除的次数（1-9），合计次数就是这一局按列表最多删几张。"
                        + "商店只删列表里还没删够的卡，都删够或页面上找不到就不删；"
                        + "事件删卡先删列表里的卡，列表删够或找不到时改删「刷存档主战员」以外主战员的基础卡，咒术卡不删。"
                        + "列表都删够后，事件里含“删除/移除”的选项排到最后。"),
                    List("闪光卡牌列表", ["展开极光", "剑雨", "缕光芒", "一缕光芒", "万众英雄"]),
                    List(
            FeatureFlagsKey,
            [],
            "按名称启用的功能模块；留空表示全部启用。填了内容则只启用列出的模块。"),
        List("复制卡牌列表", ["展开极光", "剑雨", "缕光芒", "一缕光芒", "万众英雄"]),
                    List(
                        RewardPageCardListKey,
                        [],
                        "奖励页只接收名称包含这些关键词的卡（按顺序优先）。留空表示一律跳过，不接收任何奖励卡。"),
                    List("需要冥想的卡牌", ["剑雨", "展开极光"]),
                    Integer(
                        "多少信用点以上冥想",
                        300,
                        description: "冥想与再次闪光共用的信用点门槛：冥想时当前信用点需大于该值并足够支付冥想费用；闪光页面没有出现目标闪光时，信用点大于该值并够付本次「再次闪光」费用才会花信用点再次闪光。"),
                    Boolean(
                        "按钮页快速识别",
                        true,
                        "获得/跳过/确认/继续/关闭这类只有按钮的页面：只做底部区域 OCR，跳过全图 OCR。"),
                    Integer(
                        // 对应 Python「商店刷新信用点阈值」（ChaosMode.py:61，默认 300）。
                        ChaosShopLogic.PaidRefreshCreditThresholdKey,
                        ChaosShopLogic.DefaultPaidRefreshCreditThreshold,
                        minimum: 0,
                        description: "德朗商店免费刷新次数用完后，仅当信用点大于该值且足够支付刷新价格时才付费刷新；0 = 只使用免费刷新。"),
                    Boolean("优先使用金币治疗", true),
                    Boolean("治疗崩溃", true),
                    // 批次 R：「优先移除基础牌」按用户决定删除（事件删卡改按「移除卡牌列表」说明里的规则）。
                    Boolean("进入商店", false)
                ],
                IsCollapsible: true,
                IsInitiallyExpanded: false),
            new TaskConfigGroupDescriptor(
                "路线",
                [
                    Boolean("首层刷特定闪光", false, "默认刷闪光优先级第一张；第一层未刷出时退出重刷。"),
                    Boolean("只打第一层", false),
                    List("第一层路线优先级", ["商店", "休息", "事件", "小怪", "精英"], "按顺序选择路线节点；“商店”也是一项可排序节点。"),
                    List("第二层路线优先级", ["商店", "休息", "事件", "小怪", "精英"], "按顺序选择路线节点；“商店”也是一项可排序节点。")
                ],
                IsCollapsible: true,
                IsInitiallyExpanded: false),
            new TaskConfigGroupDescriptor(
                BrokenLightAndClawGroupName,
                [
                    List("欲望卡牌优先级", ["梦之边境"])
                ],
                IsCollapsible: true,
                IsInitiallyExpanded: true),
            new TaskConfigGroupDescriptor(
                SnowboundPromiseGroupName,
                [
                    List(
                        SnowMemoryPriorityKey,
                        [],
                        "选择铭刻的记忆时优先匹配的记忆（卡名或描述关键字，字序与游戏原文一致即可）；游戏里带 target 钉子标记的卡最优先。三列重新搜索用尽仍未命中时退出本局重来（留空时也一样）。"),
                    Boolean(
                        SnowMemoryProcessKey,
                        false,
                        "开启后，在记忆雕琢界面若当前记忆卡牌未命中「加工记忆词条」，会先点击左侧「记忆加工」转换词条，再点击右侧「精密加工记忆」强化。"),
                    List(
                        SnowMemoryProcessKeywordsKey,
                        [],
                        "开启「加工记忆」时生效：目标记忆卡牌词条关键字（多个候选词条分多项填写，或用逗号分隔），无需完整填写，字序与游戏原文一致即可。留空时改用「选择铭刻的记忆」；两者都为空时不做记忆加工，直接点「精密加工记忆」。加工记忆三选一页面未命中时点跳过。"),
                    List(
                        "约定优先级",
                        [],
                        "凝结于雪上的约定：按名称优先保留的约定。留空表示直接确认；填了内容会先用「重新搜索」刷新。")
                ],
                IsCollapsible: true,
                IsInitiallyExpanded: true),
            new TaskConfigGroupDescriptor(
                ImmortalHypothesisGroupName,
                [
                    Text(
                        GatherActionOptionsKey,
                        "",
                        "战斗阶段遇到「采集行动」事件时，按这里填写的关键词（逗号分隔，按顺序优先）匹配 2~3 个选项的标题文字并点击，再点确认；都没有命中会随机选一个。例：被遗弃的补给箱,神秘商人,狩猎的痕迹。"),
                    Text(
                        DispatchSupportOptionsKey,
                        "",
                        "「派遣支援」三选一页面按这里的关键词（逗号分隔，按顺序优先）匹配三个选项的标题，命中就选中并确认；都没有命中会逐列使用「重新搜索」，全部用完仍未命中就随机选一个。例：讨伐阿比图姆群。")
                ],
                IsCollapsible: true,
                IsInitiallyExpanded: true),
            new TaskConfigGroupDescriptor(
                EquipmentGroupName,
                [
                    List("装备1号位优先级", ["蚀化臂铠"], "该装备位的目标装备名；留空表示这一位不限装备名。"),
                    List("装备2号位优先级", ["拷问工具箱"], "该装备位的目标装备名；留空表示这一位不限装备名。"),
                    List("装备3号位优先级", ["异象石碑"], "该装备位的目标装备名；留空表示这一位不限装备名。"),
                    Boolean(
                        ChaosEquipmentLogic.ChaosEquipmentRestartKey,
                        false,
                        "开启后，在怪物掉落的获得装备页面看到混沌系列装备（章鱼掉落的独特装备：混沌之识、乱世之触、怪异之壳、灾难之像、随机之球、错乱之骰），"
                        + "且它不在装备1-3号位优先级中时退出重开（二选一的选择装备界面和商店购买页面不检查）：第一层Boss前刷到则打完第一层Boss后退出，第一层Boss后刷到则立即退出。"
                        + "需在装备优先级里配置至少一件混沌系列装备才生效；刷存档主战员已装备配置的独特装备时不再触发。"),
                    // C# 新增（实机 2026-12-28，用户 2026-12-29 要求），Python 没有这一项（一律提炼）。
                    Boolean(
                        ChaosEquipmentLogic.UnneededEquipmentToTeammateKey,
                        true,
                        "开启（默认）：获得装备页面上只有命中「装备1/2/3号位优先级」的装备才给刷存档主战员，没命中的即使刷存档主战员这一位是空的也不给"
                        + "（这一位的优先级留空 = 不限装备名，仍按品质比较）；刷存档主战员不需要的装备分给队里其他主战员，该装备位空着的优先，都不空就给队伍里第一位；"
                        + "认不出其他主战员、或他们都接收不了（独特装备限制、选中后确认按钮仍是灰色）时点「提炼」。"
                        + "关闭：和以前一样直接点「提炼」换信用点。商店购买页（用不上就取消）和开启“刷装备刻印”时的规则不受影响。")
                ],
                IsCollapsible: true,
                IsInitiallyExpanded: true),
            new TaskConfigGroupDescriptor(
                EngravingGroupName,
                [
                    Text("指定面具卡牌", "丢弃最多2张卡牌"),
                    Text("面具卡牌刻印", "自身攻击卡牌伤害总量提升30%"),
                    // Python default_config['刷装备刻印']（ChaosMode.py:73，默认 False）。
                    Boolean("刷装备刻印", false, "开启后原有的装备优先级+品质比较逻辑不再生效。"),
                    List(
                        "装备刻印优先级",
                        [],
                        "开启“刷装备刻印”时生效：按列表顺序填写目标刻印关键字（装备描述包含即命中，不区分1/2/3号位），越靠前优先级越高。"
                        + "商店里会根据第三赛季光/暗刻印词条表自动判断目标刻印只可能来自哪种刻印，只点开可能出该词条的角标装备；"
                        + "关键词无法归类、或角标识别不确定时会照常点开详情页确认。"),
                    Integer("刷装备刻印信用点下限", 300, description: "信用点高于该数值才会花钱刷新，否则不刷新；仅影响商店购买。"),
                    // Python default_config['第一层Boss后最少刻印数']（ChaosMode.py:70，默认 0，config_type min 0 / max 3）。
                    Integer(
                        "第一层Boss后最少刻印数",
                        0,
                        minimum: 0,
                        maximum: 3,
                        "0=不校验（默认）。填 1/2/3 时，第一层Boss打完后统计目标主战员 1/2/3 号位装备中有几件带目标刻印"
                        + "（装备描述命中“装备刻印优先级”任意一项算 1 条），少于该数值就退出本局重开。"
                        + "只在开启“刷装备刻印”时生效，不影响“混沌装备不符重开”。"),
                    Boolean("刻印专业模式", false),
                    Integer("商店删卡信用点下限", 0, description: "仅在“刻印专业模式”下生效。"),
                    Integer("商店删卡次数上限", 2, description: "仅在“刻印专业模式”下生效。")
                ],
                IsCollapsible: true,
                IsInitiallyExpanded: true)
        ]);

    private static TaskConfigOptionDescriptor Boolean(
        string key,
        bool value,
        string description = "")
        => new(key, key, TaskConfigValueKind.Boolean, value, description);

    private static TaskConfigOptionDescriptor Integer(
        string key,
        int value,
        int? minimum = null,
        int? maximum = null,
        string description = "")
        => new(key, key, TaskConfigValueKind.Integer, value, description, null, minimum, maximum);

    private static TaskConfigOptionDescriptor Text(
        string key,
        string value,
        string description = "")
        => new(key, key, TaskConfigValueKind.Text, value, description);

    private static TaskConfigOptionDescriptor Choice(
        string key,
        IReadOnlyList<string> choices,
        string value,
        string description = "")
        => new(key, key, TaskConfigValueKind.Choice, value, description, choices);

    private static TaskConfigOptionDescriptor List(
        string key,
        IReadOnlyList<string> value,
        string description = "")
        => new(key, key, TaskConfigValueKind.StringList, value, description);

    /// <summary>「名称 + 次数」列表：Minimum / Maximum 是每项次数的范围。</summary>
    private static TaskConfigOptionDescriptor CountedList(
        string key,
        IReadOnlyList<CountedListItem> value,
        int maximum,
        string description = "")
        => new(
            key,
            key,
            TaskConfigValueKind.CountedList,
            value,
            description,
            null,
            CountedListValue.MinimumCount,
            maximum);
}
