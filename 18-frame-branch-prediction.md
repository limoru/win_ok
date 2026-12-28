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

### 文件位置

- 任务（`Kes.Tasks\ChaosModeTask.Collect.cs`）通过日志通道发出 JSON 行，tag 为 `collect`（`ChaosModeTask.CollectLogTag`），记录由 `Automation.Core\Diagnostics\BranchCollectRecorder` 构建。任务本身不写文件，单元测试不会写出假数据；也不进 `TaskContext.GetRecentLogs()`（决策快照的「最近日志」）。
- 界面写到 GUI 输出目录 `logs\collect\collect-yyyyMMdd.jsonl`，按记录 `t` 的本地日期分文件。collect 行**不进** `technical.log`、`runtime.log`，也不显示在主窗口日志列表（`TaskLogPolicy`）。
- 程序启动时，以及跨天后第一次写入时，把今天之前的 `collect-*.jsonl` 压成 `.jsonl.gz`（压缩成功再删原文件；同一天已有 `.gz` 时追加一个 gzip 成员），并删除日期早于 30 天前的采集文件。只处理这个目录里符合 `collect-yyyyMMdd.jsonl(.gz)` 命名的文件。

### 记录格式

每行一个 JSON 对象，`k` 是记录类型（永远是第一个字段），`v` 是格式版本（当前 1）。时间 `t` 是 ISO-8601 本地时间带时区，精确到毫秒（`2026-12-28T14:03:05.123+08:00`）。拿不到的值写 `null`。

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

### 体积估算

- 实测（`BranchCollectRealScreenshotTests`，8 张测试截图 + 真实 OCR）：整屏截图的 frame 记录 0.7–4.0 KB，4 张 1600×900 截图平均 2.6 KB（选卡页 72–76 行约 3.9 KB，确认页 7 行 0.7 KB）；构建 + 序列化每帧 3–90 µs。`same` 去重的帧约 0.5 KB；action 记录约 0.3 KB。
- 8 小时连续运行（稳定模式每个决策约 1.0–1.6 秒，约 1.8 万–2.9 万帧）：未压缩约 50–80 MB；过了当天压成 gzip 后约 7–20 MB（压缩率按 4–8 倍估，实际取决于页面重复程度）。保留 30 天。

### 开关与导出

- 「开发测试」页「分支预测数据采集」卡片：开关「采集分支预测数据」（默认开，保存在 `%LOCALAPPDATA%\KesAutomation\configs\app-preferences.json`）。关闭后界面不再写 collect 文件（任务仍照常运行）。
- 卡片状态每 5 秒最多刷新一次：今天已采集的帧记录数、共几天、占用多少 MB。
- 「打开采集目录」打开 `logs\collect`。「导出采集数据」在后台打包 `diagnostics\collect-export-yyyyMMdd-HHmmss.zip`，内容：`logs/collect/*`、`logs/branch-prediction.jsonl`、`logs/route-samples.jsonl`、`logs/frame-waste.jsonl`、`logs/performance.log`、`logs/analysis.log`、`frame-samples/`（存在才放；正在写的文件用共享读打开）。完成后显示 zip 路径和大小，「打开所在目录」定位到 zip。

### 分析脚本

`tools\collect-report\report.py`（只用 Python 标准库）读导出的 zip、解压后的目录或单个文件，自动识别 `.jsonl` / `.jsonl.gz`，输出中文 Markdown 报告：

```powershell
python tools\collect-report\report.py diagnostics\collect-export-20261228-140305.zip -o collect-report.md
python tools\collect-report\report.py logs\collect --min-samples 20 --min-share 0.95
```

报告包括：数据概况（天数、运行次数、记录数、路由数、`src` 分布）；每个路由的 OCR 耗时（占比、ocr/det/rec 中位数和 p90、行数中位数）；跳转表（`prev.n = 1` 的帧按上一动作分组，样本 ≥ 30 且最多目标占比 ≥ 0.98 标「可信」，动作键里的数字默认归一化成 `#`）；每个路由的锚点文字候选（≥ 95% 的帧里都出现的文字、中位位置和范围、其他路由同一位置附近出现的误判风险）；区域 OCR 预估收益（估算模型写在报告里：det 按区域面积比例、rec 按区域内行数 × 每行耗时）。阈值和估算参数都能用命令行调整（`--help`）。`tools\collect-report\sample\` 是合成样例（`make_sample.py` 生成），`test_report.py` 用它自检。

### 隐私

采集文件里只有游戏画面上的 OCR 文字和文字框坐标、路由名、动作描述、耗时，以及会话 / 运行 ID、应用版本、CPU 核数和任务配置里的几个开关。不含截图像素、窗口标题、账号、键盘输入内容或系统用户名；画面上本来就显示的文字（例如游戏内昵称）会和其他文字一样被 OCR 记下。导出 zip 里的 `frame-samples/` 是已有的派发样本截图（游戏画面）和它们的 OCR 结果，其余几个日志是已有的诊断日志（耗时、路由、分支样本）；不想发送截图可以在导出后从 zip 里删掉 `frame-samples/`。
