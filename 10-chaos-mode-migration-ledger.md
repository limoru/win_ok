# ChaosMode 行为等价迁移账本

本表按 Python `ok_tasks/utils_chaos.py` 中 `PAGE_HANDLERS` 的原始顺序维护（85 个入口，编号即 PAGE_HANDLERS 顺序）。迁移阶段以行为等价为第一目标。当前全部页面入口已完成唯一帧路由接入，后续行为迁移继续按本表推进。

状态说明：

- `已完成`：已有 C# 方法、已接入处理器顺序，并有对应纯逻辑测试或明确的组合测试。
- `正常流程实现`：已覆盖当前实机验证所需的普通流程；赛季、刻印、面具或复杂分支暂缓，并在备注中列明。
- `待迁移`：Python 入口已确认，C# 尚未实现。
- `待核对`：已有实现，但还需要补分支测试或确认与 Python 的行为差异。
- `有意差异`：C# 不复制 Python 的明显缺陷，或按用户决定改了规则，已在代码和测试中记录。
- `已删除（用户决定）`：用户决定不要的功能，C# 已删除路由和配置（旧方案里留着的键加载时忽略）。

测试规则：

- 每个 handler 至少覆盖“命中”和“未命中”两条路径。
- 涉及状态修改、配置读取、点击坐标或分支判断时，需要单独断言。
- 不使用真实游戏画面和真实输入验证 handler。

