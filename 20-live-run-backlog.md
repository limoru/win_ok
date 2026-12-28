# 20. 实机运行待办与已知约束

> 记录日期：2026-10-27
> 来源：2026-10-27 的连续实机调试图（`Kes.Gui/logs-baseline-20261022` 至 `logs-run9-prefix`）。
> 本文只记录**尚未完成**的工作和已确认的业务约束，完成的改动见 §1 的清单。

## 1. 本次已修复（供追溯）

### 1.0 稳定模式（2026-12-24，默认开启）

针对两类实机问题：帧被不属于它的模块认领（局部识别就决定页面身份），以及用点击前的旧画面做判断。

- 配置「稳定模式」（默认开）和「点击后等待毫秒」（默认 800，范围 200–3000），在「常用设置」里。
- 开启时：每帧整屏 OCR，不复用识别结果、不做底部按钮条/中心区域探测、不复用路由结果，
  点击后也不再武装中心探测（`ChaosModeTask.FrameBus.cs`、`ChaosModeTask.cs` 的 `ExpectCenterConfirmationAfterAction`）。
- 取帧：等到「最后一次输入 + 等待时间」之后才主动抓帧；抓到的帧必须序号更新、且开始拍摄时间不早于该时刻，
  否则丢弃重拍（最多 3 次），再退到等待后台抓帧；超时就跳过这一轮，不再用「最新帧」兜底（`AcquireStableFrameAsync`）。
- WGC 取帧时把帧池里排着的帧取空、只用最新一张（`WindowsGraphicsCaptureSource.WaitForFrame`）。
- 测试：`ChaosStableModeTests`。不带 schema 的测试上下文仍按快速模式运行，已有的提速路径测试不受影响。
- 关闭稳定模式即恢复原来的提速路径。提速路径要再加回来时，按「局部识别只能确认同一页」「复用限时」等规则逐项加。

### 1.1 根因：短文本被填充到 320 宽（影响一整类识别）

`PpOcrRecognizer.MinimumTargetWidth` 原为 **320**：短文本（如信用点「610」）按 48 高缩放到约 87 宽后，
被用黑边补到 320 宽，文字只占 27%，识别器随后输出乱码。

| 输入 | 320（旧） | 64（现） |
|---|---|---|
| 信用点 610（整帧） | `[ba0`，score 0.46 | **`610`，score 1.00** |
| 商店价格 96 / 200 / 105 / 30 | `9` / `140` / 未识别 | **全部 score 1.00** |
| 移除卡牌费用 80 | 读取失败 | 0.95 |

这一条同时修好了：信用点、商店价格、移除卡牌费用、战斗手牌计数（`05/10` 读成 `a0o`）等
一整类"小号数字读不出来"的问题。此前对价格、信用点做的单点探测与区域搜索补丁仍在，
但真正的病灶是这里。

