# 帧分支预测与日志分层

## 目标

当前帧总线每收到一帧都会重新 OCR、路由和投递。对于高度稳定的操作链，例如：

    点击跳过 -> 中心确认
    点击事件选项 -> 下一事件页
    点击继续 -> 结算或路线页

反复执行全图 OCR 会增加处理时间。分支预测的目标是记录“动作 -> 下一帧消费者”的真实转移关系，在样本足够稳定后，优先缩小下一帧的 OCR 区域；预测失败时仍回退到全图 OCR。

## 当前阶段：先学习，不跳过识别

当前版本只收集和分析分支，不根据预测直接跳过截图或 OCR，也不根据预测直接点击。

原因：

1. 中心确认和连续页面变化存在动画、OCR 抖动及延迟。
2. 错误的区域裁剪比多一次 OCR 更危险，可能漏掉确认按钮或误点其他页面。
3. 必须先积累真实样本，确认同一动作确实稳定进入同一消费者。

因此当前优化边界是：

- 总线每一帧仍正常截图。
- 全图 OCR 仍是最终兜底。
- 分支预测只用于生成分析记录和计算置信度。
- 后续只允许已达标分支启用局部 OCR，不允许直接跳过按钮语义判断。

## 采样模型

每个动作记录以下信息：

- 会话与运行 ID。
- 来源消费者、路由、帧号和页面指纹。
- 动作键、动作文本及是否预期中心确认。
- 下一帧消费者、路由、帧号和页面指纹。
- 下一帧是否实际出现中心确认。
- 两帧序号差、截图延迟和处理时间。
- 聚合键、样本数、目标命中数、置信度。
- 是否达到可信阈值，以及是否第一次达到阈值。

动态文本会归一化。例如：

    选择命运「第一项」
    选择命运「第二项」

会聚合到同一个动作类别，避免每个选项形成独立且样本不足的规则。

## 可信阈值

默认条件：

- 至少 5 个样本。
- 同一目标消费者的占比至少 80%。

达到条件时只输出一次 `branch-summary`，后续样本继续更新统计，但不会反复输出同等摘要。

## 异步时序

截图轮询和消费者处理是异步的，存在以下顺序：

1. 动作已经点击，但消费者还没登记动作。
2. 下一帧已经被 OCR 并观察。

如果转移记录器只保存一个“待关联动作”，第二种顺序会漏采样，甚至把后续帧关联错。

当前实现会短期缓存最近观察到的帧。动作登记后，从缓存中寻找：

- 同一会话和运行。
- 帧序号大于动作来源帧。
- 截图时间不早于动作实际发生时间。
- 仍在 8 秒关联窗口内。

找到后立即补全转移样本。缓存最多保留 32 帧，过期帧自动丢弃。

## 日志分层

日志目录默认位于 GUI 输出目录的 `logs` 下。

| 文件 | 内容 | 是否显示在主窗口 |
| --- | --- | --- |
| `runtime.log` | 重要运行日志、警告、错误、进度 | 是 |
| `technical.log` | 完整技术日志，包括 `debug`、`activity` | 否 |
| `performance.log` | OCR、路由、排队和截图耗时 | 否 |
| `branch-prediction.jsonl` | 分支转移样本和可信摘要，每行一个 JSON | 否 |
| `collect\collect-yyyyMMdd.jsonl` | 分支预测采集记录（run / frame / action），见下文「数据采集」；不进 `technical.log` | 否 |

主窗口不再展示高频的 `debug`、`activity`、`performance`、`branch` 和 `branch-summary`。系统状态展示仍由会话状态通道独立更新，不依赖这些日志。

文件写入使用后台批量队列，界面线程只负责入队，避免日志磁盘 I/O 阻塞截图和操作。

## 后续启用条件

后续启用预测优化时，建议按以下顺序：

1. 只对 `branch-summary` 中已经可信的分支启用。
2. 只缩小 OCR 区域，不直接下发点击。
3. 局部 OCR 未命中时立即回退全图 OCR。
4. 页面指纹、消费者或确认状态与预测不一致时放弃预测。
5. 每个版本保留关闭预测的开关，并对旧路径运行回归测试。

## 数据采集（实机连续运行）

