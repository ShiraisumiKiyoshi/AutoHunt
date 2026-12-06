using AutoHunt.Tasks;
using ECommons.GameHelpers;
using Lumina.Excel.Sheets;

namespace AutoHunt;

/// <summary>
/// 跨区（数据中心传送）控制器。
/// 触发：结束地图击杀满（EndMapWatcher）或手动取消全部车头。
/// 流程：（可选）取消车头 →（不在最近车次前 30 分钟内时等待）→ 跨区（DR 快捷跨界传送 /pdr worldtravel）
/// → 传送到「跨区后传送到水晶」（可选）
/// →（可选）获取车头 →（可选）开启队员招募。
/// 跨区不再依赖 Lifestream：改用 Daily Routines 的「快捷跨区传送」，传送目的地城市由其自带功能处理，
/// 因此本插件不再执行「解散小队」与「跨区前传送到城市」两个步骤。
/// 车次判定：本地时间处于某车次时间前 0~30 分钟内才立即跨区；否则等待到最近车次的前 30 分钟窗口再开始。
/// 自带状态机，不占用 TaskManager（留给招募任务链等任务使用）。
/// </summary>
internal static class CrossRegionController
{
    private enum Phase { Inactive, WaitSchedule, CancelConductors, DcTravel, ToPostCrystal, FetchConductors, CreatePF }

    private static Phase phase = Phase.Inactive;
    private static DateTime stepStart = DateTime.MinValue;
    private static string targetWorld = "";
    private static string worldAtStart = "";
    private static int travelAttempts = 0;
    private static bool pfEnqueued = false;
    private static bool fetchEnqueued = false;
    private static bool wasBetweenAreas = false;
    private static bool worldChanged = false;

    /// <summary>系统日志「使用跨界传送移动到了XXX。」确认到的服务器名（到达的可靠信号）。</summary>
    private static string logArrivedWorld = "";

    /// <summary>跨区指令最多发送次数；发满后仍然继续等待到达，不中止流程。</summary>
    private const int MaxTravelAttempts = 3;

    internal static bool Active => phase != Phase.Inactive;

    /// <summary>当前流程状态（状态页/操作条展示用）。</summary>
    internal static string CurrentState => phase switch
    {
        Phase.Inactive => "未运行",
        Phase.WaitSchedule => WaitStateText,
        Phase.CancelConductors => "取消车头",
        Phase.DcTravel => $"跨区传送中（→ {targetWorld}）",
        Phase.ToPostCrystal => "传送到跨区后水晶",
        Phase.FetchConductors => "自动获取车头",
        Phase.CreatePF => "自动开启招募",
        _ => "未知",
    };

    /// <summary>跨区阶段进度链（操作条显示）：阶段名列表 + 当前阶段下标，-1 = 未运行。</summary>
    internal static readonly string[] PhaseStepNames = { "等待车次", "取消车头", "跨区", "传送水晶", "获取车头", "开招募" };

    internal static (string[] Names, int Current) PhaseSteps
    {
        get
        {
            var cur = phase switch
            {
                Phase.WaitSchedule => 0,
                Phase.CancelConductors => 1,
                Phase.DcTravel => 2,
                Phase.ToPostCrystal => 3,
                Phase.FetchConductors => 4,
                Phase.CreatePF => 5,
                _ => -1,
            };
            return (PhaseStepNames, cur);
        }
    }

    /// <summary>默认跨区指令：Daily Routines 的快捷跨界传送，服务器名接在其后。</summary>
    internal const string DefaultWorldTravelCommand = "/pdr worldtravel";

    /// <summary>当前生效的跨区指令（配置为空时用默认值）。</summary>
    internal static string WorldTravelCommand
        => P.Config.CrossRegionWorldTravelCommand.IsNullOrEmpty()
            ? DefaultWorldTravelCommand
            : P.Config.CrossRegionWorldTravelCommand.Trim();

    /// <summary>车次窗口：本地时间处于车次时间前多少分钟内才立即跨区，否则等待到窗口。</summary>
    internal const int ScheduleWindowMinutes = 30;