| 问题 | 根因 | 修改位置 |
|---|---|---|
| 商店刷新弹窗被否决，反复点刷新 | 半透明弹窗让「取消」与背后卡名被 OCR 合并，`FindCenterConfirmation` 要求“确认+取消同行” | `ChaosModeTask.LooksLikeModalConfirmTitle`（居中提问标题回退路径 + 破坏性标题护栏） |
| 商店买不了东西（4/5 价格未识别） | 价格是**单点探测**且解析只接受纯数字 | `ParseDiscountedPrice` 数字容错 + `FindShopPrice` 窄带区域搜索 + 失败时打印区域原文 |
| 安全区能休息却一直跳过 | `ShopRestNodeStateInitialized` 一次性 latch 被商店页先占用，`FlashOrRest` 永远为 false | `EnsureShopRestNodeState`：休息页出现即恢复意图 |
| 战斗页不识别，卡在 route=none | 手牌计数是艺术字，OCR 稳定读成 `a0o` | `IsBattleAutoCheckPage` 增加「发起攻击」特征/文本判据；处理器支持按文字点击 |
| 铭刻记忆页卡死 | 要求认全 3 个「重新搜索」才行动，无期限等待 | 改为认到几个用几个 + “次数不变化即判定耗尽” + 上限兜底 |
| 选赛季导致装备配置消失 | 配置界面把一个赛季映射成唯一一个上下文分组 | `ChaosModeConfigSchema.SeasonContextGroupNames`（装备恒显示） |
| 获得装备页卡死：一直点「确认」，页面不动 | 主战员点击被帧龄校验拦下（帧龄 1200ms、落点差异 16.9 ≥ 15），但代码在**点击之前**就调用 `BeginEquipmentInstallAttempt`，点击之后又无条件 `BeginEquipmentInstallConfirmation`；状态记成“已选人”，下一帧就去点仍是灰色的「确认」，5 帧后重试，永不回头 | 2026-10-29：`HandleEquipmentInstallAsync` 两个选人分支都改为**点击真正发出后**才记录状态（检查 `LastClickBlocked`）；确认点击被拦下时不计入尝试次数；确认连续 3 次仍不离开页面则回退本次装备记录并重新选人（`MaxEquipmentConfirmAttempts`） |

## 2. 已确认的业务约束（记录，未实现）

### 2.1 刻印与装备互斥

- **约束**：装备（`装备` 分组）与刻印（`回荡在银河中的歌声 · 刻印与面具` 分组）**互斥**。
- **目标行为**：选择「回荡在银河中的歌声」赛季时，配置界面应显示**刻印组，替代装备组**，两者不同时出现。
- **当前行为**：两者并列显示（装备恒显示），这是为了在替换实现前不让任何配置项不可达。
- **改动位置**：`ChaosModeConfigSchema.SeasonContextGroupNames` 的 `switch`（一处），以及测试 `SeasonContextGroupTests.GalaxySongSeasonKeepsEquipmentUntilTheEngravingSwapExists`（该用例刻意锁定当前状态，实现替换时必须显式修改，避免悄悄退化）。
- **未决问题**：替换后，已保存的装备配置在切换赛季时如何处理（保留但不显示 / 清空 / 迁移为刻印配置），需要产品决定。

### 2.2 赛季专属奖励页与装备无关

「选择铭刻的记忆」等赛季奖励页只提供赛季奖励，不包含装备栏；装备流程在此之前已经独立完成。选卡依据是
`选择铭刻的记忆`、`加工记忆词条` 两个配置项，**不参与装备优先级**。刷新耗尽仍未命中时退出本局重开（留空也一样，与 Python 一致）；「加工记忆」开启但两个词条都为空时不做记忆加工。原「选择铭刻的记忆（加工记忆）」按位置选择已删除。

## 3. 待办（按优先级）

### P0：铭刻记忆候选名称被拼成一坨（已修）

- **现象**：候选文本是整页三张卡的正文拼接，例如
  `#1「…记忆：渴望…记忆：贪…」剩余搜索=3/4`。
- **根因**：`CreateSnowMemoryCandidatesFromRefreshButtons` 用 `string.Concat(cardLines)` 当名字；而区域边界取自相邻
  「重新搜索」按钮的中点——只认到 2 个按钮时最外侧卡片区域会退化成**整页宽度**（0.02~0.98），于是所有卡的正文都被拼进去。
  后果：配置的卡名可能匹配到**另一张卡**的候选，点下去落在错卡上。
- **已修**：
  1. 名称改用卡片标题行（`记忆：xxx`），不再拼接正文。
  2. 区域改用固定三栏 `SnowMemoryFallbackRegions`，刷新按钮按 x 就近分配到未占用的栏；某一栏没有按钮时仍会生成候选（`RefreshLine = null`），只是不参与刷新。
  3. 回归用例 `SnowMemoryPicksTheConfiguredCardEvenWhenARefreshRowIsMissing`：只给 2 个刷新按钮、配置第 3 张卡的名字，断言点击落在第 3 栏。