为了以后做「分支预测 + 区域 OCR」，先在实机上连续跑几天收集数据，再按数据决定先做哪些页面。采集**只记录，不改变任何决策、点击、等待和 OCR 调用次数**；采集代码里的异常全部吞掉（最多每 5 分钟记一条 warning），不影响帧循环。

第一晚（2026-12-28，728 个动作）的结论：帧循环时间里取帧等待占 62%（OCR 33%、路由 5%），对可信跳转做区域 OCR 估算只省 3.7% 的 OCR。所以 v2（批次 W6）加了 **settle 记录**（每次点击之后的等待时间线）和**等待过程截图**，用来判断分支预测能不能缩短点击后的等待（预测到下一页后，在等待期间用小区域确认它已经出现，就提前结束）。

### 文件位置

- 任务（`Kes.Tasks\ChaosModeTask.Collect.cs`）通过日志通道发出 JSON 行，tag 为 `collect`（`ChaosModeTask.CollectLogTag`），记录由 `Automation.Core\Diagnostics\BranchCollectRecorder` 构建。任务本身不写文件，单元测试不会写出假数据；也不进 `TaskContext.GetRecentLogs()`（决策快照的「最近日志」）。
- 界面写到 GUI 输出目录 `logs\collect\collect-yyyyMMdd.jsonl`，按记录 `t` 的本地日期分文件。collect 行**不进** `technical.log`、`runtime.log`，也不显示在主窗口日志列表（`TaskLogPolicy`）。
- 程序启动时，以及跨天后第一次写入时，把今天之前的 `collect-*.jsonl` 压成 `.jsonl.gz`（压缩成功再删原文件；同一天已有 `.gz` 时追加一个 gzip 成员），并删除日期早于 30 天前的采集文件。只处理这个目录里符合 `collect-yyyyMMdd.jsonl(.gz)` 命名的文件。

### 记录格式

每行一个 JSON 对象，`k` 是记录类型（永远是第一个字段），`v` 是格式版本（当前 2：v2 增加了 settle 记录，run / frame / action 的字段没变；分析脚本 v1、v2 都读）。批次 W7 在 v2 里加了三处新字段（版本号不变，旧字段不变）：action 的 `in`、frame 的 `cap`、settle 轮询的第 6 项，见下面「输入与抓帧耗时细分」。时间 `t` 是 ISO-8601 本地时间带时区，精确到毫秒（`2026-12-28T14:03:05.123+08:00`）。拿不到的值写 `null`。

**run**：每次运行（RunId）第一次取帧时一条。

| 字段 | 含义 |
| --- | --- |
| `t` `sid` `run` | 时间、会话 ID、运行 ID |
| `ver` | 应用版本（入口程序集 InformationalVersion，没有则 Version） |
| `cores` | `Environment.ProcessorCount` |
| `ocrThreads` `ocrCfg` | OCR 线程数和 `IOcrDiagnosticsProvider.RuntimeConfiguration`（如 `threads=3 batch=0 detSide=960 ep=cpu`） |
| `stable` `settleMs` `adaptive` | 稳定模式、点击后等待毫秒、点击后自适应等待 |
| `lang` `season` | 游戏语言、赛季内容 |

**frame**：每个经过完整路由的决策帧一条（包括 NoConsumer；中心探测未命中、直接进入下一轮的帧没有路由，不记）。

