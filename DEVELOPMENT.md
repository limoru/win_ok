# Development

## Prerequisites

- Windows 10/11
- .NET 9 SDK
- The repository pins SDK `9.0.315` in `global.json`.

The locally installed .NET 10 compiler currently fails on this Windows build with a CET compatibility error. The project therefore targets .NET 9 for the first runnable milestone.
## Current Decision

Decision recorded on `2026-10-11`: keep the project on .NET 9 for the current development milestone.

- Functionally, .NET 9 works for this project: the solution builds without warnings, the WPF UI starts, Windows target discovery works, and session/diagnostic interactions pass smoke tests.
- The current choice avoids the Windows 10 CET problem that prevents the installed .NET 10 compiler from starting.
- .NET 9 is an STS release whose support ended on `2026-05-12`. It no longer receives normal security updates, so this is an interim development choice rather than a preferred final release target.
- After Windows is updated to at least build `19045.5011`, revisit .NET 10 and remove the SDK pin from `global.json`.
- The migration expected at that point is mainly the SDK version and `TargetFramework` values (`net9.0` to `net10.0`, and `net9.0-windows` to `net10.0-windows`). The project does not intentionally depend on .NET 9-only APIs.

## CET Startup Issue

The current machine is Windows 10 22H2 build `19045.2006`. .NET 9 and later mark apphost executables as CET-compatible. CoreCLR then enables the CPU shadow stack, but this old Windows build lacks the corresponding special user-mode APC support. CoreCLR detects that combination during startup and calls fail-fast with exit code `0xC0000602`.

Microsoft fixed this in the Windows 10 servicing train. Build `19045.5011` is the lowest version reported to contain the fix. This machine currently has `KB5066791` available in Windows Update, which upgrades it to `19045.6456`.

Recommended fix:

1. Install `KB5066791` or a later cumulative update.
2. Restart Windows.
3. Confirm that the build number is at least `19045.5011`.
4. Remove the SDK pin in `global.json` or change it to the desired .NET 10 SDK version.

The local Windows Update policy currently has `NoAutoUpdate = 1`, so updates do not install automatically.

For applications that must run on unpatched Windows 10 machines, add this to the application project:

```xml
<CETCompat>false</CETCompat>
```

That workaround disables CET for the application executable. It does not fix the .NET 10 SDK compiler itself, because the SDK's own compiler apphost is also marked as CET-compatible.

## State Coverage and Isolation

The following state machines are current runtime safety boundaries:

- `ChaosRunState`
- `BattleEventFlow`
- `TargetMemberArchiveFlow`
- `PageActionSession`
- `ConfirmationSession`
- `FrameBranchTransitionTracker`

They must each reach `100%` line, branch, and method coverage. This is a scoped requirement for the six state machines above, not a claim that the entire solution has 100% coverage.

Required development rules:

1. Write the failing state-transition test before changing the implementation.
2. Cover normal, boundary, timeout, recovery, terminal, invalid-input, and reset paths for every state machine.
3. Validate every local `Reset*` method with a full-property snapshot. Only fields owned by that state method may change.
4. Never combine a fix for one state with an unrelated state cleanup. Register adjacent defects separately.
5. Before changing a shared reset, route, action arbiter, confirmation session, or frame tracker, list every state owner and direct caller.
6. After changing any shared state behavior, run all state-isolation tests, then the complete test suite and solution build.
7. When adding a state field or state machine, add it to the coverage scope and add transition tests before merging.
8. Do not keep mathematically unreachable branches just to satisfy a coverage number. Remove them only after tests and source analysis prove the behavior is unchanged.
9. A route fix must include positive and negative tests proving that adjacent consumers and disabled-button paths are unchanged.

Focused coverage verification:

```powershell
dotnet test Automation.Core.Tests\Automation.Core.Tests.csproj -c Debug --no-restore `
  --filter "FullyQualifiedName~ChaosStateIsolationTests|FullyQualifiedName~PageActionSessionTests|FullyQualifiedName~ConfirmationSessionTests|FullyQualifiedName~FrameBranchTransitionTrackerTests" `
  /p:CollectCoverage=true `
  "/p:Include=[Kes.Tasks]Kes.Tasks.ChaosRunState%2c[Kes.Tasks]Kes.Tasks.BattleEventFlow%2c[Kes.Tasks]Kes.Tasks.TargetMemberArchiveFlow%2c[Automation.Core]Automation.Core.Arbitration.PageActionSession%2c[Automation.Core]Automation.Core.Arbitration.ConfirmationSession%2c[Automation.Core]Automation.Core.Dispatching.FrameBranchTransitionTracker" `
  /p:CoverletOutputFormat=cobertura `
  /p:CoverletOutput=..\.artifacts\coverage\current-state-machines.xml `
  /p:IncludeTestAssembly=false /p:SkipAutoProps=true
```

The generated report is `.artifacts/coverage/current-state-machines.xml`.

## Build

```powershell
dotnet build AutomationPlatform.slnx
```

## Run the GUI

```powershell
.\run-gui.cmd
```

The script builds the solution and launches the WPF application through the `dotnet` host. Apphost generation is disabled for local debugging because the generated `.exe` hits a CET fail-fast on the current Windows build.

## Implemented