### P0：刻印与装备互斥（记录，未实现）

- **约束**：装备与刻印**互斥**。选「回荡在银河中的歌声」赛季时，应显示**刻印组代替装备组**。
- **现状**：两者并列显示（装备恒显示），避免替换实现前配置项不可达。
- **改动位置**：`ChaosModeConfigSchema.SeasonContextGroupNames` 一处 `switch` +
  测试 `SeasonContextGroupTests.GalaxySongSeasonKeepsEquipmentUntilTheEngravingSwapExists`（刻意锁定现状）。
- **未决**：替换后已保存的装备配置如何处置（保留不显示 / 清空 / 迁移为刻印配置）需产品决定。

### P0：刷新计数"没变化"可能只是点击没落地

- **现象**：日志里两次重新搜索后计数仍是 `3/4`、`4/4`，被判定为“已无可刷新”，随即随机选卡。
  但那两次点击的 `帧龄=2620ms / 1957ms`，很可能是点击晚到/落空，而不是真的没次数。
- **已修**：连续 **2 次**观察到计数不变才判定耗尽，中间重试一次（`SnowMemoryUnchangedRetryFrames`）。
- **根因仍是帧龄**：见下方 P0“帧龄过大”。

### P0：帧龄过大（点击依据过旧）—— 已加点击前校验

- **实测**：`帧龄=2099ms / 2480ms / 2853ms`（休息、进商店、免费刷新），最坏到 2.9 s。
- **影响**：点击落地时画面已切换，表现为“点错位置”（休息 → 训练台、路线图节点 → 安全区入口）。
- **根因**：单帧周期 1.9~2.7s（OCR 0.7~1.4s + 路由 0.2~1.2s），任何点击都落后画面 1~2 s。
- **已实现**（2026-10-27）：
  - `IFrameSourceSnapshot.TryPeekLatest()`：**只读窥视最新帧**，不消费抓帧源（可选能力，测试替身无需实现）。
  - `TaskContext.TryPeekLatestFrame()`。
  - `ClickPointAsync` 在发送前用最新帧与决策帧做 `FrameSignature.MeanAbsoluteDifference`；
    `mae ≥ 20` 时放弃本次点击并记 warning，等待下一帧重新判断。
  - 连续 3 次判定“已变化”后**放行**（fail-open），避免持续动画的页面把动作永久卡住。
  - 每次点击的日志现在带 `帧龄=… 画面差异=…`，可继续标定阈值。
  - 用例：`ClickFreshnessTests`（画面已变则跳过 / 画面一致则点击 / 连续阻塞后放行）。
- **阈值 20 的依据**：实测误点场景 mae 为 47~62，同页动画多在 10 以下；取 20 只拦“明显换页”。
- **仍需**：降低单帧周期（见下方“路由耗时”）才能把帧龄压到可接受范围；当前校验只能止损，不能提速。

### P0：无期限等待（会永久卡死）

规则：**任何“等待下一帧完整识别”都必须带帧数上限**，超限按已识别内容继续或明确失败，禁止无期限 `return true`。

已修：`铭刻记忆` 两处。剩余待审查：

| 位置 | 场景 |
|---|---|
| `ChaosModeTask.cs:3431` | 待安装装备名称/类型未识别 |
| `ChaosModeTask.ShopRest.cs:360` | 卡牌分配页未识别到成员标记 |
| `ChaosModeTask.ShopRest.cs:402` | 卡牌分配页没有可获得的成员 |
| `ChaosModeTask.SnowSeason.cs:473` | 铭刻记忆未识别到候选卡牌 |
| `ChaosModeTask.SnowSeason.cs:483` | 铭刻记忆候选卡牌文字为空 |

### P1：OCR 调用量（已实现：同屏复用）