| 字段 | 含义 |
| --- | --- |
| `t` | 截图时间 |
| `sid` `run` `seq` | 会话、运行、帧序号 |
| `w` `h` | 帧尺寸（像素） |
| `stable` | 本帧是否稳定模式 |
| `src` | 识别结果来源：`full` 整屏 OCR（含中心探测未命中后的整屏回退）、`reuse` 复用上一帧识别、`probe-footer` 底部按钮条局部 OCR、`probe-center` 中心确认弹窗局部 OCR |
| `route` | 本帧消费者（consumerId），无则 `null` |
| `routes` | 全部候选路由 id，按优先级 |
| `pub` | 帧总线投递结果：`Published` / `NoConsumer` / `QueueOverflow` / `Rejected` |
| `fp` | 页面指纹（OCR 文字 + 位置桶的 SHA-256） |
| `chg` | 与上一帧的整屏差异（64×36 灰度签名的平均绝对亮度差），1 位小数 |
| `wait` `ocr` `det` `rec` `routeMs` `pred` | 取帧等待、OCR 合计、检测、识别、路由、路由谓词耗时（毫秒取整）。`reuse` 帧和测试替身没有 OCR 统计，`det` `rec` 为 `null` |
| `boxes` `nLines` | 检测框数、识别行数（同上，可能为 `null`） |
| `cap` | 这一帧的抓帧耗时细分（批次 W7，对象，字段见「输入与抓帧耗时细分」）；帧源不提供（测试替身）时为 `null` |
| `prev` | 这一帧截图之前最近一次输入：`{route, key, action, seq, ms, n}`。`key` 动作键，`action` 归一化动作描述，`seq` 动作所在帧，`ms` 动作完成到本帧截图的毫秒数，`n` 是动作之后的第几个决策帧（从 1 开始）。本轮还没有动作为 `null` |
| `lines` | OCR 行：`[text, x, y, w, h, score]`，x/y/w/h 是 0–1 相对坐标（4 位小数），score 3 位小数。局部 OCR 的行已换算成整帧坐标 |
| `same` | 与同一 sid+run 上一条 frame 的行完全相同（文字和框相同）时，写上一条的 `seq` 代替 `lines` |

**action**：每次真正发出的输入一条（点击在 `WriteClickSample` 处记，拖动 / 滚动 / 按键在 `MarkInputDispatched` 处记；普通点击两处都会经过，只记一条）。

| 字段 | 含义 |
| --- | --- |
| `t` | 输入完成时间（`TaskContext.LastInputCompletedAt`） |
| `sid` `run` `seq` | 会话、运行、决策帧序号 |
| `route` `key` | 消费者 id、动作键（`ResolveActionBoundaryKey` 的结果，不走动作边界的路由为 `null`） |
| `action` | 归一化动作描述，规则与 `FrameBranchTransitionTracker` 聚合键相同（`FrameBranchTransitionTracker.NormalizeAction`：引号内文字换成 `<value>`，数字换成 `#`，空白压缩） |
| `raw` | 原始动作描述，截断到 120 字符 |
| `x` `y` | 点击相对坐标（4 位小数），非点击为 `null` |
| `expectCenter` | 这次输入后是否预期出现中心确认 |
| `in` | 这次输入的耗时细分（批次 W7，对象，最后一个字段，见「输入与抓帧耗时细分」）；拿不到为 `null` |

**settle**（v2）：稳定模式下每次输入（点击、拖动、滚动、按键）之后第一次取帧时一条（`AcquireStableFrameAsync`），记这次等待的时间线。只记录，不改变等待。和触发它的 action 记录用 `sid`、`run`、`seq`、`t` 对上；写在下一条 frame 记录之前。

