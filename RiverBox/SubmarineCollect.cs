using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using ECommons.Automation;
using ECommons.DalamudServices;
using ECommons.GameHelpers;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Player = ECommons.GameHelpers.LegacyPlayer.Player;

namespace RiverBox;

public class SubmarineCollect : IDisposable
{
    private SubmarineConfig _config;
    private readonly CharacterSwitcher _switcher;
    private bool _isCollecting = false;
    private int _currentPresetIndex = -1;
    private string _statusMessage = "";
    private DateTime _lastStatusUpdate = DateTime.MinValue;

    private enum CollectState
    {
        Idle,
        Relogging,
        WaitingForCharacterReady,
        ExecutingPdr,
        WaitingAfterPdr,
        ClosingUI,
        Completed
    }

    private CollectState _currentState = CollectState.Idle;
    private Stopwatch _stateTimer = new();
    private string _currentCharacterName = "";
    private System.Diagnostics.Stopwatch _closingWatch = new();

    /// <summary>xsz 模式下首次检测到"所有艇都已收取"的时刻（TickCount64），0 表示尚未检测到。</summary>
    private long _collectedSince;

    private const int PdrExecDelayMs = 3000;
    private const int WaitAfterPdrMs = 50000;
    /// <summary>xsz 发包：确认所有艇都已收取后，再等 3 秒进入下一个角色。</summary>
    private const int XszAfterCollectDelayMs = 3000;

    public bool IsCollecting => _isCollecting;
    public string StatusMessage => _statusMessage;
    public SubmarineConfig Config => _config;
    public CharacterSwitcher Switcher => _switcher;

    public SubmarineCollect()
    {
        _config = SubmarineConfig.Load();
        _switcher = new CharacterSwitcher();
        Svc.Framework.Update += OnFrameworkUpdate;
    }

    public void Dispose()
    {
        Svc.Framework.Update -= OnFrameworkUpdate;
        _switcher.Dispose();
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        if (!_isCollecting || _currentState == CollectState.Idle)
            return;

        // 用户可能在收艇进行中删掉/重排预设，否则下面各状态会直接索引越界并每帧抛异常。
        if (_currentPresetIndex < 0 || _currentPresetIndex >= _config.CharacterPresets.Count)
        {
            StopCollecting();
            UpdateStatus("角色预设列表已变更，收艇已停止");
            return;
        }

        switch (_currentState)
        {
            case CollectState.Relogging:
                HandleReloggingState();
                break;
            case CollectState.WaitingForCharacterReady:
                HandleWaitingForCharacterReadyState();
                break;
            case CollectState.ExecutingPdr:
                HandleExecutingPdrState();
                break;
            case CollectState.WaitingAfterPdr:
                HandleWaitingAfterPdrState();
                break;
            case CollectState.ClosingUI:
                HandleClosingUIState();
                break;
        }
    }

    private void HandleReloggingState()
    {
        var preset = _config.CharacterPresets[_currentPresetIndex];
        var progress = $"({_currentPresetIndex + 1}/{_config.CharacterPresets.Count})";

        if (IsOnTargetCharacter(preset))
        {
            _switcher.Acknowledge();
            UpdateStatus($"切换完成，等待角色就绪... {progress}");
            _stateTimer.Restart();
            _currentState = CollectState.WaitingForCharacterReady;
            return;
        }

        if (_switcher.IsBusy)
        {
            var msg = $"{_switcher.Status} {progress}";
            if (msg != _statusMessage)
                UpdateStatus(msg);

            if (_stateTimer.ElapsedMilliseconds > 300000)
            {
                _switcher.Cancel("切号超时");
                HandleSwitchFailure("切号超时", progress);
            }
            return;
        }

        // 状态机已结束但没落在目标角色上
        HandleSwitchFailure(_switcher.Status, progress);
    }

    /// <summary>
    /// 切号未能落在目标角色上时的统一处理。
    /// 如果此时停在选人/标题界面（未登录），继续调度下一个角色必然秒失败，
    /// 所以直接停止收艇并提示手动登录，避免连环报错。
    /// </summary>
    private void HandleSwitchFailure(string reason, string progress)
    {
        _switcher.Acknowledge();

        if (!Svc.ClientState.IsLoggedIn)
        {
            StopCollecting();
            UpdateStatus($"切号失败：{reason}，当前未登录，已停止收艇（请手动登录后重试）");
            return;
        }

        UpdateStatus($"{reason}，跳过... {progress}");
        SkipToNextCharacter();
    }