    /// <summary>等待车次阶段的展示文案。</summary>
    private static string WaitStateText
    {
        get
        {
            var pick = PickTargetEntry();
            if (pick == null) return "等待车次（无有效条目）";
            var waitMin = Math.Max(0, (int)Math.Ceiling(pick.Value.delta - (double)ScheduleWindowMinutes));
            return $"等待车次 {pick.Value.time / 60:00}:{pick.Value.time % 60:00}（{waitMin} 分钟后跨区）";
        }
    }

    /// <summary>
    /// 启动跨区流程（取消车头后调用）。前置条件不满足时提示并放弃。
    /// </summary>
    public static void Begin()
    {
        if (!P.Config.CrossRegionEnable) return;
        if (!P.Config.Enabled) return; // 总开关关闭时不启动
        if (Active)
        {
            Notify.Info("跨区：跨区流程已在进行中，忽略本次触发。");
            return;
        }
        if (!Player.Available)
        {
            Notify.Error("跨区：角色当前不可用，已取消跨区流程。");
            return;
        }
        if (P.Config.CrossRegionSchedule.Count == 0)
        {
            Notify.Error("跨区：狩猎时间表为空，请先在「跨区」标签中添加车次，已取消跨区流程。");
            return;
        }
        var pick = PickTargetEntry();
        if (pick == null)
        {
            Notify.Error("跨区：狩猎时间表中没有有效的时间条目（需为 HHMM 且时间合法），已取消跨区流程。");
            return;
        }
        if (!DependencyChecker.IsInstalled("DailyRoutines", "Daily Routines"))
        {
            Notify.Error("跨区：未安装 Daily Routines（DR），无法使用快捷跨界传送，已取消跨区流程。");
            return;
        }

        // 中断狩猎相关状态，独占控制权。
        // 按约定：本车次打完执行跨区操作前，清零所有地图副本区的击杀数
        P.TaskManager.Abort();
        P.TeleportTo = null;
        P.SwitchInProgress = false;
        P.HeldCoordinate = null;
        P.PendingArrivalSwitch = 0;
        InstanceController.ClearAllKillCounts();
        HuntController.Reset();

        Reset();
        if (pick.Value.delta > ScheduleWindowMinutes)
        {
            // 不在任何车次的前 30 分钟内：进入等待阶段，直到最近车次的前 30 分钟窗口再开始跨区
            phase = Phase.WaitSchedule;
            stepStart = DateTime.Now;
            var t = pick.Value.time;
            var waitMin = pick.Value.delta - ScheduleWindowMinutes;
            Notify.Info($"跨区：当前不在最近车次 {t / 60:00}:{t % 60:00} 的前 {ScheduleWindowMinutes} 分钟内，等待约 {waitMin} 分钟后自动开始跨区。");
            PluginLog.Information($"[AutoHunt] 跨区：进入等待车次阶段（最近车次 {t}，距开始跨区 {waitMin} 分钟）");
            return;
        }
        EnterCancelConductors();
        PluginLog.Information($"[AutoHunt] 跨区流程启动：快捷跨界传送（/pdr worldtravel），时间表 {P.Config.CrossRegionSchedule.Count} 条");
        Notify.Info($"跨区流程已启动：{(P.Config.CrossRegionAutoCancelConductor ? "先取消车头，之后" : "")}使用 DR 快捷跨界传送跨区。");
    }

    /// <summary>进入「取消车头」阶段（等待车次结束后也从这里进入）。</summary>
    private static void EnterCancelConductors()
    {
        phase = Phase.CancelConductors;
        stepStart = DateTime.Now;
        targetWorld = "";
        worldAtStart = "";
        travelAttempts = 0;
        wasBetweenAreas = false;
        worldChanged = false;
        logArrivedWorld = "";
        pfEnqueued = false;
        fetchEnqueued = false;
    }

    /// <summary>停止并复位跨区流程。</summary>
    public static void Reset()
    {
        phase = Phase.Inactive;
        targetWorld = "";
        worldAtStart = "";
        travelAttempts = 0;
        pfEnqueued = false;
        fetchEnqueued = false;
        wasBetweenAreas = false;
        worldChanged = false;
        logArrivedWorld = "";
    }