- Layered solution structure.
- Core target/session/frame/input contracts.
- Windows visible-window discovery.
- Multi-session WPF shell.
- Session creation, start/pause state, logs, and diagnostics export.
- Initial Windows client-area capture: PrintWindow with client crop and BitBlt fallback, PNG export, developer coordinate readout, and a separate screenshot-sized 1:1 preview window.
- Developer vision tools: rectangle annotation, crop preview/export, PP-OCRv5 text detection plus per-line ONNX recognition for the selected region, and OpenCV template lookup on the captured frame.
- Screenshot annotation (「截图标注」) in the 1:1 preview: annotate the capture, a PNG, a decision snapshot or a saved annotation folder with named regions/points, save `original.png` + `annotated.png` + `annotations.json` under `<app dir>\diagnostics\annotations\`, and copy an AI-ready summary to the clipboard. Usage, file locations and JSON fields: [06-gui-design.md §3.4](./06-gui-design.md#34-截图标注).
- Shared per-session frame source with a background capture loop, frame sequencing, wait-for-next-frame, first-frame timeout, and capture-error reporting.
- Windows input dispatcher for background `PostMessage` and foreground `SendInput`, including pointer, swipe, keyboard, Unicode text, serialized operations, and button-release cleanup on cancellation.
- Windows Graphics Capture (WGC) capture backend using `Windows.Graphics.Capture`, a free-threaded `Direct3D11CaptureFramePool`, and D3D11 staging-texture readback.
- WGC captures the full window and crops to the target client area so frames share the same coordinate space as `PrintWindow` and `BitBlt`.
- Automatic WGC session rebuild after target resize or capture failure, with cursor capture disabled.
- Capture preference supports explicit WGC, compatibility `BitBlt`, and `Auto` (WGC -> `PrintWindow` -> `BitBlt`). Explicit WGC failures are reported instead of silently changing backends.
- Automatic capture fallback from a successful but black `PrintWindow` result to `BitBlt`; compatibility mode uses `BitBlt` directly.
- Session startup now opens the real Windows target, waits for the first frame, reports backend/state, and disposes the capture loop when stopped.
- `SessionTaskCoordinator` serializes each session, runs modules in order, supports pause/resume and cancellation, reports the idle state, and exposes the currently executing module.
- `FrameDispatchBus` supports two delivery modes. The queued mode keeps per-consumer workers and reports overflow/timeouts; the synchronous mode (`synchronous: true`) owns no worker and awaits the consumer inline, so one frame is fully handled before the next capture. `ChaosModeTask` now runs the synchronous mode, which removes the capture/decision race behind stale-frame clicks.
- Synchronous dispatch has a 10 s soft watchdog (`ChaosModeTask.SynchronousConsumerTimeout`): at the deadline the consumer token is cancelled and a `ConsumerTimeout` error with the measured runtime is reported, while the publisher keeps waiting so a late click can never race the next frame.
- `ChaosModeTask` takes an already-available fresh frame first (`IFrameSourceFreshFrame.TryTakeFresh`, `src=queued`), and only then captures on demand (`src=now`, `CaptureFrameNowAsync`) or waits (`src=wait`). Frames are still guaranteed to be captured after the last input; the `[frame]` analysis line carries `src`, `handle=<consumer ms>` and `run=<h:mm:ss>`.
- `BgraTemplateMatcher` runs large searches (≥600k px) on a half-resolution pyramid and re-scores candidates exactly at full resolution: the full-screen 5-scale activity-flash match measured 945 ms → 207 ms on a real frame, with identical box/score at the candidate position.
- `TaskContext` carries the real frame source, input sink, activity reporter, task log sink, the active task configuration snapshot, and an optional OCR provider. It provides latest/next frame waits, relative click/swipe, keyboard/text input, sleep, and structured logging.
- `DiagnosticTask` verifies frame sequence, size, and pixel format. It reports progress through `SessionActivity`, writes tagged `status`/`warning` logs, and never sends input during diagnosis.
- `ChaosModeTask` now has the first migrated page loop: OCR is run once per new frame, button text is matched inside Python-compatible relative regions, and center-confirm, confirm, continue, and enter handlers are implemented. The chaos descriptor remains `Planned` until the migration covers enough of the run loop to be safe to start from the GUI.
- Task catalog and `TaskPlanResolver` are implemented. `ChaosMode` is registered as planned while its page processors are being migrated, and `Diagnostic` remains the runnable vertical-slice example used by the task page.
- The GUI starts the task loop after the first frame is ready, mirrors task activity and logs into the existing home/log views, and drains the loop before releasing the capture and input resources.

## Verification

The safe Windows automation smoke test runs a local WinForms target and does not send foreground mouse or keyboard input.

Build and pure logic tests:

```text
dotnet build AutomationPlatform.slnx
0 warnings, 0 errors

dotnet test Automation.Core.Tests\Automation.Core.Tests.csproj --no-restore
Passed: 514, Failed: 35 (pre-existing on this machine: temp-directory permission
tests and stale log-text assertions; the count is identical with and without
the synchronous-dispatch, active-capture, matcher and watchdog changes — see
20-live-run-backlog.md §6)
```

Current smoke result:

```text
FIRST_FRAME seq=1 400x300 method=WindowsGraphicsCapture
SECOND_FRAME seq=2
WGC_FRAME 400x300 method=WindowsGraphicsCapture
WGC_RESIZED 500x350 seq=2
WGC_RESTORED 400x300 seq=3
COMPATIBILITY_FRAME 400x300 method=BitBlt
SESSION_START state=Running frame=1 message=已连接 400x300，首帧 #1 · WindowsGraphicsCapture。
SESSION_ACTIVITY task=运行诊断 step=抓帧链路正常 detail=帧 #1 · 400x300 · BGRA32
SESSION_LOG tag=status message=诊断通过：帧 #1 · 400x300 · BGRA32
```

## Next Milestones

1. Implement configuration and hot reload from [04-config-system-and-hot-reload.md](./04-config-system-and-hot-reload.md).
2. Implement the task catalog, task plan, and task board from [09-task-board-design.md](./09-task-board-design.md).
3. Expose OCR and template matching through `TaskContext`.
4. Add multi-scale template search and optional text-angle classification.
5. Add multi-session load and resource-limit tests.