## 入口清单
| # | Python handler | C# 方法 | 状态 | 备注 |
|---:|---|---|---|---|
| 1 | `handle_keyword_pause` | `HandleKeywordPause` | 已完成 | 帧前置步骤 `RunFramePrelude` 中每帧执行；繁体关键词折成简体后比较。⚙「关键词暂停」。 |
| 2 | `handle_auto_stop` | `HandleAutoStop` | 已完成 | 帧前置步骤中执行；停止只请求一次。 |
| 3 | `handle_save_target_member` | `HandleSaveTargetMemberAsync` | 已完成 | 生命值读成 0% 也不算主界面。 |
| 4 | `handle_route_selection` | `HandleRouteSelectionActionAsync` | 已完成 | 节点识别、小地图规划与右侧核对、路线优先级、关底 boss、node_status 更新；待退出重开（记忆逃脱走路由 8，混沌装备与第一层刻印在本处理器）；刻印专业模式检查点。小地图标志绑定距离保留 C# 的 0.02（Python 0.035）。 |
| 5 | `log_credit` | `LogCredit` | 已完成 | 帧前置步骤中执行，只记录，不消费帧。 |
| 6 | `log_node_status` | `LogNodeStatus` | 已完成 | 帧前置步骤中执行，只记录，有变化才写日志。 |
| 7 | `handle_stuck_log` | `HandleStuckLogAsync`（路由 `stuck-log` 12） | 有意差异 | 卡住判定每帧都做（Python 跳过 #3/#4 处理过的帧）；按像素变化比例判定，与 Python 一致。 |
| 8 | `handle_close_page` | `HandleClosePageAsync` | 已完成 | 正式 `close-page` 帧路由；统一动作边界，按配置轮数有界重试，最多 3 次。 |
| 9 | `handle_immortal_recipe_collect` | `HandleImmortalRecipeCollectAsync`（路由 9） | 已完成 | 不朽的假说。 |
| 10 | `handle_gather_action` | `HandleGatherActionAsync`（路由 14） | 已完成 | ⚙「采集行动选项」。 |
| 11 | `handle_special_marker_event` | `HandleSpecialMarkerEventAsync`（路由 16） | 已完成 | 先查 1.5 s 冷却，再整屏找 special_marker / special_marker_2，阈值 0.7；不按地图屏蔽。 |
| 12 | `handle_keep_material_event` | `HandleKeepMaterialEventAsync`（路由 17） | 已完成 | 批次 W2（C# 专有，Python 没有）：它前面那一页「战斗结束 / 保留材料」战利品页（无「选择保留材料」标题，实机 12-28 23:38 无消费者空转 2 分半）由新路由 `battle-end-keep-material`（391，`HandleBattleEndKeepMaterialAsync`）点右下角「保留材料」，之后进入本页。 |
| 13 | `handle_dispatch_support` | `HandleDispatchSupportAsync`（路由 18） | 有意差异 | 不用 `dispatch_research_empty` 模板判断次数用完（它会匹配到 2/2 按钮），改读计数文字；「重新搜索」走 GameText（繁中「重新探索」）。⚙「派遣支援选项」为空时直接三选一、不点「重新搜索」（用户 12/28 改动，Python 会先刷新）。 |
| 14 | `handle_flash_again_confirm` | `HandleFlashAgainConfirmAsync`（路由 19） | 有意差异 | 只在刚点过再次闪光 10 s 内或画面有对应弹窗文字时点击，避免抢其他橙色确认。 |
| 15 | `handle_refine_equipment_credit` | `HandleRefineEquipmentCreditAsync` | 已完成 |  |
| 16 | `handle_center_confirm` | `HandleCenterConfirmAsync` | 已完成 |  |
| 17 | `handle_archive_target_member` | `HandleTargetMemberArchiveAsync` | 已完成 | 头像变体管理等 C# 增强保留；三个主战员都没命中或超时时写 SaveTargetMember，避免反复打开信息统计页。 |
| 18 | `handle_chaos_mask_engraving` | `HandleChaosMaskEngravingAsync`（路由 49） | 有意差异 | 替换模式拆成跨帧：点刻印位后用下一帧读描述（Python 读点击前的截图）。 |
| 19 | `handle_equipment` | `HandleEquipmentAsync` | 已完成 | 独特装备规则改为 Python 规则（1/2/3 号位共一件，词典优先、颜色兜底）；混沌装备不符重开只在获得页判断；刷装备刻印、刻印专业模式。有意差异（W4，实机 2026-12-28 用户要求）：没开刷装备刻印时刷存档主战员不需要的免费装备默认分给其他主战员（空位优先、否则队伍顺序第一位，⚙「不需要的装备分给队友」默认开），Python 直接提炼；没人能接收才提炼。 批次 W1：顶部有「请选择N张…卡牌」提示的选卡页不算装备页 / 安装装备界面（`IsEquipmentPage`、`IsEquipmentInstallPage`；实机 23:35 卡牌类型「强化」命中了装备词典）。 批次 W5（实机 12-29 00:11:20–24）：点刷存档主战员后第一帧灰色确认先再等一帧；确认没成功回到选人时沿用点击前的决定，不按选中高亮后的取色重新判定品质（Python 每帧按实时颜色判定）。 |
| 20 | `handle_card_assign` | `HandleCardAssignAsync` | 有意差异 | 保留 C#「列表外的卡不分配」；其余按 Python（白色跳过按钮、记忆卡、target_member_small）。「刷初始卡牌」置顶已删除（用户 12/28 决定），奖励优先级只看「奖励页卡牌列表」。 |
| 21 | `handle_memory_process` | 雪季路由 → `TryHandleMemoryProcessSelectionAsync` 等 | 已完成 | 多帧阶段机；⚙「加工记忆」开启但没有任何词条时不加工（与 Python 一致）。 |
| 22 | `handle_confirm` | `HandleConfirmAsync` | 已完成 | 页脚确认走统一动作边界；按配置轮数有界重试，最多 3 次。 |
| 23 | `handle_mask_card` | `HandleMaskCardAsync`（路由 80）、`HandleMaskCardOwnerCheckAsync`（路由 7） | 已完成 | 长按与详情页头像检查分两帧。 |
| 24 | `handle_convert` | `HandleConvertAsync` | 已完成 |  |
| 25 | `handle_shop` | `HandleShopAsync` | 有意差异 | 顺序按 Python：删卡 → 货架 → 免费刷新 → 付费刷新；刻印角标与专业模式已接。有意差异：「移除卡牌列表」（卡名 + 次数）里的卡本局都删够（商店、事件、三选一删的都算）就不再花信用点删卡，与商店删卡上限（含刻印专业模式「商店删卡次数上限」）取更严格的（批次 R 用户规则，取代原来的「不超过列表卡名数」）；「商店付费刷新信用点下限」填 0 表示只用免费刷新（用户已确认）。 |
| 26 | `handle_rest` | `HandleRestAsync`、`HandleRestSpecialFlashAsync`（路由 109） | 已完成 | 血量 ＜ 50% 选休息、确认后写 flash_or_rest、冥想费用、special_flash_luosi（只在休息页上找）；派遣支援由路由 118 处理。批次 W1：「点击休息」豁免点击前的整屏 / 落点差异校验（`animatedPage`，休息图标会动；Python 没有这项校验）。批次 W6：帧龄超过 500 ms 时的重新截图核对（第一道复核）也不再按整屏差异判断换页，改比右下角固定按钮「派遣支援 / 离开 / 跳过」的文字笔画（营地场景连同「德朗商店」牌子会左右晃，不当锚点），平均差异 > 40 才算换页，认不到按钮时整屏阈值 50（`ChaosModeTask.AnimatedClick.cs`）。 |
| 27 | `handle_close_button` | `HandleCloseButtonAsync` | 有意差异 | 批次 W2：已点德朗商店入口、商店页还没出现时（`IsShopEntryTransitionActive`，最多 10 秒）不认「关闭」，与 skip 一致，避免把商店入口打掉（实机 12-28 23:55）。 |
| 28 | `handle_remove` | `HandleRemoveAsync` | 已完成 | 批次 R：点「移除」时把选卡时记下的列表卡记到卡名下（`RemovedListCardCounts`）；选卡取消不记。 |
| 29 | `handle_three_choice_card_remove` | `HandleThreeChoiceCardRemoveAsync` | 已完成 | 按钮文字须等于「移除」。批次 R：同 #28 按卡名记账；没有选卡记录时看本帧金边选中的卡。 |
| 30 | `handle_flash` | `HandleFlashAsync` | 有意差异 | C# 改为精确匹配，避免遮住后两个闪光 handler。 |
| 31 | `handle_reflash` | `HandleReflashAsync` | 已完成 |  |
| 32 | `handle_grant_flash` | `HandleGrantFlashAsync` | 已完成 |  |
| 33 | `handle_copy` | `HandleCopyAsync` | 已完成 |  |
| 34 | `handle_precision_memory_process` | 雪季路由 → `HandleSnowPrecisionActionAsync` | 已完成 |  |
| 35 | `handle_leave` | `HandleLeaveAsync` | 有意差异 | 批次 W2（实机 12-28 23:55、12-29 00:12）：已点德朗商店入口、商店页还没出现时不认「离开」（过渡帧上点「离开」会落到商店页的「离开」上，入口被打掉后白等 10 秒）。休息页上的「离开」用动作键 `leave-rest`，不再被商店页刚点过的 `leave` 会话挡 5 帧（实机 12-28 23:56:06→09）。 |
| 36 | `handle_mental_breakdown` | `HandleMentalBreakdownAsync` | 已完成 |  |
| 37 | `handle_data_collected` | `HandleDataCollectedAsync`（路由 205）、`HandleDataCollectedByRunResultAsync`（ChaosModeTask.ArchiveRetention.cs） | 已完成 | 默认「存档价值（TB）」与 Python 相同。C# 新增⚙「存档保留条件」（用户要求）：「装备满足」/「卡牌满足」时只保留达标的刷存档主战员存档，另外两个删除，不达标三个都删；认不出刷存档主战员的存档或程序不是从这一局开头运行时全部保留。闪光记录在 `HandleFlashEffectAsync` 点卡时写入 `ChaosRunState.FlashRecords`，单局重置前存快照。批次 W3（有意差异，实机 2026-12-28：这页名字/头像整晚认不出存档）：认刷存档主战员的存档优先用安装装备页 / 卡牌分配页记下的队伍位次，确定后按 TB 认列（删除后会左移），TB 重复/丢失停止删除；每次进入页面写一条存档记录（`ChaosModeTask.ArchivePage.cs`，三种条件都记，存档价值模式只记录不改删除）。 批次 W5（用户 12-29「删除存档后其余存档不会左移」）：按固定列号认列（deletecards / 2 / 3 = 第 1 / 2 / 3 列），刷存档主战员的存档 = 第 位次+1 列；删掉了按 TB 认列和 TB 相同 / 丢失就停止删除的规则。 |
| 38 | `handle_expedition_result` | `HandleExpeditionResultAsync` | 已完成 | 现行 Python 已没有 engraving_log，无需迁移。 |
| 39 | `handle_next_step` | `HandleNextStepAsync` | 已完成 |  |
| 40 | `handle_craft` | `HandleCraftAsync` | 已完成 |  |
| 41 | `handle_select` | `HandleSelectAsync` | 已完成 |  |
| 42 | `handle_go_to_chaos_core` | `HandleGoToChaosCoreAsync` | 已完成 |  |
| 43 | `handle_equipment_recast` | `HandleEquipmentRecastAsync` | 已完成 |  |
| 44 | `handle_minimizemap` | `HandleMinimizemapAsync` | 已完成 | 已覆盖命中与未命中路径，使用 IFeatureMatcher。 |
| 45 | `handle_weakness_info` | `HandleWeaknessInfoAsync` | 已完成 |  |
| 46 | `handle_non_battle_page` | `HandleNonBattlePageAsync` | 已完成 | 已覆盖故事、营救、方舟城市停止请求和普通页面不误触。 |
| 47 | `handle_battle_crash` | `HandleBattleCrashAsync` | 已完成 | 已覆盖三种错乱文案与未命中路径。 |
| 48 | `handle_battle_auto_check` | `HandleBattleAutoCheckAsync` | 已完成 | 已覆盖手牌计数、start_attack_event 单次点击、自动战斗白色占比和最终 Boss 标记；跨帧开始战斗状态由 BattleEventFlow 管理。 |
| 49 | `handle_settlement` | `HandleSettlementAsync` | 已完成 |  |
| 50 | `handle_destiny_choice` | `HandleDestinyChoiceAsync` | 已完成 | ⚙「命运优先级」「拉黑命运」；三张都拉黑点跳过。 |
| 51 | `handle_main_member_flash` | `HandleMainMemberFlashAsync` | 已完成 | 已接入主战员候选优先点击、确认特征检测和候选轮换。 |
| 52 | `handle_card_reward` | `HandleCardRewardAsync` | 已完成 | target 卡、Python 优先级规则、刷新计数跨帧重试。⚙「刷初始卡牌」分支（第一个节点之前只认这张卡、没刷到就开菜单重开）已删除（用户 12/28 决定），行为等于该设置留空时；旧方案里存着的键加载时忽略。 |
| 53 | `handle_memory_card_select` | 雪季路由 → `TrySelectSnowMemoryTargetAsync` 等 | 有意差异 | 刷新用尽仍未命中时退出重开（留空也一样，与 Python 一致）。差异：每帧只点一列刷新。 |
| 54 | `handle_select_card` | `HandleSelectCardAsync` → `RunSelectCardAsync` | 有意差异 | 跨帧选卡：复制/闪光先翻到目标主战员、翻页。批次 R 用户规则改写移除分支（`ChaosModeTask.CardRemoval.cs`）：不再先翻到目标主战员；只删「移除卡牌列表」里还没删够的卡（每个卡名最多剩余次数张）；商店删卡页找不到就点跳过/取消；事件删卡页再删刷存档主战员以外主战员的基础卡（头像同排 \|Δy\| ≤ 0.25 的不删，本页找不到头像时本页不删；未配置刷存档主战员时都可删）；咒术卡不删、不兜底任意选；「刷空档同排」「优先移除基础牌」已删除。批次 W1（实机 2026-12-28/29）：待确认状态只属于置上它的选卡页（提示不同或隔 30 帧就清掉）；提交按钮按动作词（赋予闪光 / 重新闪光 / 闪光 / 复制 / 移除）找，灰色不点、连续 2 帧灰回到选卡；有意差异：TargetScroll 在卡牌列表点 (0.251, 0.735) 滚（Python 在成员列中心，实机滚了不动），连续 2 次滚动画面没变就停；卡牌列表滚轮 9 格、安卓拖 0.5（Python 3 格 / 0.25，用户要求）；冥想后的闪光选卡页按选卡流程翻页找待冥想卡、窗口在选卡页上不计时（C# 专有分支，原来当前屏没有就取消冥想；Python 没有这个分支）。批次 W5（用户 12-29）：TargetScroll 每次滚 6 格、安卓拖 0.2915（Python 3 格 / 成员列高度的 1/4，用户嫌实机太慢）。 |
| 55 | `handle_copy_member` | `HandleCopyMemberAsync` | 已完成 | 稳定模式下不连拍。 |
| 56 | `handle_copy_card_choice` | `HandleCopyCardChoiceAsync` | 已完成 | 没命中（包括「复制卡牌列表」为空）就跳过，与 Python 一致。批次 W1：C# 专有的帧龄判断在稳定模式下不做，快速模式上限 500ms → 2 秒（实机 00:13 每帧帧龄 700ms+，永远“尚未稳定”）。 |
| 57 | `handle_convert_card` | `HandleConvertCardAsync` | 已完成 |  |
| 58 | `handle_discovery_select` | `HandleDiscoverySelectAsync` | 已完成 | 已覆盖配置阈值选择、无合格项取消和存储数据解析。 |
| 59 | `handle_negotiation` | `HandleNegotiationAsync` | 有意差异 | 修正 Python 反向 `in` 判断，按意图判断包含“失败”。 |
| 60 | `handle_chaos_reward_settlement` | `HandleChaosRewardSettlementAsync` | 已完成 | 已接入只打第一层结束分支（`_finish_only_first_layer`）。⚙「领取奖励(只使用验证卡)」开关和结算页「获得」按钮分支已删除（用户 12/28 决定），行为等于该设置为 False 时；旧方案里存着的键加载时忽略。 |
| 61 | `handle_chaos_reward_claim` | `HandleChaosRewardClaimAsync` | 已完成 | 已接入战利品验证卡解析、获得与取消分支。 |
| 62 | `handle_go_to_memory_end` | `HandleSnowMemoryEndAsync`（路由 368） | 已完成 | 从雪季路由中拆出，按 Python 顺序排在继续之前。 |
| 63 | `handle_continue` | `HandleContinueAsync` | 已完成 |  |
| 64 | `handle_season_chaos_initial_page` | `HandleSeasonChaosInitialPageAsync`（路由 372） | 已完成 |  |
| 65 | `handle_zero_system_initial_page` | `HandleZeroSystemInitialPageAsync`（路由 374） | 已完成 |  |
| 66 | `handle_disable_adaptation_distortion` | —（路由 376 已删除） | 已删除（用户决定） | 只在⚙「刷空档」开启时关闭适应畸变；批次 R 随「刷空档」功能一起删除。 |
| 67 | `handle_enter` | `HandleEnterAsync` | 已完成 | 点「进入」后重置单局状态（Python 同）。 |
| 68 | `handle_obtain_reward` | `HandleObtainRewardAsync` | 有意差异 | 批次 W2（实机 12-28 23:54）：帧总线对本路由动作提交后只等 2 帧就 repair 重点（其它路由 4 帧），同页防重点窗口从 6 帧缩到 3 帧；领取后画面慢慢渐变、文字不变，第一次点击常常没生效。 |
| 69 | `handle_view_original` | `HandleFlashEffectAsync` | 已完成 | 「请决定闪光效果」页；未命中时跨帧重识别、再次闪光（免费优先）、冥想状态按 Python。批次 W1：点 target 卡、点选中的闪光卡、点免费 / 再次闪光豁免点击前的整屏 / 落点差异校验（`animatedPage`，卡面特效让差异常在 28–33；Python 没有这项校验）。批次 W6（实机 23:48:02 / 09 / 12 第一道复核整屏差异 39.2 / 35.9 / 35.7 > 35 被拦）：这三处点击的重新截图核对改比固定界面文字「查看原件 / 查看之前的闪光 / 请决定闪光效果 / 长按卡牌以查看信息 / 闪光：<名字>」的笔画，平均差异 > 40 才算换页；没有可用锚点时整屏阈值 50；都保留连续 3 次仍点击的兜底（`ChaosModeTask.AnimatedClick.cs`）。 |
| 70 | `handle_trauma_center` | `HandleTraumaCenterAsync`（路由 400） | 有意差异 | 「点战员 → 读旅行券」拆成两帧；旅行券读不出数字时不抛异常。 |
| 71 | `handle_treating` | `HandleTreatingAsync` | 已完成 |  |
| 72 | `handle_treat_approve` | `HandleTreatApproveAsync` | 已完成 |  |
| 73 | `handle_zero_system_home` | `HandleZeroSystemHomeAsync` | 已完成 |  |
| 74 | `handle_codex_search` | `HandleCodexSearchAsync` | 已完成 |  |
| 75 | `handle_expedition_unlock` | `HandleExpeditionUnlockAsync` | 已完成 |  |
| 76 | `handle_memory_elimination` | `HandleMemoryEliminationAsync` | 已完成 |  |
| 77 | `handle_chaos_craft` | `HandleChaosCraftAsync` | 已完成 |  |
| 78 | `handle_conquer_difficulty` | `HandleConquerDifficultyAsync` | 已完成 |  |
| 79 | `handle_escape` | `HandleEscapeAsync` | 已完成 |  |
| 80 | `handle_pending_memory_escape` | `HandlePendingMemoryEscapeAsync`（路由 486 / 39 / 8） | 已完成 | 点菜单后下发逃脱指令，由 escape 路由点「逃脱」。 |
| 81 | `handle_pending_chaos_equipment_escape` | `HandlePendingChaosEquipmentEscapeAsync`（路由 515） | 有意差异 | 路由条件只判断不记录第一层刻印结论，结论在处理器中保存。 |
| 82 | `handle_skip` | `HandleSkipAsync` | 已完成 |  |
| 83 | `handle_event_task` | `HandleEventTaskAsync` | 有意差异 | 奖励/宝箱图标、event1–10、精密加工记忆、拉黑、生效装备优先级 + 任务优先级、战斗事件、随机。开局规则 ⚙「刷初始卡牌」→ 找「传说卡牌」、找不到就开菜单重开，已删除（用户 12/28 决定），行为等于该设置留空时。批次 R 用户规则：「移除卡牌列表」都删够后含删除/移除的选项本局下调到最后（偏上的选项、优先级、随机都不选它，只有没别的才选；必选任务优先级不受影响，不改任务优先级设定）；「刷空档」的「移除2张」分支已删除。批次 W2（实机 12-28 23:28、12-29 00:07）：「获得…装备」「赋予…闪光」「获得…卡牌[名称]」的选项不受拉黑任务过滤（`ChaosEventOptionRules`）；点过（选中+确认）之后离开过、又回到选项文字完全相同的页时，记为已试过并在没试过的选项里按原规则重选，全部试过才按原逻辑等待（Python 没有这两条）。批次 W5（用户 12-29 更正）：拉黑例外只对刷取需要的东西（装备在生效的装备优先级里、卡牌在奖励页卡牌列表里且不是强制塞进来的咒术卡、「赋予…闪光」命中闪光优先级，`ChaosEventOptionRules.FindFarmingNeed`），不需要的照常拉黑；被豁免的卡牌/闪光选项排在装备优先级之后、任务优先级之前选上。 |
| 84 | `handle_held_cards_page` | `HandleHeldCardsPageAsync` | 已完成 |  |
| 85 | `handle_stage_end_data_details` | `HandleStageEndDataDetailsAsync` | 已完成 |  |
## 当前统计
- 总入口：85
- 已完成：71
- 正常流程实现：0
- 有意差异：13
- 待核对：0
- 待迁移：0
- 已删除（用户决定）：1（#66）
## 迁移阶段约束

- 先完成底层接缝，再实现依赖这些接缝的 handler。
- handler 实现与测试放在同一批中，不把测试集中留到最后。
- Python 的明显缺陷只有在记录为“有意差异”后才允许改变行为。
- `ChaosMode` 已开放为 `Available` 供实机验证正常流程；赛季、刻印、面具和其余待迁移入口未完成前，不得把模块描述改成“完整支持”。