    /// <summary>
    /// 暂停恢复补偿：把暂停时长加到各阶段的墙钟计时起点上，
    /// 避免暂停期间流逝的时间被误判为阶段超时（否则恢复后阶段会被静默跳过）。
    /// </summary>
    internal static void CompensatePause(long pauseMs)
    {
        if (pauseMs <= 0) return;
        if (stepStart != DateTime.MinValue) stepStart += TimeSpan.FromMilliseconds(pauseMs);
    }

    public static void Update()
    {
        if (phase == Phase.Inactive) return;
        if (!Player.Available) return;
        if (S.TeleporterIPC == null) return;

        // 总开关：关闭时立即复位（正常情况下主循环闸门已提前拦截，此处兜底）
        if (!P.Config.Enabled)
        {
            Reset();
            return;
        }
        // 运行中随时尊重开关：关闭「启用跨区功能」立即中止流程
        if (!P.Config.CrossRegionEnable)
        {
            Reset();
            Notify.Info("跨区：已关闭「启用跨区功能」，跨区流程中止。");
            return;
        }
        // 时间表被清空时中止，避免空转
        if (P.Config.CrossRegionSchedule.Count == 0)
        {
            Reset();
            Notify.Info("跨区：狩猎时间表已清空，跨区流程中止。");
            return;
        }

        try
        {
            switch (phase)
            {
                case Phase.WaitSchedule: UpdateWaitSchedule(); break;
                case Phase.CancelConductors: UpdateCancelConductors(); break;
                case Phase.DcTravel: UpdateDcTravel(); break;
                case Phase.ToPostCrystal: UpdateToPostCrystal(); break;
                case Phase.FetchConductors: UpdateFetchConductors(); break;
                case Phase.CreatePF: UpdateCreatePF(); break;
            }
        }
        catch (Exception e)
        {
            PluginLog.Error($"[AutoHunt] 跨区流程异常: {e}");
            Notify.Error("跨区流程出现异常，已中止。详见日志。");
            Reset();
        }
    }

    // ===== 阶段 0：等待车次（车次前 30 分钟窗口外挂起） =====

    private static void UpdateWaitSchedule()
    {
        var pick = PickTargetEntry();
        if (pick == null)
        {
            Notify.Error("跨区：狩猎时间表已无有效的时间条目，等待已取消。");
            Reset();
            return;
        }

        // 进入最近车次的前 30 分钟窗口 → 开始正常跨区流程
        if (pick.Value.delta <= ScheduleWindowMinutes)
        {
            var t = pick.Value.time;
            Notify.Info($"跨区：已进入车次 {t / 60:00}:{t % 60:00} 的前 {ScheduleWindowMinutes} 分钟窗口，开始跨区流程。");
            EnterCancelConductors();
            return;
        }

        // 每 5 分钟提醒一次剩余等待时间
        if (EzThrottler.Throttle("WYCrossWaitInfo", 300000))
        {
            var t = pick.Value.time;
            Notify.Info($"跨区：等待最近车次 {t / 60:00}:{t % 60:00}，约 {pick.Value.delta - ScheduleWindowMinutes} 分钟后开始跨区…");
        }
    }

    // ===== 阶段 1：取消车头（可选步骤，开关不影响后续流程） =====

    /// <summary>
    /// 「自动取消车头」开启且存在车头时，跨区前先取消全部车头；
    /// 关闭或没有车头则直接跳过本阶段进入跨区——两种情况后续流程完全一致。
    /// 注意此处清空车头不再回调 Begin（流程已在进行中），用 triggerCrossRegion: false 防止重入。
    /// </summary>
    private static void UpdateCancelConductors()
    {
        if (P.Config.CrossRegionAutoCancelConductor && Conductor.IsValid)
        {
            Notify.Info("跨区：按「自动取消车头」开关，跨区前先取消全部车头。");
            Conductor.ClearAll(triggerCrossRegion: false);
        }
        EnterDcTravel();
    }

    // ===== 阶段 2：跨区（DR 快捷跨界传送） =====