| 字段 | 含义 |
| --- | --- |
| `t` | 输入完成时间（= action 记录的 `t`）；下面的毫秒数都从它算起 |
| `sid` `run` `seq` | 会话、运行、决策帧序号（发出这次输入的那一帧，= action 记录的 `seq`） |
| `route` `key` `action` | 对应 action 记录（同一 sid + run 里时间不晚于 `t` 的最近一条）的消费者、动作键、归一化动作；本轮还没有 action 为 `null` |
| `alag` | `t` − 那条 action 的时间（毫秒）。0 表示正好是那次输入；大于 0 说明最后一次输入没有记 action |
| `settleMs` `adaptive` `minMs` | 「点击后等待毫秒」、是否「点击后自适应等待」、自适应的最短等待（关闭时 `null`） |
| `dms` | 决策帧开始拍摄距输入（负数，决策帧在输入之前拍） |
| `ams` | 开始取帧距输入（处理器发出输入之后又忙了多久） |
| `polls` | 每次自适应轮询一项：`[ms, 与决策帧差异, 与上一张轮询帧差异, 抓帧耗时, 与最后那一帧的差异, 抓帧细分]`（第 6 项是批次 W7 加的，与 frame 的 `cap` 同形，帧源不提供时为 `null`；W7 之前的记录只有 5 项）。`ms` 是轮询帧开始拍摄距输入；差异都是整屏 64×36 灰度签名的平均绝对亮度差（同 frame 的 `chg`，1 位小数），算不出来为 `null`（第一张没有上一张；不是 BGRA 帧或比最短等待早的帧都为 `null`）。最后一项在等待结束后才算：很小说明那时画面已经是最后决策用的样子 |
| `stop` | 轮询为什么停 / 没开始：`settled` 已切换并停稳（提前结束）、`deadline` 剩下的时间不够再拍一张、`short` 最短等待 + 90 ms 已超过设定值（没有轮询）、`no-decision` 没有决策帧可比、`no-capture` 帧源不能主动抓帧、`off` 关闭了自适应 |
| `end` | 等待结果：`early` 提前结束、`full` 等满设定值后抓帧、`passed` 开始取帧时设定值已经过了（没有等）、`timeout` 没拿到合格的新帧（这一轮跳过） |
| `rej` | 等满之后抓到、但太早或不比上一帧新而丢掉重拍的帧数 |
| `fseq` `fms` `fchg` `fcap` | 最后拿去做决策的帧：序号、开始拍摄距输入、`[与决策帧差异, 与最后一张轮询帧差异]`、那次抓帧耗时（取的是后台抓帧循环的帧时为 `null`）。提前结束时就是最后一张轮询帧；超时都为 `null` |
| `waitMs` | 这次取帧从开始到返回的毫秒数（`ams + waitMs` = 距输入多久才拿到决策帧） |
| `img` `nImg` `imgSkip` | 等待过程截图的路径前缀（zip 内路径，后面接 `-<序号>-<ms>.png`）和张数；没存时 `img` 为 `null`、`nImg` 为 0，`imgSkip` 是原因：`off`（没有截图存储、采集关闭）、`quota`（这个动作本次运行已存 3 次）、`limit`（截图目录超过 300 MB）、`queue-full`（后台写盘队列满了，丢掉） |

例（第一晚 23:17:39 那种情况：设定 300 ms，只来得及在 205 ms 轮询一张，那张抓帧花了 850 ms、还是旧页面；等满后最后那一帧在 1868 ms 才拍到）：

```json
{"k":"settle","v":2,"t":"2026-12-28T23:17:39.934+08:00","sid":"WIN-01","run":"RUN-1","seq":412,"route":"dispatch-support","key":null,"action":"派遣支援选项为空，直接选择<value>（不刷新）","alag":0,"settleMs":300,"adaptive":true,"minMs":200,"dms":-2274,"ams":3,"polls":[[205,2.3,null,850,36.1]],"stop":"deadline","end":"full","rej":1,"fseq":416,"fms":1868,"fchg":[37.7,35],"fcap":790,"waitMs":2653,"img":"diagnostics/collect-frames/20261228/dispatch-support__派遣支援选项为空，直接选择-value-（不刷新）/412","nImg":3,"imgSkip":null}
```

### 输入与抓帧耗时细分（v2，批次 W7）

第一晚每次点击 `[click] sent … input=` 中位 807 ms（几乎是常数），帧等待里抓帧约 0.8 s 一次。为了找出花在哪一步，每次输入、每次抓帧都分段计时，写进 action 的 `in`、frame 的 `cap`、settle 轮询的第 6 项，以及 analysis 日志的 `[click] sent` / `[input] sent` 行。**只多读几次 Stopwatch，不改变输入、抓帧的顺序和时机。** 毫秒保留 1 位小数，拿不到的段写 `null`。代码：`Automation.Core\Targeting\IInputDiagnosticsProvider.cs`（`InputCallStats`、`WindowResolveStats`）、`Automation.Core\Frames\IFrameCaptureDiagnostics.cs`（`FrameCaptureStats`）、`Automation.Targets.Windows\WindowsTimingTraces.cs`（`InputCallTimer`、`CaptureTimer`）、`Kes.Tasks\ChaosModeTask.InputTiming.cs`。

**action 的 `in`**（字段按这个顺序）：

