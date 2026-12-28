# 06. GUI 设计

## 1. 目标

- 在一个主窗口中同时监视 Windows 和 MuMu 会话。
- 为每个会话提供独立配置编辑，并支持热更新。
- 显示目标类型、绑定状态、UI 配置、当前任务、最近日志和运行时长。
- 提供按需预览，但不为预览额外创建抓帧循环。
- 优先信息密度和操作效率，不追求通用配置 UI 引擎。

## 2. 技术选型

任务板块的完整信息架构、任务方案模型和固定配置页见 [09-task-board-design.md](./09-task-board-design.md)。本文档只定义整体 GUI 边界。

使用 WPF 和 MVVM：

- 适合多会话 DataGrid、日志面板和固定配置表单。
- 与 `Automation.Core` 的会话状态和配置事件容易集成。
- Windows 原生窗口调试、DPI 和多显示器处理生态成熟。

## 3. 主界面

```text
┌───────────────────────────────────────────────────────────────────────┐
│ [发现目标] [添加绑定] [全部启动] [全部暂停] [导出诊断]                 │
├───────────────────────────────────────────────────────────────────────┤
│ 状态 | 目标类型 | 账号备注 | UI配置 | 当前任务 | 最近日志 | 操作       │
│ 🟢   | Windows  | 账号A    | PC     | Chaos    | 选择卡牌 | 暂停/配置 │
│ 🟢   | MuMu     | 账号B    | Android| Sortie   | 确认页面 | 暂停/配置 │
│ 🟡   | Windows  | 账号C    | PC     | -        | 已暂停   | 启动/配置 │
└───────────────────────────────────────────────────────────────────────┘
```

底部日志面板按会话过滤，日志行自动带 `SessionId`、目标类型和任务模块名。

### 3.1 单目标阶段的页面职责

当前阶段如果只绑定一个运行目标，不把抓帧和输入的底层后端选择放在“捕获”页。页面边界固定为：

- “捕获”页负责目标类型、目标发现、窗口选择、绑定状态和启停操作。
- “设置 / 运行时”负责捕获方式和交互方式等全局策略。
- 设置页只展示当前目标提供者声明支持的后端，不能出现“PC 目标仍可选模拟器输入”这类无效组合。
- 默认值使用“自动”：目标提供者按稳定顺序探测并回退，界面显示最终实际生效的后端和降级原因。
- 用户手动选择只作为高级覆盖项，不成为首次运行的必填配置。

这里把策略放在设置页，是因为当前只有一个活跃目标，设置项可以按“本机默认策略”保存。进入多会话阶段后，设置页中的值退化为新目标类型的默认值；每个目标类型分别保存，具体会话需要时再在“会话高级设置”中覆盖。`AutomationSession` 仍始终接收解析后的有效配置，不依赖 GUI 全局状态。

### 3.2 前台当前活动

“运行目标”区域保持原有高度，右侧拆出同高的“当前活动”卡片，直接显示当前会话正在做什么：

- 当前任务：例如 `混沌模式`。
- 当前步骤：例如 `选择卡牌`、`确认关卡`、`等待战斗结束`。
- 刷取进度：例如 `第 3 / 10 次`，有总数时同时显示进度条。
- 状态说明：当前操作的补充说明。
- 更新时间：最后一次活动快照的更新时间。
- 会话状态：空闲、等待、进行中、暂停、完成或故障。

前台数据必须绑定结构化活动快照，不能解析普通日志字符串。任务模块每次进入关键步骤或进度变化时上报快照，主页只显示最新值，避免高频更新拖慢界面。

同一条活动快照镜像到日志页，并附带特殊 tag：

| tag | 用途 |
|---|---|
| `activity` | 当前任务、步骤和状态切换 |
| `progress` | 带有 `当前 / 总数` 的进度变化 |

日志页使用强调色标签展示 tag，便于在大量调试日志中直接定位当前刷取过程。

### 3.3 开发测试页

左侧导航增加“开发测试”，集中放置图片查找和窗口调试工具：