- **标定结果**：同页帧间 `mae` p50=5.2，换页 p50=42.3；阈值 5.0 可跳过 **38.1%** 的 OCR 且**换页漏判 0**；阈值 8 起开始漏判（12.5%）。
- **已实现**（2026-10-28）：缓存上一次**全图**识别结果，下一帧画面差异 < 5.0 时直接复用，跳过全图 OCR。
  - 只缓存全图结果：中心确认探测只覆盖一块区域，复用会导致整页误判（`usedRegionProbe` 时清空缓存）。
  - 只在生产 OCR 引擎上启用（`IOcrDiagnosticsProvider`）：脚本化测试替身期望"每帧一次 OCR"，否则序列被打乱。
  - `analysis.log` 会记录 `[reuse] 帧 #N 画面差异=3.2 < 5.0，复用上一帧识别结果，跳过全图 OCR。`
  - 用例：`FrameOcrReuseTests`（同屏复用 / 换页重识别 / 阈值边界 / NaN 不复用）。
- **预期效果**：事件页停留 5 帧原本 5 次全图 OCR（约 2.4 s），现在 1 次识别 + 4 次复用。

### P1：重复业务日志（已实现：PageStateKey 去重）

同一屏停留 N 帧时，处理器每帧重新枚举页面内容并打印（事件选项 3 条 × N 帧）。

- **为什么不能直接用 `PageFingerprint`**：它的 `Normalize` 把**所有数字折叠成一个 `#`**，所以 `3/4` 与 `2/4`、`35` 与 `96` 的指纹**完全相同**。用它做去重键会让"靠数字推进"的流程（铭刻记忆刷新、商店价格、信用点、手牌数）永远认为页面没变。
  - 用例 `PageFingerprintTests` 已把这一既有事实锁住。
- **做法**：新增 `PageStateKey`（`Automation.Core.Arbitration.PageStateKey`）——归一化文本**保留数字原值** + 10×10 位置桶 → SHA256。
  - 呼吸动画 / 粒子 / 光标闪烁：文本与桶不变 → **键相同** → 可去重。
  - 计数、价格、信用点变化：文本变 → **键不同** → 必须重新处理。
- **已接入**：事件选项清单按 `PageStateKey` 只打印一次；未变化时降为一行 debug（`事件页状态未变化（N 个选项），跳过重复记录。`）。
- **没有做"跳过路由/跳过处理器"**：处理器里有依赖帧数的状态机（动作重试计数、等待页面变化、冷却），跳过调用会把它们卡死。跳过路由还额外依赖"文本相同则模板匹配结果也相同"这个不成立的假设。
- 用例：`PageStateKeyTests`（计数变化/价格变化必须换键、小位移同键、标点忽略、与指纹的差异对照、`ShouldLogState` 行为）。

### P1：路由耗时（商店/安全区 1.1~1.3s）—— 已定位并修复主因（2026-10-29）

- **实测**：`pred ≈ routeMs`（0.30~1.32s），即路由时间全部消耗在谓词评估上；`ResolveCandidates` 是
  `Where(...).ToArray()`，**每帧评估全部谓词、不短路**。
- **不能简单短路**：`PageObservation.RouteIds` 被 `ConfirmationSession` 与 `ActionArbiter` 依赖，需要完整匹配集合。
- **2026-10-29 定位**：按 route 统计 `routeMs`，只有 `shop`（1065ms）、`rest`（1045ms）、
  `snow-activity-flash`（1043ms）三档异常，其余全部 276~290ms。三者的公共开销是
  `IsSnowShopOrRestActivityFlashPage` → `FindFeatureOne("activity_flash", 全屏, 5 档缩放)`。
  离线基准（真实 1616×939 帧 + 60×75 模板）：**一次全屏 5 档匹配 945ms**，
  同样的搜索缩到休息区域只要 51ms，单档全屏 168ms。
- **修复**：`BgraTemplateMatcher` 对大面积搜索（≥60 万像素）改走**半分辨率金字塔**：
  先在半尺寸图上匹配，取局部极大值，再在全分辨率上以 ±2px 窗口用同样的 `CCoeffNormed`
  逐点复算，保证坐标与分数仍是精确值。基准从 **945ms → 207ms**（5 档），单档 208ms → 50ms。
  其他小区域搜索走原路径，行为不变。