| 字段 | 含义 |
| --- | --- |
| `kind` | 输入种类：`click` / `swipe` / `scroll` / `key` / `text` |
| `via` | 实际发出方式：`post`（PostMessage 后台消息）、`foreground`（前台 SendInput；PostMessage 失败后退回前台时也是它，那时 `post` 是失败那次花的时间）；输入通道不提供细分（测试替身）为 `null` |
| `log` | 点击前写的两条日志（analysis 的 `[click] ok` 和 activity）；只有点击有 |
| `call` | TaskContext 等输入通道发完（`IInputSink.ClickAsync` 等，包含下面 `gate` 到 `fg` 各段） |
| `gate` | 等输入通道的串行锁（`WindowsInputDispatcher._operationGate`，另一个输入还没发完时才会等） |
| `res` `win` | 找目标窗口句柄（`ResolveWindowHandle`，含 `IsWindow` 检查）和它的细分（见下面 `win`） |
| `post` | PostMessage 那一步（含坐标换算；拖动含按设定时长的分段等待）；没走 PostMessage 为 `null` |
| `fg` | 前台 SendInput 那一步（含切前台、SetCursorPos）；没走前台为 `null` |
| `sink` | 输入通道里一共花的时间（≈ `gate + res + post + fg`）；`call − sink` 是 TaskContext 到通道之间的其余部分 |
| `mark` | TaskContext 记下输入完成时间（`MarkInputCompleted`） |
| `smp` | 写路由样本（`route-samples.jsonl` 那一行，`WriteClickSample` 的前半）；只有点击有 |
| `tot` | 点击：从点击计时开始（即 `[click] sent … input=` 的起点，点击前日志之前）到开始写这条 action 记录（≈ `log + call + mark + smp`）；非点击：`call + mark` |
| `col` | 采集（`OnClick` / `OnInputMarked`）从开始到写这个字段花的时间，包含组装这条记录本身，不含最后交给日志通道 |

**frame 的 `cap`、settle 轮询第 6 项**（同形，字段按这个顺序）：

| 字段 | 含义 |
| --- | --- |
| `be` | 实际出图的方式：`PrintWindow` / `BitBlt` / `WindowsGraphicsCapture` |
| `wake` | 抓帧循环抓这一帧之前是怎么醒的：`first` 第一帧；`now` 被主动抓帧 / 窥视请求唤醒（`CaptureNow`、`TryPeekLatest`，稳定模式的轮询帧都是这种）；`interval` 有消费者在等新帧，按抓帧间隔到点；`idle` 没人等，按空闲间隔到点 |
| `wait` `plan` | 上一次抓帧结束到这次开始，抓帧循环空等了多久，以及那次等待的上限（抓帧间隔或空闲间隔）；第一帧都是 0。不算在 `tot` 里。消费者等这一帧的时间是 frame 的 `wait`（毫秒取整），两者不同 |
| `res` `win` | 找目标窗口句柄和它的细分 |
| `grab` | 实际抓取：PrintWindow / BitBlt（含 GetWindowRect、GDI 资源准备）；WGC 是会话准备 + 等帧池出帧 |
| `cvt` | 像素读出、复制、裁剪：GetDIBits + 裁到客户区；WGC 是 CopyResource + Map + 复制 + 裁剪 |
| `fb` | 先试的方式失败或全黑、换下一种之前花的时间（自动模式按 WGC → PrintWindow → BitBlt 的顺序试）；没有换为 `null`。换了以后 `grab` `cvt` 只算最后出图的那一种 |
| `tot` | 从这次抓帧开始（找窗口之前）到这一帧组好、准备发布（≈ `res + fb + grab + cvt` + 全黑检查等） |

**`win`**（`in.win`、`cap.win`）：一次找窗口句柄的细分。Windows 会话每次输入、每次抓帧都会重新找一次（`WindowsTargetDiscovery.TryResolveWindowHandle`：EnumWindows，对每个可见窗口读进程名，进程名是游戏 / 模拟器时再读进程路径）。会话绑定了固定句柄时 `fixed` 为 `true`、计数都是 0。

| 字段 | 含义 |
| --- | --- |
| `n` | EnumWindows 回调过的顶层窗口数（找到目标就停） |
| `q` `name` | 走到「读进程名」（`Process.GetProcessById` + `ProcessName`）的窗口数、这些查询合计的毫秒数 |
| `pq` `path` | 读进程路径（`Process.MainModule`）的次数和合计毫秒数：只有游戏 / 模拟器进程的窗口才读 |
| `hit` | 命中的那个窗口在候选判断里花的毫秒数（含它的进程名、进程路径查询）；没找到为 0 |
| `found` `fixed` | 找到了目标窗口；会话用的是固定句柄、没有枚举 |