    /// <summary>取下一个车次的服务器，执行 DR 快捷跨界传送。</summary>
    private static void EnterDcTravel()
    {
        var next = GetNextEntry();
        if (next == null)
        {
            Notify.Error("跨区：找不到有效的时间表条目，已中止。");
            Reset();
            return;
        }
        targetWorld = next.Value.entry.World?.Trim() ?? "";
        if (string.IsNullOrEmpty(targetWorld))
        {
            Notify.Error("跨区：时间表条目未选择服务器，请在「跨区」标签的时间表中为该时间点选择服务器，已中止。");
            Reset();
            return;
        }

        // 记录当前服务器，用于判定「确实跨过去了」
        worldAtStart = InstanceController.GetCurrentWorldName();
        if (!string.IsNullOrEmpty(worldAtStart) && worldAtStart == targetWorld)
        {
            Notify.Info($"跨区：当前已在「{targetWorld}」，跳过跨区传送。");
            phase = Phase.ToPostCrystal;
            stepStart = DateTime.Now;
            wasBetweenAreas = false;
            return;
        }
        travelAttempts = 0;
        wasBetweenAreas = false;
        worldChanged = false;
        logArrivedWorld = "";
        phase = Phase.DcTravel;
        stepStart = DateTime.Now;
        PluginLog.Information($"[AutoHunt] 跨区：从「{worldAtStart}」跨往「{targetWorld}」（{WorldTravelCommand} {targetWorld}）");
        Notify.Info($"跨区：开始跨区至「{targetWorld}」…");
    }

    private static void UpdateDcTravel()
    {
        var betweenAreas = Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51];
        if (betweenAreas) wasBetweenAreas = true;

        var nowWorld = InstanceController.GetCurrentWorldName();
        if (!string.IsNullOrEmpty(worldAtStart) && !string.IsNullOrEmpty(nowWorld) && nowWorld != worldAtStart)
            worldChanged = true;

        // 系统日志「使用跨界传送移动到了XXX。」是明确的到达信号。
        // 只靠 CurrentWorld 会漏判：读图 / 重新登录过渡期间玩家字段读不到，
        // 而日志由游戏自己打印，落地那一刻必然出现。
        var logArrived = !logArrivedWorld.IsNullOrEmpty()
            && (logArrivedWorld == targetWorld || worldChanged);

        var elapsed = (DateTime.Now - stepStart).TotalSeconds;

        // 到达判定：服务器确实变了（或名字与目标一致 / 日志已确认）、读图结束、角色可操作
        var arrived = !betweenAreas && Player.Interactable
            && (worldChanged || (!string.IsNullOrEmpty(nowWorld) && nowWorld == targetWorld) || logArrived);
        if (elapsed > 3 && arrived)
        {
            LogArrival(nowWorld);
            phase = Phase.ToPostCrystal;
            stepStart = DateTime.Now;
            wasBetweenAreas = false;
            Notify.Info($"跨区：已到达「{nowWorld}」。");
            return;
        }

        if (elapsed > 600)
        {
            Notify.Error($"跨区：等待跨界传送超时（10 分钟，目标「{targetWorld}」），已中止。");
            Reset();
            return;
        }

        if (betweenAreas) return;
        if (Svc.Condition[ConditionFlag.InCombat] || Svc.Condition[ConditionFlag.Casting]) return;
        if (!Player.Interactable || Player.IsAnimationLocked) return;