- **剩余**：285ms 的"全量谓词"基线和 OCR（p50 287ms）仍是主要成本；若要继续压，
  下一步是按帧缓存谓词结果（`PageStateKey` 比 OCR 指纹稳定）或缩小 OCR 区域。

### P1：帧获取延迟（wait p90 818ms）—— 已修复（2026-10-29）

- **实测**：主动抓帧（`src=now`）虽然保证了"动作之后的画面"，但每帧都强制新拍一张，
  等于把一次抓帧延迟（空闲期 600ms + WGC 等画面变化）加进每个决策；`wait` p50 335ms / p90 818ms，
  对比改造前 p50 261ms / p90 462ms。
- **修复**：新增 `IFrameSourceFreshFrame.TryTakeFresh(afterSequence, minimumCapturedAt)`，
  纯内存检查、不抓帧不阻塞：若缓存帧序号更新且拍摄时间不晚于最后一次输入完成，直接复用
  （`src=queued`）；否则才主动抓帧（`src=now`），最后才回退等待（`src=wait`）。
- 语义不变：仍然只用"最后一次动作之后拍摄"的帧；测试替身不实现该接口时行为与之前完全一致。

### P1：判据过严全量排查（2026-10-28 已完成第一轮）

代码里共 **66 处 `FindBoxAtPoint`（单点探测）+ 28 处精确文本匹配**（`HasTextAtPoint` 20、`HasExactGameTextAtPoint` 8）。
排查结论：这两类各自只有一个真实病灶，且都能用**一处归一化**覆盖，不需要逐条改判据。

#### 病灶一：OCR 把角标/数量并进标签 → 已由 `CleanMatch` 修复

`CleanMatch` 原来是"去噪后全等"，所以 `获得3 ≠ 获得`、`结算×2 ≠ 结算`，导致整页路由不匹配。

修复：比较失败时，**从观测文本尾部剥掉数字**再比一次，且仅当期望标签本身不以数字结尾。

| 观测 | 期望 | 结果 |
|---|---|---|
| `获得3` / `获得 3` / `获得３` | 获得 | ✅ 匹配 |
| `结算12` / `跳过2` / `移除 1` | 结算 / 跳过 / 移除 | ✅ 匹配 |
| `重新闪光` | 闪光 | ❌ 不匹配（刻意的精确区分，保留） |
| `第2层` | 第1层 | ❌ 不匹配（期望带数字，不剥离） |
| `获得卡牌3` | 获得 | ❌ 不匹配（剥数字后仍不等） |

用例：`LabelMatchTests`（16 个），覆盖上述正反两类。

**这意味着 28 处精确匹配谓词全部获得保护**，其中风险最高的几处（`获得`/`跳过`/`结算`/`移除`/`转换` 都在右下角按钮上，最容易被角标污染）不再需要单独改判据。

#### 病灶二：单点探测的"位置漂移"→ 部分已修，剩余待统一

`FindBoxAtPoint(x, y)` 只认"包含该点"的 OCR 框；框偏几个像素就返回 null。按用途分两类：

| 用途 | 数量 | 状态 |
|---|---|---|
| 读取数值（信用点、商品价格、手牌数、移除费用） | 少量但关键 | ✅ 已改为窄带区域搜索 + 数字容错 + 小区域重识别（`GetCurrentCredit` / `FindShopPrice` / `IsBattleAutoCheckPage`） |
| 判断按钮/标题是否存在 | 大多数 | ⚠️ 受 `CleanMatch` 修复保护了"文本噪声"，但仍有"点位漂移"风险 |

**剩余建议**：做一个公共 `FindLabelNearPoint(point, radius, expected)`——在点周围一个小矩形内找最匹配的标签，替换掉"点必须落在框内"的硬判定。这是最后一类系统性失配，改动面约 30~40 处，需要一轮完整回归。