- 截图预览：解析当前目标 HWND，优先使用 `PrintWindow(PW_RENDERFULLCONTENT)` 抓取整窗后裁剪客户区，失败时回退到客户区 `BitBlt`。
- 坐标网格：在截图画布上叠加固定像素网格和中心轴线。
- 坐标读取：鼠标移动时同时显示目标像素、0 到 1 相对坐标和预览控件像素；坐标换算处理 `Stretch="Uniform"` 产生的留白。
- 大预览：单击缩略图后打开独立窗口，画面保持截图像素尺寸（例如 `1600x900`），超出屏幕时滚动显示，并同步像素与相对坐标。
- 标注与裁切：在大预览上拖出矩形选区，显示选区坐标、裁切预览，并可保存为 PNG 小图。
- OCR：使用 PP-OCRv5 ONNX 检测模型自动定位选区内的文本行，再逐行使用识别模型输出文本和置信度。模型目录可通过 `KES_PPOCRV5_MODEL_DIR` 指定。
- 图片查找：把当前选区当作模板，通过 OpenCV `CCoeffNormed` 在完整截图中查找，显示最高匹配位置、相似度和匹配框。
- 开发日志：截图、保存和视觉调试动作写入 `developer` 来源日志。

当前已完成选区标注、裁切、PP-OCRv5 自动文本检测与逐行 OCR、直接尺度的 OpenCV 模板匹配和最小窗口布局验证。Windows Graphics Capture（WGC）已接入并作为自动捕获的首选路径，失败时可回退到 PrintWindow 或 BitBlt；模板多尺度搜索仍待补充。

### 3.4 截图标注

用途：调试时在截图上框出判断区域、标出该点的位置并写说明，保存后把文件夹交给 AI，AI 直接读精确坐标，不用猜。

打开方式：开发测试页「截图标注」按钮（没有截图也能打开），或单击截图缩略图进入 1:1 预览。标注功能都在预览窗口右侧栏，原有的拖选区、裁切保存、OCR 识别选区、多尺度找图、底栏坐标不变，OCR 和找图仍然针对当前选区。

**图片来源**（侧栏「图片来源」）

| 按钮 | 作用 |
|---|---|
| 当前截图 | 主界面最近一次截图。窗口里没有标注时，主界面新截图会自动替换画面（与以前一样）；已有标注时画面保持不变，侧栏提示后由用户点此按钮切换 |
| 打开图片… | 任意 PNG（也接受 jpg/bmp），统一转成 96 DPI BGRA32，坐标即图片像素 |
| 打开决策快照… | 选一个快照文件夹（需要 `metadata.json` + `original.png`），显示 `original.png`；`metadata.json` 里的程序判断区域（`regions`）画成带名称的虚线框（只读，可开关），快照 OCR 行框也可开关；文件夹里已有 `annotations.user.json` 时一并载入继续编辑 |
| 打开标注… | 重新打开以前保存的标注文件夹（需要 `annotations.json` + `original.png`）继续编辑；选决策快照文件夹也可以 |

**标注**

- 工具切换「框选区域 / 标点」。框选沿用原来的拖拽选区；标点是单击（按住可拖动微调），记录鼠标下的像素。
- 填「名称」（必填，如“商店删卡按钮”）和「说明」（可选，如“这一页应判断为商店”“应点这里”），点「添加标注」或在名称/说明框按回车。画完选区或点后，若名称框在侧栏可见区域内，焦点会自动移到名称框。
- 每个标注自动编号、按编号配色，图上画出框或点、编号和名称。删除后其余标注重新编号。
- 标注列表显示编号、类型、名称、相对坐标（0–1，4 位小数）和像素坐标；点选高亮并滚动到该处，下方可改名称/说明；`Delete` 删除选中项（焦点不在文本框时）；「全部清空」需确认。
- 「识别标注区域文字」：区域标注逐个裁切后跑 PP-OCRv5；点标注在点周围约 400x120 像素内识别，取包含该点、面积最小的文本行（同 `FindBoxAtPoint`）。决策快照来源可勾选「用快照 metadata.json 里的 OCR 行」，按 `RelativeRegion.Contains` 的规则（文本行中心落在区域内，边界包含）筛选，不重新识别。结果记入该标注的 `ocrText`。
- 「整体说明」写整页结论，例如“这一页应判断为商店”。
- 快捷键：`Ctrl+S` 保存；`Esc` 先取消正在画或画好未添加的选区/点，没有时才关闭窗口；有未保存修改时，关闭预览窗口、切换图片来源、关闭主窗口都会询问（是 = 保存后继续，否 = 放弃，取消 = 留下）。

