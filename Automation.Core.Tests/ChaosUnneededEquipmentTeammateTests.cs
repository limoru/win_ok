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
/// 批次 W4（实机 2026-12-28 23:38:17，用户 2026-12-29 要求）：获得装备页面上刷存档主战员不需要的装备，
/// 默认分给其他主战员（⚙「不需要的装备分给队友」，默认开）：该装备位为空的优先，都不空选队伍顺序第一位；
/// 认不出其他主战员那一行、或他们都不能接收（独特装备限制 / 选中后确认按钮仍为灰色）时退回「提炼」。
/// 不用真实截图和真实输入；页面布局与 <see cref="ChaosEquipmentRulesTests"/> 相同（3 行等级标签中心 y = 340 / 470 / 600）。
/// </summary>
public sealed class ChaosUnneededEquipmentTeammateTests
{
    private const int FrameWidth = 1600;
    private const int FrameHeight = 900;

    private static readonly int[] MemberTagTop = [330, 460, 590];
    private const int MemberTagLeft = 980;

    private static readonly RelativePoint RefinePoint = new(0.65, 0.93);
    private static readonly RelativePoint ConfirmPoint = new(0.921, 0.931);

    private static readonly Dictionary<string, object> NoUniquePriorities = new()
    {
        ["装备1号位优先级"] = new[] { "蚀化臂铠" },
        ["装备2号位优先级"] = new[] { "拷问工具箱" },
        ["装备3号位优先级"] = new[] { "异象石碑" }
    };

    private static readonly Dictionary<string, object> SlotPriorities = new()
    {
        ["装备1号位优先级"] = new[] { "乱世之触", "混沌之识", "蚀化臂铠" },
        ["装备2号位优先级"] = new[] { "火花面具", "拷问工具箱" },
        ["装备3号位优先级"] = new[] { "禁忌智识书", "异象石碑" }
    };

    // ---------------------------------------------------------------- ChaosEquipmentLogic.ChooseTeammate

    [Theory]
    // 目标第 3 号：第 1 号该位有装备、第 2 号该位为空 → 第 2 号。
    [InlineData(2, new[] { "史诗", "", "" }, 1)]
    // 目标第 3 号：两人该位都为空 → 队伍顺序第一个空位（第 1 号）。
    [InlineData(2, new[] { "", "", "" }, 0)]
    // 目标第 3 号：两人该位都有装备 → 队伍顺序第一位（第 1 号）。
    [InlineData(2, new[] { "普通", "史诗", "" }, 0)]
    // 目标第 1 号：第 2 号有装备、第 3 号为空 → 第 3 号。
    [InlineData(0, new[] { "", "史诗", "" }, 2)]
    // 目标第 2 号：两人都有装备 → 第 1 号。
    [InlineData(1, new[] { "普通", "", "传说" }, 0)]
    public void ChooseTeammatePrefersAnEmptySlotThenTheFirstTeammate(int target, string[] slotQualities, int expected)
    {
        var rows = slotQualities
            .Select(quality => (IReadOnlyList<string?>)new string?[] { "史诗", quality, "史诗" })
            .ToArray();

        var choice = ChaosEquipmentLogic.ChooseTeammate(rows, target, slot: 1, candidateUnique: false, []);

        Assert.Equal(expected, choice.MemberIndex);
    }