    private void HandleWaitingForCharacterReadyState()
    {
        bool canMove = Player.Available
                       && !Svc.Condition[ConditionFlag.BetweenAreas]
                       && !Svc.Condition[ConditionFlag.BetweenAreas51];

        if (canMove)
        {
            UpdateStatus($"角色可移动，等待3秒... ({_currentPresetIndex + 1}/{_config.CharacterPresets.Count})");
            _stateTimer.Restart();
            _currentState = CollectState.ExecutingPdr;
        }
        else if (_stateTimer.ElapsedMilliseconds > 60000)
        {
            UpdateStatus($"等待角色就绪超时，跳过... ({_currentPresetIndex + 1}/{_config.CharacterPresets.Count})");
            SkipToNextCharacter();
        }
    }

    private void HandleExecutingPdrState()
    {
        if (_stateTimer.ElapsedMilliseconds >= PdrExecDelayMs)
        {
            UpdateStatus($"执行收艇指令 {_config.CollectCommand}... ({_currentPresetIndex + 1}/{_config.CharacterPresets.Count})");
            ExecuteCollectCommand();
            _collectedSince = 0;
            _stateTimer.Restart();
            _currentState = CollectState.WaitingAfterPdr;
        }
    }

    /// <summary>
    /// 发送收艇指令。勾选 xsz 发包时走 /xsz submarine start（不依赖 DailyRoutines），
    /// 否则维持原来的 /pdr submarine。自动收艇与单角色收艇共用此处。
    /// </summary>
    public void ExecuteCollectCommand()
    {
        Chat.ExecuteCommand(_config.CollectCommand);
    }

    private void HandleWaitingAfterPdrState()
    {
        var vessels = SubmarineStatus.GetVesselData();
        var progress = $"({_currentPresetIndex + 1}/{_config.CharacterPresets.Count})";

        // xsz 发包收艇：不看"是否重新出航"，只确认没有任何待收取的艇就算收完，
        // 再等 1 秒直接切下一个角色（不开面板，也没有窗口需要回调关闭）。
        if (_config.UseXszSubmarine)
        {
            bool allCollected = vessels.Count > 0 && vessels.All(v => !v.IsCompleted);

            if (allCollected)
            {
                if (_collectedSince == 0)
                {
                    _collectedSince = Environment.TickCount64;
                    UpdateStatus($"潜艇已全部收取，3 秒后切换角色... {progress}");
                }
                else if (Environment.TickCount64 - _collectedSince >= XszAfterCollectDelayMs)
                {
                    UpdateStatus($"收艇完成 {progress}");
                    CompleteCharacterCollect();
                    return;
                }
            }

            if (_stateTimer.ElapsedMilliseconds > 90000)
            {
                UpdateStatus($"等待收艇完成超时，跳过... {progress}");
                SkipToNextCharacter();
            }
            return;
        }

        // DailyRoutines 模式：维持原有的"全部重新出航 + 50 秒下限"再关界面。
        bool allVoyaging = vessels.Count > 0 && vessels.All(v => v.ReturnTime > 0 && !v.IsCompleted);

        if (allVoyaging && _stateTimer.ElapsedMilliseconds >= WaitAfterPdrMs)
        {
            UpdateStatus($"收艇完成，准备关闭界面... {progress}");
            _stateTimer.Restart();
            _closingWatch.Restart();
            _currentState = CollectState.ClosingUI;
            return;
        }

        if (_stateTimer.ElapsedMilliseconds > 90000)
        {
            UpdateStatus($"等待收艇完成超时，跳过... {progress}");
            SkipToNextCharacter();
        }
    }