例（照第一晚的量级：找窗口 801 ms，其中读游戏进程路径 797 ms）：

```json
{"k":"action", …,"expectCenter":true,"in":{"kind":"click","via":"post","log":0.1,"call":801.4,"gate":0,"res":801.1,"win":{"n":143,"q":21,"name":3.2,"pq":1,"path":797,"hit":797.8,"found":true,"fixed":false},"post":0.2,"fg":null,"sink":801.3,"mark":0,"smp":0.1,"tot":801.6,"col":0.2}}
{"k":"frame", …,"nLines":5,"cap":{"be":"PrintWindow","wake":"now","wait":3,"plan":600,"res":805.2,"win":{"n":143,"q":21,"name":3.2,"pq":1,"path":797,"hit":797.8,"found":true,"fixed":false},"grab":38.5,"cvt":9.1,"fb":null,"tot":853.2},"prev":{…},"lines":[…]}
```

analysis 日志里同样的细分（字段名与 `in` 相同）：

- 点击：`[click] sent msg="…" input=802ms log=0.1 call=801.4 via=post gate=0.0 res=801.1(win=143 q=21 name=3.2 pq=1 path=797.0 hit=797.8) post=0.2 mark=0.0 smp=0.1 col=0.2`。`input=` 和以前一样（点击前日志之前到写完采集）；这里的 `col` 是采集 `OnClick` 的全部时间（含交给日志通道）。输入通道不提供细分时是 `call=… via=- mark=…`；固定句柄写 `res=0.0(fixed)`，没找到窗口在括号里加 `not-found`。「本次画面变化由上一次动作造成」那条路径（`[click] skip-check`）以前没有 `[click] sent` 行，现在也写一行。
- 拖动、滚动、按键：发出后写一行 `[input] sent kind=scroll msg="…" input=12ms call=11.9 via=post gate=0.0 res=11.6(…) post=0.2 mark=0.0`（`input=` 是 `call + mark`），同一次输入只写一次。

### 等待过程截图（v2）

为了离线验证「下一页的锚点区域什么时候能认出来」，稳定模式下对每个（动作 route + 归一化动作）每次运行最多保存 3 次完整的等待过程：决策帧 + 每张轮询帧 + 最后拿去做决策的帧（提前结束时就是最后一张轮询帧，不重复存）。

```
diagnostics\collect-frames\
  20261228\                                            输入时间的本地日期
    dispatch-support__派遣支援选项为空，直接选择-value-（不刷新）\   <route>__<归一化动作>（非法字符和空白换成 -，各截到 40 字）
      412-0-0.png       决策帧（seq 412，在输入之前拍，ms 固定写 0）
      412-1-205.png     第 1 张轮询帧（输入后 205 ms 开始拍）
      412-2-1868.png    最后拿去做决策的帧（输入后 1868 ms）
      612_2-0-0.png     同一目录里 seq 已经用过（另一次运行）时写成 <seq>_2、_3…
```