#### 明确**不要**放松的判据（保留精确匹配）

| 判据 | 原因 |
|---|---|
| `闪光` @ (0.945,0.918) | 与 `重新闪光` 同位置，必须精确区分 |
| `第N层` 一类带数字标签 | 剥离数字会让不同层混为一谈 |
| `故事` / `营救` / `方舟城市` | 页面名，彼此不能互相包含（如「故事模式」误判为「故事」） |

## 4. 日志文件布局与诊断工具

### 4.1 文件布局（`Kes.Gui/bin/.../logs`）

| 文件 | 内容 | 用途 |
|---|---|---|
| `analysis.log` | **P0 调优专用**：`[frame]`（每帧耗时/画面差异）、`[click] ok|blocked`（帧龄与差异）、`[suppress]`（抑制统计）、`[confirm]`（弹窗文本）、`[unknown-page]`（OCR 全文）、`[ocr]`（运行时配置） | 标定阈值、追性能问题；不含业务日志，可跨轮次直接对比 |
| `technical.log` | 业务信息、`[activity]`、`[warning]`、`[debug]`、`[performance]` | 追流程与失败原因（**不含 analysis 行**） |
| `runtime.log` | 主窗口显示的重要运行事件 | 人看 |
| `performance.log` | 慢帧分项耗时（有阈值+限流） | 兼容旧的对比口径 |
| `branch-prediction.jsonl` | 动作 → 下一帧消费者的转移样本 | 分支预测标定 |
| `frame-trace-WIN-01.jsonl` | 每帧 JSON（耗时、boxes/lines、四区 mae、route、consumer） | 需要结构化分析时用 |

`analysis` 标签的行**只写 analysis.log**：不进 technical.log，也不进主窗口日志面板（`TaskLogPolicy` 已排除）。

### 4.1.1 常见日志含义

| 日志 | 来源 | 触发条件 |
|---|---|---|
| `休息确认后页面仍未变化，恢复休息判断并允许重新点击`（warning） | `ChaosModeTask.HandlePendingRestConfirmation`（ChaosModeTask.cs:2578） | 点击「休息/冥想」后 `AwaitingRestConfirmation=true`；之后每帧若没看到中心确认弹窗（`HasCenterConfirmation=false`）就一直等待，**超过 `RestConfirmationTimeout=5s`** 仍未出现，就清除状态允许重新点击。它不代表识别失败，只说明"5 秒内没等到确认页"。当前帧周期 2.2~2.5s，5s 只够 2 帧，所以点击被帧龄校验拦下时会连续出现 |
| `画面已变化（…帧龄=…ms），放弃本次点击`（warning） | `ClickPointAsync` | 决策帧到点击之间画面变化超过阈值（整屏 mae≥20 或落点区域≥…）。**帧龄 1.4~1.5s 的主因是路由耗时**（商店/休息 1.05s），2026-10-29 已把活动闪光匹配从 945ms 降到 207ms |
| `[click] blocked ...` / `[click] ok ...`（analysis） | `ClickPointAsync` | 每次点击的判定结果，含帧龄与画面差异，标定阈值的原始数据 |

### 4.2 分析命令

```powershell
# 综合报表：节奏、重复投递、OCR 产出率、settle 阈值标定表
# （自动合并 technical.log + analysis.log，按时间戳排序；旧日志也能分析）
python tools/frame-bus-stats/analyze.py --log-dir "Kes.Gui\bin\Debug\net9.0-windows10.0.19041.0\logs"

# OCR det/rec 拆分与批量化占比
python tools/frame-bus-stats/ocr-split.py

# 对 PNG 跑生产 OCR，输出每行像素框/相对坐标/置信度（定位识别问题最快）
dotnet tools\ocr-probe\bin\Debug\net9.0\ocr-probe.dll <图片.png> [--grep 文本]

# 抓取游戏窗口为 PNG
powershell -NoProfile -ExecutionPolicy Bypass -File tools\frame-bus-stats\capture-window.ps1 -OutFile out.png
```