    private void HandleClosingUIState()
    {
        // 配置被改成 0 或负数时会导致每帧刷 /pdr callback 指令，这里做下限保护。
        var callbackDelay = Math.Clamp(_config.DelayBetweenCallbacksMs, 100, 5000);
        if (_stateTimer.ElapsedMilliseconds < callbackDelay)
            return;

        _stateTimer.Restart();

        // 整体超时兜底：如果长时间仍无法关闭窗口，强制关闭并继续
        if (_closingWatch.ElapsedMilliseconds > 40000)
        {
            UpdateStatus($"关闭窗口超时，强制关闭并继续... ({_currentPresetIndex + 1}/{_config.CharacterPresets.Count})");
            TryForceCloseWindow();
            CompleteCharacterCollect();
            return;
        }

        // 状态 32 (OccupiedInQuestEvent)：用回调指令 4 关闭
        if (Svc.Condition[ConditionFlag.OccupiedInQuestEvent])
        {
            UpdateStatus($"关闭任务事件窗口 (回调4)... ({_currentPresetIndex + 1}/{_config.CharacterPresets.Count})");
            Chat.ExecuteCommand("/pdr callback SelectString 4");
            return;
        }

        // 状态 31 (OccupiedInEvent)：用回调指令 2 关闭
        if (Svc.Condition[ConditionFlag.OccupiedInEvent])
        {
            UpdateStatus($"关闭事件窗口 (回调2)... ({_currentPresetIndex + 1}/{_config.CharacterPresets.Count})");
            Chat.ExecuteCommand("/pdr callback SelectString 2");
            return;
        }

        // 状态 1 (NormalConditions)：窗口已关、角色可移动，切换角色
        if (!Svc.Condition[ConditionFlag.OccupiedInEvent] &&
            !Svc.Condition[ConditionFlag.OccupiedInQuestEvent])
        {
            UpdateStatus($"窗口已关闭，切换下一角色... ({_currentPresetIndex + 1}/{_config.CharacterPresets.Count})");
            CompleteCharacterCollect();
        }
    }

    private void CompleteCharacterCollect()
    {
        var preset = _config.CharacterPresets[_currentPresetIndex];
        var vessels = SubmarineStatus.GetVesselData();
        if (vessels.Count > 0)
        {
            _config.UpdateCache(preset.CharacterName, preset.WorldName, vessels);
            UpdateStatus($"已缓存 {preset.FullName} 的 {vessels.Count} 艘潜艇数据 ({_currentPresetIndex + 1}/{_config.CharacterPresets.Count})");
        }

        var counts = SubmarineStatus.GetInventoryCounts();
        if (counts.HasValue)
            _config.UpdateItemCounts(preset.CharacterName, preset.WorldName, counts.Value.Repair, counts.Value.Ceruleum);

        _stateTimer.Restart();
        _closingWatch.Reset();
        SkipToNextCharacter();
    }

    public void StartCollecting()
    {
        if (_isCollecting)
        {
            StopCollecting();
            return;
        }

        if (_config.CharacterPresets.Count == 0)
        {
            UpdateStatus("请先添加角色预设");
            return;
        }

        // 未登录（标题画面/选人界面）时无法切号，直接拒绝启动，避免一开始就失败。
        if (!Svc.ClientState.IsLoggedIn)
        {
            UpdateStatus("当前未登录，无法开始收艇");
            return;
        }

        bool anyCompleted = false;
        foreach (var preset in _config.CharacterPresets)
        {
            var cache = _config.GetCache(preset.CharacterName, preset.WorldName);
            if (cache != null && cache.Vessels.Any(v => v.IsCompleted))
            {
                anyCompleted = true;
                break;
            }
        }

        if (!anyCompleted)
        {
            UpdateStatus("未有任何潜水艇返航");
            return;
        }

        _isCollecting = true;
        _currentPresetIndex = 0;
        _currentState = CollectState.Idle;
        _closingWatch.Reset();
        UpdateStatus("开始多角色收艇...");
        ProcessNextCharacter();
    }

    public void StopCollecting()
    {
        _isCollecting = false;
        _currentPresetIndex = -1;
        _currentState = CollectState.Idle;
        _collectedSince = 0;
        _stateTimer.Reset();
        _closingWatch.Reset();
        _switcher.Cancel("已停止收艇");
        UpdateStatus("已停止收艇");
    }

    /// <summary>手动切到指定角色（不影响收艇流程）。</summary>
    public bool SwitchToCharacter(CharacterPreset preset)
    {
        var ok = _switcher.SwitchTo(preset);
        UpdateStatus(ok ? _switcher.Status : $"切号失败：{_switcher.Status}");
        return ok;
    }

    private void ProcessNextCharacter()
    {
        if (_currentPresetIndex >= _config.CharacterPresets.Count)
        {
            if (_config.CloseGameAfterCollect)
                ShutdownGameAfterCollect();
            else
                FinishAndReturnToFirstCharacter();
            return;
        }

        var preset = _config.CharacterPresets[_currentPresetIndex];
        _currentCharacterName = preset.FullName;

        if (!preset.Enabled)
        {
            UpdateStatus($"跳过 {preset.FullName} (已禁用)");
            _currentPresetIndex++;
            ProcessNextCharacter();
            return;
        }

        if (!HasReturnedSubmarine(preset))
        {
            UpdateStatus($"跳过 {preset.FullName} (无潜艇返回)");
            _currentPresetIndex++;
            ProcessNextCharacter();
            return;
        }

        if (IsOnTargetCharacter(preset))
        {
            UpdateStatus($"已在 {preset.FullName}，直接收艇");
            _stateTimer.Restart();
            _currentState = CollectState.ExecutingPdr;
            return;
        }

        UpdateStatus($"正在处理: {preset.FullName} ({_currentPresetIndex + 1}/{_config.CharacterPresets.Count})");

        if (!_switcher.SwitchTo(preset))
        {
            var reason = _switcher.Status;
            StopCollecting();
            UpdateStatus($"切号启动失败：{reason}，已停止");
            return;
        }

        _stateTimer.Restart();
        _currentState = CollectState.Relogging;
    }