- 文件名 `<seq>-<序号>-<ms>.png` 和 settle 记录对得上：`img` 是 `diagnostics/collect-frames/<日期>/<目录>/<seq>`，`nImg` 是张数，序号 0 是决策帧、之后按拍摄顺序，文件名里的 ms 就是 `polls` 每项的第一个数（最后一张是 `fms`）。一次等待最多 12 张：决策帧 + 前 10 张轮询帧 + 最后的帧（`polls` 里照样全记）；不是 BGRA 或比最短等待早的轮询帧不存图。
- 格式：缩小到宽 960（1600×900 → 960×540，面积平均）的 8 位灰度 PNG（每行 Up 滤波、Optimal 压缩，用现有的 PNG 编码器，没有新包）。10 张实机截图实测平均 202 KB（88–335 KB）；彩色 960×540 每张 0.5–0.9 MB，一晚就会超过上限。离线 OCR 和整屏签名都只用亮度。
- 不拖慢轮询：轮询时只留帧的引用（抓帧每次都是新数组，不复制），等待结束后整批放进后台队列（容量 2 批，一批最多 12 张整帧引用、约 70 MB）就返回（入队实测 < 4 ms，含第一次调用的 JIT）；缩小、编码、写盘在后台线程（实测 35 ms/张）。队列满了这一批就丢（`imgSkip = queue-full`），名额还回去。
- 总量上限 300 MB（整个 `collect-frames` 目录，启动后第一次写入前扫描一次已有文件）：超过就不再存、记一次 warning（「等待过程截图已达上限…导出后删掉这个目录即可重新开始保存」），采集记录照常写。写盘失败最多每 5 分钟记一次 warning。
- 开关和「采集分支预测数据」是同一个：关了就不存（已经排队的会写完）。没有界面（测试）时任务拿不到截图存储，`imgSkip = off`。
- 一晚的量（按第一晚 728 个动作、约 1 小时、3 次运行估算）：每次运行每个动作最多 3 次，共约 307 次等待会存图。第一晚的设定（300 / 200 ms）下每次等待 2–3 张（设定 300 ms 时一张轮询帧、200 ms 时没有轮询），约 760 张 × 202 KB ≈ **150 MB**；抓帧本身要 0.8 s 左右，即使设定 800 ms 也只有 1 张轮询帧，约 920 张 ≈ 185 MB。抓帧如果快到 60 ms 一张、设定 800 ms，每次等待约 8 张，约 500 MB，后半夜会到 300 MB 上限停存。

### 体积估算

- 实测（`BranchCollectRealScreenshotTests`，8 张测试截图 + 真实 OCR）：整屏截图的 frame 记录 0.7–4.0 KB，4 张 1600×900 截图平均 2.6 KB（选卡页 72–76 行约 3.9 KB，确认页 7 行 0.7 KB）；构建 + 序列化每帧 3–90 µs。`same` 去重的帧约 0.5 KB；action 记录约 0.3 KB。
- 8 小时连续运行（稳定模式每个决策约 1.0–1.6 秒，约 1.8 万–2.9 万帧）：未压缩约 50–80 MB；过了当天压成 gzip 后约 7–20 MB（压缩率按 4–8 倍估，实际取决于页面重复程度）。保留 30 天。
- settle 记录每条约 0.5 KB（每张轮询帧多约 25 字节），每个动作一条：第一晚 728 个动作约 0.4 MB。
- 批次 W7 的耗时细分：action 的 `in` 约 0.25 KB、frame 的 `cap` 和每张轮询帧的第 6 项各约 0.21 KB（frame 记录平均 2.6 KB → 约 2.8 KB，增加不到 10%）。等待过程截图另算，见上一节（一晚约 150–200 MB，上限 300 MB，不自动删除）。

### 开关与导出

- 「开发测试」页「分支预测数据采集」卡片：开关「采集分支预测数据」（默认开，保存在 `%LOCALAPPDATA%\KesAutomation\configs\app-preferences.json`）。关闭后界面不再写 collect 文件（任务仍照常运行）。
- 卡片状态每 5 秒最多刷新一次：今天已采集的帧记录数、共几天、占用多少 MB。
- 「打开采集目录」打开 `logs\collect`。「导出采集数据」在后台打包 `diagnostics\collect-export-yyyyMMdd-HHmmss.zip`，内容：`logs/collect/*`、`logs/branch-prediction.jsonl`、`logs/route-samples.jsonl`、`logs/frame-waste.jsonl`、`logs/performance.log`、`logs/analysis.log`、`frame-samples/`、`diagnostics/collect-frames/`（等待过程截图，不含正在写的 `.tmp`）（存在才放；正在写的文件用共享读打开）。打包前状态文字先显示文件数和总大小（「正在打包采集数据（N 个文件，约 X MB）…」）；完成后显示 zip 路径和大小，zip 达到 100 MB 时再提示「zip 较大…只需要文字数据时可以删掉 diagnostics/collect-frames/ 和 frame-samples/」。「打开所在目录」定位到 zip。

### 分析脚本

`tools\collect-report\report.py`（只用 Python 标准库）读导出的 zip、解压后的目录或单个文件，自动识别 `.jsonl` / `.jsonl.gz`，输出中文 Markdown 报告：

