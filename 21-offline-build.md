# 离线构建

目标：在一台**不能联网**的机器上编译本项目。全部依赖（NuGet 包 + .NET SDK）都随仓库携带。

## 需要什么

1. **.NET SDK**：`offline-sdk/dotnet-sdk-9.0.315-win-x64.zip`（284.1 MB，便携版，**不需要管理员**）
   SHA256: `8445F25EE1A6D059A7D2666C4E2C5018E99AF0EB2931E5BFBE4FE023352A8875`
2. 本仓库（含 `offline-nuget/`、`offline-sdk/` 与根目录 `NuGet.Config`）。

`global.json` 是 `rollForward: latestFeature`：同一 9.0 大版本内的更高版本（如 9.0.4xx）也能用，
不会跳到 10.x。所以离线机上装任意 9.0.315+ 的 9.0 SDK 都可以。

## 第一步：安装 SDK（无需管理员）

```powershell
powershell -ExecutionPolicy Bypass -File install-sdk-no-admin.ps1
```

脚本做三件事，全部是用户级设置：

1. 把 zip 解压到 `%LOCALAPPDATA%\Microsoft\dotnet`
2. 把该目录加进**用户级** PATH
3. 设置用户级 `DOTNET_ROOT`

然后**开一个新终端**执行 `dotnet --list-sdks`，应能看到 `9.0.315`。

（这台机器上若已装有 9.0.315，可跳过这一步。）

## 第二步：构建

```powershell
powershell -ExecutionPolicy Bypass -File build-offline.ps1
```

等价于：

```powershell
dotnet restore AutomationPlatform.slnx --force
dotnet build AutomationPlatform.slnx --no-restore -v q --nologo
```

## 离线是怎么保证的

- `offline-nuget/`：34 个 `.nupkg`，共约 **360 MB**（第 34 个是可选的 `intel.ml.onnxruntime.ep.openvino.1.9.0.nupkg`，123 MB，「OCR 推理后端 = OpenVINO」用；不在时照常编译，OCR 用 CPU） —— 由 `dotnet restore --packages <空目录>` 收集，
  只包含本解决方案真正用到的包（含传递依赖）。
- 根目录 `NuGet.Config`：

```xml
<configuration>
  <packageSources>
    <clear />
    <add key="offline" value="offline-nuget" />
  </packageSources>
</configuration>
```

`<clear />` 会删掉 nuget.org 等所有在线源，因此 restore **只会**从仓库内的目录取包；
如果缺包会直接报错，不会偷偷联网。

首台离线机器第一次 restore 会把 nupkg 解压到 `%USERPROFILE%\.nuget\packages`（约 800MB），之后是增量。

## 验证记录

- 用空的 `NUGET_PACKAGES` 目录（模拟干净机器）+ 只保留 offline 源的 NuGet.Config 执行
  `dotnet restore AutomationPlatform.slnx --force` → 成功（3.5 秒，解压 31 个包），说明 restore 不依赖网络。
- 在该配置下 `dotnet build AutomationPlatform.slnx` → 0 错误，产出 Kes.Gui.dll。

## 注意

- 二进制体量较大（offline-nuget 240 MB + offline-sdk 284 MB），进 git 建议用 Git LFS，或直接拷文件夹。
- 如果以后新增了 NuGet 包，需要重新收集：删掉 `offline-nuget/*.nupkg` 后用
  `dotnet restore --packages <临时目录>` 重新收集，把 `<临时目录>/**/*.nupkg` 复制回 `offline-nuget/`。
- 若离线机缺少 SDK，`dotnet --version` 会报 `global.json` 指定的版本找不到；先跑上面的 SDK 安装脚本。