## 5. 环境注意

- .NET 9 apphost 在本机会 CET fail-fast，新建可执行项目需 `<UseAppHost>false</UseAppHost>`，用 `dotnet <dll>` 运行。
- 完整测试套件有 17 个用例因 `%TEMP%` 目录 `UnauthorizedAccessException` 失败，属环境问题，与本仓库代码无关。
- 重新构建前必须先停掉正在运行的 GUI，否则 `Kes.Gui/bin` 下的 DLL 被锁定，构建报 MSB3027。

## 6. P0 架构改造：消费者独占（串行）模型

**问题**：抓帧循环在后台持续跑，处理器在独立任务里决策/点击，两者并行。任何点击都在和抓帧赛跑，
导致帧龄 1000~2400ms、画面校验频繁误拦、刷新后仍读到旧候选。

**目标契约**：

1. 选定消费者后，**独占执行**，不允许任何并行
2. 消费者需要画面时主动 `CaptureNowAsync()`（同步、加锁、与后台循环互斥）
3. 处理期间后台不更新"最新帧"
4. 消费者结束 → 控制权交回主循环

**改动清单与进度**：

| 模块 | 改动 | 状态 |
|---|---|---|
| `FrameDispatchBus` | 消费模型从"独立 worker + 队列"改为同步回调 | ✅ 2026-10-28：新增 `synchronous` 开关与 `TryPublishAsync`；同步模式不建 worker、不建队列，发布方直接 `await` 消费者，处理完才返回 |
| `WindowsFrameSource` | 新增 `CaptureNowAsync`；与后台循环互斥 | ✅ `CaptureNowAsync` 已就位（P2） |
| 各处理器 | "等下一帧"改为"主动取帧"；删除帧数上限等待 | ✅ 2026-10-29（P4）：处理器本身没有阻塞式"等帧"（只有跨帧计数），真正的等待在运行循环取帧处，已改为主动抓帧，见下 |
| 测试 | 帧总线用例重写 | ✅ 新增 `FrameDispatchBusSyncTests`（8 个）；`RunOnceWaitsForTheConsumerBeforeReturning` 与 `DistinctConsumersExecuteBusinessActionsSerially` 改为同步语义；P4 新增 `NextFrameIsActivelyCapturedInsteadOfWaiting` |

**第一步（低风险）**：动作之后，禁止在"动作那一帧或更早"的帧上再做任何动作；
事件双击豁免。✅ 已完成。

**P3 落地要点（2026-10-28）**：

- `new FrameDispatchBus<T>(..., synchronous: true)` 时：构造**不**创建任何 worker/队列，
  `TryPublishAsync` 在调用方线程上 `await` 消费者；`TryPublish` 在同步总线上直接抛
  `InvalidOperationException`，避免误入队。
- 语义与异步路径一致：`Published` 表示负载所有权移交给消费者（由消费者 `Dispose`），
  其余结果（`NoConsumer` / `Rejected`）仍由调用方释放。
- 消费者抛异常 → 上报 `ConsumerFailed`，返回 `Rejected`，总线不进入 faulted 状态，下一帧继续。
- ~~同步模式没有超时看门狗~~ → 2026-10-29 已补，见下方 P4 补充。
- `ChaosModeTask` 增加 `synchronousFrameBus` 参数（默认 `true`，`TaskModuleCatalog` 显式传入），
  帧总线创建时打印 `[frame] 帧总线运行在同步派发模式：消费者独占执行，处理完成后才取下一帧。`
- `FrameDispatchBus.IsCompleted` 在同步模式下只在释放后为真，避免 `ChaosModeTask` 每帧重建总线。
- 回归：全量 `543` 用例（新增 8 个同步总线用例）里失败数与改造前**完全相同**（继承的 35 个既有红），无新增失败。
  其中 5 个 `ChaosModeTaskFrameBusTests` 红是历史遗留（断言 `总线继续投递帧 #N` 等已删除的日志文本），与本改造无关。