```powershell
python tools\collect-report\report.py diagnostics\collect-export-20261228-140305.zip -o collect-report.md
python tools\collect-report\report.py logs\collect --min-samples 20 --min-share 0.95
```

报告包括：数据概况（天数、运行次数、记录数、路由数、`src` 分布）；每个路由的 OCR 耗时（占比、ocr/det/rec 中位数和 p90、行数中位数）；跳转表（`prev.n = 1` 的帧按上一动作分组，样本 ≥ 30 且最多目标占比 ≥ 0.98 标「可信」，动作键里的数字默认归一化成 `#`）；每个路由的锚点文字候选（≥ 95% 的帧里都出现的文字、中位位置和范围、其他路由同一位置附近出现的误判风险）；区域 OCR 预估收益（估算模型写在报告里：det 按区域面积比例、rec 按区域内行数 × 每行耗时）。阈值和估算参数都能用命令行调整（`--help`）。

v2 新增三节：

- **6. 帧循环时间拆分**：wait / ocr / route 的总量、占比、每帧中位数和 p90；wait 再拆成「动作后第 1 帧」和其他帧。
- **7. 跳转表（动作 → 动作后第一个有路由的帧）**：跳过动作之后没有路由的过渡帧，取第一个有路由的决策帧（附它是动作后第几帧、距动作多少 ms 的中位数）；下一次动作之前都没有有路由的帧单独计数；和第 3 节对比覆盖率。
- **8. 点击后等待（settle 记录）**：每种动作（route, key, action）的样本数、early / full / passed / timeout 次数、轮询张数、画面**开始变化**（与决策帧差异 > 8）的时间、**停稳**（变化了并且与上一张观测帧差异 < 2.5，或与最后那一帧差异 < 2.5）的时间、**取到帧**（`ams + waitMs`）的时间，都给中位数 / p90；以及估算的「停稳就结束等待可省」和「开始变化就结束等待可省」（取到帧 −（那一帧开始拍摄 + 它的抓帧耗时））。概要里有结果和轮询结束原因的分布、设定值分布、轮询 / 最后那一帧的抓帧耗时、存了多少截图。阈值用 `--change-threshold` `--still-threshold` 调。`tools\collect-report\sample\` 是合成样例（`make_sample.py` 生成），`test_report.py` 用它自检。

批次 W7 新增：

- **9. 输入与抓帧耗时（in / cap）**：9.1 每种输入（click / swipe / scroll / key）各段（`log` `gate` `res` `post` `fg`、`rest` = `call − sink`、`mark` `smp` `col`）的样本数、中位 / p90、合计和占比，以及找窗口细分（枚举窗口数、读进程名次数和耗时、读进程路径的次数和中位 / p90）；9.2 抓帧各段（`res`、其中读进程路径、`fb` 次数、`grab` `cvt`、其他 = `tot − res − fb − grab − cvt`、`tot`、抓之前空等），决策帧（frame 的 `cap`）和轮询帧（settle 轮询第 6 项）分开、按后端（`be`）分行；9.3 每类耗时最大的几段和「去掉最大的一段能省多少」的估算：输入整段算省下（处理器串行），决策帧按每帧 min(frame 的 `wait`, 这一段) 算，轮询帧只给合计和每张中位数（少的是每张轮询的耗时，不直接等于少等）。没有 `in` / `cap` 的数据（W7 之前）这一节只写一句说明。

### 隐私

采集文件里只有游戏画面上的 OCR 文字和文字框坐标、路由名、动作描述、耗时，以及会话 / 运行 ID、应用版本、CPU 核数和任务配置里的几个开关。不含截图像素、窗口标题、账号、键盘输入内容或系统用户名；画面上本来就显示的文字（例如游戏内昵称）会和其他文字一样被 OCR 记下。导出 zip 里的 `frame-samples/` 是已有的派发样本截图（游戏画面）和它们的 OCR 结果，其余几个日志是已有的诊断日志（耗时、路由、分支样本）；不想发送截图可以在导出后从 zip 里删掉 `frame-samples/`。v2 的 `diagnostics/collect-frames/` 也是游戏画面截图（缩小的灰度图，用户已同意采集），同样可以从 zip 里删掉。
