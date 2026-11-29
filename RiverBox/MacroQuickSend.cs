using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using ECommons.Automation;
using ECommons.DalamudServices;

namespace RiverBox;

public class MacroQuickSend : IDisposable
{
    [DllImport("user32.dll")]
    private static extern bool OpenClipboard(uint hWndNewOwner);
    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();
    [DllImport("user32.dll")]
    private static extern bool EmptyClipboard();
    [DllImport("user32.dll")]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);
    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardData(uint uFormat);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);
    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr hMem);
    [DllImport("kernel32.dll")]
    private static extern UIntPtr GlobalSize(IntPtr hMem);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;

    private static void SetClipboardText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (!OpenClipboard(0)) return;

        try
        {
            if (!EmptyClipboard()) return;

            var bytes = Encoding.Unicode.GetBytes(text + "\0");
            var hMem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes.Length);
            if (hMem == IntPtr.Zero) return;

            var dest = GlobalLock(hMem);
            if (dest == IntPtr.Zero)
            {
                GlobalFree(hMem);
                return;
            }

            Marshal.Copy(bytes, 0, dest, bytes.Length);
            GlobalUnlock(hMem);

            // 成功后内存所有权移交系统，不能再 GlobalFree；失败才需要释放。
            if (SetClipboardData(CF_UNICODETEXT, hMem) == IntPtr.Zero)
                GlobalFree(hMem);
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static string GetClipboardText()
    {
        if (!OpenClipboard(0)) return "";
        try
        {
            var hMem = GetClipboardData(CF_UNICODETEXT);
            if (hMem == IntPtr.Zero) return "";
            var ptr = GlobalLock(hMem);
            if (ptr == IntPtr.Zero) return "";
            var text = Marshal.PtrToStringUni(ptr);
            GlobalUnlock(hMem);
            return text ?? "";
        }
        finally
        {
            CloseClipboard();
        }
    }

    private struct HeaderDragState
    {
        public Vector2 PressPos;
        public bool Dragged;
    }

    private static Config _config = new();
    private static HeaderDragState _headerDrag;
    private static bool _drawing;
    private static string _importMessage = "";
    private static DateTime _importMessageTime = DateTime.MinValue;

    private static readonly Vector4 WindowBg = new(0.03f, 0.02f, 0.06f, 0.97f);
    private static readonly Vector4 PrimaryText = new(0.9f, 0.95f, 1f, 1f);
    private static readonly Vector4 SecondaryText = new(0.5f, 0.7f, 0.8f, 0.8f);
    private static readonly Vector4 AccentColor = new(0f, 1f, 1f, 1f);
    private static readonly Vector4 NeonPurple = new(0.6f, 0.2f, 1f, 1f);
    private static readonly Vector4 NeonPink = new(1f, 0.1f, 0.5f, 1f);
    private static readonly Vector4 BtnBgNormal = new(0.08f, 0.06f, 0.14f, 0.9f);
    private static readonly Vector4 BorderGlow = new(0f, 0.8f, 1f, 0.3f);
    private static readonly Vector4 SuccessColor = new(0.2f, 1f, 0.4f, 1f);
    private static readonly Vector4 WarningColor = new(1f, 0.8f, 0.2f, 1f);

    public bool Enabled => _config.ModuleEnabled;
    public bool ShowFloating => _config.ShowFloating;

    public MacroQuickSend()
    {
        _config = LoadConfig();
        Svc.PluginInterface.UiBuilder.Draw += OnDraw;
    }

    public void Dispose()
    {
        Svc.PluginInterface.UiBuilder.Draw -= OnDraw;
    }

    /// <summary>在窗口内容区顶部画一条可拖动标题栏：按住拖动移动窗口，单击返回 true；Ctrl+右键通过 closeRequested 回传。</summary>
    private static bool DrawDraggableHeader(string windowName, string text, float width, Vector4 color, out bool closeRequested)
    {
        closeRequested = false;
        var dl = ImGui.GetWindowDrawList();
        var pos = ImGui.GetCursorScreenPos();
        float h = 24f;
        var min = pos;
        var max = pos + new Vector2(width > 0 ? width : ImGui.GetContentRegionAvail().X, h);

        ImGui.InvisibleButton($"###dragHeader", new Vector2(max.X - min.X, h));

        // hover 高亮，给"可点可拖"一点视觉反馈
        if (ImGui.IsItemHovered())
        {
            dl.AddRectFilled(min, max, ImGui.GetColorU32(new Vector4(0f, 0.8f, 1f, 0.12f)), 4f);
            ImGui.SetTooltip("左键单击: 折叠/展开\n左键拖动: 移动窗口\nCtrl+右键: 关闭悬浮窗");
        }

        // Ctrl+右键：直接关闭悬浮窗
        if (ImGui.GetIO().KeyCtrl && ImGui.IsItemClicked(ImGuiMouseButton.Right))
            closeRequested = true;

        // 拖动：按下记录起点，移动超过 4px 判定为拖动，用 SetWindowPos 移动窗口
        if (ImGui.IsItemActivated())
        {
            _headerDrag.PressPos = ImGui.GetMousePos();
            _headerDrag.Dragged = false;
        }
        if (ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
        {
            if ((ImGui.GetMousePos() - _headerDrag.PressPos).Length() > 4f)
                _headerDrag.Dragged = true;
            if (_headerDrag.Dragged)
            {
                Vector2 delta = ImGui.GetMouseDragDelta(ImGuiMouseButton.Left);
                if (delta != Vector2.Zero)
                {
                    Vector2 wp = ImGui.GetWindowPos();
                    ImGui.SetWindowPos(windowName, new Vector2(wp.X + delta.X, wp.Y + delta.Y));
                    ImGui.ResetMouseDragDelta(ImGuiMouseButton.Left);
                }
            }
        }

        bool released = ImGui.IsItemDeactivated() && ImGui.IsMouseReleased(ImGuiMouseButton.Left);
        bool clicked = released && !_headerDrag.Dragged;
        ImGui.SameLine(0f, 0f);
        ImGui.SetCursorScreenPos(pos);
        ImGui.Dummy(new Vector2(0, h)); // 占位，下面用 DrawList 画文字（不参与布局）

        // 文字垂直居中
        var tp = pos + new Vector2(4f, (h - ImGui.GetFontSize()) * 0.5f);
        dl.AddText(tp, ImGui.GetColorU32(color), text);
        return clicked;
    }

    private static void OnDraw()
    {
        if (!_config.ShowFloating || _drawing) return;

        _drawing = true;
        var begun = false;
        try
        {
            ImGui.PushStyleColor(ImGuiCol.WindowBg, WindowBg);
            ImGui.PushStyleColor(ImGuiCol.Border, BorderGlow);
            ImGui.PushStyleColor(ImGuiCol.BorderShadow, new Vector4(0f, 0f, 0f, 0f));
            ImGui.PushStyleColor(ImGuiCol.TitleBg, new Vector4(0.04f, 0.02f, 0.08f, 1f));
            ImGui.PushStyleColor(ImGuiCol.TitleBgActive, new Vector4(0.06f, 0.03f, 0.12f, 1f));
            ImGui.PushStyleColor(ImGuiCol.Button, BtnBgNormal);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.15f, 0.08f, 0.28f, 0.95f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.2f, 0.1f, 0.35f, 1f));
            ImGui.PushStyleColor(ImGuiCol.Text, PrimaryText);
            ImGui.PushStyleColor(ImGuiCol.Header, new Vector4(0.06f, 0.04f, 0.12f, 0.9f));
            ImGui.PushStyleColor(ImGuiCol.HeaderHovered, new Vector4(0f, 0.6f, 0.8f, 0.4f));
            ImGui.PushStyleColor(ImGuiCol.HeaderActive, new Vector4(0f, 0.4f, 0.6f, 0.5f));

            ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 8f);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(12, 8));
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 6f);

            var show = _config.ShowFloating;
            ImGui.Begin(
                "##MQS Floating",
                ref show,
                ImGuiWindowFlags.AlwaysAutoResize |
                ImGuiWindowFlags.NoTitleBar |
                ImGuiWindowFlags.NoScrollbar);
            begun = true;

            // 标题栏：单击折叠/展开，按住拖动移动窗口（折叠态也能拖）
            bool folded = _config.FloatingCollapsed;
            float foldW = folded ? ImGui.CalcTextSize("快捷发宏").X + 46f : 0f;
            if (DrawDraggableHeader("##MQS Floating", "快捷发宏", foldW, AccentColor, out bool closeFloating))
            {
                folded = !folded;
                _config.FloatingCollapsed = folded;
                SaveConfig(_config);
            }
            if (closeFloating)
                show = false; // 末尾 if (!show) 会统一持久化

            if (!folded)
            {
            ImGui.Separator();

            for (int g = 0; g < _config.Groups.Count; g++)
            {
                var group = _config.Groups[g];
                if (group.Macros.Count == 0) continue;

                bool collapsed = _config.CollapsedGroupIndices.Contains(g);

                ImGui.PushStyleColor(ImGuiCol.Text, NeonPurple);
                if (ImGui.Selectable($"{group.Name}###grp_{g}", false, ImGuiSelectableFlags.None, new Vector2(0, 22)))
                {
                    if (collapsed) _config.CollapsedGroupIndices.Remove(g);
                    else _config.CollapsedGroupIndices.Add(g);
                    SaveConfig(_config);
                }
                ImGui.PopStyleColor();

                if (collapsed) continue;

                ImGui.Indent(10f);

                const float btnWidth = 80f;
                const int cols = 3;

                for (int i = 0; i < group.Macros.Count; i++)
                {
                    if (i % cols != 0) ImGui.SameLine();

                    string name = string.IsNullOrWhiteSpace(group.Macros[i].Name)
                        ? $"[宏 {i + 1}]"
                        : group.Macros[i].Name;

                    ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.08f, 0.06f, 0.14f, 0.9f));
                    ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0f, 0.8f, 1f, 0.3f));
                    ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.6f, 0.2f, 1f, 0.5f));
                    ImGui.PushStyleColor(ImGuiCol.Text, AccentColor);

                    if (ImGui.Button(name, new Vector2(btnWidth, 0)))
                    {
                        SendMacro(group.Macros[i].Command);
                    }

                    ImGui.PopStyleColor(4);
                }

                ImGui.Unindent(10f);
                ImGui.Spacing();
            }
            } // !folded

            if (!show)
            {
                _config.ShowFloating = false;
                SaveConfig(_config);
            }
        }
        finally
        {
            // 样式必须在对应的 Begin/End 之后成对弹出；放入 finally 避免异常时
            // ImGui 样式栈失衡（原先 12 个 Push 只 Pop 了 10 个，每帧泄漏 2 个）。
            if (begun)
                ImGui.End();
            ImGui.PopStyleVar(3);
            ImGui.PopStyleColor(12);
            _drawing = false;
        }
    }

    public void ToggleFloatingWindow()
    {
        if (!_config.ModuleEnabled)
        {
            _config.ShowFloating = false;
            SaveConfig(_config);
            return;
        }
        _config.ShowFloating = !_config.ShowFloating;
        SaveConfig(_config);
    }

    public void DrawConfig()
    {
        ImGui.TextColored(AccentColor, "宏快捷发送");
        ImGui.TextColored(SecondaryText, "预设宏文本，一键发送，支持分组与导入导出");
        ImGui.Spacing();

        bool moduleEnabled = _config.ModuleEnabled;
        if (ImGui.Checkbox("启用模块", ref moduleEnabled))
        { _config.ModuleEnabled = moduleEnabled; SaveConfig(_config); }

        ImGui.SameLine();
        ImGui.TextColored(_config.ModuleEnabled ? SuccessColor : WarningColor,
            _config.ModuleEnabled ? "[已启用]" : "[已禁用]");

        if (!_config.ModuleEnabled)
            return;

        ImGui.Spacing();

        int lineDelay = _config.LineDelayMs;
        ImGui.SetNextItemWidth(200);
        if (ImGui.SliderInt("多行发送间隔(ms)", ref lineDelay, 0, 2000))
        {
            _config.LineDelayMs = lineDelay;
            SaveConfig(_config);
        }

        ImGui.Spacing();

        if (!_config.ModuleEnabled)
            ImGui.BeginDisabled();

        if (ImGui.Button(_config.ShowFloating ? "关闭悬浮窗" : "打开悬浮窗", new Vector2(150, 34)))
        {
            if (_config.ModuleEnabled)
            {
                _config.ShowFloating = !_config.ShowFloating;
                SaveConfig(_config);
            }
        }

        if (!_config.ModuleEnabled)
            ImGui.EndDisabled();

        ImGui.SameLine();

        if (ImGui.Button("添加分组", new Vector2(100, 34)))
        {
            var count = _config.Groups.Count + 1;
            _config.Groups.Add(new MacroGroup { Name = $"分组{count}", Macros = new() });
            _config.SelectedGroup = _config.Groups.Count - 1;
            SaveConfig(_config);
        }

        ImGui.SameLine();

        if (ImGui.Button("导出当前分组", new Vector2(130, 34)))
            ExportGroup();

        ImGui.SameLine();

        if (ImGui.Button("导入到新分组", new Vector2(130, 34)))
            ImportNewGroup();

        if (!string.IsNullOrEmpty(_importMessage) && (DateTime.Now - _importMessageTime).TotalSeconds < 2)
        {
            ImGui.SameLine();
            ImGui.TextColored(SuccessColor, _importMessage);
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        if (_config.Groups.Count == 0)
        {
            ImGui.TextColored(NeonPink, "暂无分组，请点击「添加分组」");
            return;
        }

        if (_config.SelectedGroup < 0 || _config.SelectedGroup >= _config.Groups.Count)
            _config.SelectedGroup = 0;

        var groupNames = _config.Groups.Select(g => string.IsNullOrWhiteSpace(g.Name) ? "未命名" : g.Name).ToArray();

        int selected = _config.SelectedGroup;
        ImGui.SetNextItemWidth(200);
        if (ImGui.Combo("当前分组", ref selected, groupNames, groupNames.Length))
        {
            _config.SelectedGroup = selected;
            SaveConfig(_config);
        }

        ImGui.SameLine();

        var currentGroup = _config.Groups[_config.SelectedGroup];
        string groupName = currentGroup.Name ?? "";
        ImGui.SetNextItemWidth(150);
        if (ImGui.InputText("分组名", ref groupName, 50))
            currentGroup.Name = groupName;

        if (ImGui.IsItemDeactivatedAfterEdit())
            SaveConfig(_config);

        ImGui.SameLine();

        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.75f, 0.18f, 0.18f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.88f, 0.24f, 0.24f, 1f));

        if (ImGui.Button("删除分组", new Vector2(100, 34)) && _config.Groups.Count > 1)
        {
            _config.Groups.RemoveAt(_config.SelectedGroup);
            if (_config.SelectedGroup >= _config.Groups.Count)
                _config.SelectedGroup = _config.Groups.Count - 1;
            SaveConfig(_config);
        }

        ImGui.PopStyleColor(2);

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        ImGui.Columns(2, "macro_columns", false);
        ImGui.SetColumnWidth(0, 150);
        ImGui.TextColored(SecondaryText, "宏命名");
        ImGui.NextColumn();
        ImGui.TextColored(SecondaryText, "宏指令");
        ImGui.Columns(1);

        ImGui.Spacing();

        var macros = currentGroup.Macros;
        int removeIndex = -1;

        for (int i = 0; i < macros.Count; i++)
        {
            var entry = macros[i];
            ImGui.PushID(i);

            ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0.05f, 0.04f, 0.08f, 0.55f));
            ImGui.BeginChild($"macro_row_{i}", new Vector2(0, 82), false);

            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 10f);
            ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(10, 8));
            ImGui.PushStyleColor(ImGuiCol.FrameBg, new Vector4(0.08f, 0.06f, 0.14f, 0.9f));
            ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, new Vector4(0.1f, 0.06f, 0.18f, 0.9f));
            ImGui.PushStyleColor(ImGuiCol.FrameBgActive, new Vector4(0.12f, 0.08f, 0.22f, 0.9f));

            string name = entry.Name ?? "";
            ImGui.SetCursorPosY(10);
            ImGui.SetNextItemWidth(110);
            if (ImGui.InputText("##name", ref name, 100))
                entry.Name = name;
            if (ImGui.IsItemDeactivatedAfterEdit())
                SaveConfig(_config);

            ImGui.SameLine();

            string cmd = entry.Command ?? "";
            ImGui.SetNextItemWidth(420);
            if (ImGui.InputTextMultiline("##cmd", ref cmd, 500, new Vector2(420, 52)))
                entry.Command = cmd;
            if (ImGui.IsItemDeactivatedAfterEdit())
                SaveConfig(_config);

            ImGui.PopStyleColor(3);
            ImGui.PopStyleVar(2);

            ImGui.SameLine();

            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 8f);
            ImGui.PushStyleColor(ImGuiCol.Button, NeonPurple);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.7f, 0.3f, 1f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.5f, 0.15f, 0.9f, 1f));

            if (ImGui.Button("发送", new Vector2(55, 32)))
                SendMacro(entry.Command ?? "");

            ImGui.PopStyleColor(3);

            ImGui.SameLine();

            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.75f, 0.18f, 0.18f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.88f, 0.24f, 0.24f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.65f, 0.14f, 0.14f, 1f));

            if (ImGui.Button("删除", new Vector2(55, 32)))
                removeIndex = i;

            ImGui.PopStyleColor(3);

            ImGui.SameLine();

            bool canMoveUp = i > 0;
            bool canMoveDown = i < macros.Count - 1;

            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.15f, 0.12f, 0.25f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.2f, 0.15f, 0.35f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.12f, 0.1f, 0.2f, 1f));

            if (ImGui.Button("↑", new Vector2(32, 32)) && canMoveUp)
            {
                (macros[i], macros[i - 1]) = (macros[i - 1], macros[i]);
                SaveConfig(_config);
            }

            ImGui.SameLine();

            if (ImGui.Button("↓", new Vector2(32, 32)) && canMoveDown)
            {
                (macros[i], macros[i + 1]) = (macros[i + 1], macros[i]);
                SaveConfig(_config);
            }

            ImGui.PopStyleColor(3);
            ImGui.PopStyleVar();

            ImGui.EndChild();
            ImGui.PopStyleColor();
            ImGui.Spacing();
            ImGui.PopID();
        }

        if (removeIndex >= 0)
        {
            macros.RemoveAt(removeIndex);
            SaveConfig(_config);
        }

        ImGui.Spacing();

        if (ImGui.Button("添加宏", new Vector2(100, 34)))
        {
            macros.Add(new MacroEntry());
            SaveConfig(_config);
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        ImGui.TextColored(SecondaryText, "依赖插件: 无 (使用游戏内置聊天指令，无需额外插件)");
    }

    private static void SendMacro(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        var lines = text
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();

        if (lines.Count == 0) return;

        var delayMs = _config.LineDelayMs;

        if (lines.Count == 1)
        {
            Svc.Framework.RunOnTick(() => Chat.SendMessage(lines[0]));
            return;
        }

        Task.Run(async () =>
        {
            for (int i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                _ = Svc.Framework.RunOnTick(() => Chat.SendMessage(line));
                if (i < lines.Count - 1 && delayMs > 0)
                    await Task.Delay(delayMs);
            }
        });
    }

    private void ExportGroup()
    {
        try
        {
            if (_config.SelectedGroup < 0 || _config.SelectedGroup >= _config.Groups.Count)
            {
                _importMessage = "请先选择分组";
                _importMessageTime = DateTime.Now;
                return;
            }

            var group = _config.Groups[_config.SelectedGroup];
            var export = new MacroGroup
            {
                Name = group.Name,
                Macros = group.Macros.Select(m => new MacroEntry { Name = m.Name, Command = m.Command }).ToList()
            };
            var json = System.Text.Json.JsonSerializer.Serialize(export, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            SetClipboardText(json);
            _importMessage = "已复制到剪贴板";
            _importMessageTime = DateTime.Now;
        }
        catch (Exception ex)
        {
            _importMessage = $"导出失败: {ex.Message}";
            _importMessageTime = DateTime.Now;
        }
    }

    private void ImportNewGroup()
    {
        try
        {
            var clipboard = GetClipboardText();
            if (string.IsNullOrWhiteSpace(clipboard))
            {
                _importMessage = "剪贴板为空";
                _importMessageTime = DateTime.Now;
                return;
            }

            var imported = System.Text.Json.JsonSerializer.Deserialize<MacroGroup>(clipboard);
            if (imported == null || imported.Macros == null || imported.Macros.Count == 0)
            {
                _importMessage = "格式错误或数据为空";
                _importMessageTime = DateTime.Now;
                return;
            }

            var count = _config.Groups.Count + 1;
            var newGroup = new MacroGroup
            {
                Name = imported.Name ?? $"分组{count}",
                Macros = imported.Macros.Select(m => new MacroEntry { Name = m.Name, Command = m.Command }).ToList()
            };

            _config.Groups.Add(newGroup);
            _config.SelectedGroup = _config.Groups.Count - 1;
            SaveConfig(_config);
            _importMessage = $"导入成功: {newGroup.Name} ({newGroup.Macros.Count} 个宏)";
            _importMessageTime = DateTime.Now;
        }
        catch (Exception ex)
        {
            _importMessage = $"导入失败: {ex.Message}";
            _importMessageTime = DateTime.Now;
        }
    }

    private static Config LoadConfig()
    {
        try
        {
            var path = System.IO.Path.Combine(Svc.PluginInterface.ConfigDirectory.FullName, "MacroQuickSend.json");
            if (System.IO.File.Exists(path))
            {
                var cfg = System.Text.Json.JsonSerializer.Deserialize<Config>(System.IO.File.ReadAllText(path)) ?? new Config();
                cfg.Groups ??= new();
                cfg.Groups.RemoveAll(g => g is null);
                foreach (var g in cfg.Groups)
                {
                    g.Macros ??= new();
                    g.Macros.RemoveAll(m => m is null);
                    g.Name ??= "";
                }
                cfg.CollapsedGroupIndices ??= new();
                if (cfg.SelectedGroup < 0 || cfg.SelectedGroup >= cfg.Groups.Count)
                    cfg.SelectedGroup = 0;
                return cfg;
            }
        }
        catch { }
        return new Config();
    }

    private static void SaveConfig(Config config)
    {
        try
        {
            var path = System.IO.Path.Combine(Svc.PluginInterface.ConfigDirectory.FullName, "MacroQuickSend.json");
            System.IO.File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(config));
        }
        catch { }
    }

    public class MacroEntry
    {
        public string Name { get; set; } = "";
        public string Command { get; set; } = "";
    }

    public class MacroGroup
    {
        public string Name { get; set; } = "";
        public List<MacroEntry> Macros { get; set; } = new();
    }

    private class Config
    {
        public bool ModuleEnabled { get; set; } = false;
        public bool ShowFloating { get; set; } = false;
        public bool FloatingCollapsed { get; set; } = false;
        public List<MacroGroup> Groups { get; set; } = new();
        public int SelectedGroup { get; set; } = 0;
        public int LineDelayMs { get; set; } = 300;
        public HashSet<int> CollapsedGroupIndices { get; set; } = new();
    }
}
