using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace FriendScope.Windows;

/// <summary>
/// 关闭主窗口后留在画面上的圆形按钮。不显示好友内容，点一下就把完整界面展开。
/// 按住拖动可以换位置，位置记进配置；右键有「打开 / 立即刷新 / 隐藏按钮」。
/// </summary>
public sealed class FloatingButton : Window
{
    private static readonly Vector4 RingColor = new(1.00f, 0.84f, 0.42f, 0.90f);
    private static readonly Vector4 RingHoverColor = new(1.00f, 0.93f, 0.65f, 1.00f);
    private static readonly Vector4 FillColor = new(0.10f, 0.10f, 0.15f, 0.92f);
    private static readonly Vector4 FillHoverColor = new(0.20f, 0.17f, 0.24f, 0.97f);
    private static readonly Vector4 GlyphColor = new(1.00f, 0.84f, 0.42f, 1.00f);

    private const float ButtonSize = 56f;

    private readonly Configuration config;
    private readonly Action saveConfig;
    private readonly Action openMain;
    private readonly Action requestRefresh;

    private Vector2 lastPosition;
    private bool hasPosition;
    private bool dragging;
    private bool draggedThisPress;

    public FloatingButton(Configuration config, Action saveConfig, Action openMain, Action requestRefresh)
        : base("好友雷达按钮###FriendScopeFloat")
    {
        this.config = config;
        this.saveConfig = saveConfig;
        this.openMain = openMain;
        this.requestRefresh = requestRefresh;

        Size = new Vector2(ButtonSize, ButtonSize);
        SizeCondition = ImGuiCond.Always;
        BgAlpha = 0f;
        RespectCloseHotkey = false;
        AllowPinning = false;
        AllowClickthrough = false;
        ShowCloseButton = false;

        Flags = ImGuiWindowFlags.NoTitleBar
                | ImGuiWindowFlags.NoResize
                | ImGuiWindowFlags.NoScrollbar
                | ImGuiWindowFlags.NoCollapse
                | ImGuiWindowFlags.NoSavedSettings
                | ImGuiWindowFlags.NoMove
                | ImGuiWindowFlags.NoBackground
                | ImGuiWindowFlags.NoFocusOnAppearing
                | ImGuiWindowFlags.NoNav;
    }

    public override void OnOpen()
    {
        var display = ImGui.GetIO().DisplaySize;
        Vector2 position;

        if (config.MiniWindowX >= 0 && config.MiniWindowY >= 0)
        {
            position = new Vector2(config.MiniWindowX, config.MiniWindowY);
            position.X = Math.Clamp(position.X, 0f, MathF.Max(0f, display.X - ButtonSize));
            position.Y = Math.Clamp(position.Y, 0f, MathF.Max(0f, display.Y - ButtonSize));
        }
        else
        {
            position = new Vector2(
                MathF.Max(16f, display.X - ButtonSize - 28f),
                MathF.Max(16f, display.Y * 0.52f));
        }

        Position = position;
        PositionCondition = ImGuiCond.Appearing;
    }

    public override void OnClose()
    {
        if (!hasPosition)
            return;

        config.MiniWindowX = lastPosition.X;
        config.MiniWindowY = lastPosition.Y;
        saveConfig();
    }

    public override void Draw()
    {
        var windowPos = ImGui.GetWindowPos();
        var windowSize = ImGui.GetWindowSize();
        var center = windowPos + (windowSize / 2f);
        var radius = MathF.Min(windowSize.X, windowSize.Y) * 0.5f - 2f;

        lastPosition = windowPos;
        hasPosition = true;

        ImGui.SetCursorScreenPos(windowPos);
        ImGui.InvisibleButton("##friendscope-float-button", windowSize);

        var hovered = ImGui.IsItemHovered();
        var activated = ImGui.IsItemActivated();
        var deactivated = ImGui.IsItemDeactivated();

        if (activated)
        {
            dragging = false;
            draggedThisPress = false;
        }

        if (ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
        {
            dragging = true;
            draggedThisPress = true;
            ImGui.SetWindowPos(ImGui.GetWindowPos() + ImGui.GetIO().MouseDelta);
            windowPos = ImGui.GetWindowPos();
            lastPosition = windowPos;
            center = windowPos + (windowSize / 2f);
        }

        if (dragging && ImGui.IsMouseReleased(ImGuiMouseButton.Left))
        {
            dragging = false;
            config.MiniWindowX = lastPosition.X;
            config.MiniWindowY = lastPosition.Y;
            saveConfig();
        }

        // 左键点一下（没有拖动过）就展开完整界面
        if (deactivated && !draggedThisPress && ImGui.IsMouseReleased(ImGuiMouseButton.Left))
            openMain();

        if (hovered)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

            if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
                ImGui.OpenPopup("##friendscope-float-menu");
        }

        DrawMenu();

        // 圆形按钮本体
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddCircleFilled(center, radius, ImGui.ColorConvertFloat4ToU32(hovered ? FillHoverColor : FillColor), 48);
        drawList.AddCircle(center, radius, ImGui.ColorConvertFloat4ToU32(hovered ? RingHoverColor : RingColor), 48, 2.5f);

        var textSize = ImGui.CalcTextSize("友");
        drawList.AddText(center - (textSize / 2f), ImGui.ColorConvertFloat4ToU32(GlyphColor), "友");

        if (hovered && !dragging)
            ImGui.SetTooltip("好友雷达 · 点击展开");
    }

    private void DrawMenu()
    {
        if (!ImGui.BeginPopup("##friendscope-float-menu"))
            return;

        if (ImGui.MenuItem("打开好友雷达"))
            openMain();

        if (ImGui.MenuItem("立即刷新"))
            requestRefresh();

        ImGui.Separator();
        if (ImGui.MenuItem("隐藏按钮（主窗口里可以重新打开）"))
        {
            config.ShowFloatButton = false;
            saveConfig();
            IsOpen = false;
        }

        ImGui.EndPopup();
    }
}