    /// <summary>
    /// 全部收艇结束后，切回列表最上方的第一个角色（若已在则不动）。
    /// 收艇循环到此结束，切号交由 CharacterSwitcher 自行驱动。
    /// </summary>
    private void FinishAndReturnToFirstCharacter()
    {
        _isCollecting = false;
        _currentState = CollectState.Idle;

        if (_config.CharacterPresets.Count == 0)
        {
            UpdateStatus("所有角色收艇完成");
            return;
        }

        var first = _config.CharacterPresets[0];
        if (IsOnTargetCharacter(first))
        {
            UpdateStatus($"所有角色收艇完成，已停在首个角色 {first.FullName}");
            return;
        }

        UpdateStatus($"所有角色收艇完成，切回首个角色 {first.FullName}...");
        if (!_switcher.SwitchTo(first))
            UpdateStatus($"收艇完成，但切回首个角色失败：{_switcher.Status}");
    }

    /// <summary>
    /// 全部收艇结束后直接关闭游戏（/xlkill），不再切回首个角色。
    /// </summary>
    private void ShutdownGameAfterCollect()
    {
        _isCollecting = false;
        _currentState = CollectState.Idle;
        UpdateStatus("所有角色收艇完成，关闭游戏...");
        Chat.ExecuteCommand("/xlkill");
    }

    private bool HasReturnedSubmarine(CharacterPreset preset)
    {
        if (IsOnTargetCharacter(preset))
        {
            var vessels = SubmarineStatus.GetVesselData();
            if (vessels.Count > 0)
                return vessels.Any(v => v.IsCompleted);
        }

        var cache = _config.GetCache(preset.CharacterName, preset.WorldName);
        return cache != null && cache.Vessels.Any(v => v.IsCompleted);
    }

    private static bool IsOnTargetCharacter(CharacterPreset preset)
    {
        if (!Player.Available)
            return false;
        if (Player.Name != preset.CharacterName)
            return false;
        if (Player.HomeWorld != preset.WorldName)
            return false;
        return true;
    }

    private void SkipToNextCharacter()
    {
        _currentPresetIndex++;
        _stateTimer.Reset();
        ProcessNextCharacter();
    }

    private void UpdateStatus(string message)
    {
        _statusMessage = message;
        _lastStatusUpdate = DateTime.Now;
        Svc.Log.Info($"[SubmarineCollect] {message}");
    }

    private static void TryForceCloseWindow()
    {
        try
        {
            unsafe
            {
                var addonPtr = Svc.GameGui.GetAddonByName("SelectString");
                if (addonPtr == default) return;
                var addon = (FFXIVClientStructs.FFXIV.Component.GUI.AtkUnitBase*)addonPtr.Address;
                addon->Close(true);
            }
        }
        catch { }
    }

    public void AddCurrentCharacter()
    {
        var localPlayer = Player.Object;
        if (localPlayer != null)
        {
            var playerName = localPlayer.Name.ToString();
            var worldName = localPlayer.HomeWorld.Value.Name.ToString();
            _config.AddPreset(playerName, worldName);
            UpdateStatus($"已添加当前角色: {playerName}@{worldName}");
        }
        else
        {
            UpdateStatus("无法获取当前角色信息");
        }
    }
}

public class SubmarineCharacterInfo
{
    public string CharacterName { get; set; } = "";
    public string WorldName { get; set; } = "";
    public List<SubmarineData> Submarines { get; set; } = [];
    public DateTime LastUpdateTime { get; set; } = DateTime.MinValue;
}

public class SubmarineData
{
    public int Index { get; set; } = 0;
    public uint VentureId { get; set; } = 0;
    public DateTime? ReturnTime { get; set; } = null;
    public bool IsCompleted => ReturnTime.HasValue && ReturnTime <= DateTime.Now;
}