    [Fact]
    public void ChooseTeammateDoesNotTreatAnUnreadableSlotAsEmpty()
    {
        IReadOnlyList<string?>[] rows = [["史诗", null, "史诗"], ["史诗", "普通", "史诗"], ["史诗", "", "史诗"]];

        var choice = ChaosEquipmentLogic.ChooseTeammate(rows, targetIndex: 2, slot: 1, candidateUnique: false, []);

        Assert.Equal(0, choice.MemberIndex);
        Assert.Contains("都不空", choice.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ChooseTeammateReturnsNullWhenOnlyTheTargetRowIsRecognized()
    {
        IReadOnlyList<string?>[] rows = [[]];

        var choice = ChaosEquipmentLogic.ChooseTeammate(rows, targetIndex: 0, slot: 0, candidateUnique: false, []);

        Assert.Null(choice.MemberIndex);
        Assert.Contains("没有认出其他主战员", choice.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ChooseTeammateSkipsTeammatesThatAlreadyHoldAUniqueInAnotherSlot()
    {
        // 候选是 2 号位独特装备：第 1 号的 1 号位已是独特（颜色「传说」）→ 跳过；第 2 号同一位是独特不算（会被替换）。
        IReadOnlyList<string?>[] rows = [["传说", "", ""], ["", "传说", ""], []];

        var choice = ChaosEquipmentLogic.ChooseTeammate(rows, targetIndex: 2, slot: 1, candidateUnique: true, []);

        Assert.Equal(1, choice.MemberIndex);
        Assert.Contains("都不空", choice.Reason, StringComparison.Ordinal);

        IReadOnlyList<string?>[] allHoldUnique = [["传说", "", ""], ["", "", "传说"], []];
        var none = ChaosEquipmentLogic.ChooseTeammate(allHoldUnique, targetIndex: 2, slot: 1, candidateUnique: true, []);
        Assert.Null(none.MemberIndex);
        Assert.Contains("独特装备限制", none.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ChooseTeammateSkipsRejectedTeammatesAndGivesUpWhenAllFailed()
    {
        IReadOnlyList<string?>[] rows = [["", "", ""], ["", "", ""], []];

        var second = ChaosEquipmentLogic.ChooseTeammate(rows, targetIndex: 2, slot: 0, candidateUnique: false, [0]);
        var none = ChaosEquipmentLogic.ChooseTeammate(rows, targetIndex: 2, slot: 0, candidateUnique: false, [0, 1]);

        Assert.Equal(1, second.MemberIndex);
        Assert.Null(none.MemberIndex);
        Assert.Contains("第1、2号", none.Reason, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 安装装备页面（获得装备）

    [Fact]
    public async Task UnneededEquipmentGoesToTheTeammateWithAnEmptySlot()
    {
        // 与 23:38:17 实机日志同构：刷存档主战员是第 3 号，2 号位已装史诗，候选不在优先级里 → 不需要。
        // 第 1 号 2 号位有装备、第 2 号 2 号位空着 → 分给第 2 号（原来点「提炼」）。
        var page = new InstallPage("突击护手") { TargetMember = 2 };
        var (task, context, input) = Setup(page, NoUniquePriorities, frame =>
        {
            PaintMemberSlot(frame, 2, 1, "史诗");
            PaintMemberSlot(frame, 0, 1, "史诗");
        });
        Hold(task, 1, "拷问工具箱", "史诗");

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, MemberClickPoint(1));
        Assert.True(task.RunState.EquipmentInstallAwaitingConfirm);
        Assert.Equal(1, task.RunState.PendingTeammateEquipmentMember);
        // 刷存档主战员的装备位记录不变。
        Assert.Equal("拷问工具箱", task.RunState.EquipmentNames[1]);
        Assert.Equal("史诗", task.RunState.EquipmentQualities[1]);
        var logs = context.GetRecentLogs();
        Assert.Contains(logs, log => log.Contains("刷存档主战员不需要", StringComparison.Ordinal)
                                     && log.Contains("分给第2号主战员（第2号主战员的2号位为空）", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, log => log.Contains("点击「提炼」", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnneededEquipmentGoesToTheFirstTeammateWhenNoSlotIsEmpty()
    {
        var page = new InstallPage("突击护手") { TargetMember = 2 };
        var (task, context, input) = Setup(page, NoUniquePriorities, frame =>
        {
            PaintMemberSlot(frame, 2, 1, "史诗");
            PaintMemberSlot(frame, 0, 1, "普通");
            PaintMemberSlot(frame, 1, 1, "史诗");
        });
        Hold(task, 1, "拷问工具箱", "史诗");

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, MemberClickPoint(0));
        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains("分给第1号主战员（其他主战员的2号位都不空，按队伍顺序选第1号）", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnneededEquipmentIsRefinedWhenTeammatesCannotTakeTheUnique()
    {
        // 候选火花面具是独特装备，刷存档主战员 1 号位已是独特 → 不需要；两名队友的其他装备位也都已是独特 → 提炼。
        var page = new InstallPage("火花面具") { CandidateQuality = "传说", TargetMember = 2 };
        var (task, context, input) = Setup(page, SlotPriorities, frame =>
        {
            PaintMemberSlot(frame, 2, 0, "传说");
            PaintMemberSlot(frame, 0, 0, "传说");
            PaintMemberSlot(frame, 1, 2, "传说");
        });
        Hold(task, 0, "乱世之触");

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, RefinePoint);
        Assert.False(task.RunState.EquipmentInstallAwaitingConfirm);
        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains("不能分给其他主战员（独特装备限制", StringComparison.Ordinal)
                   && log.Contains("刷存档主战员不需要的装备直接点击「提炼」", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnneededEquipmentIsRefinedWhenNoTeammateRowIsRecognized()
    {
        // 只认出刷存档主战员那一行：先等 2 帧（安装页动画可能还没停），仍认不出其他行就提炼。
        var page = new InstallPage("突击护手")
        {
            TargetMember = 2,
            LevelTags = [new FeatureBox("leveltag", MemberTagLeft, MemberTagTop[2], 20, 20, 0.99)]
        };
        var (task, context, input) = Setup(page, NoUniquePriorities, frame => PaintMemberSlot(frame, 2, 1, "史诗"));
        Hold(task, 1, "拷问工具箱", "史诗");

        for (var round = 0; round < 3; round++)
        {
            Assert.True(await task.RunOnceAsync(context, CancellationToken.None));
        }

        AssertSingleClick(input, RefinePoint);
        var logs = context.GetRecentLogs();
        Assert.Equal(2, logs.Count(log => log.Contains("只认出1名主战员，等待下一帧再分配", StringComparison.Ordinal)));
        Assert.Contains(logs, log => log.Contains("不能分给其他主战员（没有认出其他主战员那一行）", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GreyConfirmAfterPickingATeammateTriesTheNextOneThenRefines()
    {
        // 已有判断「安装装备确认按钮为灰色（未选中主战员）」：选中的队友没能接收（连续 2 帧灰色才算）。
        // 第 2 号（空位）→ 灰色 ×2 → 第 1 号 → 灰色 ×2 → 提炼。
        var page = new InstallPage("突击护手") { TargetMember = 2, FooterConfirm = true, ConfirmDisabled = true };
        var (task, context, input) = Setup(page, NoUniquePriorities, frame =>
        {
            PaintMemberSlot(frame, 2, 1, "史诗");
            PaintMemberSlot(frame, 0, 1, "史诗");
        });
        Hold(task, 1, "拷问工具箱", "史诗");

        for (var round = 0; round < 7; round++)
        {
            Assert.True(await task.RunOnceAsync(context, CancellationToken.None));
        }

        Assert.Equal(3, input.Clicks.Count);
        AssertPoint(MemberClickPoint(1), input.Clicks[0]);
        AssertPoint(MemberClickPoint(0), input.Clicks[1]);
        AssertPoint(RefinePoint, input.Clicks[2]);
        var logs = context.GetRecentLogs();
        Assert.Equal(2, logs.Count(log => log.Contains("后确认按钮仍为灰色，可能画面还没刷新，再等一帧", StringComparison.Ordinal)));
        Assert.Equal(2, logs.Count(log => log.Contains("安装装备确认按钮为灰色", StringComparison.Ordinal)));
        Assert.Contains(logs, log => log.Contains("第2号主战员没能接收这件装备", StringComparison.Ordinal));
        Assert.Contains(logs, log => log.Contains("第1号主战员没能接收这件装备", StringComparison.Ordinal));
        Assert.Contains(logs, log => log.Contains("选中后都没能完成接收", StringComparison.Ordinal));
        Assert.Empty(task.RunState.TeammateEquipmentRejectedMembers);
        Assert.Equal("拷问工具箱", task.RunState.EquipmentNames[1]);
    }

    [Fact]
    public async Task OneStaleGreyFrameAfterPickingATeammateDoesNotRejectHim()
    {
        // 实机 00:11:20–00:11:24：点主战员后第一帧画面还没显示选中，确认按钮仍是灰色；下一帧变橙色。
        var page = new InstallPage("突击护手") { TargetMember = 2, FooterConfirm = true, ConfirmDisabled = true };
        var (task, context, input, features) = SetupWithFeatures(page, NoUniquePriorities, frame =>
        {
            PaintMemberSlot(frame, 2, 1, "史诗");
            PaintMemberSlot(frame, 0, 1, "史诗");
            PaintOrangeConfirm(frame);
        });
        Hold(task, 1, "拷问工具箱", "史诗");

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));
        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));
        features.Remove("confirm_button_disabled");
        features["confirm_button"] = [ConfirmFeature("confirm_button")];
        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.Equal(2, input.Clicks.Count);
        AssertPoint(MemberClickPoint(1), input.Clicks[0]);
        Assert.InRange(input.Clicks[1].X, 0.90, 0.94);
        Assert.InRange(input.Clicks[1].Y, 0.91, 0.95);
        Assert.Empty(task.RunState.TeammateEquipmentRejectedMembers);
        Assert.Equal(1, task.RunState.PendingTeammateEquipmentMember);
        Assert.DoesNotContain(context.GetRecentLogs(), log => log.Contains("安装装备确认按钮为灰色", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TeammateConfirmClickFinishesThroughTheExistingConfirmStep()
    {
        // 选中队友后确认按钮变橙色：照常点右下角「确认」（与刷存档主战员接收装备时相同的确认流程）。
        var page = new InstallPage("突击护手") { TargetMember = 2, FooterConfirm = true };
        var (task, context, input) = Setup(page, NoUniquePriorities, frame =>
        {
            PaintMemberSlot(frame, 2, 1, "史诗");
            PaintMemberSlot(frame, 0, 1, "史诗");
            PaintOrangeConfirm(frame);
        });
        Hold(task, 1, "拷问工具箱", "史诗");

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));
        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.Equal(2, input.Clicks.Count);
        AssertPoint(MemberClickPoint(1), input.Clicks[0]);
        Assert.InRange(input.Clicks[1].X, 0.90, 0.94);
        Assert.InRange(input.Clicks[1].Y, 0.91, 0.95);
        Assert.Equal(1, task.RunState.EquipmentInstallConfirmAttempts);
        Assert.Equal("拷问工具箱", task.RunState.EquipmentNames[1]);
    }

    [Fact]
    public async Task SwitchOffKeepsTheOldRefineBehaviour()
    {
        var config = new Dictionary<string, object>(NoUniquePriorities)
        {
            [ChaosEquipmentLogic.UnneededEquipmentToTeammateKey] = false
        };
        var page = new InstallPage("突击护手") { TargetMember = 2 };
        var (task, context, input) = Setup(page, config, frame => PaintMemberSlot(frame, 2, 1, "史诗"));
        Hold(task, 1, "拷问工具箱", "史诗");

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, RefinePoint);
        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains("2号位无需替换当前装备「拷问工具箱」", StringComparison.Ordinal)
                   && log.Contains("刷存档主战员不需要的装备直接点击「提炼」", StringComparison.Ordinal)
                   && !log.Contains("不能分给其他主战员", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NeededEquipmentStillGoesToTheArchivedMember()
    {
        // 刷存档主战员需要的装备行为不变：2 号位为空 → 装给第 3 号（刷存档主战员）并记录装备位。
        var page = new InstallPage("拷问工具箱") { CandidateQuality = "史诗", TargetMember = 2 };
        var (task, context, input) = Setup(page, NoUniquePriorities);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, MemberClickPoint(2));
        Assert.Equal("拷问工具箱", task.RunState.EquipmentNames[1]);
        Assert.Null(task.RunState.PendingTeammateEquipmentMember);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("安装给刷存档主战员（第3号）", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RejectionsFromAnotherEquipmentAreForgotten()
    {
        var page = new InstallPage("突击护手") { TargetMember = 2 };
        var (task, context, input) = Setup(page, NoUniquePriorities, frame =>
        {
            PaintMemberSlot(frame, 2, 1, "史诗");
            PaintMemberSlot(frame, 0, 1, "史诗");
        });
        Hold(task, 1, "拷问工具箱", "史诗");
        task.RunState.TeammateEquipmentCandidateKey = "1|另一件装备";
        task.RunState.TeammateEquipmentRejectedMembers.Add(1);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, MemberClickPoint(1));
        Assert.Equal("1|突击护手", task.RunState.TeammateEquipmentCandidateKey);
    }

    [Fact]
    public void SwitchIsInTheEquipmentGroupAndDefaultsToOn()
    {
        var group = ChaosModeConfigSchema.Instance.Groups.Single(item =>
            item.DisplayName == ChaosModeConfigSchema.EquipmentGroupName);
        var option = group.Options.Single(item => item.Key == ChaosEquipmentLogic.UnneededEquipmentToTeammateKey);

        Assert.Equal(TaskConfigValueKind.Boolean, option.Kind);
        Assert.Equal(true, option.DefaultValue);
        Assert.False(string.IsNullOrWhiteSpace(option.Description));
        Assert.True(new TaskConfigReader(ChaosModeConfigSchema.Instance).Get(ChaosEquipmentLogic.UnneededEquipmentToTeammateKey, false));
    }

    // ---------------------------------------------------------------- helpers

    private sealed record InstallPage(string Name)
    {
        public string CandidateQuality { get; init; } = "普通";
        public int TargetMember { get; init; }
        public FeatureBox[]? LevelTags { get; init; }
        public bool FooterConfirm { get; init; }
        public bool ConfirmDisabled { get; init; }
    }

    private static (ChaosModeTask Task, TaskContext Context, RecordingInputSink Input) Setup(
        InstallPage page,
        IReadOnlyDictionary<string, object> priorities,
        Action<BgraFrame>? paint = null)
    {
        var (task, context, input, _) = SetupWithFeatures(page, priorities, paint);
        return (task, context, input);
    }

    /// <summary>同 <see cref="Setup"/>，另外返回模板匹配结果字典（测试中途可以改，模拟确认按钮变色）。</summary>
    private static (ChaosModeTask Task, TaskContext Context, RecordingInputSink Input, Dictionary<string, IReadOnlyList<FeatureBox>> Features)
        SetupWithFeatures(
            InstallPage page,
            IReadOnlyDictionary<string, object> priorities,
            Action<BgraFrame>? paint = null)
    {
        var frame = CreateFrame();
        SetQuality(frame, 0.117, 0.409, page.CandidateQuality);
        paint?.Invoke(frame);

        var lines = new List<OcrTextLine>
        {
            LineAt("装备", 0.499, 0.126, 84, 40),
            LineAt("请选择主战员", 0.921, 0.135, 170, 28),
            LineAt(page.Name, 0.343, 0.407, 200, 36),
            LineAt("战斗开始时，获得效果", 0.36, 0.58, 300, 30),
            LineAt("提炼", RefinePoint.X, RefinePoint.Y, 80),
            // 底部不能只有「提炼」（那是「只有提炼按钮，直接提炼」的另一条分支）。
            LineAt("安装", 0.78, RefinePoint.Y, 80)
        };
        if (page.FooterConfirm)
        {
            lines.Add(LineAt("确认", ConfirmPoint.X, ConfirmPoint.Y, 60));
        }

        var features = new Dictionary<string, IReadOnlyList<FeatureBox>>
        {
            ["leveltag"] = page.LevelTags ?? MemberTagTop
                .Select((top, index) => new FeatureBox("leveltag", MemberTagLeft, top, 20, 20, 0.99 - (index * 0.01)))
                .ToArray(),
            ["target_member_tiny"] =
                [new FeatureBox("target_member_tiny", 1040, MemberTagTop[page.TargetMember] + 3, 20, 20, 0.99)]
        };
        if (page.FooterConfirm)
        {
            var confirmBox = ConfirmFeature(page.ConfirmDisabled ? "confirm_button_disabled" : "confirm_button");
            features[confirmBox.FeatureName] = [confirmBox];
        }

        var config = new Dictionary<string, object>(priorities)
        {
            ["刷存档主战员"] = "海德玛丽"
        };

        var input = new RecordingInputSink();
        var context = CreateContext(frame, Ocr([.. lines]), input, config, new StaticFeatureMatcher(features));
        var task = new ChaosModeTask();
        task.RunState.EquipmentRandom = new FirstChoiceRandom();
        return (task, context, input, features);
    }

    /// <summary>右下角确认按钮的模板框（启用 confirm_button / 灰色 confirm_button_disabled）。</summary>
    private static FeatureBox ConfirmFeature(string featureName)
        => new(
            featureName,
            (int)(ConfirmPoint.X * FrameWidth) - 40,
            (int)(ConfirmPoint.Y * FrameHeight) - 20,
            80,
            40,
            0.95);

    private static void Hold(ChaosModeTask task, int slot, string name, string quality = "传说")
    {
        task.RunState.EquipmentNames[slot] = name;
        task.RunState.EquipmentQualities[slot] = quality;
    }

    private static (double X, double Y) MemberTagCenter(int member)
        => ((MemberTagLeft + 10) / (double)FrameWidth, (MemberTagTop[member] + 10) / (double)FrameHeight);

    private static RelativePoint MemberClickPoint(int member)
        => new(0.756, MemberTagCenter(member).Y);

    private static void PaintMemberSlot(BgraFrame frame, int member, int slot, string quality)
    {
        var (centerX, centerY) = MemberTagCenter(member);
        var probe = ChaosEquipmentLogic.MemberSlotProbePoints(centerX, centerY)[slot];
        SetPixel(frame, probe.EmptyX, probe.EmptyY, 100, 100, 100);
        SetQuality(frame, probe.QualityX, probe.QualityY, quality);
    }

    /// <summary>右下角确认按钮模板框里涂成橙色（启用的确认按钮约 (246,147,63)）。</summary>
    private static void PaintOrangeConfirm(BgraFrame frame)
    {
        var left = (int)(ConfirmPoint.X * FrameWidth) - 40;
        var top = (int)(ConfirmPoint.Y * FrameHeight) - 20;
        for (var y = top; y < top + 40; y++)
        {
            for (var x = left; x < left + 80; x++)
            {
                var offset = (y * frame.Stride) + (x * 4);
                frame.Pixels[offset] = 63;
                frame.Pixels[offset + 1] = 147;
                frame.Pixels[offset + 2] = 246;
            }
        }
    }

    private static void SetQuality(BgraFrame frame, double x, double y, string quality)
    {
        var (red, green, blue) = quality switch
        {
            "普通" => ((byte)61, (byte)76, (byte)138),
            "史诗" => ((byte)160, (byte)88, (byte)69),
            "传说" => ((byte)200, (byte)200, (byte)200),
            _ => ((byte)15, (byte)15, (byte)15)
        };
        SetPixel(frame, x, y, red, green, blue);
    }

    private static void SetPixel(BgraFrame frame, double x, double y, byte red, byte green, byte blue)
    {
        var px = Math.Clamp((int)Math.Round(x * frame.Width), 0, frame.Width - 1);
        var py = Math.Clamp((int)Math.Round(y * frame.Height), 0, frame.Height - 1);
        var offset = (py * frame.Stride) + (px * 4);
        frame.Pixels[offset] = blue;
        frame.Pixels[offset + 1] = green;
        frame.Pixels[offset + 2] = red;
    }

    private static void AssertSingleClick(RecordingInputSink input, RelativePoint expected)
    {
        var click = Assert.Single(input.Clicks);
        AssertPoint(expected, click);
    }

    private static void AssertPoint(RelativePoint expected, RelativePoint actual)
        => Assert.True(
            Math.Abs(actual.X - expected.X) <= 0.006 && Math.Abs(actual.Y - expected.Y) <= 0.006,
            $"点击 ({actual.X:0.000}, {actual.Y:0.000})，期望 ({expected.X:0.000}, {expected.Y:0.000})。");

    private static TaskContext CreateContext(
        BgraFrame frame,
        OcrFrameResult ocr,
        IInputSink input,
        IReadOnlyDictionary<string, object>? config,
        IFeatureMatcher featureMatcher)
        => new(
            "unneeded-equipment-teammate-test",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            new StaticFrameSource(frame),
            input,
            taskConfig: config,
            ocr: new StaticOcrProvider(ocr),
            featureMatcher: featureMatcher);

    private static OcrFrameResult Ocr(params OcrTextLine[] lines)
        => new(string.Join(" ", lines.Select(line => line.Text)), 0.99, lines);

    private static OcrTextLine LineAt(string text, double relativeX, double relativeY, int width = 160, int height = 30)
        => new(
            text,
            0.99,
            new OcrTextRegion(
                (int)Math.Round((relativeX * FrameWidth) - (width / 2d)),
                (int)Math.Round((relativeY * FrameHeight) - (height / 2d)),
                width,
                height));

    private static BgraFrame CreateFrame()
    {
        var pixels = new byte[FrameWidth * FrameHeight * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index + 3] = 255;
        }

        return new BgraFrame(FrameWidth, FrameHeight, pixels);
    }

    private sealed class FirstChoiceRandom : Random
    {
        public override int Next(int maxValue) => 0;
    }

    private sealed class StaticFrameSource(BgraFrame frame) : IFrameSource
    {
        private long _sequence;

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease>(Next());

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease>(Next());

        private TestBgraFrameLease Next()
            => new(frame, Interlocked.Increment(ref _sequence));
    }

    private sealed class TestBgraFrameLease(BgraFrame frame, long sequence) : FrameLease(
        sequence,
        DateTimeOffset.Now,
        frame.Width,
        frame.Height,
        "BGRA32"),
        IBgraFrameLease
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

    private sealed class StaticFeatureMatcher(
        IReadOnlyDictionary<string, IReadOnlyList<FeatureBox>> boxes) : IFeatureMatcher
    {
        public IReadOnlyList<FeatureBox> Find(
            BgraFrame frame,
            string featureName,
            FeatureSearchRegion? region = null,
            double? threshold = null)
            => boxes.TryGetValue(featureName, out var matches) ? matches : [];
    }

    private sealed class RecordingInputSink : IInputSink
    {
        public List<RelativePoint> Clicks { get; } = [];

        public ValueTask ClickAsync(RelativePoint point, CancellationToken cancellationToken = default)
        {
            Clicks.Add(point);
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