**P4 落地要点（2026-10-29）**：

- 处理器里没有 `GetNextFrameAsync`/`WaitNextAsync` 这类阻塞等帧调用（只有 `AssignmentRecognitionMaxFrames`
  这类跨帧计数），所以"处理器等下一帧"实际发生在 `RunFrameBusOnceAsync` 的取帧入口。P4 改的是这里。
- 取帧改为**主动抓帧**：每轮先 `context.CaptureFrameNowAsync(1s)`（唤醒抓帧循环、等到序号前进），
  拿到的是"动作之后才拍的画面"；测试替身不实现该能力时返回 `null`，自动回退到原来的
  `GetLatestFrameAsync` / `GetNextFrameAsync(250ms)` 路径，行为不变。
- 首帧也走主动抓帧：不再接受空闲抓帧循环里可能很旧的缓存帧。
- 去掉的隐性开销：空闲抓帧间隔 600ms，旧路径先等 250ms 超时、再 `TryPeekLatestFrame()` 阻塞最多 200ms；
  现在直接唤醒抓帧循环，通常 50~150ms 拿到新帧。
- `analysis.log` 的 `[frame]` 行新增 `src=now|wait|latest`，可直接看出这一帧是主动抓的还是回退等来的。
- 动作后的新鲜度仍由两层保证：`CaptureNowAsync` 保证截图发生在动作之后；`ClickPointAsync` 的
  `帧龄 / 画面差异` 校验保持原样。
- 回归：全量 `544` 用例里失败数仍是继承的 35 个，无新增失败。

**P4 补充：同步 watchdog 与运行时间日志（2026-10-29）**：

- 同步消费者**有超时**了，默认 **10 秒**（`ChaosModeTask.SynchronousConsumerTimeout`，异步队列路径仍是 30s）。
  取值依据：一个处理器只会计算+点击，单次点击含帧龄探测 ≤200ms、事件双击间隔 150ms、
  装备/选人流程最多 4~6 次点击，真实最坏 ≈1.3s；10s ≈ 5~7 倍余量，同时约等于 8~10 个帧周期，
  真卡死能在一个屏幕周期内暴露，而不是无限停住。
- 超时行为分两步，**不破坏串行契约**：
  1. 到点先取消消费者的 token（等待中的 `Task.Delay`/`WaitAsync` 会解开），并上报
     `ConsumerTimeout`，消息里带**实际已运行毫秒数**；
  2. 发布方**继续等待**消费者真正退出后才返回 `Rejected`。绝不抛弃它——被抛弃的处理器晚到的点击
     会和下一帧抢画面，正是同步模式要消灭的并行。
  如果消费者完全不响应取消（例如死循环），进程仍会停住，但日志里已有 `ConsumerTimeout` 和运行时长，
  能直接定位；这是唯一无法用协作式取消解决的形态。
- `[frame]` 行新增两个字段，用于标定超时：
  - `handle=<ms>`：本轮同步消费者的执行时长（异步路径下≈0）；
  - `run=<h:mm:ss>`：本次运行已持续的时间。
- 标定方法：跑一轮后看 `analysis.log` 的 `handle=` 分布；若 p99 > 2s，把超时提到 `max(10s, 5×p99)`；
  若长期 < 300ms，可以降到 6s 让卡死暴露更快。
- 回归：全量 `546` 用例（新增 2 个超时用例）里失败数仍是 35 个既有红，无新增失败。

**后续（可选）**：删除异步队列路径（`RunConsumerAsync`、`CoalesceStaleDeliveries`、30s 看门狗及
`FrameDispatchBusTests` 的队列用例），把总线固定为同步消费。这一步只做减法，但会改变十余个测试，
建议单独一轮。