        // 指令重发：间隔 30 秒。发满 MaxTravelAttempts 次后**不再中止**，转入静默等待——
        // DR 的跨界传送要排队 + 读图，实测有超过 2 分钟才落地的情况；
        // 之前 60 秒内连发 3 次就 Reset，真正的到达反而没人接，后续传送水晶 / 获取车头 / 开招募全部丢失。
        if (travelAttempts < MaxTravelAttempts)
        {
            if (EzThrottler.Throttle("WYCrossDcTravel", 30000))
            {
                travelAttempts++;
                PluginLog.Information($"[AutoHunt] 跨区：第{travelAttempts}次发送 {WorldTravelCommand} {targetWorld}");
                Chat.ExecuteCommand($"{WorldTravelCommand} {targetWorld}");
            }
        }
        else if (EzThrottler.Throttle("WYCrossDcTravelWait", 60000))
        {
            PluginLog.Information($"[AutoHunt] 跨区：已发送 {travelAttempts} 次指令，仍在等待到达「{targetWorld}」"
                + $"（已等待 {elapsed:0} 秒，最长 600 秒）");
        }
    }

    /// <summary>系统日志「使用跨界传送移动到了XXX。」命中：由 ChatMessageHandler 用正则抽到服务器名后转发。
    /// 仅在跨区传送阶段生效，作为「已经落地」的可靠信号。</summary>
    internal static void OnGameLogCrossWorld(string worldName)
    {
        if (phase != Phase.DcTravel) return;
        var w = worldName?.Trim() ?? "";
        if (w.IsNullOrEmpty()) return;
        w = w.TrimEnd('。', '.', ' ');
        if (w.IsNullOrEmpty() || w == logArrivedWorld) return;
        logArrivedWorld = w;
        PluginLog.Information($"[AutoHunt] 跨区：系统日志确认已跨界到「{w}」（目标「{targetWorld}」）");
    }

    private static void LogArrival(string nowWorld)
        => PluginLog.Information($"[AutoHunt] 跨区：已到达「{nowWorld}」（目标「{targetWorld}」，"
            + $"读图 {wasBetweenAreas}，服务器变更 {worldChanged}，日志确认「{logArrivedWorld}」）");

    // ===== 阶段 3：传送到跨区后水晶 =====

    private static void UpdateToPostCrystal()
    {
        var post = P.Config.CrossRegionPostAetheryteId;
        if (post == 0)
        {
            // 未配置跨区后水晶，直接进入下一阶段（获取车头/招募）
            EnterNextPhaseAfterCrystal();
            return;
        }

        var betweenAreas = Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51];
        if (wasBetweenAreas && !betweenAreas && Player.Interactable)
        {
            stepStart = DateTime.Now;
            wasBetweenAreas = false;
            Notify.Info("跨区：已传送到目标水晶。");
            EnterNextPhaseAfterCrystal();
            return;
        }

        if ((DateTime.Now - stepStart).TotalSeconds > 120)
        {
            Notify.Error("跨区：传送前往跨区后水晶超时，跳过该步骤。");
            stepStart = DateTime.Now;
            wasBetweenAreas = false;
            EnterNextPhaseAfterCrystal();
            return;
        }

        if (betweenAreas) return;
        if (Svc.Condition[ConditionFlag.InCombat] || Svc.Condition[ConditionFlag.Casting]) return;
        if (!Player.Interactable || Player.IsAnimationLocked) return;

        if (EzThrottler.Throttle("WYCrossPostTp", 2000))
        {
            if (!S.TeleporterIPC.TryTeleport(post, 0))
            {
                AutoHunt.NativeTeleport(post);
            }
            wasBetweenAreas = true;
        }
    }

    /// <summary>传送水晶完成/跳过后：按开关进入「自动获取车头」或直接进入「自动开启招募」。</summary>
    private static void EnterNextPhaseAfterCrystal()
    {
        if (P.Config.CrossRegionAutoFetchConductor)
        {
            phase = Phase.FetchConductors;
            stepStart = DateTime.Now;
            fetchEnqueued = false;
            Notify.Info("跨区：开始自动获取车头…");
        }
        else
        {
            phase = Phase.CreatePF;
            stepStart = DateTime.Now;
        }
    }

    // ===== 阶段 4：自动获取车头 =====

    private static void UpdateFetchConductors()
    {
        // 已有车头时跳过获取（避免覆盖手动设置的车头）
        if (!fetchEnqueued)
        {
            if (Conductor.IsValid)
            {
                Notify.Info("跨区：当前已有车头，跳过自动获取车头。");
                phase = Phase.CreatePF;
                stepStart = DateTime.Now;
                return;
            }
            fetchEnqueued = true;
            ConductorFetchService.Enqueue();
        }

        // 获取车头占用 TaskManager，等它跑完即进入下一阶段；超时 120 秒兜底
        // （超时时必须强制 Cancel：若任务链早已被 TaskManager 超时中止，Finish 不会执行，
        //   Running 会卡在 true，之后所有获取车头都会被"正在获取车头"拒绝）
        var busy = P.TaskManager.IsBusy || ConductorFetchService.Running;
        if (!busy)
        {
            phase = Phase.CreatePF;
            stepStart = DateTime.Now;
        }
        else if ((DateTime.Now - stepStart).TotalSeconds > 120)
        {
            Notify.Warning("跨区：自动获取车头超时，跳过并继续后续流程。");
            ConductorFetchService.Cancel();
            phase = Phase.CreatePF;
            stepStart = DateTime.Now;
        }
    }

    // ===== 阶段 5：自动开启招募 =====

    private static void UpdateCreatePF()
    {
        if (P.Config.CrossRegionAutoPF && !pfEnqueued)
        {
            pfEnqueued = true;
            if (P.Config.PfinderEnable)
            {
                Notify.Info("跨区：流程完成，自动开启队员招募…");
                TaskCreateHuntPF.Enqueue();
            }
            else
            {
                Notify.Error("跨区：流程完成。已启用「自动开启招募」，但「启用一键创建队员招募」未开启，不会自动开启招募。");
            }
        }
        else if (!pfEnqueued)
        {
            pfEnqueued = true;
            Notify.Info("跨区：流程完成（未启用自动开启招募）。");
        }

        // TaskCreateHuntPF 会占用 TaskManager，等它跑完即可结束状态机
        if (!P.TaskManager.IsBusy)
        {
            Reset();
        }
    }

    // ===== 时间表解析 =====

    /// <summary>
    /// 挑选「最近 upcoming」车次：把每个条目换算为距当前的分钟数（已过则视为明天，+1440），
    /// 取最小者。返回 (条目解析分钟数, 条目, 距当前分钟数 delta)；无有效条目返回 null。
    /// </summary>
    private static (int time, CrossRegionScheduleEntry entry, int delta)? PickTargetEntry()
    {
        var now = DateTime.Now;
        var nowMin = now.Hour * 60 + now.Minute;
        int? bestDelta = null;
        int bestTime = 0;
        CrossRegionScheduleEntry bestEntry = null;

        foreach (var e in P.Config.CrossRegionSchedule)
        {
            var t = ParseHHMM(e?.Time);
            if (t == null) continue;
            var delta = t.Value - nowMin;
            if (delta <= 0) delta += 1440;
            if (bestDelta == null || delta < bestDelta.Value)
            {
                bestDelta = delta;
                bestTime = t.Value;
                bestEntry = e;
            }
        }

        return bestDelta == null ? null : (bestTime, bestEntry, bestDelta.Value);
    }

    /// <summary>
    /// 找到狩猎时间表中「本地时间的下一个」条目：
    /// 时间晚于当前时间的最小者；若都不晚于当前时间，则取时间最小者（视为明天）。
    /// 返回 (解析后的分钟数, 条目)；无有效条目返回 null。
    /// </summary>
    private static (int time, CrossRegionScheduleEntry entry)? GetNextEntry()
    {
        var now = DateTime.Now;
        int? bestFuture = null;
        CrossRegionScheduleEntry bestFutureEntry = null;
        int? bestAny = null;
        CrossRegionScheduleEntry bestAnyEntry = null;

        foreach (var e in P.Config.CrossRegionSchedule)
        {
            var t = ParseHHMM(e?.Time);
            if (t == null) continue;
            if (bestAny == null || t.Value < bestAny.Value)
            {
                bestAny = t.Value;
                bestAnyEntry = e;
            }
            var nowMinutes = now.Hour * 60 + now.Minute;
            if (t.Value > nowMinutes && (bestFuture == null || t.Value < bestFuture.Value))
            {
                bestFuture = t.Value;
                bestFutureEntry = e;
            }
        }

        if (bestFuture != null) return (bestFuture.Value, bestFutureEntry);
        if (bestAny != null) return (bestAny.Value, bestAnyEntry);
        return null;
    }

    /// <summary>解析 HHMM 字符串为分钟数（0-1439），非法返回 null。</summary>
    public static int? ParseHHMM(string s)
    {
        if (string.IsNullOrWhiteSpace(s) || s.Length != 4 || !s.All(char.IsDigit)) return null;
        var h = int.Parse(s[..2]);
        var m = int.Parse(s[2..]);
        if (h > 23 || m > 59) return null;
        return h * 60 + m;
    }

    /// <summary>
    /// 狩猎时间表服务器下拉框数据：国服 4 个大区及其服务器，顺序与游戏「跨界传送」窗口一致
    /// （大区按 陆行鸟 → 莫古力 → 猫小胖 → 豆豆柴，各区内服务器按窗口内从上到下）。
    /// 数据为固定名单，不再读取角色当前大区——跨区目标可以在任意大区。
    /// </summary>
    public static List<(string Dc, List<string> Worlds)> GetScheduleWorldGroups()
        => InstanceMapDefaults.DcServers
            .Select(d => (d.Dc, d.Servers.ToList()))
            .ToList();

    /// <summary>获取角色当前所在服务器（世界）名称，用于流程提示。</summary>
    public static string GetCurrentWorldName() => InstanceController.GetCurrentWorldName();

    /// <summary>获取可传送水晶列表（RowId, 显示名），按名称排序。</summary>
    public static List<(uint Id, string Name)> GetTeleportableAetherytes()
    {
        var list = new List<(uint, string)>();
        try
        {
            foreach (var a in Svc.Data.GetExcelSheet<Aetheryte>())
            {
                if (!a.IsAetheryte) continue;
                var name = a.PlaceName.ValueNullable?.Name.ToString();
                if (string.IsNullOrEmpty(name)) continue;
                list.Add((a.RowId, name));
            }
        }
        catch (Exception e)
        {
            PluginLog.Warning($"[AutoHunt] 读取水晶列表失败: {e.Message}");
        }
        return list.OrderBy(x => x.Item2).ToList();
    }

    // ===== 手动快捷操作（跨区页按钮：不进入跨区流程状态机，只做单步动作） =====

    /// <summary>「跨区后传送到水晶」旁的「立刻传送」：立刻传送到下拉框选中的水晶。
    /// 与跨区流程无关，随时可手动执行；下拉框为「不传送」时拒绝并提示。</summary>
    public static void TeleportToPostCrystalNow()
    {
        var post = P.Config.CrossRegionPostAetheryteId;
        if (post == 0)
        {
            Notify.Error("尚未设置传送水晶（下拉框当前为「不传送」）。");
            return;
        }
        if (!Player.Available)
        {
            Notify.Error("尚未进入游戏角色，无法传送。");
            return;
        }
        if (Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51])
        {
            Notify.Info("正在过图，请稍后再试。");
            return;
        }
        if (Svc.Condition[ConditionFlag.InCombat])
        {
            Notify.Error("战斗中无法传送。");
            return;
        }

        var name = GetTeleportableAetherytes().FirstOrDefault(a => a.Id == post).Name ?? $"水晶 {post}";
        if (!S.TeleporterIPC.TryTeleport(post, 0))
        {
            AutoHunt.NativeTeleport(post);
            PluginLog.Information($"[AutoHunt] 立刻传送：Teleporter 不可用，改用游戏原生传送 → {name}（{post}）");
        }
        else
        {
            PluginLog.Information($"[AutoHunt] 立刻传送 → {name}（{post}）");
        }
        Notify.Info($"正在传送到 {name}…");
    }

    /// <summary>时间表行的「服务器传送」：立刻执行 DR 跨区指令（默认 /pdr worldtravel &lt;服务器&gt;），
    /// 直接前往该服务器，不走跨区流程（不取消车头、不传送水晶、不获取车头、不开招募）。</summary>
    public static void TravelToWorldNow(string world)
    {
        var target = world?.Trim() ?? "";
        if (target.IsNullOrEmpty())
        {
            Notify.Error("请先在该行选择目标服务器。");
            return;
        }
        if (!Player.Available)
        {
            Notify.Error("尚未进入游戏角色，无法跨区。");
            return;
        }
        if (Active)
        {
            Notify.Error("跨区流程正在进行中，请等流程结束后再手动跨区。");
            return;
        }
        if (Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51])
        {
            Notify.Info("正在过图，请稍后再试。");
            return;
        }

        var cur = GetCurrentWorldName();
        if (string.Equals(cur, target, StringComparison.Ordinal))
        {
            Notify.Info($"当前已在「{target}」，无需跨区。");
            return;
        }

        Chat.ExecuteCommand($"{WorldTravelCommand} {target}");
        PluginLog.Information($"[AutoHunt] 手动跨区：{WorldTravelCommand} {target}（当前 {cur}）");
        Notify.Info($"已发送跨区指令，正在前往「{target}」…");
    }
}