**保存位置**（「保存标注」/ `Ctrl+S`）

| 来源 | 位置 | 写入的文件 |
|---|---|---|
| 当前截图、打开图片 | `<程序目录>\diagnostics\annotations\<yyyyMMdd-HHmmss>[-第一个标注名]\`，重名时加 `-2`、`-3`；同一次编辑再保存覆盖同一个文件夹 | `original.png`、`annotated.png`、`annotations.json` |
| 决策快照 | 该快照文件夹 | `annotations.user.json`、`annotated.user.png`；不改原有的 `original.png`、`annotated.png`、`metadata.json`、`regions.suggested.json`、`context.log` |
| 重新打开的标注 | 原文件夹 | 覆盖上面三个文件 |

`<程序目录>` 是 `AppContext.BaseDirectory`（`run-gui.cmd` 启动时为 `Kes.Gui\bin\Debug\net9.0-windows10.0.19041.0\`）。诊断文件的目录约定：`diagnostics\` 放「导出诊断」的 JSON（「打开诊断目录」打开它），标注放它下面的 `annotations\`；`logs\` 放运行日志和 `frame-trace-<会话>.jsonl`（`KES_FRAME_TRACE` 可改目录）；派发样本在仓库根的 `frame-samples\`。`DecisionSnapshotService` 的输出目录由调用方传入，GUI 目前没有接入，建议放 `diagnostics\decision-snapshots\`，「打开决策快照…」默认从这里开始选。路径与文件名常量在 `Automation.Core\DeveloperTools\ScreenshotAnnotation.cs` 的 `ScreenshotAnnotationPaths`。

`annotated.png` 尺寸等于原图像素，只画用户标注（框/点、编号、名称），不画程序区域和 OCR 行框。

**「复制给 AI」**：没保存就先保存，然后把下面这样的文字放进剪贴板，直接粘贴到对话里：

```text
截图标注文件夹：…\diagnostics\annotations\20261218-153000-商店删卡按钮
文件：original.png（原图）、annotated.png（标注图）、annotations.json（坐标）
图片尺寸：1920x1080 像素
来源：当前截图
坐标：相对坐标 0–1，左上角为原点（与 RelativeRegion / FindBoxAtPoint 相同）；像素坐标基于原图。
整体说明：这一页应判断为商店
标注（2 条）：
1. 商店删卡按钮 区域 (0.1000, 0.2000)-(0.3000, 0.4000) 像素 x=192 y=216 w=384 h=216 说明：应点这里 识别文字：删除
2. 确认按钮 点 (0.9448, 0.9176) 像素 (1814, 991)
```

**annotations.json 字段**（UTF-8 无 BOM、缩进、中文不转义；读取时宽松：缺字段取默认值，字段名不区分大小写，数字可写成字符串，没有 `kind` 时按坐标推断，只有像素或只有相对坐标时互相换算，没有坐标的条目丢弃，编号按文件顺序重排为 1..n）

| 字段 | 说明 |
|---|---|
| `schemaVersion` | 当前为 `1` |
| `createdAt` / `updatedAt` | 第一次创建 / 最后保存时间（ISO 8601，带时区） |
| `source.kind` | `capture`（主界面截图）、`file`（打开的图片）、`decision-snapshot`（决策快照）、`annotation`（「打开标注…」重新打开后再保存的文件夹；缺 `source` 的旧文件读入时也按它处理） |
| `source.path` | 图片路径、快照文件夹或重新打开的标注文件夹；`capture` 时省略 |
| `source.reasonId` / `source.pageLabel` | 决策快照的判断点 ID 和页面名称 |
| `frame.width` / `frame.height` | 原图像素尺寸 |
| `images.original` / `images.annotated` | 同文件夹里的原图和标注图文件名 |
| `note` | 整体说明 |
| `annotations[].index` | 编号，从 1 开始 |
| `annotations[].kind` | `region` 或 `point` |
| `annotations[].label` / `note` | 名称 / 说明 |
| `annotations[].relative` | 区域：`{left, top, right, bottom}`；点：`{x, y}`。0–1，左上角为原点，4 位小数，与 `RelativeRegion` / `FindBoxAtPoint` 相同 |
| `annotations[].pixels` | 区域：`{x, y, width, height}`；点：`{x, y}`。原图像素，已夹紧在图内（区域至少 1x1，点在 `0..width-1`） |
| `annotations[].ocrText` | 可选，识别到的文字（多行用空格连接） |

换算规则：区域 `left = x / width`、`right = (x + width) / width`（`top`/`bottom` 同理），点 `x = 像素x / width`；反向换算四舍五入到整数像素。打开图片尺寸与 `frame` 不同时按相对坐标重算像素。模型、JSON 读写、坐标换算、OCR 行筛选、剪贴板文字和 `metadata.json` 读取都在 `Automation.Core\DeveloperTools`（`ScreenshotAnnotation*.cs`、`DecisionSnapshotReader.cs`），由 `Automation.Core.Tests\ScreenshotAnnotationTests.cs` 覆盖；WPF 部分在 `Kes.Gui\DeveloperPreviewWindow.Annotations.cs` 和 `Kes.Gui\DeveloperTools\ScreenshotAnnotation*.cs`。

## 4. 会话详情

详情面板包括：

1. 目标绑定信息：目标类型、绑定时长、当前连接状态。
2. `UiProfile`：WindowsPc 或 AndroidMobile。
3. 任务启用列表。
4. 当前任务模块的固定 XAML 配置表单。
5. 最近抓帧时间、帧序号、OCR 耗时和输入失败次数。
6. 按需预览区域。

## 5. 配置表单

不实现根据元数据反射生成任意控件的通用配置引擎。每个任务模块手写固定 View：

- `ChaosModeConfigView.xaml`
- 后续确有需要时，再为新增任务模块添加独立 View

公共控件项目只提供：

- `StringListEditor`
- `CountedListEditor`（「名称 + 次数」列表，每项卡名文本框 + 次数数字框；用于「移除卡牌列表」，见 `Kes.Gui/Views/CountedListEditorWindow.xaml`）
- `KeyValueListEditor`
- `SessionListView`
- `LogPanelView`
- `FramePreviewView`

配置控件直接绑定稳定英文 key，中文标签用于显示。

运行时的非业务设置使用同一个配置边界：

| 设置项 | 默认值 | 作用范围 |
|---|---|---|
| `capture.preference` | `Auto` | 当前目标类型；多会话阶段作为新会话默认值 |
| `input.preference` | `Auto` | 当前目标类型；多会话阶段作为新会话默认值 |

可选值由目标提供者通过 `TargetCapabilities` 和可用后端列表提供，GUI 不硬编码跨目标的组合。捕获页只显示当前生效值和“自动降级”提示，不复制这些选择控件。

## 6. 预览

预览订阅会话的共享 `IFrameSource`：

```text
Session CaptureLoop -> LatestFrame
                         |-> Task
                         |-> Preview
```

要求：

- 打开预览时只订阅帧，不启动第二个抓帧调用。
- 关闭预览后取消订阅并释放引用。
- 预览刷新频率可低于任务频率。
- 预览失败不影响任务抓帧。
- 不要把可变 `Bitmap` 直接跨线程传给 WPF 控件，使用不可变帧副本或受控转换。

## 7. 新目标发现

发现候选目标时：

- Windows 候选显示进程名、窗口类、标题和尺寸。
- MuMu 候选显示实例索引、名称和 Android serial。
- 多个候选不能自动选择，必须让用户确认。
- 允许“从已有会话复制配置”。
- 用户确认后才创建 `AutomationSession` 和持久绑定。

## 8. 状态与错误

状态至少包括：

- 未连接
- 已绑定
- 启动中
- 传输可用
- 游戏未就绪
- 运行中
- 已暂停
- 未启动
- 已停止
- 故障
- 需要人工处理绑定

目标断开、抓帧失败、OCR 连续失败和输入无响应都应产生明确状态，不只写日志。

## 9. 非目标

- 第一阶段不做多语言 UI。
- 不做深色模式、主题市场和复杂视觉定制。
- 不做在线配置社区界面。
- 不把 PC 与 Android 的不同页面强行渲染成同一套动态表单。